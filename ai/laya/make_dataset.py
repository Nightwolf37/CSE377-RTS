"""Synthesize balanced RTS retrieval/training examples from `move_book.json`.

Every generated situation computes its derived semantic state (`phase`, `armyRatio`,
`freePop`, `lowestResource`) and verifies that all 3 head labels (`production`,
`workers`, `army`) are 100% legal under `hard_legal_actions(state)`.

Usage:
    python ai/laya/make_dataset.py
"""

from __future__ import annotations

import json
import random
import sys
from pathlib import Path
from typing import Any

HERE = Path(__file__).resolve().parent
REPO_ROOT = HERE.parents[1]
if str(REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT))

from ai.laya.rts_state import HEADS, classify_phase, hard_legal_actions  # noqa: E402

MOVE_BOOK_PATH = HERE / "move_book.json"
DEFAULT_DATA_DIR = HERE / "data"
DEFAULT_EXAMPLES_PATH = DEFAULT_DATA_DIR / "examples.jsonl"


def _sample_value(spec: Any, rng: random.Random) -> Any:
    if isinstance(spec, bool):
        return spec
    if isinstance(spec, list) and len(spec) == 2:
        lo, hi = spec
        if isinstance(lo, int) and isinstance(hi, int):
            return rng.randint(lo, hi)
        return round(rng.uniform(float(lo), float(hi)), 3)
    return spec


def _sample_state(ranges: dict[str, Any], rng: random.Random, idx: int) -> dict[str, Any]:
    s: dict[str, Any] = {
        "stateVersion": idx,
        "matchTime": round(rng.uniform(15.0, 600.0), 1),
        "wood": 200,
        "iron": 100,
        "food": 150,
        "gold": 0,
        "currentPopulation": 4,
        "maxPopulation": 10,
        "techTier": 1,
        "workerCount": 4,
        "idleWorkers": 1,
        "friendlyMilitaryCount": 0,
        "enemyMilitaryCount": 0,
        "enemyVillagersVisible": 0,
        "enemyBuildingsVisible": 0,
        "enemyNearBase": False,
        "enemyHasCavalry": False,
        "enemyHasArchers": False,
        "enemyHasInfantry": False,
        "enemyHasSiege": False,
        "hasTcReady": True,
        "canUpgradeTc": True,
        "hasBarracks": False,
        "hasBarracksReady": False,
        "hasBarracksT2": False,
        "hasBarracksT2Ready": False,
        "canUpgradeBarracks": False,
        "hasStables": False,
        "hasStablesReady": False,
        "hasEngineer": False,
        "hasEngineerReady": False,
        "availableFarmSlots": 0,
        "hasUnfinishedBuilding": False,
        "woodDiscovered": True,
        "ironDiscovered": True,
        "goldDiscovered": False,
        "recentEvents": [],
    }
    for key, spec in ranges.items():
        s[key] = _sample_value(spec, rng)

    # Ensure coherent population math
    cur_pop = int(s["currentPopulation"])
    if "freePop" in ranges:
        free_pop = int(s["freePop"])
        max_pop = max(5, cur_pop + free_pop)
        s["maxPopulation"] = max_pop
        s["freePop"] = max_pop - cur_pop
    else:
        max_pop = max(cur_pop + 1, int(s["maxPopulation"]))
        s["maxPopulation"] = max_pop
        s["freePop"] = max(0, max_pop - cur_pop)

    s["tcTier"] = 2 if int(s["techTier"]) >= 2 else 1
    if s["tcTier"] >= 2:
        s["canUpgradeTc"] = False

    # Compute realistic combat power & armyRatio
    f_mil = int(s["friendlyMilitaryCount"])
    e_mil = int(s["enemyMilitaryCount"])
    e_vil = int(s["enemyVillagersVisible"])
    f_unit_avg = 1.6 if int(s["techTier"]) >= 2 else 1.05
    e_unit_avg = 1.8 if s.get("enemyHasCavalry") or s.get("enemyHasSiege") else 1.1
    f_pow = round(f_mil * f_unit_avg, 2)
    e_pow = round(e_mil * e_unit_avg + e_vil * 0.25, 2)
    s["friendlyPower"] = f_pow
    s["enemyPower"] = e_pow
    s["armyRatio"] = 2.0 if e_pow <= 0.0 and f_pow > 0.0 else (1.0 if e_pow <= 0.0 else min(4.0, round(f_pow / max(0.25, e_pow), 3)))

    s["needsHouse"] = s["freePop"] <= 2
    s["needsFarm"] = int(s["food"]) < 150 and int(s["availableFarmSlots"]) == 0
    pool = {"Wood": int(s["wood"]), "Iron": int(s["iron"]), "Food": int(s["food"])}
    if s["goldDiscovered"]:
        pool["Gold"] = int(s["gold"])
    s["lowestResource"] = min(pool, key=lambda k: (pool[k], k))
    s["phase"] = classify_phase(s)
    return s


def build_dataset(
    *,
    move_book_path: Path = MOVE_BOOK_PATH,
    output_path: Path = DEFAULT_EXAMPLES_PATH,
    seed: int = 42,
) -> list[dict[str, Any]]:
    book = json.loads(move_book_path.read_text(encoding="utf-8"))
    rng = random.Random(seed)
    examples: list[dict[str, Any]] = []
    idx = 0

    for scenario in book["scenarios"]:
        weight = int(scenario.get("weight", 50))
        moves = dict(scenario["moves"])
        note = str(scenario["note"])
        ranges = dict(scenario["ranges"])
        sid = str(scenario["id"])

        created = 0
        attempts = 0
        while created < weight and attempts < weight * 10:
            attempts += 1
            idx += 1
            state = _sample_state(ranges, rng, idx)
            legal = hard_legal_actions(state)
            if not all(moves[h] in legal[h] for h in HEADS):
                continue
            examples.append(
                {
                    "id": f"book-{sid}-{created:03d}",
                    "scenario": sid,
                    "source": "move_book",
                    "moves": moves,
                    "note": note,
                    "state": state,
                }
            )
            created += 1

    output_path.parent.mkdir(parents=True, exist_ok=True)
    with output_path.open("w", encoding="utf-8", newline="\n") as fh:
        for ex in examples:
            fh.write(json.dumps(ex, ensure_ascii=False) + "\n")
    return examples


def main() -> None:
    examples = build_dataset()
    print(f"Generated {len(examples)} legal 3-head RTS examples -> {DEFAULT_EXAMPLES_PATH}")


if __name__ == "__main__":
    main()
