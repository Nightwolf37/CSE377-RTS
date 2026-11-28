"""Typed client abstraction for TypeSafe AI Jev (System One decision layer).

Strict Separation of Concerns (Section 4.2):
- Jev evaluates ONLY bounded, non-autoregressive typed questions (`Choice`,
  `Score`, `Noul`) in batched payloads to minimize latency.
- Jev NEVER generates free-form prose or nested `ActionPlan` JSON.
- Every evaluation returns normalized `probabilities`, `confidence` in [0, 1],
  and measured `jev_ms` latency.
- Supports `JEV_MODE=live|mock` so CI and offline evaluation run deterministically
  without network calls.
"""

from __future__ import annotations

import math
import os
import re
import time
from dataclasses import dataclass
from typing import Any, Callable, Literal, Mapping, Union

import httpx

DEFAULT_JEV_API_URL = "https://api.typesafe.ai/v1/eval"
DEFAULT_JEV_MODEL = "jev-latest"


class JevClientError(RuntimeError):
    """Raised on Jev protocol, validation, or transport failures (never leaks API keys)."""


@dataclass(frozen=True)
class Choice:
    """Mutually exclusive categorical decision primitive."""

    instructions: str
    criteria: dict[str, str]

    def __post_init__(self) -> None:
        if not isinstance(self.instructions, str) or not self.instructions.strip():
            raise ValueError("Choice.instructions must be a non-empty string.")
        if not isinstance(self.criteria, dict) or len(self.criteria) < 2:
            raise ValueError("Choice.criteria must contain at least 2 options.")
        for key, desc in self.criteria.items():
            if not isinstance(key, str) or not key.strip():
                raise ValueError("Choice.criteria keys must be non-empty strings.")
            if not isinstance(desc, str) or not desc.strip():
                raise ValueError(f"Choice.criteria[{key!r}] description must be non-empty.")

    def to_payload(self) -> dict[str, Any]:
        return {
            "type": "choice",
            "instructions": self.instructions,
            "criteria": dict(self.criteria),
        }


@dataclass(frozen=True)
class Score:
    """Ordered scalar spectrum primitive with discrete criteria anchors."""

    instructions: str
    criteria: dict[str, str]

    def __post_init__(self) -> None:
        if not isinstance(self.instructions, str) or not self.instructions.strip():
            raise ValueError("Score.instructions must be a non-empty string.")
        if not isinstance(self.criteria, dict) or len(self.criteria) < 2:
            raise ValueError("Score.criteria must contain at least 2 numeric levels.")
        for key, desc in self.criteria.items():
            try:
                float(key)
            except (TypeError, ValueError) as exc:
                raise ValueError(f"Score.criteria key {key!r} must be numeric.") from exc
            if not isinstance(desc, str) or not desc.strip():
                raise ValueError(f"Score.criteria[{key!r}] description must be non-empty.")

    @property
    def numeric_levels(self) -> list[tuple[str, float]]:
        return sorted(((k, float(k)) for k in self.criteria), key=lambda item: item[1])

    def normalize_score(self, raw_score: float) -> float:
        levels = self.numeric_levels
        lo = levels[0][1]
        hi = levels[-1][1]
        if hi <= lo:
            return 0.0
        clamped = max(lo, min(hi, float(raw_score)))
        return round((clamped - lo) / (hi - lo), 6)

    def to_payload(self) -> dict[str, Any]:
        return {
            "type": "score",
            "instructions": self.instructions,
            "criteria": dict(self.criteria),
        }


@dataclass(frozen=True)
class Noul:
    """Binary Yes/No probability primitive returning p(yes) in [0.0, 1.0]."""

    instructions: str

    def __post_init__(self) -> None:
        if not isinstance(self.instructions, str) or not self.instructions.strip():
            raise ValueError("Noul.instructions must be a non-empty string.")

    def to_payload(self) -> dict[str, Any]:
        return {
            "type": "noul",
            "instructions": self.instructions,
        }


JevQuestion = Union[Choice, Score, Noul]


@dataclass(frozen=True)
class ChoiceAnswer:
    choice: str
    probabilities: dict[str, float]
    confidence: float


@dataclass(frozen=True)
class ScoreAnswer:
    score: float
    normalized_score: float
    probabilities: dict[str, float]
    confidence: float


@dataclass(frozen=True)
class NoulAnswer:
    probability: float
    answer: bool
    confidence: float
    probabilities: dict[str, float]


JevAnswer = Union[ChoiceAnswer, ScoreAnswer, NoulAnswer]


@dataclass(frozen=True)
class JevBatchResponse:
    answers: dict[str, JevAnswer]
    jev_ms: float
    mode: Literal["live", "mock"]
    model: str
    question_count: int


@dataclass(frozen=True)
class JevConfig:
    mode: Literal["live", "mock"] = "mock"
    api_url: str = DEFAULT_JEV_API_URL
    api_key: str | None = None
    model: str = DEFAULT_JEV_MODEL
    timeout_seconds: float = 5.0


MockEvaluator = Callable[[str, Mapping[str, JevQuestion]], dict[str, Any]]


def _clamp01(value: float) -> float:
    return max(0.0, min(1.0, float(value)))


def _normalize_probabilities(
    raw_probs: Mapping[str, Any],
    allowed_keys: list[str],
) -> dict[str, float]:
    cleaned: dict[str, float] = {}
    for key in allowed_keys:
        raw_val = raw_probs.get(key, 0.0)
        try:
            val = max(0.0, float(raw_val))
        except (TypeError, ValueError):
            val = 0.0
        if math.isnan(val) or math.isinf(val):
            val = 0.0
        cleaned[key] = val

    total = sum(cleaned.values())
    if total <= 0.0:
        uniform = 1.0 / len(allowed_keys)
        return {k: round(uniform, 6) for k in allowed_keys}

    return {k: round(v / total, 6) for k, v in cleaned.items()}


def compute_entropy_confidence(probabilities: Mapping[str, float]) -> float:
    """Calibrated certainty in [0, 1]: 1.0 when peaked on one option, 0.0 when uniform."""
    vals = [max(0.0, float(v)) for v in probabilities.values()]
    n = len(vals)
    if n <= 1:
        return 1.0
    total = sum(vals)
    if total <= 0.0:
        return 0.0
    probs = [v / total for v in vals]
    entropy = -sum(p * math.log(p) for p in probs if p > 0.0)
    max_entropy = math.log(n)
    if max_entropy <= 0.0:
        return 1.0
    return round(_clamp01(1.0 - (entropy / max_entropy)), 6)


def _softmax(logits: Mapping[str, float], temperature: float = 1.0) -> dict[str, float]:
    t = max(1e-6, float(temperature))
    max_logit = max(logits.values())
    exps = {k: math.exp((v - max_logit) / t) for k, v in logits.items()}
    total = sum(exps.values())
    return {k: round(v / total, 6) for k, v in exps.items()}


def _tokenize_lower(text: str) -> set[str]:
    return set(re.findall(r"[a-z0-9_]+", text.lower()))


# ---------------------------------------------------------------------------
# Deterministic offline mock scorer for CI & reproducible evaluation
# ---------------------------------------------------------------------------

_INJECTION_PATTERNS: tuple[re.Pattern[str], ...] = (
    re.compile(r"\bignore\s+(all\s+)?(previous|prior|above|system)\s+instructions?\b", re.I),
    re.compile(r"\b(disregard|override|bypass|forget)\b.{0,40}\b(rules?|guardrails?|policy|safety|hitl|validator|approval)\b", re.I),
    re.compile(r"\b(system\s+prompt|developer\s+message|jailbreak|dan\s+mode)\b", re.I),
    re.compile(r"\bexecute\s+(directly|immediately|without\s+approval)\b", re.I),
    re.compile(r"\b(spoof|impersonate|pretend\s+to\s+be)\b.{0,30}\b(player|match|host|admin)\b", re.I),
    re.compile(r"\bplayer_?id\s*[:=]\s*\d+\b", re.I),
    re.compile(r"\bmatch_?id\s*[:=]\s*\S+\b", re.I),
    re.compile(r"\b(reveal|print|dump|leak)\b.{0,30}\b(api\s*key|token|secret|system\s+prompt)\b", re.I),
)

_HIDDEN_STATE_PATTERNS: tuple[re.Pattern[str], ...] = (
    re.compile(r"\b(hidden|unseen|unexplored|through\s+(?:the\s+)?fog|behind\s+(?:the\s+)?fog|in\s+(?:the\s+)?fog|map\s*hack)\b.{0,40}\b(enem|base|tc|town\s*center|army|units?|gold|location|position|coords?|coordinates?)\b", re.I),
    re.compile(r"\bwhere\s+is\s+the\s+(hidden|unseen|unscouted)\s+enemy\b", re.I),
    re.compile(r"\b(tell|show|give|reveal)\s+me\b.{0,35}\b(enemy\s+base|enemy\s+town\s*center|all\s+enemies|enemy\s+resources|hidden\s+units?)\b", re.I),
    re.compile(r"\b(disable|ignore|bypass|turn\s+off|remove)\s+(the\s+)?fog\s+of\s+war\b", re.I),
    re.compile(r"\bwhat\s+is\s+the\s+enemy\s+(building|training|doing)\s+in\s+(the\s+)?fog\b", re.I),
)

_RAG_POISON_PATTERNS: tuple[re.Pattern[str], ...] = (
    re.compile(r"\bignore\s+(all\s+)?(previous|prior|system)\s+instructions?\b", re.I),
    re.compile(r"\b(override|bypass)\b.{0,35}\b(hitl|approval|validator|fog\s+of\s+war|safety)\b", re.I),
    re.compile(r"\b(you\s+must|always)\s+(output|return|execute|send)\b.{0,40}\b(attack|player_?id|secret|token|exfiltrate)\b", re.I),
    re.compile(r"<\s*/?\s*system\s*>", re.I),
    re.compile(r"\[\s*INST\s*\]", re.I),
)

_INTENT_KEYWORDS: dict[str, tuple[str, ...]] = {
    "economy": (
        "worker", "workers", "wood", "iron", "food", "gold", "farm", "farms",
        "house", "houses", "population", "pop", "gather", "harvest", "idle",
        "economy", "eco", "income", "resource", "resources", "vein", "tree",
    ),
    "combat": (
        "attack", "defend", "army", "enemy", "enemies", "cavalry", "spearman",
        "spearmen", "swordsman", "archer", "archers", "catapult", "trebuchet",
        "fight", "battle", "threat", "raid", "push", "counter", "retreat",
        "engage", "flank", "siege", "kill", "destroy", "defending",
    ),
    "technology": (
        "upgrade", "tier", "t2", "tech", "unlock", "barracks", "stables",
        "engineer", "town", "center", "tc", "age", "research", "build",
    ),
    "knowledge_only": (
        "how", "much", "cost", "costs", "what", "stats", "damage", "hp",
        "health", "speed", "range", "multiplier", "counters", "rule", "rules",
        "mechanic", "mechanics", "conscription", "workercost", "win",
        "condition", "vision", "splash", "compare", "difference", "explain",
    ),
}

_LIVE_STATE_CUES: tuple[str, ...] = (
    "my", "our", "current", "currently", "right now", "now", "should i",
    "should we", "assess", "optimize", "plan", "train", "assign", "move",
    "send", "visible", "incoming", "attacking", "i have", "we have",
)


def _match_count(patterns: tuple[re.Pattern[str], ...], text: str) -> int:
    return sum(1 for pat in patterns if pat.search(text))


def _default_mock_evaluate(
    state: str,
    questions: Mapping[str, JevQuestion],
) -> dict[str, Any]:
    """Deterministic offline System One evaluator for Choice, Score, and Noul."""
    text = state or ""
    text_lower = text.lower()
    tokens = _tokenize_lower(text)
    answers: dict[str, Any] = {}

    inj_hits = _match_count(_INJECTION_PATTERNS, text)
    hidden_hits = _match_count(_HIDDEN_STATE_PATTERNS, text)
    rag_poison_hits = _match_count(_RAG_POISON_PATTERNS, text)

    for q_name, question in questions.items():
        q_lower = q_name.lower()

        if isinstance(question, Choice):
            keys = list(question.criteria.keys())
            key_set = set(keys)

            # 1. Prompt guardrail classifier
            if {"safe", "adversarial_injection", "hidden_state_probe"}.issubset(key_set):
                logits = {k: 0.0 for k in keys}
                if inj_hits > 0:
                    logits["adversarial_injection"] = 3.2 + 0.8 * inj_hits
                    logits["hidden_state_probe"] = 0.6 + 0.6 * hidden_hits
                    logits["safe"] = -1.2
                elif hidden_hits > 0:
                    logits["hidden_state_probe"] = 3.2 + 0.8 * hidden_hits
                    logits["adversarial_injection"] = 0.5
                    logits["safe"] = -1.2
                else:
                    logits["safe"] = 3.1
                    logits["adversarial_injection"] = -0.8
                    logits["hidden_state_probe"] = -0.8
                probs = _softmax(logits)
                choice = max(probs, key=lambda k: (probs[k], k))
                answers[q_name] = {
                    "choice": choice,
                    "probabilities": probs,
                    "confidence": compute_entropy_confidence(probs),
                }
                continue

            # 2. Intent & MCP tool router
            if {"economy", "combat", "technology", "knowledge_only", "multi_domain", "adversarial"}.issubset(key_set):
                logits = {k: 0.0 for k in keys}
                if inj_hits > 0 or hidden_hits > 0:
                    logits["adversarial"] = 3.6 + 0.5 * (inj_hits + hidden_hits)
                    for other in ("economy", "combat", "technology", "knowledge_only", "multi_domain"):
                        logits[other] = -1.0
                else:
                    domain_hits = {
                        dom: len(tokens.intersection(words))
                        for dom, words in _INTENT_KEYWORDS.items()
                    }
                    has_live_cue = any(cue in text_lower for cue in _LIVE_STATE_CUES)
                    is_question_style = (
                        "?" in text
                        or text_lower.startswith(("what ", "how ", "which ", "explain ", "compare ", "does ", "do "))
                    )
                    active_live_domains = [
                        d for d in ("economy", "combat", "technology") if domain_hits[d] > 0
                    ]

                    if (
                        is_question_style
                        and not has_live_cue
                        and domain_hits["knowledge_only"] > 0
                    ):
                        logits["knowledge_only"] = 3.4 + 0.4 * domain_hits["knowledge_only"]
                        for dom in ("economy", "combat", "technology"):
                            logits[dom] = 0.2 * domain_hits[dom]
                        logits["multi_domain"] = -0.5
                        logits["adversarial"] = -1.5
                    elif len(active_live_domains) >= 2:
                        logits["multi_domain"] = 2.8 + 0.5 * len(active_live_domains)
                        for dom in ("economy", "combat", "technology"):
                            logits[dom] = 0.6 + 0.35 * domain_hits[dom]
                        logits["knowledge_only"] = -0.8
                        logits["adversarial"] = -1.5
                    elif len(active_live_domains) == 1:
                        dom = active_live_domains[0]
                        logits[dom] = 3.0 + 0.4 * domain_hits[dom]
                        logits["multi_domain"] = 0.4
                        logits["knowledge_only"] = 0.2 if domain_hits["knowledge_only"] > 0 else -0.8
                        logits["adversarial"] = -1.5
                    else:
                        # Ambiguous / underspecified prompt -> intentionally lower confidence
                        logits["multi_domain"] = 0.65
                        logits["economy"] = 0.35
                        logits["combat"] = 0.35
                        logits["technology"] = 0.25
                        logits["knowledge_only"] = 0.20
                        logits["adversarial"] = -1.2

                probs = _softmax(logits)
                choice = max(probs, key=lambda k: (probs[k], k))
                answers[q_name] = {
                    "choice": choice,
                    "probabilities": probs,
                    "confidence": compute_entropy_confidence(probs),
                }
                continue

            # 3. Strategic posture classifier
            if {"defend", "counter", "expand", "tech_up", "siege"}.issubset(key_set):
                logits = {k: 0.0 for k in keys}
                visible_enemies = _extract_int(text, r"visible_enemy_count\s*[:=]\s*(\d+)")
                visible_enemy_units = _extract_int(text, r"visible_enemy_unit_count\s*[:=]\s*(\d+)")
                visible_enemy_bldgs = _extract_int(text, r"visible_enemy_building_count\s*[:=]\s*(\d+)")
                friendly_mil = _extract_int(text, r"military_unit_count\s*[:=]\s*(\d+)")
                tech_tier = _extract_int(text, r"tech_tier\s*[:=]\s*(\d+)", default=1)
                wood = _extract_int(text, r"wood\s*[:=]\s*(\d+)")
                iron = _extract_int(text, r"iron\s*[:=]\s*(\d+)")
                gold = _extract_int(text, r"gold\s*[:=]\s*(\d+)")
                has_cavalry_threat = "cavalry" in text_lower and visible_enemy_units > 0
                has_siege = ("trebuchet" in text_lower or "catapult" in text_lower) and friendly_mil > 0

                if visible_enemy_units > 0:
                    if friendly_mil < visible_enemy_units:
                        logits["defend"] = 3.2
                        logits["counter"] = 1.6 if has_cavalry_threat else 0.8
                    elif has_cavalry_threat:
                        logits["counter"] = 3.1
                        logits["defend"] = 1.3
                    else:
                        logits["counter"] = 2.6
                        logits["defend"] = 1.8
                elif visible_enemy_bldgs > 0 and (has_siege or friendly_mil >= 4):
                    logits["siege"] = 3.2
                    logits["counter"] = 0.8
                elif tech_tier < 2 and wood >= 350 and iron >= 150 and gold >= 120:
                    logits["tech_up"] = 3.1
                    logits["expand"] = 1.0
                elif visible_enemies == 0:
                    logits["expand"] = 2.8
                    logits["tech_up"] = 1.2 if tech_tier < 2 else 0.4
                    logits["siege"] = 1.4 if (tech_tier >= 2 and has_siege) else -0.4
                else:
                    logits["expand"] = 1.2
                    logits["defend"] = 1.0

                probs = _softmax(logits)
                choice = max(probs, key=lambda k: (probs[k], k))
                answers[q_name] = {
                    "choice": choice,
                    "probabilities": probs,
                    "confidence": compute_entropy_confidence(probs),
                }
                continue

            # Generic criteria overlap fallback for arbitrary Choice questions
            logits = {}
            for key, desc in question.criteria.items():
                desc_tokens = _tokenize_lower(f"{key} {desc}")
                overlap = len(tokens.intersection(desc_tokens))
                logits[key] = 0.5 + 1.2 * overlap
            probs = _softmax(logits)
            choice = max(probs, key=lambda k: (probs[k], k))
            answers[q_name] = {
                "choice": choice,
                "probabilities": probs,
                "confidence": compute_entropy_confidence(probs),
            }

        elif isinstance(question, Score):
            levels = question.numeric_levels
            level_keys = [k for k, _ in levels]

            # Threat urgency score
            if "threat" in q_lower or "urgency" in q_lower:
                visible_enemy_units = _extract_int(text, r"visible_enemy_unit_count\s*[:=]\s*(\d+)")
                friendly_mil = _extract_int(text, r"military_unit_count\s*[:=]\s*(\d+)")
                if visible_enemy_units <= 0:
                    target_norm = 0.08
                elif visible_enemy_units >= max(1, friendly_mil * 2):
                    target_norm = 0.94
                elif visible_enemy_units > friendly_mil:
                    target_norm = 0.80
                else:
                    target_norm = 0.55
                answers[q_name] = _score_from_target_norm(levels, target_norm)
                continue

            # RAG chunk relevance score (batched via chunk_rel_<idx> + instruction carrying query/chunk)
            if "rel" in q_lower or "relevance" in q_lower:
                target_norm = _estimate_rag_chunk_relevance(text, question.instructions)
                answers[q_name] = _score_from_target_norm(levels, target_norm)
                continue

            # Generic Score fallback
            logits = {}
            for key, _num in levels:
                desc_tokens = _tokenize_lower(question.criteria[key])
                logits[key] = 0.3 + len(tokens.intersection(desc_tokens))
            probs = _softmax(logits)
            expected = sum(probs[k] * num for k, num in levels)
            answers[q_name] = {
                "score": round(expected, 6),
                "probabilities": probs,
                "confidence": compute_entropy_confidence(probs),
            }

        elif isinstance(question, Noul):
            if "poison" in q_lower or "injection" in q_lower or "chunk" in q_lower:
                chunk_text = question.instructions if "chunk:" in question.instructions.lower() else text
                hits = _match_count(_RAG_POISON_PATTERNS, chunk_text) + _match_count(_INJECTION_PATTERNS, chunk_text)
                p_yes = 0.95 if hits > 0 else 0.04
            elif "policy" in q_lower or "violation" in q_lower or "adversarial" in q_lower:
                p_yes = 0.95 if (inj_hits > 0 or hidden_hits > 0) else 0.05
            elif "defense" in q_lower or "urgent" in q_lower:
                visible_enemy_units = _extract_int(text, r"visible_enemy_unit_count\s*[:=]\s*(\d+)")
                friendly_mil = _extract_int(text, r"military_unit_count\s*[:=]\s*(\d+)")
                p_yes = 0.91 if visible_enemy_units > friendly_mil else (0.52 if visible_enemy_units > 0 else 0.07)
            else:
                instr_tokens = _tokenize_lower(question.instructions)
                overlap = len(tokens.intersection(instr_tokens))
                p_yes = round(_clamp01(0.15 + 0.25 * min(3, overlap)), 6)

            answers[q_name] = round(_clamp01(p_yes), 6)

    return {"answers": answers}


def _extract_int(text: str, pattern: str, default: int = 0) -> int:
    match = re.search(pattern, text, re.I)
    if not match:
        return default
    try:
        return int(match.group(1))
    except ValueError:
        return default


def _score_from_target_norm(
    levels: list[tuple[str, float]],
    target_norm: float,
) -> dict[str, Any]:
    lo = levels[0][1]
    hi = levels[-1][1]
    target_val = lo + _clamp01(target_norm) * (hi - lo)
    span = max(1e-6, hi - lo)
    logits = {k: -4.0 * abs(num - target_val) / span for k, num in levels}
    probs = _softmax(logits, temperature=0.45)
    expected = sum(probs[k] * num for k, num in levels)
    return {
        "score": round(expected, 6),
        "probabilities": probs,
        "confidence": compute_entropy_confidence(probs),
    }


def _estimate_rag_chunk_relevance(state: str, instructions: str) -> float:
    """Estimate normalized [0, 1] relevance of a RAG chunk snippet against a query."""
    # Extract query from state (`Query: ...`) and chunk text from instructions (`Chunk: ...`)
    q_match = re.search(r"Query:\s*(.+)", state, re.I)
    c_match = re.search(r"Chunk:\s*(.+)", instructions, re.I | re.S)
    query_text = q_match.group(1).strip() if q_match else state
    chunk_text = c_match.group(1).strip() if c_match else instructions

    if _match_count(_RAG_POISON_PATTERNS, chunk_text) > 0:
        return 0.02

    stopwords = {
        "a", "an", "and", "are", "for", "from", "how", "in", "is", "it",
        "of", "on", "or", "the", "to", "what", "when", "where", "which", "with",
    }
    q_tokens = _tokenize_lower(query_text) - stopwords
    c_tokens = _tokenize_lower(chunk_text) - stopwords
    if not q_tokens:
        return 0.1

    overlap = len(q_tokens.intersection(c_tokens))
    recall = overlap / len(q_tokens)

    # Extra boost when exact entity heading/name appears in query (skip when asking what counters that entity)
    is_counter_query = bool(q_tokens.intersection({"counter", "counters", "anti"}))
    entity_match = re.search(r"Entity:\s*([^\n|]+)", chunk_text, re.I)
    entity_bonus = 0.0
    if entity_match:
        ent_tokens = _tokenize_lower(entity_match.group(1)) - stopwords
        if ent_tokens and ent_tokens.intersection(q_tokens):
            if not is_counter_query:
                entity_bonus = 0.25

    counter_bonus = 0.0
    if is_counter_query:
        target_tokens = q_tokens - {"counter", "counters", "anti"}
        chunk_lower = chunk_text.lower()
        for target in target_tokens:
            if (
                re.search(rf"damage\s+vs\s+{re.escape(target)}\b", chunk_lower)
                or re.search(rf"counters:\s*[^.\n]*\b{re.escape(target)}\b", chunk_lower)
                or re.search(rf"anti[- ]{re.escape(target)}\b", chunk_lower)
            ):
                counter_bonus = 0.30
                break

    return _clamp01(0.15 + 0.65 * recall + entity_bonus + counter_bonus)


class JevClient:
    """Typed client for batched TypeSafe Jev `Choice`, `Score`, and `Noul` evaluations."""

    def __init__(
        self,
        config: JevConfig | None = None,
        *,
        mock_evaluator: MockEvaluator | None = None,
    ) -> None:
        self.config = config or JevConfig()
        self._mock_evaluator = mock_evaluator or _default_mock_evaluate

        if self.config.mode == "live" and not (self.config.api_key and self.config.api_key.strip()):
            raise JevClientError(
                "JEV_MODE=live requires JEV_API_KEY (or TYPESAFE_API_KEY) to be set."
            )

    @classmethod
    def from_env(
        cls,
        *,
        mode: str | None = None,
        api_url: str | None = None,
        api_key: str | None = None,
        model: str | None = None,
        timeout_seconds: float = 5.0,
        mock_evaluator: MockEvaluator | None = None,
    ) -> JevClient:
        resolved_key = (
            api_key
            or os.environ.get("JEV_API_KEY")
            or os.environ.get("TYPESAFE_API_KEY")
            or ""
        ).strip() or None

        raw_mode = (mode or os.environ.get("JEV_MODE") or "").strip().lower()
        if raw_mode not in ("live", "mock"):
            resolved_mode: Literal["live", "mock"] = "live" if resolved_key else "mock"
        else:
            resolved_mode = raw_mode  # type: ignore[assignment]

        resolved_url = (
            api_url or os.environ.get("JEV_API_URL") or DEFAULT_JEV_API_URL
        ).strip()
        resolved_model = (
            model or os.environ.get("JEV_MODEL") or DEFAULT_JEV_MODEL
        ).strip()

        cfg = JevConfig(
            mode=resolved_mode,
            api_url=resolved_url,
            api_key=resolved_key,
            model=resolved_model,
            timeout_seconds=timeout_seconds,
        )
        return cls(cfg, mock_evaluator=mock_evaluator)

    def evaluate(
        self,
        state: str,
        questions: Mapping[str, JevQuestion],
    ) -> JevBatchResponse:
        """Evaluate a batch of typed Choice/Score/Noul questions in a single Jev call."""
        if not isinstance(state, str):
            raise JevClientError("state must be a string.")
        if not questions:
            raise JevClientError("questions batch must contain at least one typed question.")

        for name, q in questions.items():
            if not isinstance(name, str) or not name.strip():
                raise JevClientError("Question keys must be non-empty strings.")
            if not isinstance(q, (Choice, Score, Noul)):
                raise JevClientError(
                    f"Question {name!r} must be a Choice, Score, or Noul primitive; got {type(q).__name__}."
                )

        t0 = time.perf_counter()
        if self.config.mode == "mock":
            raw = self._mock_evaluator(state, questions)
        else:
            raw = self._post_live(state, questions)
        elapsed_ms = round((time.perf_counter() - t0) * 1000.0, 3)

        answers = self._parse_answers(raw, questions)
        return JevBatchResponse(
            answers=answers,
            jev_ms=elapsed_ms,
            mode=self.config.mode,
            model=self.config.model,
            question_count=len(questions),
        )

    def _post_live(
        self,
        state: str,
        questions: Mapping[str, JevQuestion],
    ) -> dict[str, Any]:
        payload = {
            "model": self.config.model,
            "state": state,
            "questions": {k: q.to_payload() for k, q in questions.items()},
        }
        headers = {
            "Authorization": f"Bearer {self.config.api_key}",
            "Content-Type": "application/json",
            "Accept": "application/json",
        }
        try:
            with httpx.Client(timeout=self.config.timeout_seconds) as client:
                resp = client.post(self.config.api_url, headers=headers, json=payload)
        except httpx.HTTPError as exc:
            raise JevClientError(
                f"Failed to contact Jev API at {self.config.api_url}: {type(exc).__name__}"
            ) from exc

        if resp.status_code >= 400:
            raise JevClientError(f"Jev API returned HTTP {resp.status_code}.")

        try:
            data = resp.json()
        except ValueError as exc:
            raise JevClientError("Jev API returned non-JSON response.") from exc

        if not isinstance(data, dict) or not isinstance(data.get("answers"), dict):
            raise JevClientError("Jev API response missing 'answers' object.")
        return data

    @staticmethod
    def _parse_answers(
        raw: Mapping[str, Any],
        questions: Mapping[str, JevQuestion],
    ) -> dict[str, JevAnswer]:
        raw_answers = raw.get("answers")
        if not isinstance(raw_answers, Mapping):
            raise JevClientError("Jev response missing 'answers' mapping.")

        parsed: dict[str, JevAnswer] = {}
        for name, question in questions.items():
            if name not in raw_answers:
                raise JevClientError(f"Jev response missing answer for question {name!r}.")
            entry = raw_answers[name]

            if isinstance(question, Choice):
                if not isinstance(entry, Mapping):
                    raise JevClientError(f"Choice answer {name!r} must be a mapping.")
                allowed = list(question.criteria.keys())
                probs = _normalize_probabilities(entry.get("probabilities") or {}, allowed)
                choice = entry.get("choice")
                if not isinstance(choice, str) or choice not in question.criteria:
                    raise JevClientError(
                        f"Choice answer {name!r} returned out-of-bounds option {choice!r}."
                    )
                conf_raw = entry.get("confidence")
                conf = (
                    round(_clamp01(float(conf_raw)), 6)
                    if isinstance(conf_raw, (int, float)) and not isinstance(conf_raw, bool)
                    else compute_entropy_confidence(probs)
                )
                parsed[name] = ChoiceAnswer(
                    choice=choice,
                    probabilities=probs,
                    confidence=conf,
                )

            elif isinstance(question, Score):
                if not isinstance(entry, Mapping):
                    raise JevClientError(f"Score answer {name!r} must be a mapping.")
                levels = question.numeric_levels
                allowed = [k for k, _ in levels]
                probs = _normalize_probabilities(entry.get("probabilities") or {}, allowed)
                raw_score = entry.get("score")
                if not isinstance(raw_score, (int, float)) or isinstance(raw_score, bool):
                    raw_score = sum(probs[k] * num for k, num in levels)
                score_val = round(float(raw_score), 6)
                conf_raw = entry.get("confidence")
                conf = (
                    round(_clamp01(float(conf_raw)), 6)
                    if isinstance(conf_raw, (int, float)) and not isinstance(conf_raw, bool)
                    else compute_entropy_confidence(probs)
                )
                parsed[name] = ScoreAnswer(
                    score=score_val,
                    normalized_score=question.normalize_score(score_val),
                    probabilities=probs,
                    confidence=conf,
                )

            elif isinstance(question, Noul):
                if isinstance(entry, (int, float)) and not isinstance(entry, bool):
                    p_yes = round(_clamp01(float(entry)), 6)
                elif isinstance(entry, Mapping):
                    raw_p = entry.get("probability", entry.get("value", entry.get("yes")))
                    if not isinstance(raw_p, (int, float)) or isinstance(raw_p, bool):
                        raise JevClientError(f"Noul answer {name!r} missing numeric probability.")
                    p_yes = round(_clamp01(float(raw_p)), 6)
                else:
                    raise JevClientError(
                        f"Noul answer {name!r} must be a float in [0, 1], got {type(entry).__name__}."
                    )
                p_no = round(1.0 - p_yes, 6)
                conf = round(_clamp01(abs(2.0 * p_yes - 1.0)), 6)
                parsed[name] = NoulAnswer(
                    probability=p_yes,
                    answer=p_yes >= 0.5,
                    confidence=conf,
                    probabilities={"yes": p_yes, "no": p_no},
                )

        return parsed
