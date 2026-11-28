"""Unit tests for the 3-head RTS Laya LeJEPA engine, semantic state, and legal masks."""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
FIXTURES_DIR = REPO_ROOT / "ai" / "mcp-server" / "fixtures"
if str(REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT))

from ai.laya.laya_engine import LayaEngine  # noqa: E402
from ai.laya.laya_server import create_laya_app  # noqa: E402
from ai.laya.laya_train import train_laya  # noqa: E402
from ai.laya.make_dataset import build_dataset  # noqa: E402
from ai.laya.rts_state import (  # noqa: E402
    FEATURE_NAMES,
    HEADS,
    classify_phase,
    featurize,
    hard_legal_actions,
    project_snapshot_to_laya_state,
    soft_legal_actions,
)


class LayaCoreTestCase(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls._tmp = tempfile.TemporaryDirectory()
        cls.tmp_dir = Path(cls._tmp.name)
        cls.data_dir = cls.tmp_dir / "data"
        cls.model_dir = cls.tmp_dir / "model"
        cls.examples = build_dataset(output_path=cls.data_dir / "examples.jsonl", seed=123)
        cls.bundle, cls.ckpt_path, cls.metrics = train_laya(
            data_dir=cls.data_dir,
            model_dir=cls.model_dir,
            epochs=10,
            seed=123,
        )

    @classmethod
    def tearDownClass(cls) -> None:
        cls._tmp.cleanup()

    def test_snapshot_projection_featurize_and_phase_classification(self) -> None:
        early = json.loads((FIXTURES_DIR / "early_game_fog.json").read_text(encoding="utf-8"))
        mid = json.loads((FIXTURES_DIR / "mid_game_cavalry_threat.json").read_text(encoding="utf-8"))

        s_early = project_snapshot_to_laya_state(early)
        self.assertEqual(len(featurize(s_early)), len(FEATURE_NAMES))
        self.assertEqual(s_early["enemyMilitaryCount"], 0)
        self.assertEqual(s_early["phase"], "EXPAND")

        s_mid = project_snapshot_to_laya_state(mid)
        self.assertEqual(len(featurize(s_mid)), len(FEATURE_NAMES))
        self.assertTrue(s_mid["enemyHasCavalry"])
        self.assertEqual(s_mid["enemyMilitaryCount"], 3)
        self.assertIn(s_mid["phase"], ("UNDER_ATTACK", "ARMY_ADVANTAGE"))

        # Verify enemy_army_destroyed recentEvent transition
        mid_cleared = json.loads(json.dumps(mid))
        mid_cleared["VisibleEnemyUnits"] = []
        s_cleared = project_snapshot_to_laya_state(mid_cleared, prev_state=s_mid)
        self.assertIn("enemy_army_destroyed", s_cleared["recentEvents"])
        self.assertEqual(s_cleared["phase"], "ENEMY_ARMY_DESTROYED")

    def test_hard_and_soft_legal_action_masks_block_illegal_moves(self) -> None:
        # Pop-capped at 5/5 with 260W/140I/175F, no Barracks, no Gold discovered
        state = {
            "wood": 260,
            "iron": 140,
            "food": 175,
            "gold": 0,
            "currentPopulation": 5,
            "maxPopulation": 5,
            "freePop": 0,
            "techTier": 1,
            "workerCount": 5,
            "friendlyMilitaryCount": 0,
            "enemyMilitaryCount": 0,
            "enemyVillagersVisible": 0,
            "enemyBuildingsVisible": 0,
            "hasTcReady": True,
            "canUpgradeTc": True,
            "hasBarracks": False,
            "hasBarracksReady": False,
            "availableFarmSlots": 0,
            "woodDiscovered": True,
            "ironDiscovered": True,
            "goldDiscovered": False,
        }
        hard = hard_legal_actions(state)
        self.assertNotIn("TRAIN_WORKER", hard["production"])  # pop capped!
        self.assertNotIn("TRAIN_SPEARMAN", hard["production"])  # no T2 Barracks!
        self.assertNotIn("UPGRADE_TC_T2", hard["production"])  # insufficient resources!
        self.assertIn("BUILD_HOUSE", hard["production"])
        self.assertNotIn("GATHER_GOLD", hard["workers"])  # gold not discovered!
        self.assertNotIn("GATHER_FOOD_FARM", hard["workers"])  # no farm slots!
        self.assertNotIn("ATTACK_ARMY", hard["army"])  # no visible enemy!

        # Soft mask removes BUILD_HOUSE when freePop > 2 (user rule!)
        plenty_pop = dict(state)
        plenty_pop["maxPopulation"] = 15
        plenty_pop["freePop"] = 10
        soft = soft_legal_actions(plenty_pop)
        self.assertNotIn("BUILD_HOUSE", soft["production"])
        self.assertIn("TRAIN_WORKER", soft["production"])

    def test_dataset_examples_are_100_percent_legal(self) -> None:
        self.assertGreaterEqual(len(self.examples), 800)
        for ex in self.examples:
            legal = hard_legal_actions(ex["state"])
            for head in HEADS:
                self.assertIn(ex["moves"][head], legal[head], msg=f"Illegal example {ex['id']} head={head}")

    def test_three_head_decision_novelty_and_instant_live_teaching(self) -> None:
        engine = LayaEngine(model_dir=self.model_dir, data_dir=self.data_dir, auto_train_if_missing=False)
        self.assertGreaterEqual(engine.health()["memory"], 800)

        # Mid-game cavalry threat -> should choose legal counter & defensive/counter army move
        mid = json.loads((FIXTURES_DIR / "mid_game_cavalry_threat.json").read_text(encoding="utf-8"))
        state, decision = engine.decide_from_snapshot(mid)
        soft = soft_legal_actions(state)
        for head in HEADS:
            self.assertIn(decision["actions"][head], soft[head])
        self.assertLess(decision["latencyMs"], 200.0)
        self.assertEqual(decision["stateVersion"], mid["SnapshotSequence"])

        # Live teach override: teach BUILD_ENGINEER or TRAIN_SPEARMAN on an exact situation
        # Pick a legal alternative move on production head to verify immediate 2x vote shift
        teach_state = dict(state)
        teach_state["wood"] = 450
        teach_state["iron"] = 300
        teach_state["food"] = 300
        teach_state["gold"] = 200
        teach_state["freePop"] = 1
        teach_state["maxPopulation"] = teach_state["currentPopulation"] + 1
        teach_state["phase"] = classify_phase(teach_state)

        before_taught = engine.taught_count
        # Teach 3 times to decisively dominate kNN top-9 with 2x weight
        for _ in range(3):
            res = engine.teach(
                state=teach_state,
                head="production",
                move="BUILD_HOUSE",
                note="Urgent house taught in test",
            )
            self.assertEqual(res["moves"]["production"], "BUILD_HOUSE")
        self.assertEqual(engine.taught_count, before_taught + 3)

        after = engine.decide(teach_state)
        self.assertEqual(after["actions"]["production"], "BUILD_HOUSE")
        self.assertIn("Urgent house taught in test", after["heads"]["production"]["reason"])

    def test_standalone_laya_server_registers_routes(self) -> None:
        engine = LayaEngine(model_dir=self.model_dir, data_dir=self.data_dir, auto_train_if_missing=False)
        app = create_laya_app(engine)
        routes = {getattr(r, "path", "") for r in app.routes}
        self.assertIn("/health", routes)
        self.assertIn("/decide", routes)
        self.assertIn("/teach", routes)


if __name__ == "__main__":
    unittest.main()
