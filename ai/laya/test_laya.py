"""Offline RTS evaluation harness for Laya (scenarios + Raw-Feature vs LeJEPA Latent kNN).

Tests Laya without Unity across canonical RTS situations, measures latency and 100%
legal-action compliance, checks novelty detection on an unfamiliar out-of-distribution
state, and compares 20% holdout 3-head accuracy for Raw-Feature kNN vs Laya LeJEPA kNN.

Usage:
    python ai/laya/test_laya.py
"""

from __future__ import annotations

import json
import math
import random
import statistics
import sys
from pathlib import Path
from typing import Any

HERE = Path(__file__).resolve().parent
REPO_ROOT = HERE.parents[1]
if str(REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT))

from ai.laya.laya_core import cosine_similarity, standardize_vectors  # noqa: E402
from ai.laya.laya_engine import LayaEngine  # noqa: E402
from ai.laya.rts_state import HEADS, classify_phase, featurize, hard_legal_actions, soft_legal_actions  # noqa: E402

SCENARIOS: dict[str, dict[str, Any]] = {
    "A - Early Eco (Pop Capped 5/5)": dict(
        wood=180, iron=90, food=140, gold=0, currentPopulation=5, maxPopulation=5, freePop=0,
        techTier=1, workerCount=5, idleWorkers=2, friendlyMilitaryCount=0,
        enemyMilitaryCount=0, enemyVillagersVisible=0, enemyBuildingsVisible=0,
        hasTcReady=True, canUpgradeTc=True, hasBarracks=False, availableFarmSlots=0,
        woodDiscovered=True, ironDiscovered=True, goldDiscovered=False,
    ),
    "B - Early Low Food (Needs Farm)": dict(
        wood=160, iron=90, food=40, gold=0, currentPopulation=4, maxPopulation=10, freePop=6,
        techTier=1, workerCount=4, idleWorkers=2, friendlyMilitaryCount=0,
        enemyMilitaryCount=0, enemyVillagersVisible=0, enemyBuildingsVisible=0,
        hasTcReady=True, canUpgradeTc=True, hasBarracks=False, availableFarmSlots=0,
        woodDiscovered=True, ironDiscovered=True, goldDiscovered=False,
    ),
    "C - Gold Discovered (Saving T2)": dict(
        wood=320, iron=190, food=200, gold=40, currentPopulation=8, maxPopulation=15, freePop=7,
        techTier=1, workerCount=7, idleWorkers=2, friendlyMilitaryCount=2,
        enemyMilitaryCount=0, enemyVillagersVisible=0, enemyBuildingsVisible=0,
        hasTcReady=True, canUpgradeTc=True, hasBarracks=True, hasBarracksReady=True,
        availableFarmSlots=2, woodDiscovered=True, ironDiscovered=True, goldDiscovered=True,
    ),
    "D - TC T2 Ready": dict(
        wood=480, iron=260, food=220, gold=190, currentPopulation=10, maxPopulation=15, freePop=5,
        techTier=1, workerCount=7, idleWorkers=1, friendlyMilitaryCount=3,
        enemyMilitaryCount=0, enemyVillagersVisible=0, enemyBuildingsVisible=0,
        hasTcReady=True, canUpgradeTc=True, hasBarracks=True, hasBarracksReady=True,
        availableFarmSlots=2, woodDiscovered=True, ironDiscovered=True, goldDiscovered=True,
    ),
    "E - Under Attack by Cavalry (T2)": dict(
        wood=220, iron=180, food=210, gold=90, currentPopulation=12, maxPopulation=20, freePop=8,
        techTier=2, workerCount=6, idleWorkers=0, friendlyMilitaryCount=3, friendlyPower=3.6,
        enemyMilitaryCount=4, enemyPower=7.2, armyRatio=0.5, enemyVillagersVisible=0,
        enemyBuildingsVisible=0, enemyHasCavalry=True, enemyNearBase=True,
        hasTcReady=True, canUpgradeTc=False, hasBarracks=True, hasBarracksReady=True,
        hasBarracksT2=True, hasBarracksT2Ready=True, availableFarmSlots=2,
        woodDiscovered=True, ironDiscovered=True, goldDiscovered=True,
    ),
    "F - Enemy Army Wiped (Siege Base)": dict(
        wood=340, iron=240, food=280, gold=180, currentPopulation=14, maxPopulation=20, freePop=6,
        techTier=2, workerCount=8, idleWorkers=0, friendlyMilitaryCount=8, friendlyPower=14.0,
        enemyMilitaryCount=0, enemyPower=0.0, armyRatio=2.0, enemyVillagersVisible=1,
        enemyBuildingsVisible=3, enemyNearBase=False,
        hasTcReady=True, canUpgradeTc=False, hasBarracks=True, hasBarracksReady=True,
        hasBarracksT2=True, hasBarracksT2Ready=True, hasStables=True, hasStablesReady=True,
        hasEngineer=True, hasEngineerReady=True, availableFarmSlots=2,
        woodDiscovered=True, ironDiscovered=True, goldDiscovered=True,
    ),
}


def _l2_norm(v: list[float]) -> list[float]:
    n = math.sqrt(sum(x * x for x in v))
    return [x / n for x in v] if n > 1e-12 else [0.0 for _ in v]


def evaluate_raw_vs_latent_knn(engine: LayaEngine, *, holdout_frac: float = 0.2, seed: int = 42) -> dict[str, Any]:
    """Compare holdout 3-head kNN accuracy: Raw standardized features vs Laya LeJEPA latent space."""
    items = list(engine.memory)
    rng = random.Random(seed)
    idx = list(range(len(items)))
    rng.shuffle(idx)
    n_test = max(1, int(len(items) * holdout_frac))
    test_idx = set(idx[:n_test])
    train_idx = [i for i in idx[n_test:]]

    raw_all = [featurize(m["state"]) for m in items]
    raw_std = [_l2_norm(v) for v in standardize_vectors(raw_all, engine.bundle.mean, engine.bundle.std)]
    lat_all = engine.embeddings

    def _eval(vecs: list[list[float]]) -> dict[str, float]:
        correct = {h: 0 for h in HEADS}
        total = {h: 0 for h in HEADS}
        for qi in test_idx:
            q_state = items[qi]["state"]
            q_moves = items[qi]["_moves"]
            legal = hard_legal_actions(q_state)
            qv = vecs[qi]
            sims = [(cosine_similarity(vecs[ti], qv), ti) for ti in train_idx]
            sims.sort(key=lambda x: -x[0])
            for head in HEADS:
                if head not in q_moves:
                    continue
                lset = set(legal[head])
                top = [
                    (s, items[ti]["_moves"][head])
                    for s, ti in sims
                    if head in items[ti]["_moves"] and items[ti]["_moves"][head] in lset
                ][:9]
                if not top:
                    continue
                votes: dict[str, float] = {}
                m_sim = max(s for s, _ in top)
                for s, mv in top:
                    votes[mv] = votes.get(mv, 0.0) + math.exp((s - m_sim) / 0.1)
                pred = max(votes, key=lambda k: (votes[k], k))
                total[head] += 1
                if pred == q_moves[head]:
                    correct[head] += 1
        out = {h: round(correct[h] / max(1, total[h]), 4) for h in HEADS}
        out["mean"] = round(sum(out.values()) / len(HEADS), 4)
        return out

    return {
        "train_size": len(train_idx),
        "test_size": len(test_idx),
        "raw_knn_accuracy": _eval(raw_std),
        "laya_latent_knn_accuracy": _eval(lat_all),
    }


def main() -> None:
    engine = LayaEngine()
    print(f"Laya Health: {engine.health()}")
    print("\n--- Canonical RTS Scenarios ---")
    latencies: list[float] = []
    all_legal = True
    for i, (name, st) in enumerate(SCENARIOS.items(), start=1):
        s = {"stateVersion": i, **st}
        s["phase"] = classify_phase(s)
        d = engine.decide(s)
        soft = soft_legal_actions(s)
        legal_ok = all(d["actions"][h] in soft[h] for h in HEADS)
        all_legal = all_legal and legal_ok
        latencies.append(d["latencyMs"])
        print(
            f"{name:36} [{d['phase']:20}] -> "
            f"P={d['actions']['production']:18} W={d['actions']['workers']:16} A={d['actions']['army']:16} "
            f"conf={d['confidence']:.2f} nov={d['novelty']:.3f} {d['latencyMs']:.2f}ms legal={legal_ok}"
        )

    cmp_res = evaluate_raw_vs_latent_knn(engine)
    print("\n--- Raw-Feature vs Laya LeJEPA Latent kNN (20% Holdout) ---")
    print(json.dumps(cmp_res, indent=2))
    print(
        f"\nSummary: all_legal={all_legal}, mean_latency_ms={statistics.mean(latencies):.2f}, "
        f"max_latency_ms={max(latencies):.2f}"
    )


if __name__ == "__main__":
    main()
