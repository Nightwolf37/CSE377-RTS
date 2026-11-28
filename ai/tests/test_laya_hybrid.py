"""Integration tests for the Hybrid Laya Fast Path + Deterministic Resolver + LLM Escalation."""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path
from typing import Any, Sequence

import jsonschema

REPO_ROOT = Path(__file__).resolve().parents[2]
FIXTURES_DIR = REPO_ROOT / "ai" / "mcp-server" / "fixtures"
EVAL_FIXTURES_DIR = REPO_ROOT / "evaluation" / "fixtures"
SCHEMA_PATH = REPO_ROOT / "ai" / "agent" / "schemas" / "action_plan.schema.json"

if str(REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT))

from ai.agent.agent_runner import CommanderAgent, _load_mcp_modules  # noqa: E402
from ai.agent.llm_providers import LlmTurnOutput, MockToolCallingLlmClient, ToolDefinition  # noqa: E402
from ai.agent.service import create_app  # noqa: E402
from ai.agent.telemetry import TelemetryLogger  # noqa: E402
from ai.laya.laya_engine import LayaEngine  # noqa: E402
from ai.laya.laya_train import train_laya  # noqa: E402
from ai.laya.make_dataset import build_dataset  # noqa: E402


class _CountingLlm:
    def __init__(self) -> None:
        self.inner = MockToolCallingLlmClient()
        self.provider = self.inner.provider
        self.model = self.inner.model
        self.calls = 0
        self.last_messages: list[dict[str, Any]] = []

    def generate(self, messages: Sequence[dict[str, Any]], tools: Sequence[ToolDefinition]) -> LlmTurnOutput:
        self.calls += 1
        self.last_messages = [dict(m) for m in messages]
        return self.inner.generate(messages, tools)


class LayaHybridCommanderTestCase(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls._tmp = tempfile.TemporaryDirectory()
        cls.tmp_dir = Path(cls._tmp.name)
        cls.data_dir = cls.tmp_dir / "laya_data"
        cls.model_dir = cls.tmp_dir / "laya_model"
        cls.index_dir = cls.tmp_dir / "rag_index"
        build_dataset(output_path=cls.data_dir / "examples.jsonl", seed=77)
        train_laya(data_dir=cls.data_dir, model_dir=cls.model_dir, epochs=10, seed=77)
        cls.schema = json.loads(SCHEMA_PATH.read_text(encoding="utf-8"))
        cls.validator = jsonschema.Draft202012Validator(cls.schema)

    @classmethod
    def tearDownClass(cls) -> None:
        cls._tmp.cleanup()

    def _make_hybrid_agent(
        self,
        fixture_path: Path,
        *,
        confidence_threshold: float = 0.60,
        unfamiliar_threshold: float = 0.25,
        llm_client: Any = None,
    ) -> tuple[CommanderAgent, LayaEngine]:
        uc_mod, _ = _load_mcp_modules()
        bridge = uc_mod.UnityBridgeClient.from_env(mock_snapshot=fixture_path, player_id=0)
        engine = LayaEngine(
            model_dir=self.model_dir,
            data_dir=self.data_dir,
            confidence_threshold=confidence_threshold,
            unfamiliar_threshold=unfamiliar_threshold,
            auto_train_if_missing=False,
        )
        log_path = self.tmp_dir / f"hybrid_{fixture_path.stem}.jsonl"
        agent = CommanderAgent(
            bridge_client=bridge,
            llm_client=llm_client or _CountingLlm(),
            laya_engine=engine,
            use_laya=True,
            telemetry=TelemetryLogger(log_path=log_path),
            index_dir=self.index_dir,
        )
        return agent, engine

    def test_four_hud_presets_execute_via_laya_fastpath_with_zero_llm_calls(self) -> None:
        cases = [
            (
                FIXTURES_DIR / "mid_game_cavalry_threat.json",
                "Counter the visible enemy army composition using optimal unit counters.",
            ),
            (
                FIXTURES_DIR / "early_game_fog.json",
                "Analyze my resources, population, and idle workers to optimize my economy.",
            ),
            (
                FIXTURES_DIR / "early_game_fog.json",
                "Assess visible enemy threats and decide whether to defend, attack, or scout.",
            ),
            (
                EVAL_FIXTURES_DIR / "late_game_t1_tech_ready.json",
                "Check my tech status and plan Town Center Tier 2 upgrade or Tier 2 military buildings.",
            ),
        ]

        for fixture_path, prompt in cases:
            spy_llm = _CountingLlm()
            agent, _ = self._make_hybrid_agent(fixture_path, llm_client=spy_llm)
            res = agent.run_turn(prompt)

            self.assertFalse(res.safety["guardrail_blocked"])
            self.assertIsNotNone(res.laya)
            if not res.confidence["escalated_to_llm"]:
                self.assertEqual(spy_llm.calls, 0, msg=f"Fast path should skip LLM for {prompt}")
                self.assertEqual(res.latency_ms["llm_ms"], 0.0)
                self.assertEqual(res.routing["escalation_action"], "laya_fastpath")
            if res.proposed_plan is not None:
                errors = list(self.validator.iter_errors(res.proposed_plan))
                self.assertEqual(errors, [], msg=[e.message for e in errors])
                self.assertIsNotNone(res.cost_estimate)
                self.assertTrue(res.cost_estimate["is_valid"], msg=res.cost_estimate)

    def test_low_confidence_escalates_to_llm_with_laya_rag_context(self) -> None:
        spy_llm = _CountingLlm()
        # Force escalation by setting confidence_threshold > 1.0
        agent, _ = self._make_hybrid_agent(
            FIXTURES_DIR / "mid_game_cavalry_threat.json",
            confidence_threshold=1.01,
            llm_client=spy_llm,
        )
        res = agent.run_turn("Enemy cavalry attacking our frontline; counter them now!")

        self.assertTrue(res.confidence["escalated_to_llm"])
        self.assertGreater(spy_llm.calls, 0)
        self.assertEqual(res.routing["escalation_action"], "laya_escalate_llm")
        self.assertIsNotNone(res.laya)
        # Verify Laya's retrieved notes were injected into the LLM system prompt as RAG context
        sys_msg = spy_llm.last_messages[0]["content"]
        self.assertIn("LAYA RETRIEVED CONTEXT", sys_msg)

    def test_knowledge_only_bypasses_laya_and_uses_rag(self) -> None:
        spy_llm = _CountingLlm()
        agent, _ = self._make_hybrid_agent(FIXTURES_DIR / "early_game_fog.json", llm_client=spy_llm)
        res = agent.run_turn("What counters cavalry and how much does Spearman cost?")

        self.assertIsNone(res.laya)
        self.assertEqual(res.routing["intent"], "knowledge_only")
        self.assertEqual(res.tools_used, ["search_game_knowledge"])
        self.assertGreater(spy_llm.calls, 0)

    def test_service_registers_laya_and_async_advisor_routes(self) -> None:
        agent, _ = self._make_hybrid_agent(FIXTURES_DIR / "early_game_fog.json")
        app = create_app(agent)
        routes = {getattr(r, "path", "") for r in app.routes}
        self.assertIn("/laya/health", routes)
        self.assertIn("/laya/decide", routes)
        self.assertIn("/laya/teach", routes)
        self.assertIn("/commander/advise-async", routes)
        self.assertIn("/commander/advise-async/{job_id}", routes)

    def test_laya_fastpath_retries_alternate_build_position_on_placement_overlap(self) -> None:
        # Clean pop-capped early state (no unfinished building) -> Laya proposes BUILD_HOUSE
        pop_capped = json.loads((FIXTURES_DIR / "early_game_fog.json").read_text(encoding="utf-8"))
        pop_capped["CurrentPopulation"] = 5
        pop_capped["MaxPopulation"] = 5
        pop_capped["FriendlyBuildings"] = [
            b for b in pop_capped["FriendlyBuildings"] if b.get("IsConstructed", False)
        ]
        pop_capped_path = self.tmp_dir / "pop_capped_overlap.json"
        pop_capped_path.write_text(json.dumps(pop_capped), encoding="utf-8")

        spy_llm = _CountingLlm()
        agent, _ = self._make_hybrid_agent(pop_capped_path, llm_client=spy_llm)

        # Reject the first 2 PlaceBuilding coordinates with overlap, accept the 3rd!
        orig_call = agent.mcp_executor.call_tool_sync
        est_calls = {"count": 0}

        def flaky_placement_call(name: str, args: dict[str, Any]) -> dict[str, Any]:
            if name == "estimate_plan_cost":
                est_calls["count"] += 1
                if est_calls["count"] <= 2:
                    return {
                        "is_valid": False,
                        "failure_reason": "Action 0: placement overlaps an existing building, resource node, or planned building",
                        "missing_prerequisites": ["Action 0: placement overlaps an existing building"],
                    }
            return orig_call(name, args)

        agent.mcp_executor.call_tool_sync = flaky_placement_call  # type: ignore[method-assign]
        res = agent.run_turn("Analyze my resources, population, and idle workers to optimize my economy.")

        self.assertEqual(spy_llm.calls, 0, msg="Should resolve clear build spot on Laya fast path without escalating to LLM")
        self.assertEqual(res.routing["escalation_action"], "laya_fastpath")
        self.assertGreaterEqual(est_calls["count"], 3)
        self.assertIsNotNone(res.proposed_plan)
        assert res.proposed_plan is not None
        self.assertTrue(any(a.get("Type") == "PlaceBuilding" for a in res.proposed_plan["Actions"]))
        self.assertIsNotNone(res.cost_estimate)
        self.assertTrue(res.cost_estimate["is_valid"])

    def test_find_session_file_for_mppm_secondary_port(self) -> None:
        uc_mod, _ = _load_mcp_modules()
        import os

        with tempfile.TemporaryDirectory() as td:
            sess_dir = Path(td) / "CSE377-RTS"
            sess_dir.mkdir(parents=True, exist_ok=True)
            p1_port = 54321
            p1_file = sess_dir / f"unity_bridge_session_{p1_port}.json"
            p1_file.write_text(
                json.dumps({"url": f"http://127.0.0.1:{p1_port}", "port": p1_port, "token": "tok_p1_secret"}),
                encoding="utf-8",
            )
            old_local = os.environ.get("LOCALAPPDATA")
            os.environ["LOCALAPPDATA"] = td
            try:
                found = uc_mod.find_session_file_for_port(p1_port)
                self.assertEqual(found, p1_file)
                self.assertIsNone(uc_mod.find_session_file_for_port(59999))
            finally:
                if old_local is None:
                    os.environ.pop("LOCALAPPDATA", None)
                else:
                    os.environ["LOCALAPPDATA"] = old_local

    def test_newly_built_empty_farm_gets_workers_assigned_in_optimize_economy(self) -> None:
        # Post-farm-construction state: low wood/iron/food and a constructed 0/4 Farm
        snap = json.loads((FIXTURES_DIR / "early_game_fog.json").read_text(encoding="utf-8"))
        snap["Wood"] = 70
        snap["Iron"] = 45
        snap["Food"] = 35
        snap["FriendlyBuildings"] = [
            b for b in snap["FriendlyBuildings"] if b.get("IsConstructed", False)
        ]
        snap["FriendlyBuildings"].append(
            {
                "InstanceId": 2999,
                "Type": "Farm",
                "Tier": 1,
                "OwnerPlayerId": 0,
                "IsConstructed": True,
                "Health": 500,
                "MaxHealth": 500,
                "ProductionQueueCount": 0,
                "IsUpgrading": False,
                "CurrentlyTrainingUnit": None,
                "OccupiedWorkerSlots": 0,
                "MaxWorkerSlots": 4,
                "ConstructionProgress": 1.0,
                "UpgradeProgress": 0.0,
                "Position": {"x": -70.0, "y": 0.0, "z": -70.0},
            }
        )
        snap_path = self.tmp_dir / "post_farm_empty.json"
        snap_path.write_text(json.dumps(snap), encoding="utf-8")

        spy_llm = _CountingLlm()
        agent, _ = self._make_hybrid_agent(snap_path, llm_client=spy_llm)
        res = agent.run_turn("Analyze my resources, population, and idle workers to optimize my economy.")

        self.assertEqual(spy_llm.calls, 0)
        self.assertEqual(res.routing["escalation_action"], "laya_fastpath")
        self.assertIsNotNone(res.proposed_plan)
        assert res.proposed_plan is not None
        farm_actions = [a for a in res.proposed_plan["Actions"] if a.get("Type") == "AssignWorkersToFarm"]
        self.assertTrue(farm_actions, msg=f"Expected AssignWorkersToFarm, got {res.proposed_plan['Actions']}")
        self.assertTrue(res.cost_estimate and res.cost_estimate["is_valid"])


if __name__ == "__main__":
    unittest.main()
