"""Deterministic 3-head ActionPlan resolver for CSE377-RTS Laya.

Translates Laya's high-level discrete choices `(production, workers, army)` +
live Fog-of-War-safe `AiSafeSnapshot` into a concrete, schema-valid,
`GameActionValidator`-valid `ActionPlan` JSON object:
- Respects exact resource, population, and worker-conscription budgets
- Ensures disjoint `UnitInstanceIds` across all actions
- Queues efficient 2-4 unit training batches when affordable
- Never proposes House when free population > 2
- Uses Food strictly via `AssignWorkersToFarm` (never `AssignWorkersToResource`)
- Includes Gold whenever discovered; targets only Fog-of-War-visible enemies
"""

from __future__ import annotations

import math
import uuid
from typing import Any, Mapping

from ai.laya.rts_state import BUILDING_COSTS, UNIT_SPECS


def _dist2d(a: Mapping[str, Any] | None, b: Mapping[str, Any] | None) -> float:
    if not isinstance(a, Mapping) or not isinstance(b, Mapping):
        return 999.0
    dx = float(a.get("x", 0.0)) - float(b.get("x", 0.0))
    dz = float(a.get("z", 0.0)) - float(b.get("z", 0.0))
    return math.hypot(dx, dz)


def detect_prompt_focus(prompt: str, intent: str) -> str:
    """Map player prompt / HUD preset chip to a tactical resolution focus."""
    lower = (prompt or "").lower()
    if "t2" in lower or "tier 2" in lower or "tech status" in lower or intent == "technology":
        return "plan_t2"
    if "counter" in lower and ("enemy" in lower or "army" in lower or "cavalry" in lower):
        return "counter_army"
    if "assess" in lower or "threat" in lower or "scout" in lower:
        return "assess_threat"
    if "econom" in lower or "worker" in lower or "resource" in lower or intent == "economy":
        return "optimize_economy"
    return "full"


def find_candidate_build_positions(
    snapshot: Mapping[str, Any],
    *,
    max_candidates: int = 16,
    min_clearance: float = 7.5,
) -> list[dict[str, float]]:
    """Return an expanding ring of non-overlapping candidate ground spots (y=0) near Town Center."""
    friendly_bldgs = [b for b in (snapshot.get("FriendlyBuildings") or []) if isinstance(b, Mapping)]
    tc = next(
        (b for b in friendly_bldgs if b.get("Type") == "TownCenter" and isinstance(b.get("Position"), Mapping)),
        None,
    )
    if tc is None:
        return [{"x": 0.0, "y": 0.0, "z": 0.0}]

    bx = float(tc["Position"].get("x", 0.0))
    bz = float(tc["Position"].get("z", 0.0))
    sx = 1.0 if bx <= 0.0 else -1.0
    sz = 1.0 if bz <= 0.0 else -1.0

    obstacles: list[tuple[float, float]] = []
    for b in friendly_bldgs:
        pos = b.get("Position")
        if isinstance(pos, Mapping):
            obstacles.append((float(pos.get("x", 0.0)), float(pos.get("z", 0.0))))
    for r in (snapshot.get("DiscoveredResources") or []):
        if isinstance(r, Mapping) and isinstance(r.get("Position"), Mapping):
            obstacles.append((float(r["Position"].get("x", 0.0)), float(r["Position"].get("z", 0.0))))

    # Expanding rings biased toward map center first, then all directions so explored ground is covered.
    ring_offsets: list[tuple[float, float]] = [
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
        (22.0 * sx, 20.0 * sz),
        (-10.0 * sx, 8.0 * sz),
        (8.0 * sx, -10.0 * sz),
        (24.0 * sx, 10.0 * sz),
        (10.0 * sx, 24.0 * sz),
        (26.0 * sx, 18.0 * sz),
    ]

    candidates: list[dict[str, float]] = []
    seen: set[tuple[float, float]] = set()
    for clearance in (min_clearance, 5.5, 4.0):
        for ox, oz in ring_offsets:
            cx = round(max(-92.0, min(92.0, bx + ox)), 1)
            cz = round(max(-92.0, min(92.0, bz + oz)), 1)
            key = (cx, cz)
            if key in seen:
                continue
            if all(math.hypot(cx - ox2, cz - oz2) >= clearance for ox2, oz2 in obstacles):
                seen.add(key)
                candidates.append({"x": cx, "y": 0.0, "z": cz})
                if len(candidates) >= max_candidates:
                    return candidates
    if not candidates:
        candidates.append(
            {
                "x": round(max(-92.0, min(92.0, bx + 12.0 * sx)), 1),
                "y": 0.0,
                "z": round(max(-92.0, min(92.0, bz + 12.0 * sz)), 1),
            }
        )
    return candidates


def _find_build_position(snapshot: Mapping[str, Any]) -> dict[str, float]:
    return find_candidate_build_positions(snapshot, max_candidates=1)[0]


def _find_tc_pos(snapshot: Mapping[str, Any]) -> dict[str, float]:
    for b in (snapshot.get("FriendlyBuildings") or []):
        if isinstance(b, Mapping) and b.get("Type") == "TownCenter" and isinstance(b.get("Position"), Mapping):
            p = b["Position"]
            return {"x": float(p.get("x", 0.0)), "y": 0.0, "z": float(p.get("z", 0.0))}
    return {"x": 0.0, "y": 0.0, "z": 0.0}


def _compute_scout_and_rally_positions(snapshot: Mapping[str, Any]) -> tuple[dict[str, float], dict[str, float]]:
    tc = _find_tc_pos(snapshot)
    bx, bz = tc["x"], tc["z"]
    sx = 1.0 if bx <= 0.0 else -1.0
    sz = 1.0 if bz <= 0.0 else -1.0
    scout_pos = {
        "x": round(max(-88.0, min(88.0, bx + 35.0 * sx)), 1),
        "y": 0.0,
        "z": round(max(-88.0, min(88.0, bz + 35.0 * sz)), 1),
    }
    rally_pos = {
        "x": round(max(-88.0, min(88.0, bx + 14.0 * sx)), 1),
        "y": 0.0,
        "z": round(max(-88.0, min(88.0, bz + 14.0 * sz)), 1),
    }
    return scout_pos, rally_pos


def _map_phase_to_posture(phase: str, army_action: str, prod_action: str, focus: str) -> str:
    if focus == "plan_t2" or prod_action in ("UPGRADE_TC_T2", "UPGRADE_BARRACKS_T2", "BUILD_STABLES", "BUILD_ENGINEER"):
        return "tech_up"
    if focus == "optimize_economy":
        return "economy"
    if army_action in ("ATTACK_BUILDINGS",) or prod_action in ("TRAIN_TREBUCHET", "TRAIN_CATAPULT"):
        return "siege"
    if army_action in ("DEFEND_BASE", "RETREAT") or phase == "UNDER_ATTACK":
        return "defend"
    if army_action in ("ATTACK_ARMY", "RAID_ECONOMY") or focus == "counter_army":
        return "counter"
    return "expand"


def resolve_laya_decision_to_action_plan(
    *,
    snapshot: Mapping[str, Any],
    laya_state: Mapping[str, Any],
    laya_decision: Mapping[str, Any],
    focus: str = "full",
    build_pos_override: Mapping[str, float] | None = None,
) -> tuple[dict[str, Any] | None, str]:
    """Deterministically bind Laya's 3-head choices into an executable, schema-valid ActionPlan.

    Returns `(action_plan_or_none, human_readable_explanation)`.
    """
    actions_map = laya_decision.get("actions") or {}
    prod_move = str(actions_map.get("production", "NONE"))
    worker_move = str(actions_map.get("workers", "GATHER_WOOD"))
    army_move = str(actions_map.get("army", "HOLD"))
    phase = str(laya_decision.get("phase", laya_state.get("phase", "EXPAND")))
    conf = float(laya_decision.get("confidence", 0.75))

    # Mutable live resource/pop/worker budget for strict multi-head validity
    wood = int(snapshot.get("Wood", 0))
    iron = int(snapshot.get("Iron", 0))
    food = int(snapshot.get("Food", 0))
    gold = int(snapshot.get("Gold", 0))
    cur_pop = int(snapshot.get("CurrentPopulation", 0))
    max_pop = max(1, int(snapshot.get("MaxPopulation", 5)))
    free_pop = max(0, max_pop - cur_pop)

    friendly_units = [u for u in (snapshot.get("FriendlyUnits") or []) if isinstance(u, Mapping)]
    friendly_bldgs = [b for b in (snapshot.get("FriendlyBuildings") or []) if isinstance(b, Mapping)]
    enemy_units = [u for u in (snapshot.get("VisibleEnemyUnits") or []) if isinstance(u, Mapping)]
    enemy_bldgs = [b for b in (snapshot.get("VisibleEnemyBuildings") or []) if isinstance(b, Mapping)]

    idle_worker_ids = [
        int(u["InstanceId"])
        for u in friendly_units
        if u.get("Type") == "Worker" and str(u.get("State", "")).lower() == "idle"
    ]
    all_worker_ids = [int(u["InstanceId"]) for u in friendly_units if u.get("Type") == "Worker"]
    military_ids = [
        int(u["InstanceId"])
        for u in friendly_units
        if u.get("Type") != "Worker" and str(u.get("Type", "")) in UNIT_SPECS
    ]

    available_workers = len(all_worker_ids)
    used_unit_ids: set[int] = set()
    planned_actions: list[dict[str, Any]] = []
    step_notes: list[str] = []

    tc_pos = _find_tc_pos(snapshot)
    scout_pos, rally_pos = _compute_scout_and_rally_positions(snapshot)
    build_pos = dict(build_pos_override) if build_pos_override is not None else _find_build_position(snapshot)

    include_prod = focus in ("full", "optimize_economy", "counter_army", "plan_t2", "assess_threat")
    include_workers = focus in ("full", "optimize_economy", "plan_t2") or (
        focus == "assess_threat" and worker_move == "FLEE_TO_BASE"
    )
    include_army = focus in ("full", "assess_threat", "counter_army") or (
        phase == "UNDER_ATTACK" and army_move in ("DEFEND_BASE", "ATTACK_ARMY", "RETREAT")
    )

    # Queue space check per building type
    def _queue_capacity(btype: str, min_tier: int = 1) -> int:
        cap = 0
        for b in friendly_bldgs:
            if (
                b.get("Type") == btype
                and bool(b.get("IsConstructed", False))
                and not bool(b.get("IsUpgrading", False))
                and int(b.get("Tier", 1)) >= min_tier
            ):
                cap += max(0, 10 - int(b.get("ProductionQueueCount", 0)))
        return cap

    # 1. Production Head -> TrainUnit batch / PlaceBuilding / UpgradeBuilding
    train_actions: list[dict[str, Any]] = []
    if include_prod and prod_move != "NONE":
        if prod_move.startswith("TRAIN_"):
            unit_name = prod_move.replace("TRAIN_", "").capitalize()
            spec = UNIT_SPECS.get(unit_name)
            if spec is not None:
                btype_map = {
                    "Worker": ("TownCenter", 1),
                    "Swordsman": ("Barracks", 1),
                    "Archer": ("Barracks", 1),
                    "Spearman": ("Barracks", 2),
                    "Cavalry": ("Stables", 1),
                    "Catapult": ("Engineer", 1),
                    "Trebuchet": ("Engineer", 1),
                }
                req_bldg, req_tier = btype_map[unit_name]
                q_cap = _queue_capacity(req_bldg, req_tier)
                max_batch = 3 if unit_name == "Worker" else (2 if unit_name in ("Catapult", "Trebuchet") else 3)
                # Keep at least 2 workers alive if conscripting military
                min_reserve_workers = 0 if unit_name == "Worker" else 2
                queued = 0
                while queued < min(max_batch, q_cap):
                    w_cost = int(spec["workers"])
                    net_pop = int(spec["pop"]) - w_cost
                    if (
                        wood >= spec["wood"]
                        and iron >= spec["iron"]
                        and food >= spec["food"]
                        and gold >= spec["gold"]
                        and free_pop >= net_pop
                        and (available_workers - w_cost) >= min_reserve_workers
                    ):
                        wood -= spec["wood"]
                        iron -= spec["iron"]
                        food -= spec["food"]
                        gold -= spec["gold"]
                        free_pop -= net_pop
                        available_workers -= w_cost
                        train_actions.append({"Type": "TrainUnit", "UnitType": unit_name})
                        queued += 1
                    else:
                        break
                if queued > 0:
                    step_notes.append(f"Queue {queued}x {unit_name}")

        elif prod_move.startswith("BUILD_"):
            btype_map = {
                "BUILD_HOUSE": "House",
                "BUILD_FARM": "Farm",
                "BUILD_BARRACKS": "Barracks",
                "BUILD_STABLES": "Stables",
                "BUILD_ENGINEER": "Engineer",
            }
            btype = btype_map.get(prod_move)
            cost = BUILDING_COSTS.get(btype or "")
            # Enforce user rule: House only when freePop <= 2
            house_ok = (btype != "House") or (int(laya_state.get("freePop", free_pop)) <= 2)
            if (
                btype
                and cost
                and house_ok
                and wood >= cost["wood"]
                and iron >= cost["iron"]
                and food >= cost["food"]
                and gold >= cost["gold"]
            ):
                wood -= cost["wood"]
                iron -= cost["iron"]
                food -= cost["food"]
                gold -= cost["gold"]
                planned_actions.append(
                    {
                        "Type": "PlaceBuilding",
                        "BuildingType": btype,
                        "TargetPosition": build_pos,
                    }
                )
                step_notes.append(f"Build {btype}")

        elif prod_move == "UPGRADE_TC_T2":
            cost = BUILDING_COSTS["TownCenter_T2"]
            if (
                bool(laya_state.get("canUpgradeTc", False))
                and wood >= cost["wood"]
                and iron >= cost["iron"]
                and gold >= cost["gold"]
            ):
                wood -= cost["wood"]
                iron -= cost["iron"]
                gold -= cost["gold"]
                planned_actions.append({"Type": "UpgradeBuilding", "BuildingType": "TownCenter"})
                step_notes.append("Upgrade Town Center to T2")

        elif prod_move == "UPGRADE_BARRACKS_T2":
            cost = BUILDING_COSTS["Barracks_T2"]
            if (
                bool(laya_state.get("canUpgradeBarracks", False))
                and wood >= cost["wood"]
                and iron >= cost["iron"]
                and gold >= cost["gold"]
            ):
                wood -= cost["wood"]
                iron -= cost["iron"]
                gold -= cost["gold"]
                planned_actions.append({"Type": "UpgradeBuilding", "BuildingType": "Barracks"})
                step_notes.append("Upgrade Barracks to T2")

    # 2. Workers Head -> AssignWorkersToResource / AssignWorkersToFarm / MoveUnits (Flee)
    if include_workers and all_worker_ids:
        # Check whether a constructed Farm is sitting completely unstaffed while Food is low.
        avail_farm_slots = int(laya_state.get("availableFarmSlots", 0))
        constructed_farms = [
            b for b in friendly_bldgs
            if b.get("Type") == "Farm" and bool(b.get("IsConstructed", False))
        ]
        occupied_farm_workers = sum(int(b.get("OccupiedWorkerSlots", 0)) for b in constructed_farms)
        if (
            focus in ("optimize_economy", "full")
            and avail_farm_slots > 0
            and worker_move != "FLEE_TO_BASE"
            and (
                (occupied_farm_workers == 0 and food < 180)
                or (str(laya_state.get("lowestResource", "")) == "Food" and worker_move != "GATHER_GOLD")
            )
        ):
            worker_move = "GATHER_FOOD_FARM"

        # Prefer idle workers; fall back to up to 2 workers when actively redirecting for Farm/Gold/T2/Flee
        candidate_workers = [wid for wid in idle_worker_ids if wid not in used_unit_ids]
        if not candidate_workers and worker_move in ("GATHER_GOLD", "GATHER_FOOD_FARM", "FLEE_TO_BASE", "GATHER_WOOD", "GATHER_IRON"):
            candidate_workers = [wid for wid in all_worker_ids if wid not in used_unit_ids][:2]
        # Respect available_workers budget left after conscription so workers aren't both ordered & conscripted unnecessarily
        max_assign = min(len(candidate_workers), max(1, available_workers)) if available_workers > 0 else 0
        chosen_workers = candidate_workers[: min(4, max_assign)]

        if chosen_workers:
            if worker_move == "GATHER_WOOD" and bool(laya_state.get("woodDiscovered", True)):
                planned_actions.append(
                    {
                        "Type": "AssignWorkersToResource",
                        "UnitInstanceIds": chosen_workers,
                        "ResourceType": "Wood",
                    }
                )
                used_unit_ids.update(chosen_workers)
                step_notes.append(f"Assign {len(chosen_workers)} worker(s) to Wood")
            elif worker_move == "GATHER_IRON" and bool(laya_state.get("ironDiscovered", True)):
                planned_actions.append(
                    {
                        "Type": "AssignWorkersToResource",
                        "UnitInstanceIds": chosen_workers,
                        "ResourceType": "Iron",
                    }
                )
                used_unit_ids.update(chosen_workers)
                step_notes.append(f"Assign {len(chosen_workers)} worker(s) to Iron")
            elif worker_move == "GATHER_GOLD" and bool(laya_state.get("goldDiscovered", False)):
                planned_actions.append(
                    {
                        "Type": "AssignWorkersToResource",
                        "UnitInstanceIds": chosen_workers,
                        "ResourceType": "Gold",
                    }
                )
                used_unit_ids.update(chosen_workers)
                step_notes.append(f"Assign {len(chosen_workers)} worker(s) to Gold")
            elif worker_move == "GATHER_FOOD_FARM" and int(laya_state.get("availableFarmSlots", 0)) > 0:
                farm_workers = chosen_workers[: int(laya_state.get("availableFarmSlots", 1))]
                planned_actions.append(
                    {
                        "Type": "AssignWorkersToFarm",
                        "UnitInstanceIds": farm_workers,
                    }
                )
                used_unit_ids.update(farm_workers)
                step_notes.append(f"Assign {len(farm_workers)} worker(s) to Farm")
            elif worker_move == "BUILD":
                # Builders auto-join via BuildingQueueManager; assign any extra idle workers to lowest resource.
                low = str(laya_state.get("lowestResource", "Wood"))
                if low == "Gold" and bool(laya_state.get("goldDiscovered", False)):
                    res_type = "Gold"
                elif low == "Iron" and bool(laya_state.get("ironDiscovered", True)):
                    res_type = "Iron"
                elif bool(laya_state.get("woodDiscovered", True)):
                    res_type = "Wood"
                else:
                    res_type = None
                if res_type and idle_worker_ids:
                    extra_idle = [wid for wid in idle_worker_ids if wid not in used_unit_ids][:3]
                    if extra_idle:
                        planned_actions.append(
                            {
                                "Type": "AssignWorkersToResource",
                                "UnitInstanceIds": extra_idle,
                                "ResourceType": res_type,
                            }
                        )
                        used_unit_ids.update(extra_idle)
                        step_notes.append(f"Assign {len(extra_idle)} idle worker(s) to {res_type}")
            elif worker_move == "FLEE_TO_BASE":
                planned_actions.append(
                    {
                        "Type": "MoveUnits",
                        "UnitInstanceIds": chosen_workers,
                        "TargetPosition": tc_pos,
                    }
                )
                used_unit_ids.update(chosen_workers)
                step_notes.append(f"Retreat {len(chosen_workers)} worker(s) to Town Center")

    # 3. Army Head -> AttackTarget / MoveUnits (Defend, Retreat, Scout)
    if include_army and army_move != "HOLD":
        avail_mil = [uid for uid in military_ids if uid not in used_unit_ids]

        if army_move == "ATTACK_ARMY" and avail_mil and enemy_units:
            mil_enemies = [e for e in enemy_units if e.get("Type") != "Worker"] or enemy_units
            target = min(
                mil_enemies,
                key=lambda e: (_dist2d(tc_pos, e.get("Position")), int(e.get("Health", 9999))),
            )
            planned_actions.append(
                {
                    "Type": "AttackTarget",
                    "UnitInstanceIds": avail_mil,
                    "TargetEntityInstanceId": int(target["InstanceId"]),
                }
            )
            used_unit_ids.update(avail_mil)
            step_notes.append(f"Attack visible enemy {target.get('Type')} #{target['InstanceId']} with {len(avail_mil)} unit(s)")

        elif army_move == "RAID_ECONOMY" and avail_mil:
            enemy_workers = [e for e in enemy_units if e.get("Type") == "Worker"]
            target = enemy_workers[0] if enemy_workers else (enemy_units[0] if enemy_units else (enemy_bldgs[0] if enemy_bldgs else None))
            if target is not None:
                planned_actions.append(
                    {
                        "Type": "AttackTarget",
                        "UnitInstanceIds": avail_mil,
                        "TargetEntityInstanceId": int(target["InstanceId"]),
                    }
                )
                used_unit_ids.update(avail_mil)
                step_notes.append(f"Raid enemy {target.get('Type')} #{target['InstanceId']} with {len(avail_mil)} unit(s)")

        elif army_move == "ATTACK_BUILDINGS" and avail_mil and enemy_bldgs:
            # Prefer enemy TownCenter or production buildings
            priority = {"TownCenter": 0, "Barracks": 1, "Stables": 1, "Engineer": 1, "Farm": 2, "House": 3}
            target = min(
                enemy_bldgs,
                key=lambda b: (priority.get(str(b.get("Type", "")), 4), _dist2d(tc_pos, b.get("Position"))),
            )
            planned_actions.append(
                {
                    "Type": "AttackTarget",
                    "UnitInstanceIds": avail_mil,
                    "TargetEntityInstanceId": int(target["InstanceId"]),
                }
            )
            used_unit_ids.update(avail_mil)
            step_notes.append(f"Demolish enemy {target.get('Type')} #{target['InstanceId']} with {len(avail_mil)} unit(s)")

        elif army_move == "DEFEND_BASE" and avail_mil:
            if enemy_units and bool(laya_state.get("enemyNearBase", False)):
                target = min(enemy_units, key=lambda e: _dist2d(tc_pos, e.get("Position")))
                planned_actions.append(
                    {
                        "Type": "AttackTarget",
                        "UnitInstanceIds": avail_mil,
                        "TargetEntityInstanceId": int(target["InstanceId"]),
                    }
                )
                used_unit_ids.update(avail_mil)
                step_notes.append(f"Defend base against {target.get('Type')} #{target['InstanceId']}")
            else:
                planned_actions.append(
                    {
                        "Type": "MoveUnits",
                        "UnitInstanceIds": avail_mil,
                        "TargetPosition": rally_pos,
                    }
                )
                used_unit_ids.update(avail_mil)
                step_notes.append(f"Rally {len(avail_mil)} unit(s) to defensive line")

        elif army_move == "RETREAT" and avail_mil:
            planned_actions.append(
                {
                    "Type": "MoveUnits",
                    "UnitInstanceIds": avail_mil,
                    "TargetPosition": tc_pos,
                }
            )
            used_unit_ids.update(avail_mil)
            step_notes.append(f"Retreat {len(avail_mil)} unit(s) to Town Center")

        elif army_move == "SCOUT":
            scout_id = (
                avail_mil[0]
                if avail_mil
                else next((wid for wid in idle_worker_ids if wid not in used_unit_ids), None)
            )
            if scout_id is None and focus == "assess_threat" and len(all_worker_ids) >= 2:
                scout_id = next((wid for wid in all_worker_ids if wid not in used_unit_ids), None)
            if scout_id is not None:
                planned_actions.append(
                    {
                        "Type": "MoveUnits",
                        "UnitInstanceIds": [scout_id],
                        "TargetPosition": scout_pos,
                    }
                )
                used_unit_ids.add(scout_id)
                step_notes.append(f"Send unit #{scout_id} to scout forward")

    # Append TrainUnit actions after non-conscripting orders (matches GameActionValidator order)
    planned_actions.extend(train_actions)

    # Build explanation from Laya's 3-head reasons
    heads = laya_decision.get("heads") or {}
    prod_reason = (heads.get("production") or {}).get("reason", "")
    work_reason = (heads.get("workers") or {}).get("reason", "")
    army_reason = (heads.get("army") or {}).get("reason", "")
    explanation = (
        f"[Laya | Phase: {phase} | Conf: {conf:.0%} | Novelty: {laya_decision.get('novelty', 0.0):.2f}] "
        f"Production={prod_move}, Workers={worker_move}, Army={army_move}. "
        f"{prod_reason or work_reason or army_reason}"
    )

    if not planned_actions:
        return None, explanation + " (Advisory only: no immediate executable actions required.)"

    posture = _map_phase_to_posture(phase, army_move, prod_move, focus)
    summary = "; ".join(step_notes)[:200] if step_notes else f"{prod_move} / {worker_move} / {army_move}"
    rationale = (prod_reason or work_reason or army_reason or f"Laya 3-head tactical decision in {phase} phase.")[:500]

    plan: dict[str, Any] = {
        "PlanId": f"laya-{uuid.uuid4().hex[:8]}",
        "Summary": summary,
        "Rationale": rationale,
        "Posture": posture,
        "Confidence": round(max(0.0, min(1.0, conf)), 3),
        "Actions": planned_actions[:12],
    }
    return plan, explanation
