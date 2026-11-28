"""Unit tests for offline LLM -> Laya distillation pipeline and sanity checks."""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
if str(REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT))

from ai.laya.distill_with_llm import (  # noqa: E402
    build_distillation_prompt,
    distill_dataset,
    parse_teacher_response,
    validate_distilled_label,
)
from ai.laya.laya_engine import LayaEngine  # noqa: E402
from ai.laya.laya_train import train_laya  # noqa: E402
from ai.laya.make_dataset import build_dataset  # noqa: E402
from ai.laya.rts_state import hard_legal_actions, soft_legal_actions  # noqa: E402


class LayaDistillationTestCase(unittest.TestCase):
    def test_sanity_checks_reject_illegal_and_nonsensical_llm_labels(self) -> None:
        state = {
            "phase": "UNDER_ATTACK",
            "wood": 500,
            "iron": 250,
            "food": 200,
            "gold": 200,
            "currentPopulation": 6,
            "maxPopulation": 15,
            "freePop": 9,
            "techTier": 1,
            "workerCount": 5,
            "friendlyMilitaryCount": 1,
            "enemyMilitaryCount": 5,
            "enemyVillagersVisible": 0,
            "enemyBuildingsVisible": 0,
            "armyRatio": 0.25,
            "enemyNearBase": True,
            "hasTcReady": True,
            "canUpgradeTc": True,
            "hasBarracks": True,
            "hasBarracksReady": True,
            "woodDiscovered": True,
            "ironDiscovered": True,
            "goldDiscovered": True,
            "availableFarmSlots": 0,
        }
        # 1. House spam when freePop=9 > 2 rejected
        ok, err = validate_distilled_label(
            state, {"production": "BUILD_HOUSE", "workers": "GATHER_WOOD", "army": "DEFEND_BASE"}
        )
        self.assertFalse(ok)
        self.assertIn("BUILD_HOUSE", err or "")

        # 2. TC2 upgrade while critically outnumbered under attack rejected
        ok, err = validate_distilled_label(
            state, {"production": "UPGRADE_TC_T2", "workers": "GATHER_WOOD", "army": "DEFEND_BASE"}
        )
        self.assertFalse(ok)
        self.assertIn("UPGRADE_TC_T2", err or "")

        # 3. Illegal T2 unit at techTier=1 rejected
        ok, err = validate_distilled_label(
            state, {"production": "TRAIN_SPEARMAN", "workers": "GATHER_WOOD", "army": "DEFEND_BASE"}
        )
        self.assertFalse(ok)
        self.assertIn("Illegal", err or "")

        # 4. Valid defensive label accepted
        ok, err = validate_distilled_label(
            state, {"production": "TRAIN_SWORDSMAN", "workers": "GATHER_IRON", "army": "DEFEND_BASE"}
        )
        self.assertTrue(ok, msg=err)

    def test_prompt_parser_and_dry_run_distillation_into_laya_memory(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            tmp = Path(td)
            data_dir = tmp / "data"
            model_dir = tmp / "model"
            build_dataset(output_path=data_dir / "examples.jsonl", seed=11)

            distilled_path = data_dir / "distilled.jsonl"
            summary = distill_dataset(limit=25, output_path=distilled_path, dry_run=True, seed=99)
            self.assertEqual(summary["accepted"], 25)
            self.assertEqual(summary["rejected"], 0)
            self.assertTrue(distilled_path.is_file())

            # Train + load into LayaEngine and verify distilled examples are indexed
            train_laya(data_dir=data_dir, model_dir=model_dir, epochs=6, seed=11)
            engine = LayaEngine(model_dir=model_dir, data_dir=data_dir, auto_train_if_missing=False)
            self.assertEqual(engine.health()["distilled"], 25)

            # Prompt & parser smoke check
            first = json.loads(distilled_path.read_text(encoding="utf-8").splitlines()[0])
            prompt = build_distillation_prompt(first["state"], soft_legal_actions(first["state"]))
            self.assertIn("LEGAL ACTIONS", prompt)
            parsed = parse_teacher_response(
                'Here is JSON: {"production":"NONE","workers":"GATHER_WOOD","army":"HOLD","note":"ok"}'
            )
            self.assertIsNotNone(parsed)
            assert parsed is not None
            self.assertEqual(parsed["production"], "NONE")


if __name__ == "__main__":
    unittest.main()
