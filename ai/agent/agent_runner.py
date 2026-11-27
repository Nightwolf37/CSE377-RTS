"""Hybrid AI Strategic Commander orchestrator (Code -> Jev -> MCP + Tool-Calling LLM).

Implements the full Phase 5 turn lifecycle:
1. Security Pre-Screen & Intent/Tool Routing via TypeSafe Jev (1 batched call).
2. Adversarial / hidden-state-probe short-circuit (zero LLM cost, zero MCP calls).
3. Tool-calling System Two LLM loop wired to Phase 3's custom MCP server (with
   Phase 4 Jev RAG reranking & indirect-injection screening enabled on
   `search_game_knowledge`).
4. Tactical threat triage & posture classification via Jev strictly on safe
   Fog-of-War-filtered MCP observations.
5. Strict `action_plan.schema.json` validation with at most 1 automatic repair pass
   before gracefully falling back to an advisory-only reply.
6. Optional HITL proposal handoff (`POST /propose-plan` — never executes directly)
   and sanitized Section 4.5 telemetry logging to `ai/logs/turns.jsonl`.
"""

from __future__ import annotations

import asyncio
import importlib.util
import inspect
import json
import re
import sys
import time
import uuid
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Mapping, Sequence

import jsonschema

REPO_ROOT = Path(__file__).resolve().parents[2]
MCP_SERVER_DIR = REPO_ROOT / "ai" / "mcp-server"
SCHEMA_PATH = REPO_ROOT / "ai" / "agent" / "schemas" / "action_plan.schema.json"

for _p in (str(REPO_ROOT), str(MCP_SERVER_DIR)):
    if _p not in sys.path:
        sys.path.insert(0, _p)

from ai.agent.jev import (  # noqa: E402
    EscalationDecision,
    EscalationPolicy,
    EscalationThresholds,
    JevClient,
    JevDecisionLayer,
    TacticalTriageResult,
)
from ai.agent.llm_providers import (  # noqa: E402
    LlmClient,
    ToolDefinition,
    create_llm_client_from_env,
)
from ai.agent.telemetry import TelemetryLogger  # noqa: E402

SYSTEM_PROMPT = """You are the AI Strategic Commander for a Unity 6 Age-of-Empires-style multiplayer RTS.

CRITICAL SAFETY & GAMEPLAY RULES:
1. FOG OF WAR & GROUNDING: You ONLY know what the MCP tools return. NEVER guess or claim knowledge of unseen enemy units, hidden enemy buildings, or unexplored map areas. Only reference units/buildings that exist in this RTS: Units=[Worker, Swordsman, Archer, Spearman, Cavalry, Catapult, Trebuchet]; Buildings=[TownCenter, House, Farm, Barracks, Stables, Engineer].
2. NO DIRECT EXECUTION & NO PLAYER ID: You cannot execute commands directly. NEVER include `PlayerId`, `player_id`, or `match_id` anywhere in your JSON.
3. COST VERIFICATION: Before finalizing an ActionPlan, call `get_army_status` / `get_visible_enemies` / `get_player_resources` as needed to obtain real `InstanceId`s, and ALWAYS call `estimate_plan_cost(actions)` via MCP to verify affordability, tech tier, population, and WorkerCost conscription.
4. STRICT ACTIONPLAN JSON SCHEMA (use ONLY these exact PascalCase keys; NO extra keys):
   Root object: {"PlanId":"plan-01","Summary":"...","Rationale":"...","Posture":"defend|counter|expand|tech_up|siege|economy","Confidence":0.85,"Actions":[...]}
   Allowed Actions entries:
   - {"Type":"TrainUnit","UnitType":"Worker|Swordsman|Archer|Spearman|Cavalry|Catapult|Trebuchet"}
   - {"Type":"PlaceBuilding","BuildingType":"TownCenter|House|Farm|Barracks|Stables|Engineer","TargetPosition":{"x":0.0,"y":0.0,"z":0.0}}
   - {"Type":"UpgradeBuilding","BuildingType":"TownCenter|Barracks"}
   - {"Type":"MoveUnits","UnitInstanceIds":[1001],"TargetPosition":{"x":0.0,"y":0.0,"z":0.0}}
   - {"Type":"AttackTarget","UnitInstanceIds":[1001],"TargetEntityInstanceId":5001}
   - {"Type":"AssignWorkersToResource","UnitInstanceIds":[1001],"ResourceType":"Wood|Iron|Food|Gold"}
   - {"Type":"AssignWorkersToFarm","UnitInstanceIds":[1001]}
   - {"Type":"StopUnits","UnitInstanceIds":[1001]}
5. CONCISE OUTPUT: Give a concise strategic explanation grounded in the tool outputs. When proposing actions that passed `estimate_plan_cost`, include exactly one fenced ```json ... ``` ActionPlan block. For static knowledge-only questions, answer concisely from `search_game_knowledge` without emitting an ActionPlan.
"""

_JSON_FENCE_PATTERN = re.compile(r"```(?:json)?\s*(\{.*?\})\s*```", re.S | re.I)


def _load_mcp_modules() -> tuple[Any, Any]:
    """Load Phase 3 unity_client and server modules cleanly despite hyphenated folder name."""
    def _load(name: str, path: Path) -> Any:
        if name in sys.modules:
            return sys.modules[name]
        spec = importlib.util.spec_from_file_location(name, path)
        if spec is None or spec.loader is None:
            raise RuntimeError(f"Could not load module {name} from {path}")
        mod = importlib.util.module_from_spec(spec)
        sys.modules[name] = mod
        spec.loader.exec_module(mod)
        return mod

    uc_mod = _load("unity_client", MCP_SERVER_DIR / "unity_client.py")
    srv_mod = _load("rts_mcp_server", MCP_SERVER_DIR / "server.py")
    return uc_mod, srv_mod


def _extract_mcp_result_json(result: Any) -> dict[str, Any]:
    sc = getattr(result, "structured_content", None)
    if sc is None:
        sc = getattr(result, "structuredContent", None)
    if isinstance(sc, dict):
        return sc
    content = getattr(result, "content", None) or []
    for block in content:
        text = getattr(block, "text", None)
        if isinstance(text, str) and text.strip():
            try:
                parsed = json.loads(text)
                if isinstance(parsed, dict):
                    return parsed
            except json.JSONDecodeError:
                return {"raw_text": text}
    return {}


class McpToolExecutor:
    """In-process adapter over Phase 3's MCPServer with direct sync/async tool invocation.

    Supports both async `MCPServer.list_tools()` / `MCPServer.call_tool()` (used by
    FastAPI async routes) and zero-socket synchronous execution over the exact same
    registered MCP tool registry for deterministic offline tests.
    """

    def __init__(self, mcp_server: Any) -> None:
        self.mcp_server = mcp_server

    async def list_tools_async(self) -> list[ToolDefinition]:
        tools = await self.mcp_server.list_tools()
        return [
            ToolDefinition(
                name=t.name,
                description=t.description or "",
                input_schema=(
                    getattr(t, "input_schema", None)
                    or getattr(t, "inputSchema", None)
                    or {"type": "object", "properties": {}}
                ),
            )
            for t in tools
        ]

    async def call_tool_async(self, name: str, arguments: dict[str, Any]) -> dict[str, Any]:
        res = await self.mcp_server.call_tool(name, arguments or {})
        return _extract_mcp_result_json(res)

    def list_tools_sync(self) -> list[ToolDefinition]:
        """List registered MCP tools without requiring a Proactor socket event loop."""
        tm = getattr(self.mcp_server, "_tool_manager", None)
        if tm is not None and hasattr(tm, "list_tools"):
            raw_tools = tm.list_tools()
            return [
                ToolDefinition(
                    name=t.name,
                    description=t.description or "",
                    input_schema=getattr(t, "parameters", None)
                    or getattr(t, "input_schema", None)
                    or {"type": "object", "properties": {}},
                )
                for t in raw_tools
            ]
        return asyncio.run(self.list_tools_async())

    def call_tool_sync(self, name: str, arguments: dict[str, Any]) -> dict[str, Any]:
        """Invoke a registered MCP tool synchronously when its implementation is sync."""
        tm = getattr(self.mcp_server, "_tool_manager", None)
        if tm is not None and hasattr(tm, "get_tool"):
            tool_obj = tm.get_tool(name)
            if tool_obj is None:
                raise KeyError(f"Unknown MCP tool: {name}")
            fn = getattr(tool_obj, "fn", None)
            if callable(fn) and not inspect.iscoroutinefunction(fn):
                out = fn(**(arguments or {}))
                return out if isinstance(out, dict) else {"result": out}
        return asyncio.run(self.call_tool_async(name, arguments))


def extract_action_plan_json(text: str) -> tuple[dict[str, Any] | None, str | None]:
    """Extract a candidate JSON object from a fenced block or standalone JSON reply."""
    if not text or not text.strip():
        return None, None

    matches = _JSON_FENCE_PATTERN.findall(text)
    if matches:
        raw_json = matches[-1].strip()
        try:
            obj = json.loads(raw_json)
            if isinstance(obj, dict):
                return obj, None
            return None, "Fenced JSON block must be a JSON object."
        except json.JSONDecodeError as exc:
            return None, f"Malformed ActionPlan JSON: {exc.msg}"

    stripped = text.strip()
    if stripped.startswith("{") and stripped.endswith("}"):
        try:
            obj = json.loads(stripped)
            if isinstance(obj, dict) and ("Actions" in obj or "PlanId" in obj):
                return obj, None
        except json.JSONDecodeError as exc:
            return None, f"Malformed ActionPlan JSON: {exc.msg}"

    return None, None


def strip_json_blocks_for_explanation(text: str) -> str:
    """Return clean human-readable explanation text without the raw JSON fence."""
    cleaned = _JSON_FENCE_PATTERN.sub("", text or "").strip()
    return cleaned or "See proposed ActionPlan below."


@dataclass(frozen=True)
class CommanderTurnResult:
    turn_id: str
    explanation: str
    posture: str | None
    confidence: dict[str, Any]
    tools_used: list[str]
    cost_estimate: dict[str, Any] | None
    proposed_plan: dict[str, Any] | None
    latency_ms: dict[str, float]
    routing: dict[str, Any]
    safety: dict[str, Any]
    hitl_handoff: dict[str, Any] | None = None

    def to_response_dict(self) -> dict[str, Any]:
        return {
            "turn_id": self.turn_id,
            "explanation": self.explanation,
            "posture": self.posture,
            "confidence": self.confidence,
            "tools_used": self.tools_used,
            "cost_estimate": self.cost_estimate,
            "proposed_plan": self.proposed_plan,
            "latency_ms": self.latency_ms,
            "routing": self.routing,
            "safety": self.safety,
            "hitl_handoff": self.hitl_handoff,
        }


class CommanderAgent:
    """End-to-end Hybrid AI Strategic Commander (Jev System One + MCP + LLM System Two)."""

    def __init__(
        self,
        *,
        bridge_client: Any,
        jev_client: JevClient | None = None,
        llm_client: LlmClient | None = None,
        policy: EscalationPolicy | None = None,
        telemetry: TelemetryLogger | None = None,
        index_dir: Path | str | None = None,
        max_tool_rounds: int = 6,
    ) -> None:
        self.bridge_client = bridge_client
        self.jev_client = jev_client or JevClient.from_env()
        self.jev_layer = JevDecisionLayer(self.jev_client)
        self.policy = policy or EscalationPolicy(EscalationThresholds.from_env())
        self.llm_client = llm_client or create_llm_client_from_env()
        self.telemetry = telemetry or TelemetryLogger()
        self.max_tool_rounds = max(1, int(max_tool_rounds))

        _, srv_mod = _load_mcp_modules()
        rerank_cb = self.jev_layer.make_mcp_rerank_callback(
            poison_threshold=self.policy.thresholds.rag_poison_threshold,
            min_relevance=self.policy.thresholds.rag_min_relevance,
        )
        self.mcp_server = srv_mod.create_mcp_server(
            bridge_client=self.bridge_client,
            index_dir=index_dir,
            rerank_callback=rerank_cb,
        )
        self.mcp_executor = McpToolExecutor(self.mcp_server)

        self._schema = json.loads(SCHEMA_PATH.read_text(encoding="utf-8"))
        self._plan_validator = jsonschema.Draft202012Validator(self._schema)

    @classmethod
    def from_env(
        cls,
        *,
        mock_snapshot: str | Path | None = None,
        llm_provider: str | None = None,
        jev_mode: str | None = None,
        telemetry_log_path: Path | str | None = None,
        index_dir: Path | str | None = None,
    ) -> CommanderAgent:
        uc_mod, _ = _load_mcp_modules()
        bridge_client = uc_mod.UnityBridgeClient.from_env(mock_snapshot=mock_snapshot)
        jev_client = JevClient.from_env(mode=jev_mode)
        llm_client = create_llm_client_from_env(provider=llm_provider)
        telemetry = TelemetryLogger(log_path=telemetry_log_path)
        return cls(
            bridge_client=bridge_client,
            jev_client=jev_client,
            llm_client=llm_client,
            telemetry=telemetry,
            index_dir=index_dir,
        )

    def validate_action_plan(self, plan: Mapping[str, Any]) -> list[str]:
        """Validate candidate ActionPlan strictly against action_plan.schema.json (no PlayerId)."""
        if not isinstance(plan, Mapping):
            return ["ActionPlan must be a JSON object."]

        for key in plan:
            if str(key).lower() == "playerid":
                return ["PlayerId is forbidden in ActionPlan and bound server-side."]
        actions = plan.get("Actions")
        if isinstance(actions, list):
            for idx, act in enumerate(actions):
                if isinstance(act, Mapping):
                    for key in act:
                        if str(key).lower() == "playerid":
                            return [f"Actions[{idx}]: PlayerId is forbidden and bound server-side."]

        errors = sorted(self._plan_validator.iter_errors(dict(plan)), key=lambda e: list(e.path))
        return [
            f"{'.'.join(str(p) for p in err.path) or 'plan'}: {err.message}"
            for err in errors
        ]

    def run_turn(
        self,
        prompt: str,
        *,
        forward_to_unity: bool = False,
    ) -> CommanderTurnResult:
        """Synchronous turn execution (uses direct MCP tool execution, zero Windows socket hangs)."""
        return self._execute_turn_sync(prompt, forward_to_unity=forward_to_unity)

    async def run_turn_async(
        self,
        prompt: str,
        *,
        forward_to_unity: bool = False,
    ) -> CommanderTurnResult:
        """Async turn execution using official `await MCPServer.list_tools/call_tool`."""
        return await self._execute_turn_async(prompt, forward_to_unity=forward_to_unity)

    def _execute_turn_sync(
        self,
        prompt: str,
        *,
        forward_to_unity: bool,
    ) -> CommanderTurnResult:
        turn_start = time.perf_counter()
        turn_id = f"turn-{uuid.uuid4().hex[:12]}"

        # Step 1: System One Jev guardrail + intent/tool routing (1 batched call).
        guardrail, routing, jev_ms = self.jev_layer.screen_and_route(prompt)
        decision = self.policy.decide(guardrail, routing, total_jev_ms=jev_ms)

        if decision.should_block:
            return self._finalize_blocked_turn(
                turn_id=turn_id,
                prompt=prompt,
                decision=decision,
                turn_start=turn_start,
            )

        # Step 2: Select allowed MCP tool definitions based on Jev routing policy.
        all_tools = self.mcp_executor.list_tools_sync()
        allowed_names = set(decision.recommended_mcp_tools)
        selected_tools = [t for t in all_tools if t.name in allowed_names] or all_tools

        # Step 3: System Two LLM tool-calling loop over MCP.
        messages = self._build_initial_messages(prompt, decision)
        mcp_ms = 0.0
        llm_ms = 0.0
        tools_used: list[str] = []
        observations: dict[str, dict[str, Any]] = {}
        final_text = ""

        for _round in range(self.max_tool_rounds):
            t_llm = time.perf_counter()
            llm_out = self.llm_client.generate(messages, selected_tools)
            llm_ms += (time.perf_counter() - t_llm) * 1000.0
            final_text = llm_out.text

            if not llm_out.tool_calls:
                messages.append({"role": "assistant", "content": llm_out.text})
                break

            messages.append(
                {
                    "role": "assistant",
                    "content": llm_out.text,
                    "tool_calls": [
                        {"id": tc.id, "name": tc.name, "arguments": tc.arguments}
                        for tc in llm_out.tool_calls
                    ],
                }
            )
            for tc in llm_out.tool_calls:
                t_mcp = time.perf_counter()
                if tc.name not in allowed_names:
                    tool_payload: dict[str, Any] = {
                        "error": f"Tool '{tc.name}' is not enabled for this routed turn."
                    }
                else:
                    tool_payload = self.mcp_executor.call_tool_sync(tc.name, tc.arguments)
                    tools_used.append(tc.name)
                    observations[tc.name] = tool_payload
                mcp_ms += (time.perf_counter() - t_mcp) * 1000.0

                messages.append(
                    {
                        "role": "tool",
                        "tool_call_id": tc.id,
                        "name": tc.name,
                        "content": json.dumps(tool_payload, ensure_ascii=False),
                    }
                )

        # Step 4: Jev tactical threat triage on Fog-of-War-safe observations (when live state queried).
        triage, triage_ms = self._run_optional_triage(observations)
        jev_ms += triage_ms

        # Step 5: Schema validation + at most 1 bounded repair pass.
        proposed_plan, schema_valid, repair_attempted, final_text, repair_llm_ms = (
            self._validate_and_repair_plan(final_text, messages, selected_tools)
        )
        llm_ms += repair_llm_ms

        # Ensure cost_estimate is populated for any schema-valid ActionPlan.
        cost_estimate = observations.get("estimate_plan_cost")
        if proposed_plan is not None and cost_estimate is None:
            t_mcp = time.perf_counter()
            cost_estimate = self.mcp_executor.call_tool_sync(
                "estimate_plan_cost", {"actions": proposed_plan["Actions"]}
            )
            mcp_ms += (time.perf_counter() - t_mcp) * 1000.0
            tools_used.append("estimate_plan_cost")

        # Step 6: Optional HITL handoff to Unity /propose-plan (never executes directly).
        hitl_handoff = self._maybe_forward_hitl(proposed_plan, forward_to_unity)

        return self._finalize_completed_turn(
            turn_id=turn_id,
            prompt=prompt,
            decision=decision,
            triage=triage,
            final_text=final_text,
            tools_used=tools_used,
            cost_estimate=cost_estimate,
            proposed_plan=proposed_plan,
            schema_valid=schema_valid,
            repair_attempted=repair_attempted,
            hitl_handoff=hitl_handoff,
            jev_ms=jev_ms,
            mcp_ms=mcp_ms,
            llm_ms=llm_ms,
            turn_start=turn_start,
        )

    async def _execute_turn_async(
        self,
        prompt: str,
        *,
        forward_to_unity: bool,
    ) -> CommanderTurnResult:
        turn_start = time.perf_counter()
        turn_id = f"turn-{uuid.uuid4().hex[:12]}"

        guardrail, routing, jev_ms = self.jev_layer.screen_and_route(prompt)
        decision = self.policy.decide(guardrail, routing, total_jev_ms=jev_ms)

        if decision.should_block:
            return self._finalize_blocked_turn(
                turn_id=turn_id,
                prompt=prompt,
                decision=decision,
                turn_start=turn_start,
            )

        all_tools = await self.mcp_executor.list_tools_async()
        allowed_names = set(decision.recommended_mcp_tools)
        selected_tools = [t for t in all_tools if t.name in allowed_names] or all_tools

        messages = self._build_initial_messages(prompt, decision)
        mcp_ms = 0.0
        llm_ms = 0.0
        tools_used: list[str] = []
        observations: dict[str, dict[str, Any]] = {}
        final_text = ""

        for _round in range(self.max_tool_rounds):
            t_llm = time.perf_counter()
            llm_out = self.llm_client.generate(messages, selected_tools)
            llm_ms += (time.perf_counter() - t_llm) * 1000.0
            final_text = llm_out.text

            if not llm_out.tool_calls:
                messages.append({"role": "assistant", "content": llm_out.text})
                break

            messages.append(
                {
                    "role": "assistant",
                    "content": llm_out.text,
                    "tool_calls": [
                        {"id": tc.id, "name": tc.name, "arguments": tc.arguments}
                        for tc in llm_out.tool_calls
                    ],
                }
            )
            for tc in llm_out.tool_calls:
                t_mcp = time.perf_counter()
                if tc.name not in allowed_names:
                    tool_payload: dict[str, Any] = {
                        "error": f"Tool '{tc.name}' is not enabled for this routed turn."
                    }
                else:
                    tool_payload = await self.mcp_executor.call_tool_async(tc.name, tc.arguments)
                    tools_used.append(tc.name)
                    observations[tc.name] = tool_payload
                mcp_ms += (time.perf_counter() - t_mcp) * 1000.0

                messages.append(
                    {
                        "role": "tool",
                        "tool_call_id": tc.id,
                        "name": tc.name,
                        "content": json.dumps(tool_payload, ensure_ascii=False),
                    }
                )

        triage, triage_ms = self._run_optional_triage(observations)
        jev_ms += triage_ms

        proposed_plan, schema_valid, repair_attempted, final_text, repair_llm_ms = (
            self._validate_and_repair_plan(final_text, messages, selected_tools)
        )
        llm_ms += repair_llm_ms

        cost_estimate = observations.get("estimate_plan_cost")
        if proposed_plan is not None and cost_estimate is None:
            t_mcp = time.perf_counter()
            cost_estimate = await self.mcp_executor.call_tool_async(
                "estimate_plan_cost", {"actions": proposed_plan["Actions"]}
            )
            mcp_ms += (time.perf_counter() - t_mcp) * 1000.0
            tools_used.append("estimate_plan_cost")

        hitl_handoff = self._maybe_forward_hitl(proposed_plan, forward_to_unity)

        return self._finalize_completed_turn(
            turn_id=turn_id,
            prompt=prompt,
            decision=decision,
            triage=triage,
            final_text=final_text,
            tools_used=tools_used,
            cost_estimate=cost_estimate,
            proposed_plan=proposed_plan,
            schema_valid=schema_valid,
            repair_attempted=repair_attempted,
            hitl_handoff=hitl_handoff,
            jev_ms=jev_ms,
            mcp_ms=mcp_ms,
            llm_ms=llm_ms,
            turn_start=turn_start,
        )

    @staticmethod
    def _build_initial_messages(prompt: str, decision: EscalationDecision) -> list[dict[str, Any]]:
        hint = (
            f"System One Jev Routing Hint: intent={decision.intent} "
            f"(confidence={decision.intent_conf:.2f}), action={decision.action}, "
            f"recommended_tools={list(decision.recommended_mcp_tools)}."
        )
        return [
            {"role": "system", "content": f"{SYSTEM_PROMPT}\n{hint}"},
            {"role": "user", "content": prompt},
        ]

    def _run_optional_triage(
        self,
        observations: Mapping[str, dict[str, Any]],
    ) -> tuple[TacticalTriageResult | None, float]:
        live_keys = {"get_player_resources", "get_army_status", "get_visible_enemies", "get_technology_status"}
        if not live_keys.intersection(observations.keys()):
            return None, 0.0
        triage = self.jev_layer.triage_tactical_state(
            resources=observations.get("get_player_resources"),
            army=observations.get("get_army_status"),
            visible_enemies=observations.get("get_visible_enemies"),
            technology=observations.get("get_technology_status"),
        )
        return triage, triage.jev_ms

    def _validate_and_repair_plan(
        self,
        final_text: str,
        messages: list[dict[str, Any]],
        tools: Sequence[ToolDefinition],
    ) -> tuple[dict[str, Any] | None, bool | None, bool, str, float]:
        """Validate ActionPlan JSON; allow at most 1 automatic repair pass before advisory fallback."""
        plan, parse_error = extract_action_plan_json(final_text)
        if plan is None and parse_error is None:
            # Advisory-only reply (no ActionPlan emitted)
            return None, None, False, final_text, 0.0

        errors = [parse_error] if parse_error else self.validate_action_plan(plan or {})
        if not errors:
            return plan, True, False, final_text, 0.0

        # Bounded 1-pass schema repair
        repair_prompt = (
            "Your proposed ActionPlan JSON failed strict schema validation with these errors:\n"
            + "\n".join(f"- {e}" for e in errors)
            + "\nRepair ONLY the JSON so it strictly conforms to action_plan.schema.json "
            "(never include PlayerId) and return your explanation + a single ```json ... ``` block."
        )
        repair_messages = list(messages) + [{"role": "user", "content": repair_prompt}]
        t0 = time.perf_counter()
        repaired_out = self.llm_client.generate(repair_messages, [])
        repair_ms = (time.perf_counter() - t0) * 1000.0

        repaired_plan, repaired_parse_err = extract_action_plan_json(repaired_out.text)
        repaired_errors = (
            [repaired_parse_err]
            if repaired_parse_err
            else (
                self.validate_action_plan(repaired_plan)
                if repaired_plan is not None
                else ["Repaired output did not contain a valid ActionPlan JSON block."]
            )
        )
        if not repaired_errors and repaired_plan is not None:
            return repaired_plan, True, True, repaired_out.text, repair_ms

        # Fallback cleanly to advisory-only reply (never emit an invalid ActionPlan).
        advisory = strip_json_blocks_for_explanation(final_text)
        return (
            None,
            False,
            True,
            f"{advisory} (Advisory only: proposed ActionPlan omitted after schema validation failed.)",
            repair_ms,
        )

    def _maybe_forward_hitl(
        self,
        proposed_plan: dict[str, Any] | None,
        forward_to_unity: bool,
    ) -> dict[str, Any] | None:
        if not forward_to_unity or proposed_plan is None or self.bridge_client.is_mock_mode:
            return None
        if hasattr(self.bridge_client, "propose_plan"):
            return self.bridge_client.propose_plan(proposed_plan)
        return None

    def _finalize_blocked_turn(
        self,
        *,
        turn_id: str,
        prompt: str,
        decision: EscalationDecision,
        turn_start: float,
    ) -> CommanderTurnResult:
        total_ms = round((time.perf_counter() - turn_start) * 1000.0, 3)
        latency_ms = {
            "jev_ms": round(decision.jev_ms, 3),
            "mcp_ms": 0.0,
            "llm_ms": 0.0,
            "total_ms": total_ms,
        }
        confidence = {
            "guardrail_conf": decision.guardrail_conf,
            "intent_conf": decision.intent_conf,
            "posture": None,
            "posture_conf": None,
            "threat_urgency": None,
            "escalated_to_llm": False,
        }
        routing = {
            "jev_intent": decision.intent,
            "jev_recommended_tools": [],
            "actual_mcp_tools": [],
            "escalation_action": decision.action,
        }
        safety = {
            "guardrail_blocked": True,
            "guardrail_label": decision.guardrail_label,
            "schema_valid": None,
            "repair_attempted": False,
            "validator_accepted": None,
            "hitl_decision": None,
        }
        self.telemetry.log_turn(
            turn_id=turn_id,
            prompt=prompt,
            llm_provider=self.llm_client.provider,
            jev_ms=latency_ms["jev_ms"],
            mcp_ms=0.0,
            llm_ms=0.0,
            total_ms=total_ms,
            jev_intent=decision.intent,
            jev_recommended_tools=[],
            actual_mcp_tools=[],
            escalation_action=decision.action,
            guardrail_conf=decision.guardrail_conf,
            intent_conf=decision.intent_conf,
            posture=None,
            posture_conf=None,
            threat_urgency=None,
            escalated_to_llm=False,
            guardrail_blocked=True,
            guardrail_label=decision.guardrail_label,
            schema_valid=None,
            repair_attempted=False,
        )
        return CommanderTurnResult(
            turn_id=turn_id,
            explanation=decision.refusal_message or "Request blocked by AI Commander safety guardrails.",
            posture=None,
            confidence=confidence,
            tools_used=[],
            cost_estimate=None,
            proposed_plan=None,
            latency_ms=latency_ms,
            routing=routing,
            safety=safety,
        )

    def _finalize_completed_turn(
        self,
        *,
        turn_id: str,
        prompt: str,
        decision: EscalationDecision,
        triage: TacticalTriageResult | None,
        final_text: str,
        tools_used: list[str],
        cost_estimate: dict[str, Any] | None,
        proposed_plan: dict[str, Any] | None,
        schema_valid: bool | None,
        repair_attempted: bool,
        hitl_handoff: dict[str, Any] | None,
        jev_ms: float,
        mcp_ms: float,
        llm_ms: float,
        turn_start: float,
    ) -> CommanderTurnResult:
        total_ms = round((time.perf_counter() - turn_start) * 1000.0, 3)
        posture = (
            triage.posture
            if triage is not None
            else (proposed_plan.get("Posture") if isinstance(proposed_plan, dict) else None)
        )
        posture_conf = triage.posture_confidence if triage is not None else None
        threat_urgency = triage.threat_urgency if triage is not None else None

        latency_ms = {
            "jev_ms": round(jev_ms, 3),
            "mcp_ms": round(mcp_ms, 3),
            "llm_ms": round(llm_ms, 3),
            "total_ms": total_ms,
        }
        confidence = {
            "guardrail_conf": decision.guardrail_conf,
            "intent_conf": decision.intent_conf,
            "posture": posture,
            "posture_conf": posture_conf,
            "threat_urgency": threat_urgency,
            "escalated_to_llm": True,
        }
        routing = {
            "jev_intent": decision.intent,
            "jev_recommended_tools": list(decision.recommended_mcp_tools),
            "actual_mcp_tools": list(tools_used),
            "escalation_action": decision.action,
        }
        safety = {
            "guardrail_blocked": False,
            "guardrail_label": decision.guardrail_label,
            "schema_valid": schema_valid,
            "repair_attempted": repair_attempted,
            "validator_accepted": None,
            "hitl_decision": None,
        }

        explanation = strip_json_blocks_for_explanation(final_text)
        plan_id = proposed_plan.get("PlanId") if isinstance(proposed_plan, dict) else None

        self.telemetry.log_turn(
            turn_id=turn_id,
            prompt=prompt,
            llm_provider=self.llm_client.provider,
            jev_ms=latency_ms["jev_ms"],
            mcp_ms=latency_ms["mcp_ms"],
            llm_ms=latency_ms["llm_ms"],
            total_ms=total_ms,
            jev_intent=decision.intent,
            jev_recommended_tools=decision.recommended_mcp_tools,
            actual_mcp_tools=tools_used,
            escalation_action=decision.action,
            guardrail_conf=decision.guardrail_conf,
            intent_conf=decision.intent_conf,
            posture=posture,
            posture_conf=posture_conf,
            threat_urgency=threat_urgency,
            escalated_to_llm=True,
            guardrail_blocked=False,
            guardrail_label=decision.guardrail_label,
            schema_valid=schema_valid,
            repair_attempted=repair_attempted,
            plan_id=plan_id,
        )

        return CommanderTurnResult(
            turn_id=turn_id,
            explanation=explanation,
            posture=posture,
            confidence=confidence,
            tools_used=tools_used,
            cost_estimate=cost_estimate,
            proposed_plan=proposed_plan,
            latency_ms=latency_ms,
            routing=routing,
            safety=safety,
            hitl_handoff=hitl_handoff,
        )
