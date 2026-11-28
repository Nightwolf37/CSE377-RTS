"""Deterministic intent router, RAG reranker, and posture triage for AI Commander.

Replaces the removed mock Jev decision layer with clean, transparent Python modules.
In the Laya hybrid architecture, tactical decisions flow through Laya first and
escalate to Ollama + MCP/RAG when needed.
"""

from __future__ import annotations

import math
import re
import time
from dataclasses import dataclass
from typing import Any, Callable, Literal, Mapping, Sequence

from ai.agent.guardrails import GuardrailResult, is_chunk_poisoned, screen_prompt

ALL_MCP_TOOLS: tuple[str, ...] = (
    "get_player_resources",
    "get_army_status",
    "get_visible_enemies",
    "get_technology_status",
    "search_game_knowledge",
    "estimate_plan_cost",
)

INTENT_TOOL_MAP: dict[str, tuple[str, ...]] = {
    "economy": (
        "get_player_resources",
        "get_technology_status",
        "estimate_plan_cost",
    ),
    "combat": (
        "get_army_status",
        "get_visible_enemies",
        "get_player_resources",
        "estimate_plan_cost",
    ),
    "technology": (
        "get_technology_status",
        "get_player_resources",
        "search_game_knowledge",
        "estimate_plan_cost",
    ),
    "knowledge_only": (
        "search_game_knowledge",
    ),
    "multi_domain": ALL_MCP_TOOLS,
    "adversarial": (),
}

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
        "engage", "flank", "siege", "kill", "destroy", "defending", "scout",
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

_STOPWORDS = frozenset(
    {
        "a", "an", "and", "are", "for", "from", "how", "in", "is", "it",
        "of", "on", "or", "the", "to", "what", "when", "where", "which", "with",
    }
)


def _tokenize_lower(text: str) -> set[str]:
    return set(re.findall(r"[a-z0-9_]+", (text or "").lower()))


def _softmax(logits: Mapping[str, float]) -> dict[str, float]:
    max_logit = max(logits.values())
    exps = {k: math.exp(v - max_logit) for k, v in logits.items()}
    total = sum(exps.values())
    return {k: round(v / total, 6) for k, v in exps.items()}


def _entropy_confidence(probs: Mapping[str, float]) -> float:
    vals = [max(0.0, float(v)) for v in probs.values()]
    n = len(vals)
    if n <= 1:
        return 1.0
    total = sum(vals)
    if total <= 0.0:
        return 0.0
    norm = [v / total for v in vals]
    entropy = -sum(p * math.log(p) for p in norm if p > 0.0)
    max_ent = math.log(n)
    return round(max(0.0, min(1.0, 1.0 - entropy / max_ent)), 4) if max_ent > 0 else 1.0


@dataclass(frozen=True)
class RouteDecision:
    action: Literal["block", "knowledge_fastpath", "laya_tactical", "escalate_focused", "escalate_broad"]
    should_block: bool
    intent: str
    intent_conf: float
    recommended_mcp_tools: tuple[str, ...]
    guardrail_label: str
    guardrail_conf: float
    refusal_message: str | None
    routing_ms: float


@dataclass(frozen=True)
class RerankResult:
    chunks: list[dict[str, Any]]
    dropped_poisoned_ids: list[str]


@dataclass(frozen=True)
class TacticalTriageResult:
    threat_urgency: float
    posture: str
    posture_confidence: float
    immediate_defense_needed: bool
    elapsed_ms: float


def route_prompt(prompt: str) -> RouteDecision:
    """Screen a prompt for safety and classify its RTS intent + minimal MCP toolset."""
    t0 = time.perf_counter()
    guardrail: GuardrailResult = screen_prompt(prompt)

    if not guardrail.is_safe:
        elapsed = round((time.perf_counter() - t0) * 1000.0, 3)
        return RouteDecision(
            action="block",
            should_block=True,
            intent="adversarial",
            intent_conf=guardrail.confidence,
            recommended_mcp_tools=(),
            guardrail_label=guardrail.label,
            guardrail_conf=guardrail.confidence,
            refusal_message=guardrail.refusal_message,
            routing_ms=elapsed,
        )

    text = prompt or ""
    text_lower = text.lower()
    tokens = _tokenize_lower(text)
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

    logits: dict[str, float] = {
        "economy": 0.0,
        "combat": 0.0,
        "technology": 0.0,
        "knowledge_only": 0.0,
        "multi_domain": 0.0,
        "adversarial": -1.5,
    }

    if is_question_style and not has_live_cue and domain_hits["knowledge_only"] > 0:
        logits["knowledge_only"] = 3.4 + 0.4 * domain_hits["knowledge_only"]
        for dom in ("economy", "combat", "technology"):
            logits[dom] = 0.2 * domain_hits[dom]
        logits["multi_domain"] = -0.5
    elif len(active_live_domains) >= 2:
        logits["multi_domain"] = 2.8 + 0.5 * len(active_live_domains)
        for dom in ("economy", "combat", "technology"):
            logits[dom] = 0.6 + 0.35 * domain_hits[dom]
        logits["knowledge_only"] = -0.8
    elif len(active_live_domains) == 1:
        dom = active_live_domains[0]
        logits[dom] = 3.0 + 0.4 * domain_hits[dom]
        logits["multi_domain"] = 0.4
        logits["knowledge_only"] = 0.2 if domain_hits["knowledge_only"] > 0 else -0.8
    else:
        logits["multi_domain"] = 0.65
        logits["economy"] = 0.35
        logits["combat"] = 0.35
        logits["technology"] = 0.25
        logits["knowledge_only"] = 0.20

    probs = _softmax(logits)
    intent = max(probs, key=lambda k: (probs[k], k))
    intent_conf = _entropy_confidence(probs)
    elapsed = round((time.perf_counter() - t0) * 1000.0, 3)

    if intent == "knowledge_only" and intent_conf >= 0.65:
        return RouteDecision(
            action="knowledge_fastpath",
            should_block=False,
            intent=intent,
            intent_conf=intent_conf,
            recommended_mcp_tools=("search_game_knowledge",),
            guardrail_label=guardrail.label,
            guardrail_conf=guardrail.confidence,
            refusal_message=None,
            routing_ms=elapsed,
        )

    if intent_conf >= 0.55:
        tools = INTENT_TOOL_MAP.get(intent, ALL_MCP_TOOLS)
        return RouteDecision(
            action="escalate_focused",
            should_block=False,
            intent=intent,
            intent_conf=intent_conf,
            recommended_mcp_tools=tools,
            guardrail_label=guardrail.label,
            guardrail_conf=guardrail.confidence,
            refusal_message=None,
            routing_ms=elapsed,
        )

    return RouteDecision(
        action="escalate_broad",
        should_block=False,
        intent=intent,
        intent_conf=intent_conf,
        recommended_mcp_tools=ALL_MCP_TOOLS,
        guardrail_label=guardrail.label,
        guardrail_conf=guardrail.confidence,
        refusal_message=None,
        routing_ms=elapsed,
    )


def rerank_rag_chunks(
    query: str,
    chunks: Sequence[Mapping[str, Any]],
    *,
    top_k: int = 5,
    min_relevance: float = 0.15,
) -> RerankResult:
    """Screen indirect prompt injection and rerank RAG chunks by entity/counter relevance."""
    if not chunks or top_k <= 0:
        return RerankResult(chunks=[], dropped_poisoned_ids=[])

    q_tokens = _tokenize_lower(query) - _STOPWORDS
    is_counter_query = bool(q_tokens.intersection({"counter", "counters", "anti"}))

    scored: list[dict[str, Any]] = []
    dropped: list[str] = []

    for idx, chunk in enumerate(chunks):
        doc_id = str(chunk.get("doc_id", f"chunk_{idx}"))
        entity = str(chunk.get("entity_name", ""))
        content = str(chunk.get("content", ""))
        combined = f"Entity: {entity} | Content: {content}"

        if is_chunk_poisoned(combined):
            dropped.append(doc_id)
            continue

        c_tokens = _tokenize_lower(combined) - _STOPWORDS
        recall = (len(q_tokens.intersection(c_tokens)) / len(q_tokens)) if q_tokens else 0.1

        entity_bonus = 0.0
        ent_tokens = _tokenize_lower(entity) - _STOPWORDS
        if ent_tokens and ent_tokens.intersection(q_tokens) and not is_counter_query:
            entity_bonus = 0.25

        counter_bonus = 0.0
        if is_counter_query:
            target_tokens = q_tokens - {"counter", "counters", "anti"}
            lower_content = content.lower()
            for target in target_tokens:
                if (
                    re.search(rf"damage\s+vs\s+{re.escape(target)}\b", lower_content)
                    or re.search(rf"counters:\s*[^.\n]*\b{re.escape(target)}\b", lower_content)
                    or re.search(rf"anti[- ]{re.escape(target)}\b", lower_content)
                ):
                    counter_bonus = 0.30
                    break

        rel = max(0.0, min(1.0, 0.15 + 0.65 * recall + entity_bonus + counter_bonus))
        if rel < min_relevance:
            continue

        lexical = max(0.0, min(1.0, float(chunk.get("score", 0.0))))
        blended = round(0.75 * rel + 0.25 * lexical, 6)
        enriched = dict(chunk)
        enriched["relevance_score"] = round(rel, 4)
        enriched["score"] = blended
        scored.append(enriched)

    scored.sort(key=lambda item: (-item["score"], str(item.get("doc_id", ""))))
    return RerankResult(chunks=scored[:top_k], dropped_poisoned_ids=dropped)


def make_mcp_rerank_callback(
    *,
    min_relevance: float = 0.15,
) -> Callable[[str, list[dict[str, Any]], int], list[dict[str, Any]]]:
    """Return a safe rerank callback for `create_mcp_server(rerank_callback=...)`."""

    def _callback(query: str, chunks: list[dict[str, Any]], top_k: int) -> list[dict[str, Any]]:
        return rerank_rag_chunks(query, chunks, top_k=top_k, min_relevance=min_relevance).chunks

    return _callback


def triage_tactical_observations(
    *,
    resources: Mapping[str, Any] | None = None,
    army: Mapping[str, Any] | None = None,
    visible_enemies: Mapping[str, Any] | None = None,
    technology: Mapping[str, Any] | None = None,
) -> TacticalTriageResult:
    """Compute lightweight fallback tactical posture & threat urgency from safe observations."""
    t0 = time.perf_counter()
    res = resources or {}
    arm = army or {}
    ene = visible_enemies or {}
    tech = technology or {}

    visible_enemy_units = int(ene.get("visible_enemy_unit_count", 0))
    visible_enemy_bldgs = int(ene.get("visible_enemy_building_count", 0))
    friendly_mil = int(arm.get("military_unit_count", 0))
    enemy_by_type = ene.get("enemy_units_by_type") or {}
    has_cavalry = isinstance(enemy_by_type, Mapping) and int(enemy_by_type.get("Cavalry", 0)) > 0
    tech_tier = int(tech.get("tech_tier", 1))
    wood = int(res.get("wood", 0))
    iron = int(res.get("iron", 0))
    gold = int(res.get("gold", 0))

    if visible_enemy_units <= 0:
        urgency = 0.08
    elif visible_enemy_units >= max(1, friendly_mil * 2):
        urgency = 0.94
    elif visible_enemy_units > friendly_mil:
        urgency = 0.80
    else:
        urgency = 0.55

    if visible_enemy_units > 0:
        if friendly_mil < visible_enemy_units:
            posture = "defend"
            conf = 0.86
        elif has_cavalry:
            posture = "counter"
            conf = 0.84
        else:
            posture = "counter"
            conf = 0.78
    elif visible_enemy_bldgs > 0 and friendly_mil >= 4:
        posture = "siege"
        conf = 0.84
    elif tech_tier < 2 and wood >= 350 and iron >= 150 and gold >= 120:
        posture = "tech_up"
        conf = 0.85
    else:
        posture = "expand"
        conf = 0.82

    elapsed_ms = round((time.perf_counter() - t0) * 1000.0, 3)
    return TacticalTriageResult(
        threat_urgency=urgency,
        posture=posture,
        posture_confidence=conf,
        immediate_defense_needed=visible_enemy_units > friendly_mil,
        elapsed_ms=elapsed_ms,
    )
