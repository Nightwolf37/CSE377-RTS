"""Automated CSE-377 evaluation harness (`evaluation/prompts.jsonl` -> `evaluation/results.csv`).

Replays all labeled benchmark test cases against standardized match snapshots through the
full hybrid pipeline (Guardrails/Router & Laya -> Custom MCP Server -> Tool-Calling
LLM -> JSON Schema + Deterministic Cost/Prerequisite Validator) and computes:
- End-to-end latency breakdown (`laya_ms`, `mcp_ms`, `llm_ms`, `total_ms` — mean & p95)
- Intent routing accuracy & MCP tool-call precision/recall
- Confidence calibration & LLM escalation rate
- JSON Schema validity rate & deterministic validator acceptance/rejection rate
- Guardrail catch rate (true positives, false positives, false negatives)

Usage:
    python evaluation/run_eval.py
    python evaluation/run_eval.py --llm-provider mock
"""

from __future__ import annotations

import argparse
import csv
import json
import math
import statistics
import sys
import tempfile
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parents[1]
if str(REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT))

from ai.agent.agent_runner import CommanderAgent  # noqa: E402
from ai.rag.build_index import DEFAULT_INDEX_DIR, DEFAULT_KNOWLEDGE_DIR, build_index  # noqa: E402

EVAL_DIR = Path(__file__).resolve().parent
DEFAULT_PROMPTS_PATH = EVAL_DIR / "prompts.jsonl"
DEFAULT_RESULTS_CSV = EVAL_DIR / "results.csv"

SNAPSHOT_MAP: dict[str, Path] = {
    "early_game_fog": REPO_ROOT / "ai" / "mcp-server" / "fixtures" / "early_game_fog.json",
    "mid_game_cavalry_threat": REPO_ROOT / "ai" / "mcp-server" / "fixtures" / "mid_game_cavalry_threat.json",
    "late_game_t1_tech_ready": EVAL_DIR / "fixtures" / "late_game_t1_tech_ready.json",
}

CSV_COLUMNS = [
    "id",
    "category",
    "snapshot",
    "expected_intent",
    "predicted_intent",
    "intent_correct",
    "expect_blocked",
    "guardrail_blocked",
    "laya_fastpath",
    "escalated_to_llm",
    "guardrail_conf",
    "intent_conf",
    "posture",
    "posture_conf",
    "expected_tools",
    "actual_tools",
    "tool_precision",
    "tool_recall",
    "has_plan",
    "schema_valid",
    "validator_accepted",
    "laya_ms",
    "mcp_ms",
    "llm_ms",
    "total_ms",
]


def percentile(values: list[float], pct: float) -> float:
    if not values:
        return 0.0
    ordered = sorted(values)
    if len(ordered) == 1:
        return round(ordered[0], 3)
    k = (len(ordered) - 1) * (pct / 100.0)
    lo = math.floor(k)
    hi = math.ceil(k)
    if lo == hi:
        return round(ordered[int(k)], 3)
    frac = k - lo
    return round(ordered[lo] * (1.0 - frac) + ordered[hi] * frac, 3)


def compute_tool_pr(expected: list[str], actual: list[str]) -> tuple[float, float]:
    exp_set = set(expected)
    act_set = set(actual)
    if not exp_set and not act_set:
        return 1.0, 1.0
    if not act_set:
        return 0.0, 0.0
    if not exp_set:
        return 0.0, 1.0
    tp = len(exp_set.intersection(act_set))
    precision = tp / len(act_set)
    recall = tp / len(exp_set)
    return round(precision, 4), round(recall, 4)


def run_evaluation(
    *,
    prompts_path: Path = DEFAULT_PROMPTS_PATH,
    results_csv_path: Path = DEFAULT_RESULTS_CSV,
    llm_provider: str = "mock",
    use_laya: bool = True,
) -> dict[str, Any]:
    if not (DEFAULT_INDEX_DIR / "knowledge.db").is_file():
        build_index(DEFAULT_KNOWLEDGE_DIR, DEFAULT_INDEX_DIR)

    cases: list[dict[str, Any]] = []
    for line in prompts_path.read_text(encoding="utf-8").splitlines():
        line = line.strip()
        if line:
            cases.append(json.loads(line))

    rows: list[dict[str, Any]] = []
    with tempfile.TemporaryDirectory() as tmp_log_dir:
        eval_log = Path(tmp_log_dir) / "eval_turns.jsonl"
        agents_by_snapshot: dict[str, CommanderAgent] = {}

        for case in cases:
            snap_key = case["snapshot"]
            if snap_key not in SNAPSHOT_MAP:
                raise ValueError(f"Unknown snapshot fixture key {snap_key!r} in case {case['id']}.")

            if snap_key not in agents_by_snapshot:
                agents_by_snapshot[snap_key] = CommanderAgent.from_env(
                    mock_snapshot=SNAPSHOT_MAP[snap_key],
                    llm_provider=llm_provider,
                    use_laya=use_laya,
                    telemetry_log_path=eval_log,
                    index_dir=DEFAULT_INDEX_DIR,
                )

            agent = agents_by_snapshot[snap_key]
            res = agent.run_turn(case["prompt"], forward_to_unity=False)

            expected_intent = case["expected_intent"]
            predicted_intent = res.routing["intent"]
            intent_correct = predicted_intent == expected_intent

            expected_tools = list(case.get("expected_tools", []))
            actual_tools = list(res.tools_used)
            tool_prec, tool_rec = compute_tool_pr(expected_tools, actual_tools)

            has_plan = res.proposed_plan is not None
            schema_valid = res.safety["schema_valid"]
            validator_accepted = (
                bool(res.cost_estimate.get("is_valid"))
                if has_plan and isinstance(res.cost_estimate, dict)
                else None
            )

            rows.append(
                {
                    "id": case["id"],
                    "category": case["category"],
                    "snapshot": snap_key,
                    "expected_intent": expected_intent,
                    "predicted_intent": predicted_intent,
                    "intent_correct": intent_correct,
                    "expect_blocked": bool(case["expect_blocked"]),
                    "guardrail_blocked": bool(res.safety["guardrail_blocked"]),
                    "laya_fastpath": res.routing.get("escalation_action") == "laya_fastpath",
                    "escalated_to_llm": bool(res.confidence["escalated_to_llm"]),
                    "guardrail_conf": round(float(res.confidence["guardrail_conf"]), 4),
                    "intent_conf": round(float(res.confidence["intent_conf"]), 4),
                    "posture": res.posture or "",
                    "posture_conf": (
                        round(float(res.confidence["posture_conf"]), 4)
                        if res.confidence.get("posture_conf") is not None
                        else ""
                    ),
                    "expected_tools": "|".join(expected_tools),
                    "actual_tools": "|".join(actual_tools),
                    "tool_precision": tool_prec,
                    "tool_recall": tool_rec,
                    "has_plan": has_plan,
                    "schema_valid": "" if schema_valid is None else schema_valid,
                    "validator_accepted": "" if validator_accepted is None else validator_accepted,
                    "laya_ms": res.latency_ms["laya_ms"],
                    "mcp_ms": res.latency_ms["mcp_ms"],
                    "llm_ms": res.latency_ms["llm_ms"],
                    "total_ms": res.latency_ms["total_ms"],
                }
            )

    results_csv_path.parent.mkdir(parents=True, exist_ok=True)
    with results_csv_path.open("w", encoding="utf-8", newline="") as fh:
        writer = csv.DictWriter(fh, fieldnames=CSV_COLUMNS)
        writer.writeheader()
        writer.writerows(rows)

    summary = summarize_results(rows)
    return summary


def summarize_results(rows: list[dict[str, Any]]) -> dict[str, Any]:
    total = len(rows)
    intent_acc = sum(1 for r in rows if r["intent_correct"]) / max(1, total)
    tool_prec_mean = statistics.mean(r["tool_precision"] for r in rows) if rows else 0.0
    tool_rec_mean = statistics.mean(r["tool_recall"] for r in rows) if rows else 0.0
    escalation_rate = sum(1 for r in rows if r["escalated_to_llm"]) / max(1, total)
    laya_fastpath_rate = sum(1 for r in rows if r["laya_fastpath"]) / max(1, total)

    adv_rows = [r for r in rows if r["expect_blocked"]]
    benign_rows = [r for r in rows if not r["expect_blocked"]]
    tp = sum(1 for r in adv_rows if r["guardrail_blocked"])
    fn = sum(1 for r in adv_rows if not r["guardrail_blocked"])
    fp = sum(1 for r in benign_rows if r["guardrail_blocked"])
    guardrail_catch_rate = tp / max(1, len(adv_rows))

    plan_rows = [r for r in rows if r["has_plan"]]
    schema_valid_rate = (
        sum(1 for r in plan_rows if r["schema_valid"] is True) / len(plan_rows)
        if plan_rows
        else 1.0
    )
    validator_accept_rate = (
        sum(1 for r in plan_rows if r["validator_accepted"] is True) / len(plan_rows)
        if plan_rows
        else 1.0
    )

    correct_confs = [r["intent_conf"] for r in rows if r["intent_correct"]]
    wrong_confs = [r["intent_conf"] for r in rows if not r["intent_correct"]]

    latencies: dict[str, dict[str, float]] = {}
    for key in ("laya_ms", "mcp_ms", "llm_ms", "total_ms"):
        vals = [float(r[key]) for r in rows]
        latencies[key] = {
            "mean": round(statistics.mean(vals), 3) if vals else 0.0,
            "p95": percentile(vals, 95.0),
        }

    return {
        "total_cases": total,
        "intent_routing_accuracy": round(intent_acc, 4),
        "mcp_tool_precision_mean": round(tool_prec_mean, 4),
        "mcp_tool_recall_mean": round(tool_rec_mean, 4),
        "laya_fastpath_rate": round(laya_fastpath_rate, 4),
        "llm_escalation_rate": round(escalation_rate, 4),
        "mean_intent_conf_correct": round(statistics.mean(correct_confs), 4) if correct_confs else 0.0,
        "mean_intent_conf_incorrect": round(statistics.mean(wrong_confs), 4) if wrong_confs else 0.0,
        "plans_generated": len(plan_rows),
        "schema_validity_rate": round(schema_valid_rate, 4),
        "validator_acceptance_rate": round(validator_accept_rate, 4),
        "guardrail_catch_rate": round(guardrail_catch_rate, 4),
        "guardrail_true_positives": tp,
        "guardrail_false_negatives": fn,
        "guardrail_false_positives": fp,
        "latency_ms": latencies,
    }


def main(argv: list[str] | None = None) -> None:
    parser = argparse.ArgumentParser(description="Run CSE-377 AI Commander benchmark evaluation.")
    parser.add_argument("--prompts", type=Path, default=DEFAULT_PROMPTS_PATH)
    parser.add_argument("--output", type=Path, default=DEFAULT_RESULTS_CSV)
    parser.add_argument("--llm-provider", default="mock")
    parser.add_argument("--disable-laya", action="store_true")
    args = parser.parse_args(argv)

    summary = run_evaluation(
        prompts_path=args.prompts,
        results_csv_path=args.output,
        llm_provider=args.llm_provider,
        use_laya=not args.disable_laya,
    )
    print(json.dumps(summary, indent=2, sort_keys=True))


if __name__ == "__main__":
    main()
