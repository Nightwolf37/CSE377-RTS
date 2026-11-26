"""Sanitized CSE-377 Section 4.5 telemetry logger (ai/logs/turns.jsonl).

Automatically scrubs API keys, bearer tokens, secrets, and any forbidden
hidden-enemy / Fog-of-War keys before writing JSONL records to disk.
"""

from __future__ import annotations

import json
import os
import re
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Mapping

REPO_ROOT = Path(__file__).resolve().parents[2]
DEFAULT_TELEMETRY_LOG_PATH = REPO_ROOT / "ai" / "logs" / "turns.jsonl"

_SECRET_KEY_PATTERN = re.compile(
    r"(api[_-]?key|secret|token|password|passwd|authorization|auth[_-]?header|credential|private[_-]?key)",
    re.I,
)
_FORBIDDEN_FOW_KEY_PATTERN = re.compile(
    r"(hidden[_-]?enemy|unseen[_-]?enemy|fog[_-]?bypass|all[_-]?enemies[_-]?raw)",
    re.I,
)

_SECRET_VALUE_PATTERNS: tuple[re.Pattern[str], ...] = (
    re.compile(r"(Bearer\s+)[A-Za-z0-9._~+/=-]{6,}", re.I),
    re.compile(r"\b(sk-ant-[A-Za-z0-9_-]{8,})\b"),
    re.compile(r"\b(sk-[A-Za-z0-9_-]{12,})\b"),
    re.compile(r"\b(AIza[0-9A-Za-z_-]{16,})\b"),
    re.compile(r"\b(jev_[A-Za-z0-9_-]{8,})\b", re.I),
    re.compile(r"\b(ts_[A-Za-z0-9_-]{10,})\b", re.I),
    re.compile(
        r"((?:JEV_API_KEY|TYPESAFE_API_KEY|LLM_API_KEY|OPENAI_API_KEY|GEMINI_API_KEY|"
        r"ANTHROPIC_API_KEY|UNITY_BRIDGE_TOKEN)\s*[:=]\s*)([^\s,;\"']+)",
        re.I,
    ),
)


def scrub_text(text: str) -> str:
    """Redact API keys, bearer tokens, and secret assignments from free text."""
    cleaned = text
    cleaned = _SECRET_VALUE_PATTERNS[0].sub(r"\1[REDACTED]", cleaned)
    for pat in _SECRET_VALUE_PATTERNS[1:-1]:
        cleaned = pat.sub("[REDACTED]", cleaned)
    cleaned = _SECRET_VALUE_PATTERNS[-1].sub(r"\1[REDACTED]", cleaned)
    return cleaned


def sanitize_value(value: Any) -> Any:
    """Recursively scrub secrets and drop forbidden Fog-of-War keys from any JSON-like value."""
    if isinstance(value, str):
        return scrub_text(value)
    if isinstance(value, Mapping):
        out: dict[str, Any] = {}
        for raw_key, raw_val in value.items():
            key = str(raw_key)
            if _FORBIDDEN_FOW_KEY_PATTERN.search(key):
                continue
            if _SECRET_KEY_PATTERN.search(key):
                out[key] = "[REDACTED]"
                continue
            out[key] = sanitize_value(raw_val)
        return out
    if isinstance(value, (list, tuple)):
        return [sanitize_value(item) for item in value]
    return value


def utc_now_iso() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


class TelemetryLogger:
    """Append-only sanitized JSONL logger for CSE-377 AI Commander turns and HITL feedback."""

    def __init__(self, log_path: Path | str | None = None) -> None:
        env_path = os.environ.get("AI_TELEMETRY_LOG")
        if log_path is not None:
            self.log_path = Path(log_path)
        elif env_path and env_path.strip():
            self.log_path = Path(env_path.strip())
        else:
            self.log_path = DEFAULT_TELEMETRY_LOG_PATH

    def _append(self, record: Mapping[str, Any]) -> dict[str, Any]:
        sanitized = sanitize_value(dict(record))
        self.log_path.parent.mkdir(parents=True, exist_ok=True)
        line = json.dumps(sanitized, sort_keys=True, ensure_ascii=False)
        with self.log_path.open("a", encoding="utf-8", newline="\n") as fh:
            fh.write(line + "\n")
        return sanitized

    def log_turn(
        self,
        *,
        turn_id: str,
        prompt: str,
        llm_provider: str,
        jev_ms: float,
        mcp_ms: float,
        llm_ms: float,
        total_ms: float,
        jev_intent: str,
        jev_recommended_tools: list[str] | tuple[str, ...],
        actual_mcp_tools: list[str],
        escalation_action: str,
        guardrail_conf: float,
        intent_conf: float,
        posture: str | None,
        posture_conf: float | None,
        threat_urgency: float | None,
        escalated_to_llm: bool,
        guardrail_blocked: bool,
        guardrail_label: str,
        schema_valid: bool | None,
        repair_attempted: bool = False,
        validator_accepted: bool | None = None,
        hitl_decision: str | None = None,
        plan_id: str | None = None,
        extra: Mapping[str, Any] | None = None,
    ) -> dict[str, Any]:
        """Log a single commander turn containing all Section 4.5 metrics."""
        record: dict[str, Any] = {
            "event_type": "commander_turn",
            "turn_id": turn_id,
            "timestamp_utc": utc_now_iso(),
            "prompt_preview": prompt[:240],
            "llm_provider": llm_provider,
            "plan_id": plan_id,
            "latency_ms": {
                "jev_ms": round(float(jev_ms), 3),
                "mcp_ms": round(float(mcp_ms), 3),
                "llm_ms": round(float(llm_ms), 3),
                "total_ms": round(float(total_ms), 3),
            },
            "routing": {
                "jev_intent": jev_intent,
                "jev_recommended_tools": list(jev_recommended_tools),
                "actual_mcp_tools": list(actual_mcp_tools),
                "escalation_action": escalation_action,
            },
            "confidence": {
                "guardrail_conf": round(float(guardrail_conf), 6),
                "intent_conf": round(float(intent_conf), 6),
                "posture": posture,
                "posture_conf": round(float(posture_conf), 6) if posture_conf is not None else None,
                "threat_urgency": round(float(threat_urgency), 6) if threat_urgency is not None else None,
                "escalated_to_llm": bool(escalated_to_llm),
            },
            "safety": {
                "guardrail_blocked": bool(guardrail_blocked),
                "guardrail_label": guardrail_label,
                "schema_valid": schema_valid,
                "repair_attempted": bool(repair_attempted),
                "validator_accepted": validator_accepted,
                "hitl_decision": hitl_decision,
            },
        }
        if extra:
            record["extra"] = dict(extra)
        return self._append(record)

    def log_hitl_feedback(
        self,
        *,
        turn_id: str,
        hitl_decision: str,
        plan_id: str | None = None,
        validator_accepted: bool | None = None,
        validator_reason: str | None = None,
        execution_results: list[str] | None = None,
    ) -> dict[str, Any]:
        """Log player APPROVED/REJECTED HITL feedback and deterministic validator outcome."""
        decision_norm = hitl_decision.strip().upper()
        if decision_norm not in ("APPROVED", "REJECTED"):
            raise ValueError(f"hitl_decision must be 'APPROVED' or 'REJECTED', got {hitl_decision!r}.")

        record: dict[str, Any] = {
            "event_type": "hitl_feedback",
            "turn_id": turn_id,
            "plan_id": plan_id,
            "timestamp_utc": utc_now_iso(),
            "safety": {
                "hitl_decision": decision_norm,
                "validator_accepted": validator_accepted,
                "validator_reason": validator_reason,
                "execution_results": list(execution_results or []),
            },
        }
        return self._append(record)

    def read_records(self) -> list[dict[str, Any]]:
        """Read all logged JSONL entries (useful for tests and Phase 7 evaluation)."""
        if not self.log_path.is_file():
            return []
        records: list[dict[str, Any]] = []
        for line in self.log_path.read_text(encoding="utf-8").splitlines():
            line = line.strip()
            if line:
                records.append(json.loads(line))
        return records
