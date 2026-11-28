"""Authoritative Fog-of-War-safe RTS state projection, semantic phase, and 3-head legal masks.

Implements the professor's RTS Laya design (`laya.md`):
- Derived semantic state (`phase`, `armyRatio`, `enemyVillagersVisible`, `recentEvents`)
- 28-dimensional normalized numeric feature vector (`featurize`)
- Factorized 3-head action space (`production`, `workers`, `army`)
- Hard legal action mask (strictly enforces costs, pop, worker conscription, tech tier, visibility)
- Soft phase mask (prunes legal-but-unwise moves for the current game phase while never emptying a head)
"""

from __future__ import annotations

import math
from typing import Any, Mapping

HEADS: tuple[str, ...] = ("production", "workers", "army")

GAME_PHASES: tuple[str, ...] = (
    "EARLY_ECONOMY",
    "UNDER_ATTACK",
    "ARMY_ADVANTAGE",
    "ENEMY_ARMY_DESTROYED",
    "EXPAND",
)

PRODUCTION_ACTIONS: tuple[str, ...] = (
    "TRAIN_WORKER",
    "TRAIN_SWORDSMAN",
    "TRAIN_ARCHER",
    "TRAIN_SPEARMAN",
    "TRAIN_CAVALRY",
    "TRAIN_CATAPULT",
    "TRAIN_TREBUCHET",
    "BUILD_HOUSE",
    "BUILD_FARM",
    "BUILD_BARRACKS",
    "BUILD_STABLES",
    "BUILD_ENGINEER",
    "UPGRADE_TC_T2",
    "UPGRADE_BARRACKS_T2",
    "NONE",
)

WORKER_ACTIONS: tuple[str, ...] = (
    "GATHER_WOOD",
    "GATHER_IRON",
    "GATHER_GOLD",
    "GATHER_FOOD_FARM",
    "BUILD",
    "FLEE_TO_BASE",
)

ARMY_ACTIONS: tuple[str, ...] = (
    "ATTACK_ARMY",
    "RAID_ECONOMY",
    "ATTACK_BUILDINGS",
    "DEFEND_BASE",
    "RETREAT",
    "SCOUT",
    "HOLD",
)

ACTIONS_BY_HEAD: dict[str, tuple[str, ...]] = {
    "production": PRODUCTION_ACTIONS,
    "workers": WORKER_ACTIONS,
    "army": ARMY_ACTIONS,
}

# Authoritative costs from ai/rag/knowledge/units.json & technologies.json
UNIT_SPECS: dict[str, dict[str, Any]] = {
    "Worker": {"wood": 0, "iron": 0, "food": 50, "gold": 0, "pop": 1, "workers": 0, "power": 0.25},
    "Swordsman": {"wood": 0, "iron": 20, "food": 60, "gold": 0, "pop": 1, "workers": 1, "power": 1.0},
    "Archer": {"wood": 0, "iron": 30, "food": 50, "gold": 0, "pop": 1, "workers": 1, "power": 1.0},
    "Spearman": {"wood": 0, "iron": 40, "food": 60, "gold": 0, "pop": 1, "workers": 1, "power": 1.2},
    "Cavalry": {"wood": 0, "iron": 40, "food": 80, "gold": 20, "pop": 1, "workers": 1, "power": 2.0},
    "Catapult": {"wood": 0, "iron": 100, "food": 100, "gold": 50, "pop": 2, "workers": 2, "power": 2.5},
    "Trebuchet": {"wood": 0, "iron": 100, "food": 150, "gold": 100, "pop": 4, "workers": 4, "power": 3.0},
}

BUILDING_COSTS: dict[str, dict[str, int]] = {
    "House": {"wood": 50, "iron": 20, "food": 0, "gold": 0},
    "Farm": {"wood": 100, "iron": 50, "food": 0, "gold": 0},
    "Barracks": {"wood": 200, "iron": 100, "food": 0, "gold": 0},
    "Stables": {"wood": 250, "iron": 150, "food": 0, "gold": 50},
    "Engineer": {"wood": 300, "iron": 200, "food": 0, "gold": 100},
    "TownCenter_T2": {"wood": 400, "iron": 200, "food": 0, "gold": 150},
    "Barracks_T2": {"wood": 100, "iron": 100, "food": 0, "gold": 50},
}

FEATURE_NAMES: tuple[str, ...] = (
    "wood_norm",
    "iron_norm",
    "food_norm",
    "gold_norm",
    "pop_ratio",
    "free_pop_norm",
    "worker_count_norm",
    "idle_worker_norm",
    "friendly_military_norm",
    "friendly_power_norm",
    "enemy_military_norm",
    "enemy_power_norm",
    "army_ratio_norm",
    "enemy_villagers_visible",
    "enemy_buildings_visible",
    "enemy_has_cavalry",
    "enemy_has_archers",
    "enemy_has_infantry",
    "enemy_has_siege",
    "tech_tier_norm",
    "has_barracks",
    "has_barracks_t2",
    "has_stables",
    "has_engineer",
    "available_farm_slots_norm",
    "gold_discovered",
    "has_unfinished_building",
    "phase_code",
)

_PHASE_CODE: dict[str, float] = {
    "EARLY_ECONOMY": 0.0,
    "EXPAND": 0.25,
    "UNDER_ATTACK": 0.50,
    "ARMY_ADVANTAGE": 0.75,
    "ENEMY_ARMY_DESTROYED": 1.0,
}


def _clamp(val: float, lo: float = 0.0, hi: float = 1.0) -> float:
    return max(lo, min(hi, float(val)))


def _dist2d(a: Mapping[str, Any] | None, b: Mapping[str, Any] | None) -> float:
    if not isinstance(a, Mapping) or not isinstance(b, Mapping):
        return 999.0
    dx = float(a.get("x", 0.0)) - float(b.get("x", 0.0))
    dz = float(a.get("z", 0.0)) - float(b.get("z", 0.0))
    return math.hypot(dx, dz)


def classify_phase(state: Mapping[str, Any]) -> str:
    """Rule-based RTS game phase derived strictly from Fog-of-War-safe state."""
    enemy_power = float(state.get("enemyPower", 0.0))
    enemy_mil = int(state.get("enemyMilitaryCount", 0))
    enemy_bldgs = int(state.get("enemyBuildingsVisible", 0))
    enemy_villagers = int(state.get("enemyVillagersVisible", 0))
    friendly_mil = int(state.get("friendlyMilitaryCount", 0))
    army_ratio = float(state.get("armyRatio", 1.0))
    worker_count = int(state.get("workerCount", 0))
    enemy_near_base = bool(state.get("enemyNearBase", False))
    events = set(state.get("recentEvents") or [])

    if "enemy_army_destroyed" in events and enemy_mil == 0:
        return "ENEMY_ARMY_DESTROYED"

    if enemy_mil > 0 and (army_ratio < 1.15 or enemy_near_base or "under_attack" in events):
        return "UNDER_ATTACK"

    if enemy_mil == 0 and enemy_bldgs > 0 and friendly_mil >= 2:
        return "ENEMY_ARMY_DESTROYED"

    if (enemy_power > 0.0 or enemy_bldgs > 0 or enemy_villagers > 0) and army_ratio >= 1.25 and friendly_mil >= 2:
        return "ARMY_ADVANTAGE"

    if worker_count < 6 and friendly_mil < 2 and enemy_mil == 0 and enemy_bldgs == 0:
        return "EARLY_ECONOMY"

    return "EXPAND"


def _compute_lowest_resource(
    wood: int,
    iron: int,
    food: int,
    gold: int,
    gold_discovered: bool,
) -> str:
    pool: dict[str, int] = {"Wood": wood, "Iron": iron, "Food": food}
    if gold_discovered:
        pool["Gold"] = gold
    return min(pool, key=lambda k: (pool[k], k))


def project_snapshot_to_laya_state(
    snapshot: Mapping[str, Any],
    *,
    prev_state: Mapping[str, Any] | None = None,
) -> dict[str, Any]:
    """Convert an authoritative Fog-of-War-safe `AiSafeSnapshot` dict into Laya's semantic state."""
    wood = int(snapshot.get("Wood", 0))
    iron = int(snapshot.get("Iron", 0))
    food = int(snapshot.get("Food", 0))
    gold = int(snapshot.get("Gold", 0))
    cur_pop = int(snapshot.get("CurrentPopulation", 0))
    max_pop = max(1, int(snapshot.get("MaxPopulation", 5)))
    free_pop = max(0, max_pop - cur_pop)
    tech_tier = int(snapshot.get("TechTier", 1))
    match_time = float(snapshot.get("MatchTime", 0.0))
    state_version = int(snapshot.get("SnapshotSequence", 1))

    friendly_units = [u for u in (snapshot.get("FriendlyUnits") or []) if isinstance(u, Mapping)]
    friendly_bldgs = [b for b in (snapshot.get("FriendlyBuildings") or []) if isinstance(b, Mapping)]
    enemy_units = [u for u in (snapshot.get("VisibleEnemyUnits") or []) if isinstance(u, Mapping)]
    enemy_bldgs = [b for b in (snapshot.get("VisibleEnemyBuildings") or []) if isinstance(b, Mapping)]
    resources = [r for r in (snapshot.get("DiscoveredResources") or []) if isinstance(r, Mapping)]

    # Friendly units breakdown
    worker_count = 0
    idle_workers = 0
    friendly_mil_count = 0
    friendly_power = 0.0
    for u in friendly_units:
        utype = str(u.get("Type", ""))
        if utype == "Worker":
            worker_count += 1
            if str(u.get("State", "")).lower() == "idle":
                idle_workers += 1
        elif utype in UNIT_SPECS:
            friendly_mil_count += 1
            friendly_power += float(UNIT_SPECS[utype]["power"])

    # Honor explicit IdleWorkerCount if present and larger/consistent
    if "IdleWorkerCount" in snapshot and worker_count > 0:
        idle_workers = min(worker_count, max(idle_workers, int(snapshot.get("IdleWorkerCount", 0))))

    # Friendly buildings breakdown
    tc_pos = None
    tc_tier = 1
    has_tc_ready = False
    can_upgrade_tc = False
    has_barracks = False
    has_barracks_ready = False
    has_barracks_t2 = False
    has_barracks_t2_ready = False
    can_upgrade_barracks = False
    has_stables = False
    has_stables_ready = False
    has_engineer = False
    has_engineer_ready = False
    farm_count = 0
    available_farm_slots = 0
    has_unfinished_building = False

    for b in friendly_bldgs:
        btype = str(b.get("Type", ""))
        btier = int(b.get("Tier", 1))
        constructed = bool(b.get("IsConstructed", False))
        upgrading = bool(b.get("IsUpgrading", False))
        if not constructed or upgrading:
            has_unfinished_building = True

        if btype == "TownCenter":
            tc_pos = b.get("Position")
            tc_tier = max(tc_tier, btier)
            if constructed and not upgrading:
                has_tc_ready = True
                if btier < 2:
                    can_upgrade_tc = True
        elif btype == "Barracks":
            has_barracks = True
            if btier >= 2:
                has_barracks_t2 = True
            if constructed and not upgrading:
                has_barracks_ready = True
                if btier >= 2:
                    has_barracks_t2_ready = True
                elif tech_tier >= 2:
                    can_upgrade_barracks = True
        elif btype == "Stables":
            has_stables = True
            if constructed and not upgrading:
                has_stables_ready = True
        elif btype == "Engineer":
            has_engineer = True
            if constructed and not upgrading:
                has_engineer_ready = True
        elif btype == "Farm":
            farm_count += 1
            if constructed:
                max_slots = int(b.get("MaxWorkerSlots", 4))
                occ_slots = int(b.get("OccupiedWorkerSlots", 0))
                available_farm_slots += max(0, max_slots - occ_slots)

    # Visible enemy units & buildings breakdown (strictly Fog-of-War filtered!)
    enemy_mil_count = 0
    enemy_villagers = 0
    enemy_power = 0.0
    enemy_has_cavalry = False
    enemy_has_archers = False
    enemy_has_infantry = False
    enemy_has_siege = False
    enemy_near_base = False

    for eu in enemy_units:
        etype = str(eu.get("Type", ""))
        if etype == "Worker":
            enemy_villagers += 1
            enemy_power += 0.25
        elif etype in UNIT_SPECS:
            enemy_mil_count += 1
            enemy_power += float(UNIT_SPECS[etype]["power"])
            if etype == "Cavalry":
                enemy_has_cavalry = True
            elif etype == "Archer":
                enemy_has_archers = True
            elif etype in ("Swordsman", "Spearman"):
                enemy_has_infantry = True
            elif etype in ("Catapult", "Trebuchet"):
                enemy_has_siege = True
        if tc_pos is not None and _dist2d(tc_pos, eu.get("Position")) <= 40.0:
            enemy_near_base = True

    enemy_bldg_count = len(enemy_bldgs)

    # Discovered resources (strictly Fog-of-War filtered)
    discovered_types = {
        str(r.get("ResourceType", ""))
        for r in resources
        if int(r.get("Remaining", 1)) > 0
    }
    wood_discovered = "Wood" in discovered_types
    iron_discovered = "Iron" in discovered_types
    gold_discovered = "Gold" in discovered_types

    # Army ratio (capped to [0, 4.0] for numerical stability)
    if enemy_power <= 0.0:
        army_ratio = 2.0 if friendly_power > 0.0 else 1.0
    else:
        army_ratio = min(4.0, round(friendly_power / max(0.25, enemy_power), 3))

    # Recent events derived from previous snapshot if tracked
    recent_events: list[str] = []
    if prev_state is not None:
        if int(prev_state.get("enemyMilitaryCount", 0)) >= 2 and enemy_mil_count == 0:
            recent_events.append("enemy_army_destroyed")
        if not bool(prev_state.get("goldDiscovered", False)) and gold_discovered:
            recent_events.append("gold_discovered")
        if int(prev_state.get("techTier", 1)) < tech_tier:
            recent_events.append("tc_upgraded")
    if enemy_near_base and enemy_mil_count > 0:
        recent_events.append("under_attack")

    lowest_resource = _compute_lowest_resource(wood, iron, food, gold, gold_discovered)

    state: dict[str, Any] = {
        "stateVersion": state_version,
        "matchTime": round(match_time, 1),
        "wood": wood,
        "iron": iron,
        "food": food,
        "gold": gold,
        "currentPopulation": cur_pop,
        "maxPopulation": max_pop,
        "freePop": free_pop,
        "techTier": tech_tier,
        "tcTier": tc_tier,
        "workerCount": worker_count,
        "idleWorkers": idle_workers,
        "friendlyMilitaryCount": friendly_mil_count,
        "friendlyPower": round(friendly_power, 2),
        "enemyMilitaryCount": enemy_mil_count,
        "enemyVillagersVisible": enemy_villagers,
        "enemyBuildingsVisible": enemy_bldg_count,
        "enemyPower": round(enemy_power, 2),
        "armyRatio": army_ratio,
        "enemyNearBase": enemy_near_base,
        "enemyHasCavalry": enemy_has_cavalry,
        "enemyHasArchers": enemy_has_archers,
        "enemyHasInfantry": enemy_has_infantry,
        "enemyHasSiege": enemy_has_siege,
        "hasTcReady": has_tc_ready,
        "canUpgradeTc": can_upgrade_tc,
        "hasBarracks": has_barracks,
        "hasBarracksReady": has_barracks_ready,
        "hasBarracksT2": has_barracks_t2,
        "hasBarracksT2Ready": has_barracks_t2_ready,
        "canUpgradeBarracks": can_upgrade_barracks,
        "hasStables": has_stables,
        "hasStablesReady": has_stables_ready,
        "hasEngineer": has_engineer,
        "hasEngineerReady": has_engineer_ready,
        "farmCount": farm_count,
        "availableFarmSlots": available_farm_slots,
        "hasUnfinishedBuilding": has_unfinished_building,
        "woodDiscovered": wood_discovered,
        "ironDiscovered": iron_discovered,
        "goldDiscovered": gold_discovered,
        "lowestResource": lowest_resource,
        "needsHouse": free_pop <= 2,
        "needsFarm": food < 150 and available_farm_slots == 0,
        "recentEvents": recent_events,
    }
    state["phase"] = classify_phase(state)
    return state


def featurize(state: Mapping[str, Any]) -> list[float]:
    """Turn a compact RTS semantic state dict into a 28-element float feature vector."""
    wood = float(state.get("wood", 0))
    iron = float(state.get("iron", 0))
    food = float(state.get("food", 0))
    gold = float(state.get("gold", 0))
    cur_pop = float(state.get("currentPopulation", 0))
    max_pop = max(1.0, float(state.get("maxPopulation", 5)))
    free_pop = float(state.get("freePop", max(0.0, max_pop - cur_pop)))
    phase = str(state.get("phase") or classify_phase(state))

    return [
        _clamp(wood / 600.0),
        _clamp(iron / 400.0),
        _clamp(food / 400.0),
        _clamp(gold / 250.0),
        _clamp(cur_pop / max_pop),
        _clamp(free_pop / 10.0),
        _clamp(float(state.get("workerCount", 0)) / 12.0),
        _clamp(float(state.get("idleWorkers", 0)) / 6.0),
        _clamp(float(state.get("friendlyMilitaryCount", 0)) / 12.0),
        _clamp(float(state.get("friendlyPower", 0.0)) / 18.0),
        _clamp(float(state.get("enemyMilitaryCount", 0)) / 12.0),
        _clamp(float(state.get("enemyPower", 0.0)) / 18.0),
        _clamp(float(state.get("armyRatio", 1.0)) / 3.0),
        1.0 if int(state.get("enemyVillagersVisible", 0)) > 0 else 0.0,
        1.0 if int(state.get("enemyBuildingsVisible", 0)) > 0 else 0.0,
        1.0 if bool(state.get("enemyHasCavalry", False)) else 0.0,
        1.0 if bool(state.get("enemyHasArchers", False)) else 0.0,
        1.0 if bool(state.get("enemyHasInfantry", False)) else 0.0,
        1.0 if bool(state.get("enemyHasSiege", False)) else 0.0,
        1.0 if int(state.get("techTier", 1)) >= 2 else 0.0,
        1.0 if bool(state.get("hasBarracks", False)) else 0.0,
        1.0 if bool(state.get("hasBarracksT2", False)) else 0.0,
        1.0 if bool(state.get("hasStables", False)) else 0.0,
        1.0 if bool(state.get("hasEngineer", False)) else 0.0,
        _clamp(float(state.get("availableFarmSlots", 0)) / 8.0),
        1.0 if bool(state.get("goldDiscovered", False)) else 0.0,
        1.0 if bool(state.get("hasUnfinishedBuilding", False)) else 0.0,
        _PHASE_CODE.get(phase, 0.25),
    ]


def _can_afford_cost(state: Mapping[str, Any], cost: Mapping[str, int]) -> bool:
    return (
        int(state.get("wood", 0)) >= cost.get("wood", 0)
        and int(state.get("iron", 0)) >= cost.get("iron", 0)
        and int(state.get("food", 0)) >= cost.get("food", 0)
        and int(state.get("gold", 0)) >= cost.get("gold", 0)
    )


def _can_train_unit(state: Mapping[str, Any], unit_name: str, building_ready_key: str, min_tier: int = 1) -> bool:
    spec = UNIT_SPECS[unit_name]
    if not bool(state.get(building_ready_key, False)):
        return False
    if int(state.get("techTier", 1)) < min_tier:
        return False
    if not _can_afford_cost(state, spec):
        return False
    free_pop = int(state.get("freePop", max(0, int(state.get("maxPopulation", 5)) - int(state.get("currentPopulation", 0)))))
    workers = int(state.get("workerCount", 0))
    # Net population delta for conscripted units is 0 (worker despawns and unit spawns),
    # except Catapult (pop 2, worker 2 -> net 0) and Trebuchet (pop 4, worker 4 -> net 0).
    # However GameActionValidator checks worker_cost <= available workers AND net pop <= maxPop.
    net_pop = int(spec["pop"]) - int(spec["workers"])
    if net_pop > free_pop:
        return False
    if int(spec["workers"]) > workers:
        return False
    return True


def hard_legal_actions(state: Mapping[str, Any]) -> dict[str, list[str]]:
    """Compute strictly legal actions per head based on hard RTS rules (no illegal move possible)."""
    tech_tier = int(state.get("techTier", 1))
    worker_count = int(state.get("workerCount", 0))
    friendly_mil = int(state.get("friendlyMilitaryCount", 0))
    enemy_mil = int(state.get("enemyMilitaryCount", 0))
    enemy_villagers = int(state.get("enemyVillagersVisible", 0))
    enemy_bldgs = int(state.get("enemyBuildingsVisible", 0))

    # --- Head 1: Production ---
    prod: list[str] = []
    if _can_train_unit(state, "Worker", "hasTcReady", min_tier=1):
        prod.append("TRAIN_WORKER")
    if _can_train_unit(state, "Swordsman", "hasBarracksReady", min_tier=1):
        prod.append("TRAIN_SWORDSMAN")
    if _can_train_unit(state, "Archer", "hasBarracksReady", min_tier=1):
        prod.append("TRAIN_ARCHER")
    if _can_train_unit(state, "Spearman", "hasBarracksT2Ready", min_tier=2):
        prod.append("TRAIN_SPEARMAN")
    if _can_train_unit(state, "Cavalry", "hasStablesReady", min_tier=2):
        prod.append("TRAIN_CAVALRY")
    if _can_train_unit(state, "Catapult", "hasEngineerReady", min_tier=2):
        prod.append("TRAIN_CATAPULT")
    if _can_train_unit(state, "Trebuchet", "hasEngineerReady", min_tier=2):
        prod.append("TRAIN_TREBUCHET")

    if _can_afford_cost(state, BUILDING_COSTS["House"]):
        prod.append("BUILD_HOUSE")
    if _can_afford_cost(state, BUILDING_COSTS["Farm"]):
        prod.append("BUILD_FARM")
    if _can_afford_cost(state, BUILDING_COSTS["Barracks"]):
        prod.append("BUILD_BARRACKS")
    if tech_tier >= 2 and _can_afford_cost(state, BUILDING_COSTS["Stables"]):
        prod.append("BUILD_STABLES")
    if tech_tier >= 2 and _can_afford_cost(state, BUILDING_COSTS["Engineer"]):
        prod.append("BUILD_ENGINEER")

    if bool(state.get("canUpgradeTc", False)) and _can_afford_cost(state, BUILDING_COSTS["TownCenter_T2"]):
        prod.append("UPGRADE_TC_T2")
    if (
        tech_tier >= 2
        and bool(state.get("canUpgradeBarracks", False))
        and _can_afford_cost(state, BUILDING_COSTS["Barracks_T2"])
    ):
        prod.append("UPGRADE_BARRACKS_T2")

    prod.append("NONE")

    # --- Head 2: Workers ---
    workers: list[str] = []
    if worker_count > 0:
        if bool(state.get("woodDiscovered", True)):
            workers.append("GATHER_WOOD")
        if bool(state.get("ironDiscovered", True)):
            workers.append("GATHER_IRON")
        if bool(state.get("goldDiscovered", False)):
            workers.append("GATHER_GOLD")
        if int(state.get("availableFarmSlots", 0)) > 0:
            workers.append("GATHER_FOOD_FARM")
        if bool(state.get("hasUnfinishedBuilding", False)):
            workers.append("BUILD")
        if enemy_mil > 0 and bool(state.get("enemyNearBase", False)):
            workers.append("FLEE_TO_BASE")
    if not workers:
        # Safe fallback when 0 workers or nothing discovered yet
        workers.append("FLEE_TO_BASE" if enemy_mil > 0 else "GATHER_WOOD")

    # --- Head 3: Army ---
    army: list[str] = []
    if friendly_mil > 0:
        if enemy_mil > 0:
            army.append("ATTACK_ARMY")
            army.append("DEFEND_BASE")
            army.append("RETREAT")
        if enemy_villagers > 0:
            army.append("RAID_ECONOMY")
        if enemy_bldgs > 0:
            army.append("ATTACK_BUILDINGS")
        if enemy_mil == 0 and enemy_bldgs == 0:
            army.append("SCOUT")
        else:
            # Scouting is still legally possible if desired
            army.append("SCOUT")
    elif worker_count > 0 and enemy_mil == 0 and enemy_bldgs == 0:
        # Early game: 1 worker can scout when no military exists yet
        army.append("SCOUT")
    army.append("HOLD")

    return {"production": prod, "workers": workers, "army": army}


def soft_legal_actions(
    state: Mapping[str, Any],
    hard_mask: Mapping[str, list[str]] | None = None,
) -> dict[str, list[str]]:
    """Apply phase-aware soft mask pruning legal-but-unwise moves (never empties a head)."""
    hard = dict(hard_mask) if hard_mask is not None else hard_legal_actions(state)
    phase = str(state.get("phase") or classify_phase(state))
    free_pop = int(state.get("freePop", max(0, int(state.get("maxPopulation", 5)) - int(state.get("currentPopulation", 0)))))
    food = int(state.get("food", 0))
    farm_slots = int(state.get("availableFarmSlots", 0))
    worker_count = int(state.get("workerCount", 0))
    army_ratio = float(state.get("armyRatio", 1.0))

    prod = list(hard["production"])
    workers = list(hard["workers"])
    army = list(hard["army"])

    # Soft rule 1: Never spam Houses when free pop > 2 (explicit user requirement!)
    if free_pop > 2 and "BUILD_HOUSE" in prod and len(prod) > 1:
        prod.remove("BUILD_HOUSE")

    # Soft rule 2: Avoid building extra Farm when ample open farm slots already exist and Food is healthy
    if farm_slots >= 3 and food >= 180 and "BUILD_FARM" in prod and len(prod) > 1:
        prod.remove("BUILD_FARM")

    # Soft rule 3: Avoid duplicate Barracks / Stables / Engineer if already built and other useful options exist
    if bool(state.get("hasBarracks", False)) and "BUILD_BARRACKS" in prod and len(prod) > 1:
        prod.remove("BUILD_BARRACKS")
    if bool(state.get("hasStables", False)) and "BUILD_STABLES" in prod and len(prod) > 1:
        prod.remove("BUILD_STABLES")
    if bool(state.get("hasEngineer", False)) and "BUILD_ENGINEER" in prod and len(prod) > 1:
        prod.remove("BUILD_ENGINEER")

    # Soft rule 4: Keep at least 2 workers alive before conscripting military (unless desperately defending)
    if worker_count <= 2 and phase != "UNDER_ATTACK":
        for act in ("TRAIN_SWORDSMAN", "TRAIN_ARCHER", "TRAIN_SPEARMAN", "TRAIN_CAVALRY", "TRAIN_CATAPULT", "TRAIN_TREBUCHET"):
            if act in prod and len(prod) > 1:
                prod.remove(act)

    # Soft rule 5: Phase-specific pruning (`laya.md` soft mask)
    if phase == "UNDER_ATTACK":
        if army_ratio < 0.8 and "UPGRADE_TC_T2" in prod and len(prod) > 1:
            prod.remove("UPGRADE_TC_T2")
        if "SCOUT" in army and len(army) > 1:
            army.remove("SCOUT")
        if army_ratio < 0.85 and "ATTACK_BUILDINGS" in army and len(army) > 1:
            army.remove("ATTACK_BUILDINGS")
    elif phase == "EARLY_ECONOMY":
        if "RETREAT" in army and len(army) > 1:
            army.remove("RETREAT")
        if "DEFEND_BASE" in army and len(army) > 1:
            army.remove("DEFEND_BASE")
    elif phase == "ARMY_ADVANTAGE":
        if "RETREAT" in army and len(army) > 1:
            army.remove("RETREAT")
    elif phase == "ENEMY_ARMY_DESTROYED":
        if "RETREAT" in army and len(army) > 1:
            army.remove("RETREAT")
        if "DEFEND_BASE" in army and len(army) > 1:
            army.remove("DEFEND_BASE")

    # Soft rule 6: Don't pick NONE if actionable non-NONE production choices exist and resources aren't tight
    # (keep NONE available so Laya can still choose to save for TC2/Barracks when appropriate)

    return {
        "production": prod or list(hard["production"]),
        "workers": workers or list(hard["workers"]),
        "army": army or list(hard["army"]),
    }
