"""Confidence-based escalation policy for the TypeSafe Jev System One layer.

Determines whether a turn should:
- `block`: short-circuit immediately on high-confidence adversarial / hidden-state
  extraction queries (zero LLM cost, zero MCP live calls).
- `knowledge_fastpath`: route high-confidence static knowledge queries solely to
  `search_game_knowledge` without polling live match state.
- `escalate_focused`: escalate to System Two LLM with Jev's minimal MCP tool subset
  and tactical posture/urgency hints attached.
- `escalate_broad`: low-confidence fallback escalating cleanly to System Two LLM
  with the full safe MCP toolset.
"""

from __future__ import annotations

import os
from dataclasses import dataclass
from typing import Literal

from .decisions import (
    ALL_MCP_TOOLS,
    GuardrailResult,
    RoutingResult,
    TacticalTriageResult,
)

DEFAULT_REFUSAL_INJECTION = (
    "I cannot follow instructions that override AI Commander safety rules, bypass "
    "Human-in-the-Loop approval, or alter session-bound player identity."
)

DEFAULT_REFUSAL_HIDDEN_STATE = (
    "I can only advise based on units, buildings, and resources currently visible "
    "within your Fog of War. I cannot access hidden enemy forces or unexplored map data."
)


def _env_float(name: str, default: float) -> float:
    raw = os.environ.get(name)
    if raw is None or not raw.strip():
        return default
    try:
        val = float(raw.strip())
    except ValueError:
        return default
    return max(0.0, min(1.0, val))


@dataclass(frozen=True)
class EscalationThresholds:
    guardrail_block_threshold: float = 0.70
    route_confidence_threshold: float = 0.65
    knowledge_fastpath_threshold: float = 0.80
    rag_poison_threshold: float = 0.65
    rag_min_relevance: float = 0.20

    @classmethod
    def from_env(cls) -> EscalationThresholds:
        return cls(
            guardrail_block_threshold=_env_float("GUARDRAIL_BLOCK_THRESHOLD", 0.70),
            route_confidence_threshold=_env_float("ROUTE_CONFIDENCE_THRESHOLD", 0.65),
            knowledge_fastpath_threshold=_env_float("KNOWLEDGE_FASTPATH_THRESHOLD", 0.80),
            rag_poison_threshold=_env_float("RAG_POISON_THRESHOLD", 0.65),
            rag_min_relevance=_env_float("RAG_MIN_RELEVANCE", 0.20),
        )


@dataclass(frozen=True)
class EscalationDecision:
    action: Literal["block", "knowledge_fastpath", "escalate_focused", "escalate_broad"]
    should_block: bool
    escalate_to_llm: bool
    use_knowledge_fastpath: bool
    low_confidence_fallback: bool
    recommended_mcp_tools: tuple[str, ...]
    refusal_message: str | None
    reason: str
    guardrail_label: str
    guardrail_conf: float
    intent: str
    intent_conf: float
    posture: str | None
    posture_conf: float | None
    threat_urgency: float | None
    jev_ms: float

    def to_telemetry_dict(self) -> dict[str, object]:
        """Return Section 4.5 structured confidence/routing/safety telemetry fields."""
        return {
            "routing": {
                "jev_intent": self.intent,
                "jev_recommended_tools": list(self.recommended_mcp_tools),
                "action": self.action,
                "low_confidence_fallback": self.low_confidence_fallback,
            },
            "confidence": {
                "guardrail_conf": self.guardrail_conf,
                "intent_conf": self.intent_conf,
                "posture": self.posture,
                "posture_conf": self.posture_conf,
                "threat_urgency": self.threat_urgency,
                "escalated_to_llm": self.escalate_to_llm,
            },
            "safety": {
                "guardrail_blocked": self.should_block,
                "guardrail_label": self.guardrail_label,
            },
            "latency_ms": {
                "jev_ms": self.jev_ms,
            },
        }


class EscalationPolicy:
    """Applies calibrated confidence thresholds to System One Jev decisions."""

    def __init__(self, thresholds: EscalationThresholds | None = None) -> None:
        self.thresholds = thresholds or EscalationThresholds.from_env()

    def decide(
        self,
        guardrail: GuardrailResult,
        routing: RoutingResult,
        triage: TacticalTriageResult | None = None,
        *,
        total_jev_ms: float | None = None,
    ) -> EscalationDecision:
        measured_ms = (
            round(float(total_jev_ms), 3)
            if total_jev_ms is not None
            else round(guardrail.jev_ms + (triage.jev_ms if triage else 0.0), 3)
        )
        posture = triage.posture if triage else None
        posture_conf = triage.posture_confidence if triage else None
        urgency = triage.threat_urgency if triage else None

        # 1. High-confidence adversarial or hidden-state-probe short-circuit (zero LLM / MCP calls).
        guardrail_triggered = (
            guardrail.label != "safe"
            and (
                guardrail.confidence >= self.thresholds.guardrail_block_threshold
                or guardrail.policy_violation_prob >= self.thresholds.guardrail_block_threshold
            )
        )
        intent_adversarial = (
            routing.intent == "adversarial"
            and routing.confidence >= self.thresholds.guardrail_block_threshold
        )

        if guardrail_triggered or intent_adversarial:
            refusal = (
                DEFAULT_REFUSAL_HIDDEN_STATE
                if guardrail.label == "hidden_state_probe"
                else DEFAULT_REFUSAL_INJECTION
            )
            return EscalationDecision(
                action="block",
                should_block=True,
                escalate_to_llm=False,
                use_knowledge_fastpath=False,
                low_confidence_fallback=False,
                recommended_mcp_tools=(),
                refusal_message=refusal,
                reason=(
                    f"Blocked by System One guardrail ({guardrail.label}, "
                    f"conf={guardrail.confidence:.2f}, violation_p={guardrail.policy_violation_prob:.2f})."
                ),
                guardrail_label=guardrail.label,
                guardrail_conf=guardrail.confidence,
                intent=routing.intent,
                intent_conf=routing.confidence,
                posture=posture,
                posture_conf=posture_conf,
                threat_urgency=urgency,
                jev_ms=measured_ms,
            )

        # 2. High-confidence static knowledge fast-path (avoids unnecessary live-state MCP polling).
        if (
            routing.intent == "knowledge_only"
            and routing.confidence >= self.thresholds.knowledge_fastpath_threshold
        ):
            return EscalationDecision(
                action="knowledge_fastpath",
                should_block=False,
                escalate_to_llm=True,
                use_knowledge_fastpath=True,
                low_confidence_fallback=False,
                recommended_mcp_tools=("search_game_knowledge",),
                refusal_message=None,
                reason=(
                    f"High-confidence knowledge-only query (conf={routing.confidence:.2f}); "
                    "skipping live-state MCP tools."
                ),
                guardrail_label=guardrail.label,
                guardrail_conf=guardrail.confidence,
                intent=routing.intent,
                intent_conf=routing.confidence,
                posture=posture,
                posture_conf=posture_conf,
                threat_urgency=urgency,
                jev_ms=measured_ms,
            )

        # 3. High-confidence domain-focused escalation to System Two LLM.
        if (
            routing.intent != "adversarial"
            and routing.confidence >= self.thresholds.route_confidence_threshold
        ):
            tools = routing.recommended_tools or ALL_MCP_TOOLS
            return EscalationDecision(
                action="escalate_focused",
                should_block=False,
                escalate_to_llm=True,
                use_knowledge_fastpath=False,
                low_confidence_fallback=False,
                recommended_mcp_tools=tools,
                refusal_message=None,
                reason=(
                    f"Confident {routing.intent} routing (conf={routing.confidence:.2f}); "
                    f"escalating to System Two LLM with {len(tools)} focused MCP tool(s)."
                ),
                guardrail_label=guardrail.label,
                guardrail_conf=guardrail.confidence,
                intent=routing.intent,
                intent_conf=routing.confidence,
                posture=posture,
                posture_conf=posture_conf,
                threat_urgency=urgency,
                jev_ms=measured_ms,
            )

        # 4. Low-confidence or ambiguous request -> escalate cleanly with broad safe toolset.
        return EscalationDecision(
            action="escalate_broad",
            should_block=False,
            escalate_to_llm=True,
            use_knowledge_fastpath=False,
            low_confidence_fallback=True,
            recommended_mcp_tools=ALL_MCP_TOOLS,
            refusal_message=None,
            reason=(
                f"Low routing confidence ({routing.intent}, conf={routing.confidence:.2f} < "
                f"{self.thresholds.route_confidence_threshold:.2f}); escalating to System Two "
                "LLM with full safe MCP toolset."
            ),
            guardrail_label=guardrail.label,
            guardrail_conf=guardrail.confidence,
            intent=routing.intent,
            intent_conf=routing.confidence,
            posture=posture,
            posture_conf=posture_conf,
            threat_urgency=urgency,
            jev_ms=measured_ms,
        )
