"""Custom CSE-377 Python MCP server exposing 6 discrete RTS live-state & RAG tools.

Security & Architecture invariants:
- Server-side session binding: ``player_id`` and ``match_id`` are injected from
  server config/environment; NONE of the MCP tool schemas accept ``player_id``
  or ``match_id`` parameters.
- Strictly read-only & dry-run: zero direct game-execution tools exist here.
- Fog-of-War strictness: ``get_visible_enemies()`` returns only Fog-of-War-visible
  entities and explicitly reports ``visible_enemy_count: 0`` when none are in sight.
- RAG integration: ``search_game_knowledge()`` queries Phase 1's offline RAG store
  with an optional server-injected ``rerank_callback`` slot for relevance reranking
  and indirect-injection screening.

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


_UNIT_POWER_WEIGHTS: dict[str, float] = {
    "Worker": 0.25,
    "Swordsman": 1.0,
    "Archer": 1.0,
    "Spearman": 1.2,
    "Cavalry": 2.0,
    "Catapult": 2.5,
    "Trebuchet": 3.0,
}


def _compute_trainable_units_now(snap: dict[str, Any]) -> list[str]:
    tech_tier = int(snap.get("TechTier", 1))
    trainable: set[str] = set()
    for b in snap.get("FriendlyBuildings", []):
        if not isinstance(b, dict) or not b.get("IsConstructed", False) or b.get("IsUpgrading", False):
            continue
        b_type = str(b.get("Type", ""))
        b_tier = int(b.get("Tier", 1))
        if b_type == "TownCenter":
            trainable.add("Worker")
        elif b_type == "Barracks":
            trainable.update(("Swordsman", "Archer"))
            if b_tier >= 2 and tech_tier >= 2:
                trainable.add("Spearman")
        elif b_type == "Stables" and tech_tier >= 2:
            trainable.add("Cavalry")
        elif b_type == "Engineer" and tech_tier >= 2:
            trainable.update(("Catapult", "Trebuchet"))
    return sorted(trainable)


def _find_suggested_build_position(snap: dict[str, Any]) -> dict[str, float] | None:
    """Pick a deterministic, explored-near-base, non-overlapping ground build spot (y=0)."""
    friendly_buildings = [
        b for b in snap.get("FriendlyBuildings", []) if isinstance(b, dict)
    ]
    tc = next(
        (b for b in friendly_buildings if b.get("Type") == "TownCenter" and isinstance(b.get("Position"), dict)),
        None,
    )
    if tc is None:
        return None
    tc_pos = tc["Position"]
    bx = float(tc_pos.get("x", 0.0))
    bz = float(tc_pos.get("z", 0.0))

    # Bias offsets toward map center so build spots stay inside bounds & explored territory.
    sx = 1.0 if bx <= 0.0 else -1.0
    sz = 1.0 if bz <= 0.0 else -1.0

    obstacles: list[tuple[float, float]] = []
    for b in friendly_buildings:
        pos = b.get("Position")
        if isinstance(pos, dict):
            obstacles.append((float(pos.get("x", 0.0)), float(pos.get("z", 0.0))))
    for r in snap.get("DiscoveredResources", []):
        if isinstance(r, dict) and isinstance(r.get("Position"), dict):
            pos = r["Position"]
            obstacles.append((float(pos.get("x", 0.0)), float(pos.get("z", 0.0))))

    offsets = (
        (10.0 * sx, 10.0 * sz),
        (13.0 * sx, 4.0 * sz),
        (4.0 * sx, 13.0 * sz),
        (15.0 * sx, 11.0 * sz),
        (11.0 * sx, 15.0 * sz),
        (16.0 * sx, 16.0 * sz),
        (18.0 * sx, 6.0 * sz),
        (6.0 * sx, 18.0 * sz),
        (13.0 * sx, -7.0 * sz),
        (-7.0 * sx, 13.0 * sz),
        (20.0 * sx, 13.0 * sz),
        (13.0 * sx, 20.0 * sz),
        (22.0 * sx, 2.0 * sz),
        (2.0 * sx, 22.0 * sz),
    )
    for clearance in (7.5, 6.0):
        for dx, dz in offsets:
            cx = round(max(-92.0, min(92.0, bx + dx)), 1)
            cz = round(max(-92.0, min(92.0, bz + dz)), 1)
            if all((cx - ox) ** 2 + (cz - oz) ** 2 >= clearance ** 2 for ox, oz in obstacles):
                return {"x": cx, "y": 0.0, "z": cz}

    return {"x": round(max(-92.0, min(92.0, bx + 12.0 * sx)), 1), "y": 0.0, "z": round(max(-92.0, min(92.0, bz + 12.0 * sz)), 1)}


def _summarize_resources(snap: dict[str, Any]) -> dict[str, Any]:
    friendly_units = snap.get("FriendlyUnits", [])
    living_workers_list = [
        u
        for u in friendly_units
        if u.get("Type") == "Worker" and int(u.get("Health", 1)) > 0
    ]
    living_workers = len(living_workers_list)
    idle_worker_ids = [
        int(u["InstanceId"])
        for u in living_workers_list
        if str(u.get("State", "Idle")) == "Idle" and "InstanceId" in u
    ][:MAX_SAMPLE_UNIT_IDS_PER_TYPE]

    idle_workers = int(snap.get("IdleWorkerCount", 0))
    busy_workers = int(snap.get("BusyWorkerCount", 0))
    total_workers = max(living_workers, idle_workers + busy_workers)

    cur_pop = int(snap.get("CurrentPopulation", 0))
    max_pop = int(snap.get("MaxPopulation", 5))
    pop_available = max(0, max_pop - cur_pop)
    wood = int(snap.get("Wood", 0))
    iron = int(snap.get("Iron", 0))
    food = int(snap.get("Food", 0))
    gold = int(snap.get("Gold", 0))
    houses_under_construction = sum(
        1
        for b in snap.get("FriendlyBuildings", [])
        if isinstance(b, dict) and b.get("Type") == "House" and not b.get("IsConstructed", False)
    )

    discovered_resource_types = sorted(
        {
            str(r.get("ResourceType"))
            for r in snap.get("DiscoveredResources", [])
            if isinstance(r, dict) and r.get("ResourceType") and int(r.get("Remaining", 0)) > 0
        }
    )
    available_farm_slots = sum(
        max(0, int(b.get("MaxWorkerSlots", 4)) - int(b.get("OccupiedWorkerSlots", 0)))
        for b in snap.get("FriendlyBuildings", [])
        if isinstance(b, dict) and b.get("Type") == "Farm" and b.get("IsConstructed", False)
    )
    constructed_buildings = dict(
        sorted(
            Counter(
                str(b.get("Type", "Unknown"))
                for b in snap.get("FriendlyBuildings", [])
                if isinstance(b, dict) and b.get("IsConstructed", False)
            ).items()
        )
    )
    trainable_units_now = _compute_trainable_units_now(snap)
    tc_pos = next(
        (
            b.get("Position")
            for b in snap.get("FriendlyBuildings", [])
            if isinstance(b, dict) and b.get("Type") == "TownCenter" and isinstance(b.get("Position"), dict)
        ),
        None,
    )

    farms_under_construction = sum(
        1
        for b in snap.get("FriendlyBuildings", [])
        if isinstance(b, dict) and b.get("Type") == "Farm" and not b.get("IsConstructed", False)
    )
    tracked_resources: dict[str, int] = {"Wood": wood, "Iron": iron, "Food": food}
    if "Gold" in discovered_resource_types:
        tracked_resources["Gold"] = gold
    lowest_resource = min(tracked_resources, key=lambda k: tracked_resources[k])

    needs_house = pop_available <= 2 and houses_under_construction == 0
    can_afford_house = wood >= 50 and iron >= 20
    needs_farm = (food < 150 or lowest_resource == "Food") and available_farm_slots == 0 and farms_under_construction == 0
    can_afford_farm = wood >= 100 and iron >= 50

    tc_free_queue = sum(
        max(0, 10 - int(b.get("ProductionQueueCount", 0)))
        for b in snap.get("FriendlyBuildings", [])
        if isinstance(b, dict)
        and b.get("Type") == "TownCenter"
        and b.get("IsConstructed", False)
        and not b.get("IsUpgrading", False)
    )
    max_workers_affordable_now = min(pop_available, food // 50, tc_free_queue)
    worker_ids = [
        int(u["InstanceId"])
        for u in living_workers_list
        if "InstanceId" in u
    ][:MAX_SAMPLE_UNIT_IDS_PER_TYPE]

    return {
        "wood": wood,
        "iron": iron,
        "food": food,
        "gold": gold,
        "lowest_resource": lowest_resource,
        "population": {
            "current": cur_pop,
            "max": max_pop,
            "available": pop_available,
        },
        "needs_house": needs_house,
        "can_afford_house": can_afford_house,
        "needs_farm": needs_farm,
        "can_afford_farm": can_afford_farm,
        "max_workers_affordable_now": max_workers_affordable_now,
        "idle_workers": idle_workers,
        "busy_workers": busy_workers,
        "total_workers": total_workers,
        "idle_worker_ids": idle_worker_ids,
        "worker_ids": worker_ids,
        "discovered_resource_types": discovered_resource_types,
        "available_farm_slots": available_farm_slots,
        "constructed_buildings": constructed_buildings,
        "trainable_units_now": trainable_units_now,
        "base_position": tc_pos,
        "suggested_build_position": _find_suggested_build_position(snap),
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
        "owner_scope": "YOUR_OWN_FRIENDLY_UNITS_ONLY (not enemy units; call get_visible_enemies for enemy army)",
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

    friendly_living = [
        u for u in snap.get("FriendlyUnits", []) if isinstance(u, dict) and int(u.get("Health", 1)) > 0
    ]
    friendly_military = [u for u in friendly_living if u.get("Type") != "Worker"]
    friendly_military_ids = [
        int(u["InstanceId"]) for u in friendly_military if "InstanceId" in u
    ][:MAX_SAMPLE_UNIT_IDS_PER_TYPE]
    friendly_military_power = round(
        sum(_UNIT_POWER_WEIGHTS.get(str(u.get("Type", "")), 1.0) for u in friendly_military), 2
    )
    visible_enemy_military_power = round(
        sum(_UNIT_POWER_WEIGHTS.get(str(u.get("type", "")), 1.0) for u in enemy_units), 2
    )

    if total_visible == 0:
        power_assessment = "no_enemy_intel_scout"
    elif len(friendly_military) >= 2 and friendly_military_power > max(1.0, visible_enemy_military_power * 1.4):
        power_assessment = "enemy_weaker_attack_window"
    else:
        power_assessment = "balanced_or_outnumbered_defend"

    idle_workers = [
        u for u in friendly_living
        if u.get("Type") == "Worker" and str(u.get("State", "Idle")) == "Idle" and "InstanceId" in u
    ]
    scout_candidate_unit_id = (
        friendly_military_ids[0]
        if friendly_military_ids
        else (int(idle_workers[0]["InstanceId"]) if idle_workers else None)
    )

    tc = next(
        (
            b for b in snap.get("FriendlyBuildings", [])
            if isinstance(b, dict) and b.get("Type") == "TownCenter" and isinstance(b.get("Position"), dict)
        ),
        None,
    )
    bx = float(tc["Position"].get("x", 0.0)) if tc else 0.0
    bz = float(tc["Position"].get("z", 0.0)) if tc else 0.0
    sx = 1.0 if bx <= 0.0 else -1.0
    sz = 1.0 if bz <= 0.0 else -1.0
    suggested_scout_position = {
        "x": round(max(-100.0, min(100.0, bx + 45.0 * sx)), 1),
        "y": 0.0,
        "z": round(max(-100.0, min(100.0, bz + 45.0 * sz)), 1),
    }
    defensive_rally_position = {
        "x": round(max(-105.0, min(105.0, bx + 16.0 * sx)), 1),
        "y": 0.0,
        "z": round(max(-105.0, min(105.0, bz + 16.0 * sz)), 1),
    }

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
        "enemy_units": enemy_units[:10],
        "enemy_buildings": enemy_buildings[:10],
        "friendly_military_count": len(friendly_military),
        "friendly_military_power": friendly_military_power,
        "visible_enemy_military_power": visible_enemy_military_power,
        "power_assessment": power_assessment,
        "friendly_military_ids": friendly_military_ids,
        "scout_candidate_unit_id": scout_candidate_unit_id,
        "suggested_scout_position": suggested_scout_position,
        "defensive_rally_position": defensive_rally_position,
        "trainable_units_now": _compute_trainable_units_now(snap),
        "suggested_build_position": _find_suggested_build_position(snap),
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

    discovered_resource_types = sorted(
        {
            str(r.get("ResourceType"))
            for r in snap.get("DiscoveredResources", [])
            if isinstance(r, dict) and r.get("ResourceType") and int(r.get("Remaining", 0)) > 0
        }
    )
    living_workers = [
        u
        for u in snap.get("FriendlyUnits", [])
        if isinstance(u, dict) and u.get("Type") == "Worker" and int(u.get("Health", 1)) > 0
    ]
    idle_worker_ids = [
        int(u["InstanceId"])
        for u in living_workers
        if str(u.get("State", "Idle")) == "Idle" and "InstanceId" in u
    ][:MAX_SAMPLE_UNIT_IDS_PER_TYPE]
    worker_ids = [
        int(u["InstanceId"])
        for u in living_workers
        if "InstanceId" in u
    ][:MAX_SAMPLE_UNIT_IDS_PER_TYPE]

    # When TC2 is already built, summarize next T2 military structures (Barracks_T2, Stables, Engineer).
    t2_next_structures: list[dict[str, Any]] = []
    if tech_tier >= 2:
        has_barracks_t2 = any(
            b.get("Type") == "Barracks" and int(b.get("Tier", 1)) >= 2 for b in friendly_buildings
        )
        has_barracks_t1 = any(
            b.get("Type") == "Barracks" and int(b.get("Tier", 1)) == 1 and b.get("IsConstructed", False) and not b.get("IsUpgrading", False)
            for b in friendly_buildings
        )
        if not has_barracks_t2 and has_barracks_t1:
            cost = {"wood": 100, "iron": 100, "food": 0, "gold": 50}
            miss = {k: cost[k] - res[k] for k in cost if cost[k] > res[k]}
            t2_next_structures.append({
                "action": "UpgradeBuilding",
                "building_type": "Barracks",
                "target": "Barracks_T2",
                "cost": cost,
                "can_start_now": len(miss) == 0,
                "missing_resources": miss,
            })
        for b_name, cost in (
            ("Stables", {"wood": 250, "iron": 150, "food": 0, "gold": 50}),
            ("Engineer", {"wood": 300, "iron": 200, "food": 0, "gold": 100}),
        ):
            already = any(b.get("Type") == b_name for b in friendly_buildings)
            if not already:
                miss = {k: cost[k] - res[k] for k in cost if cost[k] > res[k]}
                t2_next_structures.append({
                    "action": "PlaceBuilding",
                    "building_type": b_name,
                    "target": b_name,
                    "cost": cost,
                    "can_start_now": len(miss) == 0,
                    "missing_resources": miss,
                })

    # Highlight discovered resources specifically needed for the next tier-ready upgrade or T2 structure.
    discovered_set = set(discovered_resource_types)
    needed_gather_resources: list[str] = []
    upgrade_candidates = (
        [u for u in available_upgrades if u.get("tier_requirement_met", False) and not u.get("can_start_now", False)]
        if tech_tier < 2
        else [s for s in t2_next_structures if not s.get("can_start_now", False)]
    )
    for item in upgrade_candidates:
        for res_key in ("gold", "iron", "wood", "food"):
            if int(item.get("missing_resources", {}).get(res_key, 0)) > 0:
                title = res_key.capitalize()
                if title in discovered_set and title not in needed_gather_resources:
                    needed_gather_resources.append(title)

    return {
        "tech_tier": tech_tier,
        "town_center_tier": tc_tier or tech_tier,
        "current_resources": res,
        "discovered_resource_types": discovered_resource_types,
        "needed_upgrade_gather_resources": needed_gather_resources,
        "t2_next_structures": t2_next_structures,
        "suggested_build_position": _find_suggested_build_position(snap),
        "idle_worker_ids": idle_worker_ids,
        "worker_ids": worker_ids,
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
            "Return ONLY YOUR OWN FRIENDLY (allied) unit counts by type, average HP, "
            "state breakdown, active production queues, and sample friendly unit IDs. "
            "Never returns enemy units—call get_visible_enemies to inspect the enemy army."
        ),
    )
    def get_army_status() -> dict[str, Any]:
        snap = bridge_client.get_snapshot()
        return _summarize_army(snap)

    @server.tool(
        name="get_visible_enemies",
        description=(
            "Return strictly Fog-of-War-filtered ENEMY army composition (enemy_units_by_type, "
            "enemy_units) and ENEMY buildings currently inside friendly vision. ALWAYS call this "
            "tool first to scout, assess, or counter the visible enemy army."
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
