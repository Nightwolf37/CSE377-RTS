"""Offline LLM Knowledge Distillation ("Teacher -> Student") for CSE377-RTS Laya.

Implements the professor's distillation pipeline (`laya.md`):
1. Generates diverse RTS states across all 5 game phases.
2. Computes hard + soft legal action masks for the 3 factorized heads.
3. Queries a local LLM (e.g. Ollama `llama3.1:8b` at `temperature=0`) — or a
   deterministic `--dry-run` teacher for offline testing — with semantic state
   and legal choices.
4. Runs deterministic sanity checks to reject illegal or nonsensical LLM labels.
5. Writes validated examples to `ai/laya/data/distilled.jsonl` and optionally
   retrains Laya's LeJEPA encoder (`--retrain`).

Usage:
    python ai/laya/distill_with_llm.py --limit 100 --model llama3.1:8b --retrain
    python ai/laya/distill_with_llm.py --limit 40 --dry-run
"""

from __future__ import annotations

import argparse
import json
import os
import random
import re
import sys
from pathlib import Path
from typing import Any, Callable, Mapping

import httpx

HERE = Path(__file__).resolve().parent
REPO_ROOT = HERE.parents[1]
if str(REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT))

from ai.laya.laya_train import train_laya  # noqa: E402
from ai.laya.make_dataset import DEFAULT_DATA_DIR, MOVE_BOOK_PATH, _sample_state  # noqa: E402
from ai.laya.rts_state import (  # noqa: E402
    HEADS,
    hard_legal_actions,
    soft_legal_actions,
)

DEFAULT_DISTILLED_PATH = DEFAULT_DATA_DIR / "distilled.jsonl"
_JSON_OBJ_RE = re.compile(r"\{.*\}", re.S)


def build_distillation_prompt(
    state: Mapping[str, Any],
    legal_mask: Mapping[str, list[str]],
) -> str:
    """Construct a compact, semantic, mask-constrained prompt for the offline LLM teacher."""
    compact_state = {
        "phase": state.get("phase"),
        "resources": {
            "wood": state.get("wood"),
            "iron": state.get("iron"),
            "food": state.get("food"),
            "gold": state.get("gold"),
            "lowestResource": state.get("lowestResource"),
            "goldDiscovered": state.get("goldDiscovered"),
        },
        "population": {
            "current": state.get("currentPopulation"),
            "max": state.get("maxPopulation"),
            "freePop": state.get("freePop"),
            "needsHouse": state.get("needsHouse"),
        },
        "economy": {
            "workerCount": state.get("workerCount"),
            "idleWorkers": state.get("idleWorkers"),
            "availableFarmSlots": state.get("availableFarmSlots"),
            "needsFarm": state.get("needsFarm"),
            "techTier": state.get("techTier"),
        },
        "combat": {
            "friendlyMilitaryCount": state.get("friendlyMilitaryCount"),
            "enemyMilitaryCount": state.get("enemyMilitaryCount"),
            "enemyVillagersVisible": state.get("enemyVillagersVisible"),
            "enemyBuildingsVisible": state.get("enemyBuildingsVisible"),
            "armyRatio": state.get("armyRatio"),
            "enemyNearBase": state.get("enemyNearBase"),
            "enemyHasCavalry": state.get("enemyHasCavalry"),
            "enemyHasArchers": state.get("enemyHasArchers"),
            "enemyHasInfantry": state.get("enemyHasInfantry"),
            "enemyHasSiege": state.get("enemyHasSiege"),
        },
        "recentEvents": state.get("recentEvents", []),
    }
    return (
        "You are an expert RTS grandmaster labeling training data for a fast 3-head AI.\n"
        "Choose EXACTLY ONE legal move for each head from the allowed lists below.\n"
        "Rules: Build House ONLY when freePop <= 2; counter enemy Cavalry with Spearman, "
        "Archers/Siege with Cavalry/Swordsman, Infantry with Archer/Catapult; "
        "demolish enemy buildings with Trebuchet/ATTACK_BUILDINGS when enemy army is wiped; "
        "prioritize Gold when discovered for Tier 2.\n\n"
        f"GAME STATE:\n{json.dumps(compact_state, indent=2)}\n\n"
        f"LEGAL ACTIONS:\n{json.dumps(dict(legal_mask), indent=2)}\n\n"
        'Respond with ONLY a single JSON object: '
        '{"production":"...","workers":"...","army":"...","note":"one concise sentence"}'
    )


def parse_teacher_response(raw_text: str) -> dict[str, str] | None:
    """Extract a JSON object with `production`, `workers`, `army`, and optional `note`."""
    if not raw_text or not raw_text.strip():
        return None
    match = _JSON_OBJ_RE.search(raw_text)
    if not match:
        return None
    try:
        obj = json.loads(match.group(0))
    except json.JSONDecodeError:
        return None
    if not isinstance(obj, dict):
        return None
    if not all(isinstance(obj.get(h), str) for h in HEADS):
        return None
    return {
        "production": obj["production"].strip(),
        "workers": obj["workers"].strip(),
        "army": obj["army"].strip(),
        "note": str(obj.get("note", "")).strip(),
    }


def validate_distilled_label(
    state: Mapping[str, Any],
    moves: Mapping[str, str],
) -> tuple[bool, str | None]:
    """Deterministic sanity checks rejecting illegal or strategically broken LLM labels."""
    hard = hard_legal_actions(state)
    for head in HEADS:
        act = moves.get(head)
        if act not in hard[head]:
            return False, f"Illegal {head} action {act!r} (allowed: {hard[head]})"

    free_pop = int(state.get("freePop", max(0, int(state.get("maxPopulation", 5)) - int(state.get("currentPopulation", 0)))))
    if moves["production"] == "BUILD_HOUSE" and free_pop > 2:
        return False, f"Sanity check failed: BUILD_HOUSE proposed with freePop={free_pop} > 2."

    phase = str(state.get("phase", ""))
    army_ratio = float(state.get("armyRatio", 1.0))
    if phase == "UNDER_ATTACK" and army_ratio < 0.8 and moves["production"] == "UPGRADE_TC_T2":
        return False, "Sanity check failed: UPGRADE_TC_T2 proposed while critically outnumbered under attack."

    if moves["army"] == "ATTACK_ARMY" and int(state.get("enemyMilitaryCount", 0)) <= 0:
        return False, "Sanity check failed: ATTACK_ARMY with 0 visible enemy military."
    if moves["army"] == "ATTACK_BUILDINGS" and int(state.get("enemyBuildingsVisible", 0)) <= 0:
        return False, "Sanity check failed: ATTACK_BUILDINGS with 0 visible enemy buildings."
    if moves["army"] == "RAID_ECONOMY" and int(state.get("enemyVillagersVisible", 0)) <= 0:
        return False, "Sanity check failed: RAID_ECONOMY with 0 visible enemy workers."

    return True, None


def query_ollama_teacher(
    prompt: str,
    *,
    model: str = "llama3.1:8b",
    host: str | None = None,
    timeout: float = 60.0,
) -> str:
    base = (host or os.environ.get("OLLAMA_HOST") or "http://127.0.0.1:11434").rstrip("/")
    payload = {
        "model": model,
        "stream": False,
        "format": "json",
        "options": {"temperature": 0},
        "messages": [
            {"role": "system", "content": "Return ONLY valid JSON with keys production, workers, army, note."},
            {"role": "user", "content": prompt},
        ],
    }
    with httpx.Client(timeout=timeout) as client:
        resp = client.post(f"{base}/api/chat", json=payload)
        resp.raise_for_status()
        data = resp.json()
    return str(((data.get("message") or {}).get("content")) or "")


def _dry_run_teacher(state: Mapping[str, Any], legal_mask: Mapping[str, list[str]]) -> str:
    """Deterministic teacher used for `--dry-run` and offline unit tests."""
    prod = legal_mask["production"][0]
    if state.get("needsHouse") and "BUILD_HOUSE" in legal_mask["production"]:
        prod = "BUILD_HOUSE"
    elif state.get("needsFarm") and "BUILD_FARM" in legal_mask["production"]:
        prod = "BUILD_FARM"
    elif state.get("phase") == "UNDER_ATTACK" and state.get("enemyHasCavalry") and "TRAIN_SPEARMAN" in legal_mask["production"]:
        prod = "TRAIN_SPEARMAN"
    elif "UPGRADE_TC_T2" in legal_mask["production"]:
        prod = "UPGRADE_TC_T2"
    elif "TRAIN_WORKER" in legal_mask["production"]:
        prod = "TRAIN_WORKER"

    work = legal_mask["workers"][0]
    low = str(state.get("lowestResource", "Wood"))
    if low == "Gold" and "GATHER_GOLD" in legal_mask["workers"]:
        work = "GATHER_GOLD"
    elif low == "Food" and "GATHER_FOOD_FARM" in legal_mask["workers"]:
        work = "GATHER_FOOD_FARM"
    elif low == "Iron" and "GATHER_IRON" in legal_mask["workers"]:
        work = "GATHER_IRON"
    elif "GATHER_WOOD" in legal_mask["workers"]:
        work = "GATHER_WOOD"

    army = legal_mask["army"][0]
    phase = str(state.get("phase", "EXPAND"))
    if phase == "UNDER_ATTACK" and "DEFEND_BASE" in legal_mask["army"]:
        army = "DEFEND_BASE"
    elif phase == "ENEMY_ARMY_DESTROYED" and "ATTACK_BUILDINGS" in legal_mask["army"]:
        army = "ATTACK_BUILDINGS"
    elif phase == "ARMY_ADVANTAGE" and "ATTACK_ARMY" in legal_mask["army"]:
        army = "ATTACK_ARMY"
    elif "SCOUT" in legal_mask["army"]:
        army = "SCOUT"

    return json.dumps(
        {
            "production": prod,
            "workers": work,
            "army": army,
            "note": f"Distilled {phase} decision: {prod}, {work}, {army}.",
        }
    )


def distill_dataset(
    *,
    limit: int = 100,
    output_path: Path = DEFAULT_DISTILLED_PATH,
    model: str = "llama3.1:8b",
    ollama_host: str | None = None,
    dry_run: bool = False,
    teacher_fn: Callable[[str, Mapping[str, Any], Mapping[str, list[str]]], str] | None = None,
    seed: int = 2026,
    retrain: bool = False,
) -> dict[str, Any]:
    book = json.loads(MOVE_BOOK_PATH.read_text(encoding="utf-8"))
    scenarios = book["scenarios"]
    rng = random.Random(seed)

    accepted: list[dict[str, Any]] = []
    rejected = 0

    for i in range(limit):
        sc = scenarios[i % len(scenarios)]
        state = _sample_state(sc["ranges"], rng, i + 1)
        hard = hard_legal_actions(state)
        soft = soft_legal_actions(state, hard)
        prompt = build_distillation_prompt(state, soft)

        if teacher_fn is not None:
            raw = teacher_fn(prompt, state, soft)
        elif dry_run:
            raw = _dry_run_teacher(state, soft)
        else:
            raw = query_ollama_teacher(prompt, model=model, host=ollama_host)

        parsed = parse_teacher_response(raw)
        if parsed is None:
            rejected += 1
            continue

        moves = {h: parsed[h] for h in HEADS}
        ok, _err = validate_distilled_label(state, moves)
        if not ok:
            rejected += 1
            continue

        accepted.append(
            {
                "id": f"distilled-{i:04d}",
                "source": "llm_distilled",
                "teacher": "dry_run" if dry_run else model,
                "moves": moves,
                "note": parsed["note"] or f"LLM distilled ({state['phase']}): {moves}",
                "state": state,
            }
        )

    output_path.parent.mkdir(parents=True, exist_ok=True)
    with output_path.open("w", encoding="utf-8", newline="\n") as fh:
        for ex in accepted:
            fh.write(json.dumps(ex, ensure_ascii=False) + "\n")

    summary: dict[str, Any] = {
        "requested": limit,
        "accepted": len(accepted),
        "rejected": rejected,
        "output": str(output_path),
    }
    if retrain and accepted:
        _, ckpt, metrics = train_laya(data_dir=output_path.parent, model_dir=HERE)
        summary["retrained_checkpoint"] = str(ckpt)
        summary["train_metrics"] = metrics
    return summary


def main(argv: list[str] | None = None) -> None:
    parser = argparse.ArgumentParser(description="Offline LLM -> Laya RTS distillation pipeline.")
    parser.add_argument("--limit", type=int, default=100, help="Number of synthetic RTS states to label")
    parser.add_argument("--model", default="llama3.1:8b", help="Local Ollama model name")
    parser.add_argument("--ollama-host", default=None, help="Ollama host URL (default http://127.0.0.1:11434)")
    parser.add_argument("--output", type=Path, default=DEFAULT_DISTILLED_PATH)
    parser.add_argument("--dry-run", action="store_true", help="Use deterministic teacher instead of Ollama")
    parser.add_argument("--retrain", action="store_true", help="Retrain Laya LeJEPA encoder after distillation")
    args = parser.parse_args(argv)

    summary = distill_dataset(
        limit=args.limit,
        output_path=args.output,
        model=args.model,
        ollama_host=args.ollama_host,
        dry_run=args.dry_run,
        retrain=args.retrain,
    )
    print(json.dumps(summary, indent=2))


if __name__ == "__main__":
    main()
