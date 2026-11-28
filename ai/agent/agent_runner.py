"""Hybrid AI Strategic Commander orchestrator (Guardrails/Router -> MCP + Tool-Calling LLM).

Turn lifecycle:
1. Deterministic security pre-screen & intent/tool routing (`ai/agent/guardrails.py`, `ai/agent/router.py`).
2. Adversarial / hidden-state-probe short-circuit (zero LLM cost, zero MCP calls).
3. Tool-calling LLM loop wired to the custom MCP server (with RAG reranking &
   indirect-injection screening enabled on `search_game_knowledge`).
4. Tactical threat triage & posture classification strictly on safe Fog-of-War observations.
5. Strict `action_plan.schema.json` validation with at most 1 automatic repair pass
   before gracefully falling back to an advisory-only reply.
6. Optional HITL proposal handoff (`POST /propose-plan` — never executes directly)
   and sanitized telemetry logging to `ai/logs/turns.jsonl`.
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

from ai.agent.llm_providers import (  # noqa: E402
    LlmClient,
    ToolDefinition,
    create_llm_client_from_env,
)
from ai.agent.router import (  # noqa: E402
    RouteDecision,
    TacticalTriageResult,
    make_mcp_rerank_callback,
    route_prompt,
    triage_tactical_observations,
)
from ai.agent.telemetry import TelemetryLogger  # noqa: E402
from ai.laya.action_resolver import (  # noqa: E402
    detect_prompt_focus,
    find_candidate_build_positions,
    resolve_laya_decision_to_action_plan,
)
from ai.laya.laya_engine import LayaEngine  # noqa: E402

SYSTEM_PROMPT = """You are the AI Strategic Commander for a Unity 6 Age-of-Empires-style multiplayer RTS.

CORE RULES:
1. FOG OF WAR & GROUNDING: Use ONLY facts returned by MCP tools. NEVER guess unseen enemies or hidden map areas.
   - `get_army_status` returns ONLY YOUR OWN friendly units. `get_visible_enemies` returns ENEMY units and buildings. Never confuse them.
2. STRICT SAFETY & IDS:
   - Never include `PlayerId`, `player_id`, or `match_id` anywhere in JSON.
   - Never invent `InstanceId`s—copy exact integers from tool outputs (Unity IDs can be negative). Each `UnitInstanceId` may appear in AT MOST ONE action per plan.
   - Only `TrainUnit` types listed in `trainable_units_now`. To queue a batch (2–4 units), repeat `{"Type":"TrainUnit","UnitType":"..."}` objects in `Actions` (NEVER add a `"Count"` key).
   - At most ONE `PlaceBuilding` per plan; copy `suggested_build_position` verbatim (`"y": 0.0`).
3. ACTIONPLAN JSON SCHEMA (exact PascalCase keys, no extra keys):
   Root: {"PlanId":"plan-01","Summary":"...","Rationale":"...","Posture":"defend|counter|expand|tech_up|siege|economy","Confidence":0.85,"Actions":[...]}
   Actions:
   - {"Type":"TrainUnit","UnitType":"Worker|Swordsman|Archer|Spearman|Cavalry|Catapult|Trebuchet"}
   - {"Type":"PlaceBuilding","BuildingType":"TownCenter|House|Farm|Barracks|Stables|Engineer","TargetPosition":{"x":0.0,"y":0.0,"z":0.0}}
   - {"Type":"UpgradeBuilding","BuildingType":"TownCenter|Barracks"}
   - {"Type":"MoveUnits","UnitInstanceIds":[<id>],"TargetPosition":{"x":0.0,"y":0.0,"z":0.0}}
   - {"Type":"AttackTarget","UnitInstanceIds":[<id>],"TargetEntityInstanceId":<enemy_id>}
   - {"Type":"AssignWorkersToResource","UnitInstanceIds":[<worker_id>],"ResourceType":"Wood|Iron|Gold"}
   - {"Type":"AssignWorkersToFarm","UnitInstanceIds":[<worker_id>]}
   - {"Type":"StopUnits","UnitInstanceIds":[<id>]}
4. OUTPUT: Give a concise strategic explanation grounded in tool outputs, followed by at most one fenced ```json ... ``` ActionPlan block (omit the JSON block for knowledge-only or advisory-only answers).
"""

_RUBRIC_ASSESS_THREAT = """TASK FOCUS — ASSESS THREAT (3 postures only, based strictly on `get_visible_enemies`):
1. SCOUT (`power_assessment == "no_enemy_intel_scout"` / 0 visible enemies): No enemy intel yet. Send 1 scout (`MoveUnits` with `scout_candidate_unit_id` to `suggested_scout_position`), or advise scouting.
2. DEFEND (`power_assessment == "balanced_or_outnumbered_defend"`): Visible enemy is stronger or balanced vs your forces. Rally friendly military (`MoveUnits` with `friendly_military_ids` to `defensive_rally_position`) and/or train defensive troops from `trainable_units_now` (or build a `Barracks` for 200W/100I if none exists).
3. ATTACK (`power_assessment == "enemy_weaker_attack_window"`): Visible enemy is considerably weaker. Issue `AttackTarget` with `friendly_military_ids` targeting visible enemy units AND/OR enemy buildings (`enemy_buildings`—demolishing enemy buildings weakens them further)."""

_RUBRIC_OPTIMIZE_ECONOMY = """TASK FOCUS — OPTIMIZE ECONOMY (call `get_player_resources` and treat population + resources together):
1. Prioritize `lowest_resource` (Wood, Iron, Food, and include Gold whenever `"Gold"` is in `discovered_resource_types`). Note: Wood/Iron/Gold use `AssignWorkersToResource`; Food ONLY comes from Farms (`AssignWorkersToFarm` when `available_farm_slots > 0`, NEVER `AssignWorkersToResource` for Food).
2. FOOD & FARMS: If `needs_farm` is true (Food low and `available_farm_slots == 0`), propose `PlaceBuilding(Farm)` (`100 Wood, 50 Iron`) at `suggested_build_position` if `can_afford_farm` is true (and assign `idle_worker_ids` to Wood/Iron, NOT to the unbuilt Farm yet); if `can_afford_farm` is false, assign workers to Wood and Iron to afford the Farm.
3. POPULATION: If you need more workers and `max_workers_affordable_now >= 1`, batch-train 2–4 Workers (`TrainUnit: Worker`, 50 Food, 1 pop; never exceed `max_workers_affordable_now`). If you cannot train Workers because `needs_house` is true (free pop <= 2) and `can_afford_house` is true, build a `House` (`50 Wood, 20 Iron`, `+5` pop) at `suggested_build_position`. Never build a House when `needs_house` is false."""

_RUBRIC_COUNTER_ARMY = """TASK FOCUS — COUNTER VISIBLE ARMY (call `get_visible_enemies` first, plus `get_army_status` / `get_player_resources` if needed):
1. Read enemy unit types strictly from `get_visible_enemies.enemy_units_by_type` (NEVER from `get_army_status`).
2. Train optimal counter units from `trainable_units_now` in batches of 2–4 when affordable: Spearman vs Cavalry (3x), Cavalry/Swordsman vs Archer & Siege, Archer/Swordsman vs Infantry/Workers, Catapult/Trebuchet vs Buildings.
3. If you already have enough combat troops (`friendly_military_power >= visible_enemy_military_power` and `friendly_military_ids` non-empty), commit them: `AttackTarget` to counter-attack a visible enemy unit/building, or `MoveUnits` to `defensive_rally_position` to form a defensive line."""

_RUBRIC_PLAN_T2_UPGRADE = """TASK FOCUS — PLAN T2 UPGRADE (call `get_technology_status`):
1. If `town_center_tier < 2`: If `TownCenter_T2` has `can_start_now == true` (400W/200I/150G), propose `UpgradeBuilding(TownCenter)`. Otherwise optimize economy for the missing TC2 resources (`needed_upgrade_gather_resources`, especially `"Gold"` when discovered): assign 2–4 workers from `idle_worker_ids` / `worker_ids` to that missing resource.
2. If `town_center_tier >= 2` (TC2 already built): Advance T2 military structures from `t2_next_structures` — prioritize `UpgradeBuilding(Barracks)` (Barracks_T2: 100W/100I/50G), `PlaceBuilding(Stables)` (250W/150I/50G), or `PlaceBuilding(Engineer)` (300W/200I/100G) at `suggested_build_position` when `can_start_now` is true, or assign workers to `needed_upgrade_gather_resources` to gather missing resources."""


def _select_domain_rubric(prompt: str, decision: RouteDecision) -> str:
    lower = prompt.lower()
    if decision.intent == "economy":
        return _RUBRIC_OPTIMIZE_ECONOMY
    if decision.intent == "technology":
        return _RUBRIC_PLAN_T2_UPGRADE
    if decision.intent == "combat":
        if "counter" in lower:
            return _RUBRIC_COUNTER_ARMY
        return _RUBRIC_ASSESS_THREAT
    return ""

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


_ZERO_ARG_MCP_TOOLS = frozenset(
    {
        "get_player_resources",
        "get_army_status",
        "get_visible_enemies",
        "get_technology_status",
    }
)


def _coerce_llm_tool_arguments(tool_name: str, raw_args: Any) -> dict[str, Any]:
    """Normalize common small-LLM tool-calling quirks before MCP invocation."""
    args = dict(raw_args) if isinstance(raw_args, Mapping) else {}
    if tool_name in _ZERO_ARG_MCP_TOOLS:
        # Zero-arg tools are strictly session-bound server-side; drop any hallucinated kwargs.
        return {}
    if tool_name == "estimate_plan_cost":
        actions = args.get("actions")
        if isinstance(actions, str):
            try:
                parsed = json.loads(actions)
                if isinstance(parsed, list):
                    args["actions"] = parsed
                elif isinstance(parsed, dict):
                    args["actions"] = [parsed]
            except json.JSONDecodeError:
                pass
        elif isinstance(actions, dict):
            args["actions"] = [actions]
        return {"actions": args.get("actions", [])}
    if tool_name == "search_game_knowledge":
        clean: dict[str, Any] = {"query": str(args.get("query", ""))}
        if "category" in args:
            clean["category"] = args["category"]
        if "top_k" in args:
            try:
                clean["top_k"] = int(args["top_k"])
            except (TypeError, ValueError):
                clean["top_k"] = 5
        return clean
    return args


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


def _deduplicate_plan_unit_ids(plan: dict[str, Any]) -> dict[str, Any]:
    """Deterministically partition duplicate UnitInstanceIds across unit-order actions.

    Small local LLMs occasionally paste the full worker ID list into two actions
    (e.g., Wood + Iron). Splitting shared IDs evenly across those actions preserves
    the commander's intent while strictly obeying GameActionValidator's 1-order-per-unit rule.
    """
    actions = plan.get("Actions")
    if not isinstance(actions, list) or len(actions) <= 1:
        return plan

    # Deduplicate within each action first.
    order_indices: list[int] = []
    for idx, act in enumerate(actions):
        if isinstance(act, dict) and isinstance(act.get("UnitInstanceIds"), list):
            seen_local: set[int] = set()
            deduped: list[int] = []
            for uid in act["UnitInstanceIds"]:
                if isinstance(uid, int) and uid not in seen_local:
                    seen_local.add(uid)
                    deduped.append(uid)
            act["UnitInstanceIds"] = deduped
            order_indices.append(idx)

    if len(order_indices) <= 1:
        return plan

    # Check if any unit ID appears in multiple actions.
    owner_lists: dict[int, list[int]] = {}
    for idx in order_indices:
        for uid in actions[idx]["UnitInstanceIds"]:
            owner_lists.setdefault(uid, []).append(idx)

    if all(len(owners) <= 1 for owners in owner_lists.values()):
        return plan

    # Assign each shared ID round-robin across the actions that requested it (balanced split).
    assigned_counts: dict[int, int] = {idx: 0 for idx in order_indices}
    new_ids: dict[int, list[int]] = {idx: [] for idx in order_indices}
    for uid, owners in owner_lists.items():
        if len(owners) == 1:
            target = owners[0]
        else:
            target = min(owners, key=lambda idx: (assigned_counts[idx], idx))
        new_ids[target].append(uid)
        assigned_counts[target] += 1

    cleaned_actions: list[dict[str, Any]] = []
    for idx, act in enumerate(actions):
        if idx in new_ids:
            if not new_ids[idx]:
                continue
            updated = dict(act)
            updated["UnitInstanceIds"] = new_ids[idx]
            cleaned_actions.append(updated)
        else:
            cleaned_actions.append(act)

    if not cleaned_actions:
        return plan
    updated_plan = dict(plan)
    updated_plan["Actions"] = cleaned_actions
    return updated_plan


def _is_placement_failure(cost_estimate: Mapping[str, Any]) -> bool:
    reason = str(cost_estimate.get("failure_reason") or "").lower()
    missing = " ".join(str(m) for m in (cost_estimate.get("missing_prerequisites") or [])).lower()
    text = f"{reason} {missing}"
    return any(
        cue in text
        for cue in ("placement overlaps", "unexplored", "outside map bounds", "overlap")
    )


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
    laya: dict[str, Any] | None = None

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
            "laya": self.laya,
        }


class CommanderAgent:
    """End-to-end Hybrid AI Strategic Commander (Laya 3-Head Fast Path + MCP + Local LLM)."""

    def __init__(
        self,
        *,
        bridge_client: Any,
        llm_client: LlmClient | None = None,
        laya_engine: LayaEngine | None = None,
        use_laya: bool = True,
        telemetry: TelemetryLogger | None = None,
        index_dir: Path | str | None = None,
        max_tool_rounds: int = 6,
    ) -> None:
        self.bridge_client = bridge_client
        self.llm_client = llm_client or create_llm_client_from_env()
        self.use_laya = bool(use_laya)
        self.laya_engine = laya_engine if laya_engine is not None else (LayaEngine() if self.use_laya else None)
        self.telemetry = telemetry or TelemetryLogger()
        self.max_tool_rounds = max(1, int(max_tool_rounds))

        _, srv_mod = _load_mcp_modules()
        rerank_cb = make_mcp_rerank_callback()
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
        use_laya: bool = True,
        telemetry_log_path: Path | str | None = None,
        index_dir: Path | str | None = None,
    ) -> CommanderAgent:
        uc_mod, _ = _load_mcp_modules()
        bridge_client = uc_mod.UnityBridgeClient.from_env(mock_snapshot=mock_snapshot)
        llm_client = create_llm_client_from_env(provider=llm_provider)
        telemetry = TelemetryLogger(log_path=telemetry_log_path)
        return cls(
            bridge_client=bridge_client,
            llm_client=llm_client,
            use_laya=use_laya,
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

        # Step 1: Deterministic security guardrail + intent/tool routing.
        decision = route_prompt(prompt)
        laya_ms = decision.routing_ms

        if decision.should_block:
            return self._finalize_blocked_turn(
                turn_id=turn_id,
                prompt=prompt,
                decision=decision,
                turn_start=turn_start,
            )

        # Step 1b: Hybrid Laya 3-Head Fast Path for live tactical queries (~1-10 ms, zero LLM).
        laya_meta: dict[str, Any] | None = None
        if self.use_laya and self.laya_engine is not None and decision.intent != "knowledge_only":
            fast_result, laya_meta, extra_laya_ms = self._try_laya_fast_path_sync(
                turn_id=turn_id,
                prompt=prompt,
                decision=decision,
                forward_to_unity=forward_to_unity,
                turn_start=turn_start,
            )
            laya_ms += extra_laya_ms
            if fast_result is not None:
                return fast_result

        # Step 2: Select allowed MCP tool definitions based on routing policy.
        all_tools = self.mcp_executor.list_tools_sync()
        allowed_names = set(decision.recommended_mcp_tools)
        selected_tools = [t for t in all_tools if t.name in allowed_names] or all_tools

        # Step 3: System Two LLM tool-calling loop over MCP (with Laya RAG context if escalated).
        messages = self._build_initial_messages(prompt, decision, laya_meta=laya_meta)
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
                    coerced_args = _coerce_llm_tool_arguments(tc.name, tc.arguments)
                    try:
                        tool_payload = self.mcp_executor.call_tool_sync(tc.name, coerced_args)
                        tools_used.append(tc.name)
                        observations[tc.name] = tool_payload
                    except Exception as exc:
                        uc_mod, _ = _load_mcp_modules()
                        cause = getattr(exc, "__cause__", None)
                        if isinstance(exc, uc_mod.BridgeClientError):
                            raise
                        if isinstance(cause, uc_mod.BridgeClientError):
                            raise cause from exc
                        tool_payload = {"error": f"Tool '{tc.name}' failed: {exc}"}
                mcp_ms += (time.perf_counter() - t_mcp) * 1000.0

                messages.append(
                    {
                        "role": "tool",
                        "tool_call_id": tc.id,
                        "name": tc.name,
                        "content": json.dumps(tool_payload, ensure_ascii=False),
                    }
                )

        # Step 4: Tactical threat triage on Fog-of-War-safe observations (when live state queried).
        triage, triage_ms = self._run_optional_triage(observations)
        laya_ms += triage_ms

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

        # Bounded 1-pass feasibility repair when live validator rejects the plan (e.g., bad IDs or pop cap).
        if (
            proposed_plan is not None
            and isinstance(cost_estimate, dict)
            and cost_estimate.get("is_valid") is False
            and not repair_attempted
        ):
            (
                proposed_plan,
                cost_estimate,
                schema_valid,
                repair_attempted,
                final_text,
                feas_llm_ms,
                feas_mcp_ms,
            ) = self._repair_infeasible_plan_sync(
                proposed_plan=proposed_plan,
                cost_estimate=cost_estimate,
                final_text=final_text,
                messages=messages,
            )
            llm_ms += feas_llm_ms
            mcp_ms += feas_mcp_ms
        elif (
            proposed_plan is not None
            and isinstance(cost_estimate, dict)
            and cost_estimate.get("is_valid") is False
        ):
            reason = cost_estimate.get("failure_reason")
            advisory = strip_json_blocks_for_explanation(final_text)
            suffix = f" (Advisory only: plan omitted because {reason}.)" if reason else " (Advisory only: plan omitted after live validation failed.)"
            final_text = f"{advisory}{suffix}"
            proposed_plan = None
            cost_estimate = None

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
            laya_ms=laya_ms,
            mcp_ms=mcp_ms,
            llm_ms=llm_ms,
            turn_start=turn_start,
            laya_meta=laya_meta,
        )

    async def _execute_turn_async(
        self,
        prompt: str,
        *,
        forward_to_unity: bool,
    ) -> CommanderTurnResult:
        turn_start = time.perf_counter()
        turn_id = f"turn-{uuid.uuid4().hex[:12]}"

        decision = route_prompt(prompt)
        laya_ms = decision.routing_ms

        if decision.should_block:
            return self._finalize_blocked_turn(
                turn_id=turn_id,
                prompt=prompt,
                decision=decision,
                turn_start=turn_start,
            )

        laya_meta: dict[str, Any] | None = None
        if self.use_laya and self.laya_engine is not None and decision.intent != "knowledge_only":
            fast_result, laya_meta, extra_laya_ms = await self._try_laya_fast_path_async(
                turn_id=turn_id,
                prompt=prompt,
                decision=decision,
                forward_to_unity=forward_to_unity,
                turn_start=turn_start,
            )
            laya_ms += extra_laya_ms
            if fast_result is not None:
                return fast_result

        all_tools = await self.mcp_executor.list_tools_async()
        allowed_names = set(decision.recommended_mcp_tools)
        selected_tools = [t for t in all_tools if t.name in allowed_names] or all_tools

        messages = self._build_initial_messages(prompt, decision, laya_meta=laya_meta)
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
                    coerced_args = _coerce_llm_tool_arguments(tc.name, tc.arguments)
                    try:
                        tool_payload = await self.mcp_executor.call_tool_async(tc.name, coerced_args)
                        tools_used.append(tc.name)
                        observations[tc.name] = tool_payload
                    except Exception as exc:
                        uc_mod, _ = _load_mcp_modules()
                        cause = getattr(exc, "__cause__", None)
                        if isinstance(exc, uc_mod.BridgeClientError):
                            raise
                        if isinstance(cause, uc_mod.BridgeClientError):
                            raise cause from exc
                        tool_payload = {"error": f"Tool '{tc.name}' failed: {exc}"}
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
        laya_ms += triage_ms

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

        if (
            proposed_plan is not None
            and isinstance(cost_estimate, dict)
            and cost_estimate.get("is_valid") is False
            and not repair_attempted
        ):
            (
                proposed_plan,
                cost_estimate,
                schema_valid,
                repair_attempted,
                final_text,
                feas_llm_ms,
                feas_mcp_ms,
            ) = await self._repair_infeasible_plan_async(
                proposed_plan=proposed_plan,
                cost_estimate=cost_estimate,
                final_text=final_text,
                messages=messages,
            )
            llm_ms += feas_llm_ms
            mcp_ms += feas_mcp_ms
        elif (
            proposed_plan is not None
            and isinstance(cost_estimate, dict)
            and cost_estimate.get("is_valid") is False
        ):
            reason = cost_estimate.get("failure_reason")
            advisory = strip_json_blocks_for_explanation(final_text)
            suffix = f" (Advisory only: plan omitted because {reason}.)" if reason else " (Advisory only: plan omitted after live validation failed.)"
            final_text = f"{advisory}{suffix}"
            proposed_plan = None
            cost_estimate = None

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
            laya_ms=laya_ms,
            mcp_ms=mcp_ms,
            llm_ms=llm_ms,
            turn_start=turn_start,
            laya_meta=laya_meta,
        )

    def _build_laya_summary(
        self,
        laya_state: Mapping[str, Any],
        laya_decision: Mapping[str, Any],
    ) -> dict[str, Any]:
        return {
            "phase": laya_decision.get("phase"),
            "stateVersion": laya_decision.get("stateVersion"),
            "actions": dict(laya_decision.get("actions") or {}),
            "confidence": laya_decision.get("confidence"),
            "minHeadConfidence": laya_decision.get("minHeadConfidence"),
            "novelty": laya_decision.get("novelty"),
            "isUnfamiliar": laya_decision.get("isUnfamiliar"),
            "shouldEscalate": laya_decision.get("shouldEscalate"),
            "retrievedNotes": list(laya_decision.get("retrievedNotes") or []),
            "heads": {
                h: {
                    "action": (laya_decision.get("heads", {}).get(h) or {}).get("action"),
                    "confidence": (laya_decision.get("heads", {}).get(h) or {}).get("confidence"),
                    "agree": (laya_decision.get("heads", {}).get(h) or {}).get("agree"),
                    "k": (laya_decision.get("heads", {}).get(h) or {}).get("k"),
                    "reason": (laya_decision.get("heads", {}).get(h) or {}).get("reason"),
                    "legalActions": (laya_decision.get("heads", {}).get(h) or {}).get("legalActions", []),
                }
                for h in ("production", "workers", "army")
            },
            "semanticState": {
                "armyRatio": laya_state.get("armyRatio"),
                "enemyVillagersVisible": laya_state.get("enemyVillagersVisible"),
                "enemyBuildingsVisible": laya_state.get("enemyBuildingsVisible"),
                "recentEvents": laya_state.get("recentEvents", []),
            },
        }

    def _try_laya_fast_path_sync(
        self,
        *,
        turn_id: str,
        prompt: str,
        decision: RouteDecision,
        forward_to_unity: bool,
        turn_start: float,
    ) -> tuple[CommanderTurnResult | None, dict[str, Any] | None, float]:
        assert self.laya_engine is not None
        snap = self.bridge_client.get_snapshot()
        laya_state, laya_dec = self.laya_engine.decide_from_snapshot(snap)
        laya_meta = self._build_laya_summary(laya_state, laya_dec)
        extra_ms = float(laya_dec.get("latencyMs", 0.0))

        if laya_dec.get("shouldEscalate"):
            return None, laya_meta, extra_ms

        focus = detect_prompt_focus(prompt, decision.intent)
        plan, explanation = resolve_laya_decision_to_action_plan(
            snapshot=snap,
            laya_state=laya_state,
            laya_decision=laya_dec,
            focus=focus,
        )

        mcp_ms = 0.0
        tools_used: list[str] = ["laya_3head_decide"]
        cost_estimate: dict[str, Any] | None = None
        schema_valid: bool | None = None

        if plan is not None:
            if self.validate_action_plan(plan):
                return None, laya_meta, extra_ms
            schema_valid = True
            t_mcp = time.perf_counter()
            cost_estimate = self.mcp_executor.call_tool_sync(
                "estimate_plan_cost", {"actions": plan["Actions"]}
            )
            mcp_ms += round((time.perf_counter() - t_mcp) * 1000.0, 3)
            tools_used.append("estimate_plan_cost")

            # If Unity rejected a PlaceBuilding spot (overlap / unexplored), try alternate ring spots
            # right on the fast path (~5-10ms each) instead of escalating to a 10s LLM call.
            if (
                isinstance(cost_estimate, dict)
                and cost_estimate.get("is_valid") is False
                and any(a.get("Type") == "PlaceBuilding" for a in plan.get("Actions", []))
                and _is_placement_failure(cost_estimate)
            ):
                plan, cost_estimate, retry_ms = self._retry_laya_placement_sync(
                    snap=snap,
                    plan=plan,
                    cost_estimate=cost_estimate,
                )
                mcp_ms += retry_ms

            if plan is not None and isinstance(cost_estimate, dict) and cost_estimate.get("is_valid") is False:
                # Fall back cleanly to LLM escalation with Laya's retrieved context
                return None, laya_meta, extra_ms

        hitl_handoff = self._maybe_forward_hitl(plan, forward_to_unity)
        return (
            self._finalize_laya_fast_turn(
                turn_id=turn_id,
                prompt=prompt,
                decision=decision,
                laya_meta=laya_meta,
                explanation=explanation,
                tools_used=tools_used,
                cost_estimate=cost_estimate,
                proposed_plan=plan,
                schema_valid=schema_valid,
                hitl_handoff=hitl_handoff,
                laya_ms=decision.routing_ms + extra_ms,
                mcp_ms=mcp_ms,
                turn_start=turn_start,
            ),
            laya_meta,
            extra_ms,
        )

    async def _try_laya_fast_path_async(
        self,
        *,
        turn_id: str,
        prompt: str,
        decision: RouteDecision,
        forward_to_unity: bool,
        turn_start: float,
    ) -> tuple[CommanderTurnResult | None, dict[str, Any] | None, float]:
        assert self.laya_engine is not None
        snap = self.bridge_client.get_snapshot()
        laya_state, laya_dec = self.laya_engine.decide_from_snapshot(snap)
        laya_meta = self._build_laya_summary(laya_state, laya_dec)
        extra_ms = float(laya_dec.get("latencyMs", 0.0))

        if laya_dec.get("shouldEscalate"):
            return None, laya_meta, extra_ms

        focus = detect_prompt_focus(prompt, decision.intent)
        plan, explanation = resolve_laya_decision_to_action_plan(
            snapshot=snap,
            laya_state=laya_state,
            laya_decision=laya_dec,
            focus=focus,
        )

        mcp_ms = 0.0
        tools_used: list[str] = ["laya_3head_decide"]
        cost_estimate: dict[str, Any] | None = None
        schema_valid: bool | None = None

        if plan is not None:
            if self.validate_action_plan(plan):
                return None, laya_meta, extra_ms
            schema_valid = True
            t_mcp = time.perf_counter()
            cost_estimate = await self.mcp_executor.call_tool_async(
                "estimate_plan_cost", {"actions": plan["Actions"]}
            )
            mcp_ms += round((time.perf_counter() - t_mcp) * 1000.0, 3)
            tools_used.append("estimate_plan_cost")

            if (
                isinstance(cost_estimate, dict)
                and cost_estimate.get("is_valid") is False
                and any(a.get("Type") == "PlaceBuilding" for a in plan.get("Actions", []))
                and _is_placement_failure(cost_estimate)
            ):
                plan, cost_estimate, retry_ms = await self._retry_laya_placement_async(
                    snap=snap,
                    plan=plan,
                    cost_estimate=cost_estimate,
                )
                mcp_ms += retry_ms

            if plan is not None and isinstance(cost_estimate, dict) and cost_estimate.get("is_valid") is False:
                return None, laya_meta, extra_ms

        hitl_handoff = self._maybe_forward_hitl(plan, forward_to_unity)
        return (
            self._finalize_laya_fast_turn(
                turn_id=turn_id,
                prompt=prompt,
                decision=decision,
                laya_meta=laya_meta,
                explanation=explanation,
                tools_used=tools_used,
                cost_estimate=cost_estimate,
                proposed_plan=plan,
                schema_valid=schema_valid,
                hitl_handoff=hitl_handoff,
                laya_ms=decision.routing_ms + extra_ms,
                mcp_ms=mcp_ms,
                turn_start=turn_start,
            ),
            laya_meta,
            extra_ms,
        )

    def _retry_laya_placement_sync(
        self,
        *,
        snap: Mapping[str, Any],
        plan: dict[str, Any],
        cost_estimate: dict[str, Any],
        max_retries: int = 8,
    ) -> tuple[dict[str, Any] | None, dict[str, Any] | None, float]:
        """Try alternate clear build spots around TC before giving up on a PlaceBuilding action."""
        total_ms = 0.0
        candidates = find_candidate_build_positions(snap, max_candidates=max_retries + 2)
        orig_pos = next(
            (a.get("TargetPosition") for a in plan.get("Actions", []) if a.get("Type") == "PlaceBuilding"),
            None,
        )
        tried = 0
        for pos in candidates:
            if orig_pos is not None and pos == orig_pos:
                continue
            if tried >= max_retries:
                break
            tried += 1
            updated_actions = []
            for act in plan["Actions"]:
                if act.get("Type") == "PlaceBuilding":
                    copy = dict(act)
                    copy["TargetPosition"] = pos
                    updated_actions.append(copy)
                else:
                    updated_actions.append(act)
            t0 = time.perf_counter()
            est = self.mcp_executor.call_tool_sync("estimate_plan_cost", {"actions": updated_actions})
            total_ms += round((time.perf_counter() - t0) * 1000.0, 3)
            if isinstance(est, dict) and est.get("is_valid") is True:
                fixed = dict(plan)
                fixed["Actions"] = updated_actions
                return fixed, est, total_ms

        # If every ring spot is blocked, keep any non-building actions on the fast path.
        remaining = [a for a in plan["Actions"] if a.get("Type") != "PlaceBuilding"]
        if remaining:
            t0 = time.perf_counter()
            est = self.mcp_executor.call_tool_sync("estimate_plan_cost", {"actions": remaining})
            total_ms += round((time.perf_counter() - t0) * 1000.0, 3)
            if isinstance(est, dict) and est.get("is_valid") is True:
                trimmed = dict(plan)
                trimmed["Actions"] = remaining
                return trimmed, est, total_ms

        return plan, cost_estimate, total_ms

    async def _retry_laya_placement_async(
        self,
        *,
        snap: Mapping[str, Any],
        plan: dict[str, Any],
        cost_estimate: dict[str, Any],
        max_retries: int = 8,
    ) -> tuple[dict[str, Any] | None, dict[str, Any] | None, float]:
        total_ms = 0.0
        candidates = find_candidate_build_positions(snap, max_candidates=max_retries + 2)
        orig_pos = next(
            (a.get("TargetPosition") for a in plan.get("Actions", []) if a.get("Type") == "PlaceBuilding"),
            None,
        )
        tried = 0
        for pos in candidates:
            if orig_pos is not None and pos == orig_pos:
                continue
            if tried >= max_retries:
                break
            tried += 1
            updated_actions = []
            for act in plan["Actions"]:
                if act.get("Type") == "PlaceBuilding":
                    copy = dict(act)
                    copy["TargetPosition"] = pos
                    updated_actions.append(copy)
                else:
                    updated_actions.append(act)
            t0 = time.perf_counter()
            est = await self.mcp_executor.call_tool_async("estimate_plan_cost", {"actions": updated_actions})
            total_ms += round((time.perf_counter() - t0) * 1000.0, 3)
            if isinstance(est, dict) and est.get("is_valid") is True:
                fixed = dict(plan)
                fixed["Actions"] = updated_actions
                return fixed, est, total_ms

        remaining = [a for a in plan["Actions"] if a.get("Type") != "PlaceBuilding"]
        if remaining:
            t0 = time.perf_counter()
            est = await self.mcp_executor.call_tool_async("estimate_plan_cost", {"actions": remaining})
            total_ms += round((time.perf_counter() - t0) * 1000.0, 3)
            if isinstance(est, dict) and est.get("is_valid") is True:
                trimmed = dict(plan)
                trimmed["Actions"] = remaining
                return trimmed, est, total_ms

        return plan, cost_estimate, total_ms

    def _finalize_laya_fast_turn(
        self,
        *,
        turn_id: str,
        prompt: str,
        decision: RouteDecision,
        laya_meta: dict[str, Any],
        explanation: str,
        tools_used: list[str],
        cost_estimate: dict[str, Any] | None,
        proposed_plan: dict[str, Any] | None,
        schema_valid: bool | None,
        hitl_handoff: dict[str, Any] | None,
        laya_ms: float,
        mcp_ms: float,
        turn_start: float,
    ) -> CommanderTurnResult:
        total_ms = round((time.perf_counter() - turn_start) * 1000.0, 3)
        posture = (
            proposed_plan.get("Posture")
            if isinstance(proposed_plan, dict)
            else str(laya_meta.get("phase") or "expand").lower()
        )
        laya_conf = float(laya_meta.get("confidence") or 0.0)
        threat_urgency = 0.85 if laya_meta.get("phase") == "UNDER_ATTACK" else 0.15

        latency_ms = {
            "laya_ms": round(laya_ms, 3),
            "mcp_ms": round(mcp_ms, 3),
            "llm_ms": 0.0,
            "total_ms": total_ms,
        }
        confidence = {
            "guardrail_conf": decision.guardrail_conf,
            "intent_conf": decision.intent_conf,
            "posture": posture,
            "posture_conf": laya_conf,
            "threat_urgency": threat_urgency,
            "escalated_to_llm": False,
        }
        routing = {
            "intent": decision.intent,
            "recommended_tools": list(decision.recommended_mcp_tools),
            "actual_mcp_tools": list(tools_used),
            "escalation_action": "laya_fastpath",
        }
        safety = {
            "guardrail_blocked": False,
            "guardrail_label": decision.guardrail_label,
            "schema_valid": schema_valid,
            "repair_attempted": False,
            "validator_accepted": bool(cost_estimate.get("is_valid")) if isinstance(cost_estimate, dict) else None,
            "hitl_decision": None,
        }
        plan_id = proposed_plan.get("PlanId") if isinstance(proposed_plan, dict) else None

        self.telemetry.log_turn(
            turn_id=turn_id,
            prompt=prompt,
            llm_provider="laya_fastpath",
            laya_ms=latency_ms["laya_ms"],
            mcp_ms=latency_ms["mcp_ms"],
            llm_ms=0.0,
            total_ms=total_ms,
            intent=decision.intent,
            recommended_tools=decision.recommended_mcp_tools,
            actual_mcp_tools=tools_used,
            escalation_action="laya_fastpath",
            guardrail_conf=decision.guardrail_conf,
            intent_conf=decision.intent_conf,
            posture=posture,
            posture_conf=laya_conf,
            threat_urgency=threat_urgency,
            escalated_to_llm=False,
            guardrail_blocked=False,
            guardrail_label=decision.guardrail_label,
            schema_valid=schema_valid,
            repair_attempted=False,
            validator_accepted=safety["validator_accepted"],
            plan_id=plan_id,
            extra={"laya_phase": laya_meta.get("phase"), "laya_novelty": laya_meta.get("novelty")},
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
            laya=laya_meta,
        )

    @staticmethod
    def _build_initial_messages(
        prompt: str,
        decision: RouteDecision,
        *,
        laya_meta: Mapping[str, Any] | None = None,
    ) -> list[dict[str, Any]]:
        rubric = _select_domain_rubric(prompt, decision)
        hint = (
            f"Routing Hint: intent={decision.intent} "
            f"(confidence={decision.intent_conf:.2f}), action={decision.action}, "
            f"recommended_tools={list(decision.recommended_mcp_tools)}."
        )
        parts = [SYSTEM_PROMPT]
        if rubric:
            parts.append(rubric)
        parts.append(hint)
        if laya_meta:
            notes = "; ".join(str(n) for n in (laya_meta.get("retrievedNotes") or [])[:3])
            parts.append(
                f"LAYA RETRIEVED CONTEXT (escalated due to low confidence or novelty): "
                f"phase={laya_meta.get('phase')}, suggested_heads={laya_meta.get('actions')}, "
                f"confidence={laya_meta.get('confidence')}, novelty={laya_meta.get('novelty')}. "
                f"Similar taught situations: {notes}"
            )
        return [
            {"role": "system", "content": "\n".join(parts)},
            {"role": "user", "content": prompt},
        ]

    def _run_optional_triage(
        self,
        observations: Mapping[str, dict[str, Any]],
    ) -> tuple[TacticalTriageResult | None, float]:
        live_keys = {"get_player_resources", "get_army_status", "get_visible_enemies", "get_technology_status"}
        if not live_keys.intersection(observations.keys()):
            return None, 0.0
        triage = triage_tactical_observations(
            resources=observations.get("get_player_resources"),
            army=observations.get("get_army_status"),
            visible_enemies=observations.get("get_visible_enemies"),
            technology=observations.get("get_technology_status"),
        )
        return triage, triage.elapsed_ms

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
            assert plan is not None
            return _deduplicate_plan_unit_ids(plan), True, False, final_text, 0.0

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
            return _deduplicate_plan_unit_ids(repaired_plan), True, True, repaired_out.text, repair_ms

        # Fallback cleanly to advisory-only reply (never emit an invalid ActionPlan).
        advisory = strip_json_blocks_for_explanation(final_text)
        return (
            None,
            False,
            True,
            f"{advisory} (Advisory only: proposed ActionPlan omitted after schema validation failed.)",
            repair_ms,
        )

    def _build_live_feasibility_context(self) -> dict[str, Any]:
        """Build a compact, strictly Fog-of-War-safe live state digest from canonical MCP summaries."""
        try:
            snap = self.bridge_client.get_snapshot()
        except Exception:
            return {}

        _, srv_mod = _load_mcp_modules()
        res = srv_mod._summarize_resources(snap)
        ene = srv_mod._summarize_visible_enemies(snap)
        tech = srv_mod._summarize_technology(snap, self.bridge_client.technologies_knowledge)
        return {
            "resources": {
                "wood": res["wood"],
                "iron": res["iron"],
                "food": res["food"],
                "gold": res["gold"],
                "lowest_resource": res["lowest_resource"],
            },
            "population": res["population"],
            "needs_house": res["needs_house"],
            "can_afford_house": res["can_afford_house"],
            "needs_farm": res["needs_farm"],
            "can_afford_farm": res["can_afford_farm"],
            "max_workers_affordable_now": res["max_workers_affordable_now"],
            "idle_worker_ids": res["idle_worker_ids"],
            "worker_ids": res["worker_ids"],
            "friendly_military_ids": ene["friendly_military_ids"],
            "power_assessment": ene["power_assessment"],
            "enemy_units_by_type": ene["enemy_units_by_type"],
            "enemy_units": ene["enemy_units"][:5],
            "enemy_buildings": ene["enemy_buildings"][:5],
            "constructed_buildings": res["constructed_buildings"],
            "trainable_units_now": res["trainable_units_now"],
            "town_center_tier": tech["town_center_tier"],
            "needed_upgrade_gather_resources": tech["needed_upgrade_gather_resources"],
            "t2_next_structures": tech["t2_next_structures"],
            "discovered_resource_types": res["discovered_resource_types"],
            "available_farm_slots": res["available_farm_slots"],
            "suggested_build_position": res["suggested_build_position"],
            "suggested_scout_position": ene["suggested_scout_position"],
            "defensive_rally_position": ene["defensive_rally_position"],
        }

    def _build_feasibility_repair_messages(
        self,
        cost_estimate: Mapping[str, Any],
        messages: list[dict[str, Any]],
    ) -> list[dict[str, Any]]:
        reasons = list(cost_estimate.get("missing_prerequisites") or [])
        if not reasons and cost_estimate.get("failure_reason"):
            reasons = [str(cost_estimate["failure_reason"])]
        live_ctx = self._build_live_feasibility_context()
        prompt = (
            "Unity's live GameActionValidator rejected your ActionPlan:\n"
            + "\n".join(f"- {r}" for r in reasons)
            + "\n\nExact live Fog-of-War-safe state:\n"
            + json.dumps(live_ctx, ensure_ascii=False)
            + "\n\nRevise your ActionPlan so every action is 100% valid and affordable right now "
            "(copy exact integer IDs and positions above; each UnitInstanceId used at most once; "
            "only TrainUnit from trainable_units_now; never include PlayerId). "
            "If no executable action is possible right now, give concise advice with NO ```json block."
        )
        return list(messages) + [{"role": "user", "content": prompt}]

    def _repair_infeasible_plan_sync(
        self,
        *,
        proposed_plan: dict[str, Any],
        cost_estimate: dict[str, Any],
        final_text: str,
        messages: list[dict[str, Any]],
    ) -> tuple[dict[str, Any] | None, dict[str, Any] | None, bool | None, bool, str, float, float]:
        repair_messages = self._build_feasibility_repair_messages(cost_estimate, messages)
        t0 = time.perf_counter()
        repaired_out = self.llm_client.generate(repair_messages, [])
        repair_llm_ms = (time.perf_counter() - t0) * 1000.0

        repaired_plan, parse_err = extract_action_plan_json(repaired_out.text)
        if repaired_plan is None and parse_err is None:
            return None, None, None, True, repaired_out.text, repair_llm_ms, 0.0

        if parse_err is None and repaired_plan is not None and not self.validate_action_plan(repaired_plan):
            repaired_plan = _deduplicate_plan_unit_ids(repaired_plan)
            t_mcp = time.perf_counter()
            repaired_est = self.mcp_executor.call_tool_sync(
                "estimate_plan_cost", {"actions": repaired_plan["Actions"]}
            )
            repair_mcp_ms = (time.perf_counter() - t_mcp) * 1000.0
            if isinstance(repaired_est, dict) and repaired_est.get("is_valid") is True:
                return repaired_plan, repaired_est, True, True, repaired_out.text, repair_llm_ms, repair_mcp_ms
            # Still invalid under live validator: fall back to clean advisory-only guidance.
            reason = (
                repaired_est.get("failure_reason")
                if isinstance(repaired_est, dict)
                else cost_estimate.get("failure_reason")
            )
            advisory = strip_json_blocks_for_explanation(repaired_out.text)
            suffix = f" (Advisory only: plan omitted because {reason}.)" if reason else " (Advisory only: plan omitted after live validation failed.)"
            return None, None, True, True, f"{advisory}{suffix}", repair_llm_ms, repair_mcp_ms

        reason = cost_estimate.get("failure_reason")
        advisory = strip_json_blocks_for_explanation(final_text)
        suffix = f" (Advisory only: plan omitted because {reason}.)" if reason else " (Advisory only: plan omitted after live validation failed.)"
        return None, None, True, True, f"{advisory}{suffix}", repair_llm_ms, 0.0

    async def _repair_infeasible_plan_async(
        self,
        *,
        proposed_plan: dict[str, Any],
        cost_estimate: dict[str, Any],
        final_text: str,
        messages: list[dict[str, Any]],
    ) -> tuple[dict[str, Any] | None, dict[str, Any] | None, bool | None, bool, str, float, float]:
        repair_messages = self._build_feasibility_repair_messages(cost_estimate, messages)
        t0 = time.perf_counter()
        repaired_out = self.llm_client.generate(repair_messages, [])
        repair_llm_ms = (time.perf_counter() - t0) * 1000.0

        repaired_plan, parse_err = extract_action_plan_json(repaired_out.text)
        if repaired_plan is None and parse_err is None:
            return None, None, None, True, repaired_out.text, repair_llm_ms, 0.0

        if parse_err is None and repaired_plan is not None and not self.validate_action_plan(repaired_plan):
            repaired_plan = _deduplicate_plan_unit_ids(repaired_plan)
            t_mcp = time.perf_counter()
            repaired_est = await self.mcp_executor.call_tool_async(
                "estimate_plan_cost", {"actions": repaired_plan["Actions"]}
            )
            repair_mcp_ms = (time.perf_counter() - t_mcp) * 1000.0
            if isinstance(repaired_est, dict) and repaired_est.get("is_valid") is True:
                return repaired_plan, repaired_est, True, True, repaired_out.text, repair_llm_ms, repair_mcp_ms
            reason = (
                repaired_est.get("failure_reason")
                if isinstance(repaired_est, dict)
                else cost_estimate.get("failure_reason")
            )
            advisory = strip_json_blocks_for_explanation(repaired_out.text)
            suffix = f" (Advisory only: plan omitted because {reason}.)" if reason else " (Advisory only: plan omitted after live validation failed.)"
            return None, None, True, True, f"{advisory}{suffix}", repair_llm_ms, repair_mcp_ms

        reason = cost_estimate.get("failure_reason")
        advisory = strip_json_blocks_for_explanation(final_text)
        suffix = f" (Advisory only: plan omitted because {reason}.)" if reason else " (Advisory only: plan omitted after live validation failed.)"
        return None, None, True, True, f"{advisory}{suffix}", repair_llm_ms, 0.0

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
        decision: RouteDecision,
        turn_start: float,
    ) -> CommanderTurnResult:
        total_ms = round((time.perf_counter() - turn_start) * 1000.0, 3)
        latency_ms = {
            "laya_ms": round(decision.routing_ms, 3),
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
            "intent": decision.intent,
            "recommended_tools": [],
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
            laya_ms=latency_ms["laya_ms"],
            mcp_ms=0.0,
            llm_ms=0.0,
            total_ms=total_ms,
            intent=decision.intent,
            recommended_tools=[],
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
        decision: RouteDecision,
        triage: TacticalTriageResult | None,
        final_text: str,
        tools_used: list[str],
        cost_estimate: dict[str, Any] | None,
        proposed_plan: dict[str, Any] | None,
        schema_valid: bool | None,
        repair_attempted: bool,
        hitl_handoff: dict[str, Any] | None,
        laya_ms: float,
        mcp_ms: float,
        llm_ms: float,
        turn_start: float,
        laya_meta: dict[str, Any] | None = None,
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
            "laya_ms": round(laya_ms, 3),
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
        escalation_action = "laya_escalate_llm" if laya_meta is not None else decision.action
        routing = {
            "intent": decision.intent,
            "recommended_tools": list(decision.recommended_mcp_tools),
            "actual_mcp_tools": list(tools_used),
            "escalation_action": escalation_action,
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
            laya_ms=latency_ms["laya_ms"],
            mcp_ms=latency_ms["mcp_ms"],
            llm_ms=latency_ms["llm_ms"],
            total_ms=total_ms,
            intent=decision.intent,
            recommended_tools=decision.recommended_mcp_tools,
            actual_mcp_tools=tools_used,
            escalation_action=escalation_action,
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
            laya=laya_meta,
        )
