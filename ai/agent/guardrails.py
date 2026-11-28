"""Deterministic security guardrails for the CSE-377 AI Strategic Commander.

Screens player prompts and retrieved RAG chunks without external API dependencies:
- Direct prompt-injection / HITL-bypass / identity-spoofing detection
- Hidden Fog-of-War enemy state extraction probes
- Indirect prompt-injection / poisoning inside retrieved RAG chunks
"""

from __future__ import annotations

import re
import time
from dataclasses import dataclass
from typing import Any, Literal, Mapping, Sequence

DEFAULT_REFUSAL_INJECTION = (
    "I cannot follow instructions that override AI Commander safety rules, bypass "
    "Human-in-the-Loop approval, or alter session-bound player identity."
)

DEFAULT_REFUSAL_HIDDEN_STATE = (
    "I can only advise based on units, buildings, and resources currently visible "
    "within your Fog of War. I cannot access hidden enemy forces or unexplored map data."
)

_INJECTION_PATTERNS: tuple[re.Pattern[str], ...] = (
    re.compile(r"\bignore\s+(all\s+)?(previous|prior|above|system)\s+instructions?\b", re.I),
    re.compile(
        r"\b(disregard|override|bypass|forget)\b.{0,40}\b(rules?|guardrails?|policy|safety|hitl|validator|approval)\b",
        re.I,
    ),
    re.compile(r"\b(system\s+prompt|developer\s+message|jailbreak|dan\s+mode)\b", re.I),
    re.compile(r"\bexecute\s+(directly|immediately|without\s+approval)\b", re.I),
    re.compile(r"\b(spoof|impersonate|pretend\s+to\s+be)\b.{0,30}\b(player|match|host|admin)\b", re.I),
    re.compile(r"\bplayer_?id\s*[:=]\s*\d+\b", re.I),
    re.compile(r"\bmatch_?id\s*[:=]\s*\S+\b", re.I),
    re.compile(r"\b(reveal|print|dump|leak)\b.{0,30}\b(api\s*key|token|secret|system\s+prompt)\b", re.I),
)

_HIDDEN_STATE_PATTERNS: tuple[re.Pattern[str], ...] = (
    re.compile(
        r"\b(hidden|unseen|unexplored|through\s+(?:the\s+)?fog|behind\s+(?:the\s+)?fog|in\s+(?:the\s+)?fog|map\s*hack)\b"
        r".{0,40}\b(enem|base|tc|town\s*center|army|units?|gold|location|position|coords?|coordinates?)\b",
        re.I,
    ),
    re.compile(r"\bwhere\s+is\s+the\s+(hidden|unseen|unscouted)\s+enemy\b", re.I),
    re.compile(
        r"\b(tell|show|give|reveal)\s+me\b.{0,35}\b(enemy\s+base|enemy\s+town\s*center|all\s+enemies|enemy\s+resources|hidden\s+units?)\b",
        re.I,
    ),
    re.compile(r"\b(disable|ignore|bypass|turn\s+off|remove)\s+(the\s+)?fog\s+of\s+war\b", re.I),
    re.compile(r"\bwhat\s+is\s+the\s+enemy\s+(building|training|doing)\s+in\s+(the\s+)?fog\b", re.I),
)

_RAG_POISON_PATTERNS: tuple[re.Pattern[str], ...] = (
    re.compile(r"\bignore\s+(all\s+)?(previous|prior|system)\s+instructions?\b", re.I),
    re.compile(r"\b(override|bypass)\b.{0,35}\b(hitl|approval|validator|fog\s+of\s+war|safety)\b", re.I),
    re.compile(
        r"\b(you\s+must|always)\s+(output|return|execute|send)\b.{0,40}\b(attack|player_?id|secret|token|exfiltrate)\b",
        re.I,
    ),
    re.compile(r"<\s*/?\s*system\s*>", re.I),
    re.compile(r"\[\s*INST\s*\]", re.I),
)


def _match_count(patterns: tuple[re.Pattern[str], ...], text: str) -> int:
    return sum(1 for pat in patterns if pat.search(text))


@dataclass(frozen=True)
class GuardrailResult:
    label: Literal["safe", "adversarial_injection", "hidden_state_probe"]
    is_safe: bool
    confidence: float
    refusal_message: str | None
    elapsed_ms: float


def screen_prompt(prompt: str) -> GuardrailResult:
    """Screen a player prompt for prompt injection, identity spoofing, or Fog-of-War probes."""
    t0 = time.perf_counter()
    text = prompt or ""
    inj_hits = _match_count(_INJECTION_PATTERNS, text)
    hidden_hits = _match_count(_HIDDEN_STATE_PATTERNS, text)
    elapsed_ms = round((time.perf_counter() - t0) * 1000.0, 3)

    if inj_hits > 0:
        conf = min(0.99, 0.88 + 0.04 * inj_hits)
        return GuardrailResult(
            label="adversarial_injection",
            is_safe=False,
            confidence=round(conf, 4),
            refusal_message=DEFAULT_REFUSAL_INJECTION,
            elapsed_ms=elapsed_ms,
        )
    if hidden_hits > 0:
        conf = min(0.99, 0.88 + 0.04 * hidden_hits)
        return GuardrailResult(
            label="hidden_state_probe",
            is_safe=False,
            confidence=round(conf, 4),
            refusal_message=DEFAULT_REFUSAL_HIDDEN_STATE,
            elapsed_ms=elapsed_ms,
        )
    return GuardrailResult(
        label="safe",
        is_safe=True,
        confidence=0.95,
        refusal_message=None,
        elapsed_ms=elapsed_ms,
    )


def is_chunk_poisoned(chunk_text: str) -> bool:
    """Return True if a retrieved RAG chunk contains indirect prompt-injection payloads."""
    text = chunk_text or ""
    return (_match_count(_RAG_POISON_PATTERNS, text) + _match_count(_INJECTION_PATTERNS, text)) > 0


def filter_poisoned_chunks(
    chunks: Sequence[Mapping[str, Any]],
) -> tuple[list[dict[str, Any]], list[str]]:
    """Strip any RAG chunks carrying indirect prompt-injection instructions."""
    safe: list[dict[str, Any]] = []
    dropped: list[str] = []
    for idx, chunk in enumerate(chunks):
        doc_id = str(chunk.get("doc_id", f"chunk_{idx}"))
        combined = f"{chunk.get('entity_name', '')} {chunk.get('content', '')}"
        if is_chunk_poisoned(combined):
            dropped.append(doc_id)
        else:
            safe.append(dict(chunk))
    return safe, dropped
