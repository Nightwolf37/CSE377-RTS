"""Phase 3 tests for the custom CSE-377 Python MCP server and Unity bridge client."""

from __future__ import annotations

import asyncio
import http.server
import importlib.util
import json
import sys
import tempfile
import threading
import unittest
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parents[2]
MCP_SERVER_DIR = REPO_ROOT / "ai" / "mcp-server"
FIXTURES_DIR = MCP_SERVER_DIR / "fixtures"

for _p in (str(REPO_ROOT), str(MCP_SERVER_DIR)):
    if _p not in sys.path:
        sys.path.insert(0, _p)


def _load_module(module_name: str, path: Path) -> Any:
    spec = importlib.util.spec_from_file_location(module_name, path)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"Could not load module {module_name} from {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[module_name] = module
    spec.loader.exec_module(module)
    return module


unity_client_mod = _load_module("unity_client", MCP_SERVER_DIR / "unity_client.py")
mcp_server_mod = _load_module("rts_mcp_server", MCP_SERVER_DIR / "server.py")

UnityBridgeClient = unity_client_mod.UnityBridgeClient
SessionConfig = unity_client_mod.SessionConfig
BridgeClientError = unity_client_mod.BridgeClientError
IdentityBindingError = unity_client_mod.IdentityBindingError
create_mcp_server = mcp_server_mod.create_mcp_server


def _extract_tool_json(result: Any) -> dict[str, Any]:
    """Decode structured or text JSON from MCP CallToolResult."""
    sc = getattr(result, "structured_content", None)
    if sc is None:
        sc = getattr(result, "structuredContent", None)
    if isinstance(sc, dict):
        return sc
    content = getattr(result, "content", None) or []
    for block in content:
        text = getattr(block, "text", None)
        if isinstance(text, str) and text.strip():
            return json.loads(text)
    raise AssertionError(f"Could not decode JSON payload from MCP tool result: {result!r}")


def _collect_schema_keys(obj: Any) -> set[str]:
    keys: set[str] = set()
    if isinstance(obj, dict):
        props = obj.get("properties")
        if isinstance(props, dict):
            keys.update(str(k) for k in props.keys())
        for val in obj.values():
            keys.update(_collect_schema_keys(val))
    elif isinstance(obj, list):
        for item in obj:
            keys.update(_collect_schema_keys(item))
    return keys


class _MockUnityBridgeHttpHandler(http.server.BaseHTTPRequestHandler):
    expected_token: str = ""
    snapshot_payload: dict[str, Any] = {}
    recorded_estimate_bodies: list[dict[str, Any]] = []

    def log_message(self, format: str, *args: Any) -> None:  # noqa: A002
        return

    def _send_json(self, status: int, payload: dict[str, Any]) -> None:
        raw = json.dumps(payload).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(raw)))
        self.end_headers()
        self.wfile.write(raw)

    def _check_auth(self) -> bool:
        auth = self.headers.get("Authorization", "")
        if auth != f"Bearer {self.expected_token}":
            self._send_json(401, {"error": "Unauthorized"})
            return False
        return True

    def do_GET(self) -> None:  # noqa: N802
        if not self._check_auth():
            return
        if self.path == "/health":
            self._send_json(
                200,
                {
                    "status": "ok",
                    "ready": True,
                    "localPlayerId": self.snapshot_payload.get("PlayerId", 0),
                    "gameplayControlEnabled": True,
                },
            )
            return
        if self.path == "/snapshot":
            self._send_json(200, self.snapshot_payload)
            return
        self._send_json(404, {"error": "Not Found"})

    def do_POST(self) -> None:  # noqa: N802
        if not self._check_auth():
            return
        if self.path == "/estimate-cost":
            length = int(self.headers.get("Content-Length", "0"))
            body = json.loads(self.rfile.read(length).decode("utf-8"))
            if "PlayerId" in body:
                self._send_json(400, {"error": "PlayerId must not be supplied by caller."})
                return
            self.recorded_estimate_bodies.append(body)
            self._send_json(
                200,
                {
                    "PlayerId": self.snapshot_payload.get("PlayerId", 0),
                    "TotalWood": 50,
                    "TotalIron": 20,
                    "TotalFood": 0,
                    "TotalGold": 0,
                    "CurrentPopulation": 6,
                    "MaxPopulation": 10,
                    "PopulationDelta": 0,
                    "ProjectedPopulation": 6,
                    "AvailableWorkers": 4,
                    "RequiredConscriptedWorkers": 0,
                    "CanAffordResources": True,
                    "HasPopulationSpace": True,
                    "HasEnoughWorkers": True,
                    "IsValid": True,
                    "FailureReason": None,
                    "MissingPrerequisites": [],
                    "Warnings": [],
                },
            )
            return
        self._send_json(404, {"error": "Not Found"})


class McpServerPhase3TestCase(unittest.TestCase):
    """Schema, Fog-of-War, mock-mode, and loopback HTTP tests for Phase 3 MCP server."""

    @classmethod
    def setUpClass(cls) -> None:
        cls._temp_index = tempfile.TemporaryDirectory()
        cls.index_dir = Path(cls._temp_index.name) / "rag_index"

    @classmethod
    def tearDownClass(cls) -> None:
        cls._temp_index.cleanup()

    def _make_mock_server(
        self,
        fixture_path: Path,
        *,
        player_id: int | None = 0,
        match_id: str | None = None,
        rerank_callback: Any = None,
    ) -> Any:
        client = UnityBridgeClient.from_env(
            mock_snapshot=fixture_path,
            player_id=player_id,
            match_id=match_id,
        )
        return create_mcp_server(
            client,
            index_dir=self.index_dir,
            rerank_callback=rerank_callback,
        )

    def test_all_six_tools_registered_without_identity_parameters(self) -> None:
        server = self._make_mock_server(FIXTURES_DIR / "early_game_fog.json")
        tools = asyncio.run(server.list_tools())

        expected_names = {
            "get_player_resources",
            "get_army_status",
            "get_visible_enemies",
            "get_technology_status",
            "estimate_plan_cost",
            "search_game_knowledge",
        }
        actual_names = {t.name for t in tools}
        self.assertEqual(actual_names, expected_names)

        forbidden_params = {"player_id", "playerid", "match_id", "matchid"}
        for tool in tools:
            schema = getattr(tool, "input_schema", None) or getattr(tool, "inputSchema", None) or {}
            keys_lower = {k.lower() for k in _collect_schema_keys(schema)}
            leaked = forbidden_params.intersection(keys_lower)
            self.assertEqual(
                leaked,
                set(),
                msg=f"Tool {tool.name} must not expose identity/scope params: {leaked}",
            )

            if tool.name in (
                "get_player_resources",
                "get_army_status",
                "get_visible_enemies",
                "get_technology_status",
            ):
                self.assertEqual(schema.get("properties", {}), {})

    def test_early_game_fog_tools_and_zero_visible_enemies(self) -> None:
        server = self._make_mock_server(
            FIXTURES_DIR / "early_game_fog.json",
            player_id=0,
            match_id="match-mock-early-001",
        )

        res = _extract_tool_json(asyncio.run(server.call_tool("get_player_resources", {})))
        self.assertEqual(res["wood"], 260)
        self.assertEqual(res["iron"], 140)
        self.assertEqual(res["food"], 175)
        self.assertEqual(res["gold"], 20)
        self.assertEqual(res["population"], {"current": 6, "max": 10, "available": 4})
        self.assertEqual(res["idle_workers"], 1)
        self.assertEqual(res["total_workers"], 4)

        army = _extract_tool_json(asyncio.run(server.call_tool("get_army_status", {})))
        self.assertEqual(army["total_friendly_units"], 6)
        self.assertEqual(army["worker_count"], 4)
        self.assertEqual(army["military_unit_count"], 2)
        self.assertEqual(army["by_type"]["Swordsman"]["count"], 1)
        self.assertEqual(army["by_type"]["Archer"]["count"], 1)
        self.assertEqual(len(army["active_production_queues"]), 1)
        self.assertEqual(army["active_production_queues"][0]["currently_training"], "Worker")

        enemies = _extract_tool_json(asyncio.run(server.call_tool("get_visible_enemies", {})))
        self.assertEqual(enemies["visible_enemy_count"], 0)
        self.assertEqual(enemies["enemy_units"], [])
        self.assertEqual(enemies["enemy_buildings"], [])
        self.assertIn("Fog-of-War", enemies["fog_of_war_note"])

        tech = _extract_tool_json(asyncio.run(server.call_tool("get_technology_status", {})))
        self.assertEqual(tech["tech_tier"], 1)
        self.assertEqual(tech["town_center_tier"], 1)
        self.assertEqual(len(tech["under_construction_buildings"]), 1)
        self.assertIn("Barracks", tech["unlocked_buildings"])
        self.assertNotIn("Stables", tech["unlocked_buildings"])
        tc_upgrade = next(u for u in tech["available_upgrades"] if u["to_building"] == "TownCenter_T2")
        self.assertEqual(tc_upgrade["cost"], {"wood": 400, "iron": 200, "food": 0, "gold": 150})
        self.assertFalse(tc_upgrade["can_start_now"])

    def test_fog_of_war_excludes_hidden_and_unseen_enemies(self) -> None:
        base_fixture = json.loads((FIXTURES_DIR / "early_game_fog.json").read_text(encoding="utf-8"))
        # Inject forbidden hidden enemy fields and non-visible entries to test defense-in-depth.
        base_fixture["HiddenEnemyUnits"] = [
            {"InstanceId": 9991, "Type": "Trebuchet", "OwnerPlayerId": 1, "Health": 200, "MaxHealth": 200}
        ]
        base_fixture["HiddenEnemyBuildings"] = [
            {"InstanceId": 9992, "Type": "TownCenter", "OwnerPlayerId": 1, "Health": 2500, "MaxHealth": 2500}
        ]
        base_fixture["VisibleEnemyUnits"] = [
            {
                "InstanceId": 9993,
                "Type": "Cavalry",
                "OwnerPlayerId": 1,
                "Health": 180,
                "MaxHealth": 180,
                "IsVisible": False,
                "Position": {"x": 80.0, "y": 0.0, "z": 80.0},
            }
        ]

        with tempfile.TemporaryDirectory() as tmp_dir:
            poisoned_path = Path(tmp_dir) / "fow_poisoned.json"
            poisoned_path.write_text(json.dumps(base_fixture), encoding="utf-8")

            server = self._make_mock_server(poisoned_path, player_id=0)
            enemies = _extract_tool_json(asyncio.run(server.call_tool("get_visible_enemies", {})))
            self.assertEqual(enemies["visible_enemy_count"], 0)
            self.assertEqual(enemies["enemy_units"], [])
            self.assertEqual(enemies["enemy_buildings"], [])

            # Attacking a hidden enemy entity ID must be rejected by estimate_plan_cost.
            est = _extract_tool_json(
                asyncio.run(
                    server.call_tool(
                        "estimate_plan_cost",
                        {
                            "actions": [
                                {
                                    "Type": "AttackTarget",
                                    "UnitInstanceIds": [1005],
                                    "TargetEntityInstanceId": 9991,
                                }
                            ]
                        },
                    )
                )
            )
            self.assertFalse(est["is_valid"])
            self.assertIn("Fog of War", est["failure_reason"])

    def test_mid_game_visible_enemies_and_cost_conscription_estimation(self) -> None:
        server = self._make_mock_server(
            FIXTURES_DIR / "mid_game_cavalry_threat.json",
            player_id=0,
            match_id="match-mock-mid-002",
        )

        enemies = _extract_tool_json(asyncio.run(server.call_tool("get_visible_enemies", {})))
        self.assertEqual(enemies["visible_enemy_count"], 3)
        self.assertEqual(enemies["enemy_units_by_type"], {"Archer": 1, "Cavalry": 2})

        # Valid affordable plan: 1 Spearman (1 worker) + 1 Trebuchet (4 workers) + 1 House
        valid_est = _extract_tool_json(
            asyncio.run(
                server.call_tool(
                    "estimate_plan_cost",
                    {
                        "actions": [
                            {"Type": "TrainUnit", "UnitType": "Spearman"},
                            {"Type": "TrainUnit", "UnitType": "Trebuchet"},
                            {
                                "Type": "PlaceBuilding",
                                "BuildingType": "House",
                                "TargetPosition": {"x": -60.0, "y": 0.0, "z": -60.0},
                            },
                            {
                                "Type": "AttackTarget",
                                "UnitInstanceIds": [1110, 1111],
                                "TargetEntityInstanceId": 5001,
                            },
                        ]
                    },
                )
            )
        )
        self.assertTrue(valid_est["is_valid"], msg=valid_est)
        self.assertTrue(valid_est["can_afford_resources"])
        self.assertTrue(valid_est["workers"]["has_enough"])
        self.assertEqual(valid_est["workers"]["required_conscripted"], 5)
        self.assertEqual(
            valid_est["total_cost"],
            {"wood": 50, "iron": 160, "food": 210, "gold": 100},
        )

        # Conscription overflow: 2 Trebuchets require 8 workers, only 6 available.
        overflow_est = _extract_tool_json(
            asyncio.run(
                server.call_tool(
                    "estimate_plan_cost",
                    {
                        "actions": [
                            {"Type": "TrainUnit", "UnitType": "Trebuchet"},
                            {"Type": "TrainUnit", "UnitType": "Trebuchet"},
                        ]
                    },
                )
            )
        )
        self.assertFalse(overflow_est["is_valid"])
        self.assertFalse(overflow_est["workers"]["has_enough"])
        self.assertEqual(overflow_est["workers"]["required_conscripted"], 8)

        # Double-assigning the same worker ID to two jobs in one plan must be rejected.
        dup_worker_est = _extract_tool_json(
            asyncio.run(
                server.call_tool(
                    "estimate_plan_cost",
                    {
                        "actions": [
                            {
                                "Type": "AssignWorkersToResource",
                                "UnitInstanceIds": [1101, 1102],
                                "ResourceType": "Wood",
                            },
                            {
                                "Type": "AssignWorkersToResource",
                                "UnitInstanceIds": [1102, 1103],
                                "ResourceType": "Iron",
                            },
                        ]
                    },
                )
            )
        )
        self.assertFalse(dup_worker_est["is_valid"])
        self.assertIn("already assigned", dup_worker_est["failure_reason"])

        # Spoofed PlayerId inside actions must be rejected immediately.
        spoof_est = _extract_tool_json(
            asyncio.run(
                server.call_tool(
                    "estimate_plan_cost",
                    {"actions": [{"Type": "TrainUnit", "UnitType": "Spearman", "PlayerId": 1}]},
                )
            )
        )
        self.assertFalse(spoof_est["is_valid"])
        self.assertIn("PlayerId", spoof_est["failure_reason"])

    def test_search_game_knowledge_and_jev_rerank_slot(self) -> None:
        server = self._make_mock_server(FIXTURES_DIR / "early_game_fog.json")

        res = _extract_tool_json(
            asyncio.run(
                server.call_tool(
                    "search_game_knowledge",
                    {"query": "what counters cavalry?", "category": "units", "top_k": 3},
                )
            )
        )
        self.assertFalse(res["reranked"])
        self.assertGreater(res["result_count"], 0)
        names = [item["entity_name"] for item in res["results"]]
        self.assertIn("Spearman", names)

        # Verify Phase 4 Jev rerank callback integration slot.
        def mock_jev_reranker(query: str, chunks: list[dict[str, Any]], top_k: int) -> list[dict[str, Any]]:
            reordered = list(reversed(chunks[:top_k]))
            for item in reordered:
                item["jev_rerank_score"] = 0.99
            return reordered

        reranked_server = self._make_mock_server(
            FIXTURES_DIR / "early_game_fog.json",
            rerank_callback=mock_jev_reranker,
        )
        reranked = _extract_tool_json(
            asyncio.run(
                reranked_server.call_tool(
                    "search_game_knowledge",
                    {"query": "siege units", "category": "units", "top_k": 2},
                )
            )
        )
        self.assertTrue(reranked["reranked"])
        self.assertEqual(reranked["result_count"], 2)
        self.assertEqual(reranked["results"][0]["jev_rerank_score"], 0.99)

    def test_live_loopback_http_bridge_and_security_guards(self) -> None:
        fixture = json.loads((FIXTURES_DIR / "early_game_fog.json").read_text(encoding="utf-8"))
        token = "test-session-token-abcdef123456"

        class Handler(_MockUnityBridgeHttpHandler):
            expected_token = token
            snapshot_payload = fixture
            recorded_estimate_bodies = []

        httpd = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        port = httpd.server_address[1]
        thread = threading.Thread(target=httpd.serve_forever, daemon=True)
        thread.start()
        try:
            with tempfile.TemporaryDirectory() as tmp_dir:
                session_file = Path(tmp_dir) / "unity_bridge_session.json"
                # Write with UTF-8 BOM to guard against C# Encoding.UTF8 preamble regressions.
                session_file.write_text(
                    json.dumps({"url": f"http://127.0.0.1:{port}", "port": port, "token": token}),
                    encoding="utf-8-sig",
                )

                client = UnityBridgeClient.from_env(
                    session_file=session_file,
                    player_id=0,
                    match_id="match-mock-early-001",
                )
                server = create_mcp_server(client, index_dir=self.index_dir)

                health = client.get_health()
                self.assertEqual(health["status"], "ok")

                resources = _extract_tool_json(
                    asyncio.run(server.call_tool("get_player_resources", {}))
                )
                self.assertEqual(resources["wood"], 260)

                est = _extract_tool_json(
                    asyncio.run(
                        server.call_tool(
                            "estimate_plan_cost",
                            {
                                "actions": [
                                    {
                                        "Type": "PlaceBuilding",
                                        "BuildingType": "House",
                                        "TargetPosition": {"x": -65.0, "y": 0.0, "z": -65.0},
                                    }
                                ]
                            },
                        )
                    )
                )
                self.assertTrue(est["is_valid"])
                self.assertEqual(est["source"], "unity_bridge")
                self.assertEqual(est["total_cost"]["wood"], 50)
                self.assertEqual(len(Handler.recorded_estimate_bodies), 1)
                self.assertNotIn("PlayerId", Handler.recorded_estimate_bodies[0])

                # Wrong session-bound PLAYER_ID must raise IdentityBindingError.
                mismatched_client = UnityBridgeClient.from_env(
                    bridge_url=f"http://127.0.0.1:{port}",
                    bridge_token=token,
                    player_id=1,
                )
                with self.assertRaises(IdentityBindingError):
                    mismatched_client.get_snapshot()

                # Wrong bearer token must raise BridgeClientError without leaking token.
                bad_auth_client = UnityBridgeClient.from_env(
                    bridge_url=f"http://127.0.0.1:{port}",
                    bridge_token="wrong-secret-token-xyz",
                )
                with self.assertRaises(BridgeClientError) as ctx:
                    bad_auth_client.get_snapshot()
                self.assertNotIn("wrong-secret-token-xyz", str(ctx.exception))

            # Non-loopback URL must be rejected before any network call.
            with self.assertRaises(BridgeClientError):
                UnityBridgeClient(
                    SessionConfig(
                        bridge_url="http://example.com:8765",
                        bridge_token=token,
                    )
                )
        finally:
            httpd.shutdown()
            httpd.server_close()
            thread.join(timeout=2.0)


if __name__ == "__main__":
    unittest.main()
