"""Custom CSE-377 Python MCP server exposing 6 discrete RTS live-state & RAG tools.

Security & Architecture invariants:
- Server-side session binding: ``player_id`` and ``match_id`` are injected from
  server config/environment; NONE of the MCP tool schemas accept ``player_id``
  or ``match_id`` parameters.
- Strictly read-only & dry-run: zero direct game-execution tools exist here.
- Fog-of-War strictness: ``get_visible_enemies()`` returns only Fog-of-War-visible
  entities and explicitly reports ``visible_enemy_count: 0`` when none are in sight.
- RAG integration: ``search_game_knowledge()`` queries Phase 1's offline RAG store
  with an optional server-injected ``rerank_callback`` slot for Phase 4 TypeSafe Jev.

Usage:
    # Stdio transport against live UnityAiBridgeServer
    python ai/mcp-server/server.py

    # Stdio transport against a deterministic mock snapshot fixture
    python ai/mcp-server/server.py --mock-snapshot ai/mcp-server/fixtures/early_game_fog.json

    # Optional Streamable HTTP transport (loopback only)
    python ai/mcp-server/server.py --transport streamable-http --port 8770
"""

from __future__ import annotations

import argparse
import sys
from collections import Counter, defaultdict
from pathlib import Path
from typing import Any, Callable

# Allow direct execution via `python ai/mcp-server/server.py` as well as module imports.
_THIS_DIR = Path(__file__).resolve().parent
_REPO_ROOT = _THIS_DIR.parents[1]
for _p in (str(_REPO_ROOT), str(_THIS_DIR)):
    if _p not in sys.path:
        sys.path.insert(0, _p)

from mcp.server.mcpserver import MCPServer  # noqa: E402

from ai.rag.build_index import DEFAULT_INDEX_DIR, DEFAULT_KNOWLEDGE_DIR, build_index  # noqa: E402
from ai.rag.retriever import search_knowledge  # noqa: E402
from unity_client import UnityBridgeClient  # noqa: E402

RerankCallback = Callable[[str, list[dict[str, Any]], int], list[dict[str, Any]]]

MAX_SAMPLE_UNIT_IDS_PER_TYPE = 10
MAX_RAG_TOP_K = 20

_CATEGORY_ALIASES: dict[str, str | None] = {
    "": None,
    "all": None,
    "any": None,
    "none": None,
    "null": None,
    "unit": "units",
    "units": "units",
    "building": "buildings",
    "buildings": "buildings",
    "tech": "technologies",
    "technology": "technologies",
    "technologies": "technologies",
    "upgrade": "technologies",
    "upgrades": "technologies",
    "eco": "economy",
    "economy": "economy",
    "rule": "rules",
    "rules": "rules",
    "mechanic": "rules",
    "mechanics": "rules",
}


def _normalize_rag_category(category: str | None) -> str | None:
    if category is None:
        return None
    key = str(category).strip().lower()
    if key in _CATEGORY_ALIASES:
        return _CATEGORY_ALIASES[key]
    return key


def _ensure_rag_index(index_dir: Path) -> None:
    if not (index_dir / "knowledge.db").is_file():
        build_index(knowledge_dir=DEFAULT_KNOWLEDGE_DIR, index_dir=index_dir)


def _summarize_resources(snap: dict[str, Any]) -> dict[str, Any]:
    friendly_units = snap.get("FriendlyUnits", [])
    living_workers = sum(
        1
        for u in friendly_units
        if u.get("Type") == "Worker" and int(u.get("Health", 1)) > 0
    )
    idle_workers = int(snap.get("IdleWorkerCount", 0))
    busy_workers = int(snap.get("BusyWorkerCount", 0))
    total_workers = max(living_workers, idle_workers + busy_workers)

    cur_pop = int(snap.get("CurrentPopulation", 0))
    max_pop = int(snap.get("MaxPopulation", 5))

    return {
        "wood": int(snap.get("Wood", 0)),
        "iron": int(snap.get("Iron", 0)),
        "food": int(snap.get("Food", 0)),
        "gold": int(snap.get("Gold", 0)),
        "population": {
            "current": cur_pop,
            "max": max_pop,
            "available": max(0, max_pop - cur_pop),
        },
        "idle_workers": idle_workers,
        "busy_workers": busy_workers,
        "total_workers": total_workers,
        "match_time": round(float(snap.get("MatchTime", 0.0)), 2),
        "snapshot_sequence": int(snap.get("SnapshotSequence", 0)),
    }


def _summarize_army(snap: dict[str, Any]) -> dict[str, Any]:
    friendly_units = [
        u for u in snap.get("FriendlyUnits", []) if int(u.get("Health", 1)) > 0
    ]
    grouped: dict[str, list[dict[str, Any]]] = defaultdict(list)
    state_breakdown: Counter[str] = Counter()

    for unit in friendly_units:
        u_type = str(unit.get("Type", "Unknown"))
        u_state = str(unit.get("State", "Idle"))
        grouped[u_type].append(unit)
        state_breakdown[u_state] += 1

    by_type: dict[str, dict[str, Any]] = {}
    for u_type in sorted(grouped):
        entries = grouped[u_type]
        count = len(entries)
        avg_hp = round(sum(int(u.get("Health", 0)) for u in entries) / count, 1)
        hp_ratios = [
            (int(u.get("Health", 0)) / max(1, int(u.get("MaxHealth", 1)))) * 100.0
            for u in entries
        ]
        avg_hp_pct = round(sum(hp_ratios) / count, 1)
        type_states = dict(sorted(Counter(str(u.get("State", "Idle")) for u in entries).items()))
        sample_ids = [
            int(u["InstanceId"])
            for u in entries[:MAX_SAMPLE_UNIT_IDS_PER_TYPE]
            if "InstanceId" in u
        ]
        by_type[u_type] = {
            "count": count,
            "avg_hp": avg_hp,
            "avg_hp_pct": avg_hp_pct,
            "states": type_states,
            "sample_unit_ids": sample_ids,
        }

    active_queues: list[dict[str, Any]] = []
    for bldg in snap.get("FriendlyBuildings", []):
        q_count = int(bldg.get("ProductionQueueCount", 0))
        if q_count > 0 or bldg.get("CurrentlyTrainingUnit"):
            active_queues.append(
                {
                    "building_id": int(bldg.get("InstanceId", 0)),
                    "building_type": str(bldg.get("Type", "Unknown")),
                    "tier": int(bldg.get("Tier", 1)),
                    "queue_count": q_count,
                    "currently_training": bldg.get("CurrentlyTrainingUnit"),
                }
            )

    worker_count = len(grouped.get("Worker", []))
    total_units = len(friendly_units)

    return {
        "total_friendly_units": total_units,
        "military_unit_count": total_units - worker_count,
        "worker_count": worker_count,
        "by_type": by_type,
        "state_breakdown": dict(sorted(state_breakdown.items())),
        "active_production_queues": active_queues,
    }


def _summarize_visible_enemies(snap: dict[str, Any]) -> dict[str, Any]:
    enemy_units_raw = snap.get("VisibleEnemyUnits", [])
    enemy_buildings_raw = snap.get("VisibleEnemyBuildings", [])

    enemy_units = [
        {
            "instance_id": int(u.get("InstanceId", 0)),
            "type": str(u.get("Type", "Unknown")),
            "health": int(u.get("Health", 0)),
            "max_health": int(u.get("MaxHealth", 0)),
            "state": str(u.get("State", "Idle")),
            "position": u.get("Position"),
        }
        for u in enemy_units_raw
    ]
    enemy_buildings = [
        {
            "instance_id": int(b.get("InstanceId", 0)),
            "type": str(b.get("Type", "Unknown")),
            "tier": int(b.get("Tier", 1)),
            "is_constructed": bool(b.get("IsConstructed", True)),
            "health": int(b.get("Health", 0)),
            "max_health": int(b.get("MaxHealth", 0)),
            "position": b.get("Position"),
        }
        for b in enemy_buildings_raw
    ]

    unit_counts = dict(sorted(Counter(u["type"] for u in enemy_units).items()))
    total_visible = len(enemy_units) + len(enemy_buildings)

    note = (
        "No enemy units or buildings are currently within your Fog-of-War vision. "
        "Unseen enemy forces may still exist outside vision."
        if total_visible == 0
        else "Strictly Fog-of-War filtered; only currently visible enemy entities are listed."
    )

    return {
        "visible_enemy_count": total_visible,
        "visible_enemy_unit_count": len(enemy_units),
        "visible_enemy_building_count": len(enemy_buildings),
        "enemy_units_by_type": unit_counts,
        "enemy_units": enemy_units,
        "enemy_buildings": enemy_buildings,
        "fog_of_war_note": note,
    }


def _summarize_technology(
    snap: dict[str, Any],
    tech_kb: dict[str, Any],
) -> dict[str, Any]:
    tech_tier = int(snap.get("TechTier", 1))
    friendly_buildings = snap.get("FriendlyBuildings", [])

    constructed: list[dict[str, Any]] = []
    under_construction: list[dict[str, Any]] = []
    upgrading: list[dict[str, Any]] = []
    building_counts: Counter[str] = Counter()
    tc_tier = 0

    for b in friendly_buildings:
        b_type = str(b.get("Type", "Unknown"))
        b_tier = int(b.get("Tier", 1))
        is_constructed = bool(b.get("IsConstructed", False))
        is_upgrading = bool(b.get("IsUpgrading", False))

        if b_type == "TownCenter":
            tc_tier = max(tc_tier, b_tier)

        if is_constructed:
            building_counts[b_type] += 1
            entry = {
                "instance_id": int(b.get("InstanceId", 0)),
                "type": b_type,
                "tier": b_tier,
                "is_upgrading": is_upgrading,
                "health": int(b.get("Health", 0)),
                "max_health": int(b.get("MaxHealth", 0)),
            }
            if b_type == "Farm":
                entry["occupied_worker_slots"] = int(b.get("OccupiedWorkerSlots", 0))
                entry["max_worker_slots"] = int(b.get("MaxWorkerSlots", 4))
            constructed.append(entry)
        else:
            under_construction.append(
                {
                    "instance_id": int(b.get("InstanceId", 0)),
                    "type": b_type,
                    "tier": b_tier,
                    "construction_progress": round(float(b.get("ConstructionProgress", 0.0)), 3),
                }
            )

        if is_upgrading:
            upgrading.append(
                {
                    "instance_id": int(b.get("InstanceId", 0)),
                    "type": b_type,
                    "tier": b_tier,
                    "upgrade_progress": round(float(b.get("UpgradeProgress", 0.0)), 3),
                }
            )

    tier_unlocks = tech_kb.get("tier_unlocks", {})
    t1 = tier_unlocks.get("tier_1", {})
    t2 = tier_unlocks.get("tier_2", {})
    unlocked_buildings = list(t1.get("buildings", []))
    unlocked_units = list(t1.get("units", []))
    if tech_tier >= 2:
        unlocked_buildings.extend(t2.get("buildings", []))
        unlocked_units.extend(t2.get("units", []))

    upgrade_paths = tech_kb.get("upgrade_paths", [])
    available_upgrades: list[dict[str, Any]] = []
    res = {
        "wood": int(snap.get("Wood", 0)),
        "iron": int(snap.get("Iron", 0)),
        "food": int(snap.get("Food", 0)),
        "gold": int(snap.get("Gold", 0)),
    }

    for up in upgrade_paths:
        from_name = str(up["from_building"])
        from_base = from_name.split("_", 1)[0]
        from_tier = 2 if "_T2" in from_name else 1
        req_tier = int(up.get("required_tier", 1))
        cost = up.get("cost", {})

        matching_bldg = next(
            (
                b
                for b in friendly_buildings
                if b.get("IsConstructed", False)
                and not b.get("IsUpgrading", False)
                and str(b.get("Type", "")) == from_base
                and int(b.get("Tier", 1)) == from_tier
            ),
            None,
        )
        if matching_bldg is None:
            continue

        missing_res = {
            k: max(0, int(cost.get(k, 0)) - res[k])
            for k in ("wood", "iron", "food", "gold")
            if int(cost.get(k, 0)) > res[k]
        }
        tier_ok = tech_tier >= req_tier
        available_upgrades.append(
            {
                "from_building": from_name,
                "to_building": str(up["to_building"]),
                "building_instance_id": int(matching_bldg.get("InstanceId", 0)),
                "required_tier": req_tier,
                "tier_requirement_met": tier_ok,
                "cost": {
                    "wood": int(cost.get("wood", 0)),
                    "iron": int(cost.get("iron", 0)),
                    "food": int(cost.get("food", 0)),
                    "gold": int(cost.get("gold", 0)),
                },
                "can_start_now": tier_ok and len(missing_res) == 0,
                "missing_resources": missing_res,
            }
        )

    return {
        "tech_tier": tech_tier,
        "town_center_tier": tc_tier or tech_tier,
        "constructed_buildings": constructed,
        "under_construction_buildings": under_construction,
        "upgrading_buildings": upgrading,
        "building_counts": dict(sorted(building_counts.items())),
        "unlocked_buildings": unlocked_buildings,
        "unlocked_units": unlocked_units,
        "available_upgrades": available_upgrades,
    }


def create_mcp_server(
    bridge_client: UnityBridgeClient,
    *,
    index_dir: Path | str | None = None,
    rerank_callback: RerankCallback | None = None,
) -> MCPServer:
    """Create the CSE-377 RTS MCPServer with all 6 discrete session-bound tools."""
    resolved_index_dir = Path(index_dir) if index_dir is not None else DEFAULT_INDEX_DIR
    _ensure_rag_index(resolved_index_dir)

    server = MCPServer(
        name="cse377-rts-commander",
        title="CSE-377 RTS Strategic Commander MCP Server",
        description=(
            "Read-only, Fog-of-War-strict live game state and static knowledge "
            "MCP server for the Unity 6 Multiplayer RTS AI Commander."
        ),
        instructions=(
            "Use these 6 discrete tools to inspect the local player's visible RTS state, "
            "query static unit/building/rule knowledge, and dry-run plan costs before "
            "proposing a schema-valid ActionPlan for Human-in-the-Loop approval. "
            "Player identity and match scope are bound server-side. Never claim knowledge "
            "of unseen enemy forces outside Fog of War."
        ),
    )

    @server.tool(
        name="get_player_resources",
        description=(
            "Return the local player's current Wood, Iron, Food, Gold, population "
            "(current/max/available), and idle/busy/total worker counts."
        ),
    )
    def get_player_resources() -> dict[str, Any]:
        snap = bridge_client.get_snapshot()
        return _summarize_resources(snap)

    @server.tool(
        name="get_army_status",
        description=(
            "Return the local player's friendly unit counts by type, average HP, "
            "idle/combat/gathering state breakdown, active production queues, and sample unit IDs."
        ),
    )
    def get_army_status() -> dict[str, Any]:
        snap = bridge_client.get_snapshot()
        return _summarize_army(snap)

    @server.tool(
        name="get_visible_enemies",
        description=(
            "Return strictly Fog-of-War-filtered enemy units and buildings currently inside "
            "friendly vision, including positions, types, and HP. Explicitly returns "
            "visible_enemy_count=0 when no enemies are visible."
        ),
    )
    def get_visible_enemies() -> dict[str, Any]:
        snap = bridge_client.get_snapshot()
        return _summarize_visible_enemies(snap)

    @server.tool(
        name="get_technology_status",
        description=(
            "Return the local player's Town Center tech tier, constructed and under-construction "
            "buildings, active upgrades, unlocked buildings/units, and available next upgrades."
        ),
    )
    def get_technology_status() -> dict[str, Any]:
        snap = bridge_client.get_snapshot()
        return _summarize_technology(snap, bridge_client.technologies_knowledge)

    @server.tool(
        name="estimate_plan_cost",
        description=(
            "Dry-run cost and prerequisite estimator for a proposed list of AiAction objects. "
            "Returns total Wood/Iron/Food/Gold cost, resource affordability, population delta, "
            "worker conscription count, and validation warnings without mutating game state."
        ),
    )
    def estimate_plan_cost(actions: list[dict[str, Any]]) -> dict[str, Any]:
        return bridge_client.estimate_plan_cost(actions)

    @server.tool(
        name="search_game_knowledge",
        description=(
            "Search the static RTS knowledge base (units, buildings, technologies, economy, rules) "
            "for authoritative unit stats, counters, upgrade costs, worker conscription, and mechanics."
        ),
    )
    def search_game_knowledge(
        query: str,
        category: str | None = None,
        top_k: int = 5,
    ) -> dict[str, Any]:
        try:
            parsed_top_k = int(top_k)
        except (TypeError, ValueError):
            parsed_top_k = 5
        norm_category = _normalize_rag_category(category)

        if parsed_top_k <= 0:
            return {
                "query": query,
                "category": norm_category,
                "result_count": 0,
                "reranked": False,
                "results": [],
            }

        clamped_k = min(parsed_top_k, MAX_RAG_TOP_K)
        fetch_k = min(MAX_RAG_TOP_K, clamped_k * 2) if rerank_callback is not None else clamped_k
        chunks = search_knowledge(
            query=query,
            category=norm_category,
            top_k=fetch_k,
            index_dir=resolved_index_dir,
        )

        reranked = False
        if rerank_callback is not None and chunks:
            chunks = rerank_callback(query, chunks, clamped_k)[:clamped_k]
            reranked = True
        else:
            chunks = chunks[:clamped_k]

        return {
            "query": query,
            "category": norm_category,
            "result_count": len(chunks),
            "reranked": reranked,
            "results": chunks,
        }

    return server


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Run the CSE-377 RTS Strategic Commander MCP server."
    )
    parser.add_argument(
        "--mock-snapshot",
        type=str,
        default=None,
        help="Path to a mock AiSafeSnapshot JSON fixture (runs offline without Unity).",
    )
    parser.add_argument(
        "--transport",
        choices=("stdio", "streamable-http"),
        default="stdio",
        help="MCP transport protocol (default: stdio).",
    )
    parser.add_argument(
        "--host",
        type=str,
        default="127.0.0.1",
        help="Bind host for streamable-http transport (loopback only, default: 127.0.0.1).",
    )
    parser.add_argument(
        "--port",
        type=int,
        default=8770,
        help="Bind port for streamable-http transport (default: 8770).",
    )
    parser.add_argument(
        "--index-dir",
        type=str,
        default=None,
        help="Optional override path for the Phase 1 RAG index directory.",
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> None:
    args = parse_args(argv)
    client = UnityBridgeClient.from_env(mock_snapshot=args.mock_snapshot)
    server = create_mcp_server(client, index_dir=args.index_dir)

    if args.transport == "streamable-http":
        if args.host not in ("127.0.0.1", "localhost", "::1"):
            raise SystemExit("Refusing to bind MCP HTTP transport to a non-loopback host.")
        server.run(transport="streamable-http", host=args.host, port=args.port)
    else:
        server.run(transport="stdio")


if __name__ == "__main__":
    main()
