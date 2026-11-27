# CSE-377 AI Strategic Commander — System Architecture

## 1. End-to-End Architecture Diagram

```mermaid
flowchart LR
    subgraph Unity["Unity 6 RTS Client (Singleplayer / Photon Host P0 / Client P1)"]
        UI["AiCommanderPanel.cs<br/>(Chat, Quick Chips, HITL APPROVE / REJECT)"]
        VAL["GameActionValidator.cs<br/>(LocalPlayerId Binding, EstimatePlanCost, ValidatePlan)"]
        VIS["VisibilityService.cs & AiSafeSnapshot.cs<br/>(Fail-Closed Fog-of-War Filter)"]
        BRIDGE["UnityAiBridgeServer.cs<br/>(127.0.0.1:8765, Bearer Auth, Read-Only/Dry-Run)"]
        ROUTER["RtsCommandRouter.cs<br/>(Unified Command Entry Point)"]
        PHOTON["Photon Fusion 2<br/>(Host Authority & State Sync)"]
    end

    subgraph PythonAI["Local Python AI Runtime (127.0.0.1)"]
        SVC["FastAPI Commander Service<br/>(ai/agent/service.py — 127.0.0.1:8766)"]
        RUNNER["CommanderAgent Orchestrator<br/>(ai/agent/agent_runner.py)"]
        JEV["TypeSafe Jev System One<br/>(ai/agent/jev/{client,decisions,policy}.py)"]
        LLM["System Two Tool-Calling LLM<br/>(ai/agent/llm_providers.py)"]
        MCP["Custom Python MCP Server<br/>(ai/mcp-server/server.py — 6 Discrete Tools)"]
        RAG["Offline Deterministic RAG Store<br/>(ai/rag/{build_index,retriever}.py — SQLite FTS5 + TF-IDF)"]
        TEL["Sanitized Telemetry Logger<br/>(ai/agent/telemetry.py -> ai/logs/turns.jsonl)"]
    end

    UI -- "POST /commander/query<br/>POST /commander/hitl-feedback" --> SVC
    SVC --> RUNNER
    RUNNER -- "1. Guardrail + Intent Routing<br/>4. Threat Triage & Posture" --> JEV
    RUNNER -- "2. Multi-Turn Tool Calling<br/>5. Bounded 1-Pass Schema Repair" --> LLM
    RUNNER -- "MCP Tool Calls" --> MCP
    MCP -- "GET /snapshot<br/>POST /estimate-cost" --> BRIDGE
    MCP -- "search_game_knowledge<br/>(+ Jev Rerank & Poison Filter)" --> RAG
    RAG -. "Jev Reranker" .-> JEV
    BRIDGE --> VIS
    BRIDGE --> VAL
    RUNNER --> TEL
    SVC -- "Explanation + Schema-Valid ActionPlan" --> UI
    UI -- "On APPROVE Only" --> VAL
    VAL -- "Authoritative Execution" --> ROUTER
    ROUTER --> PHOTON
```

---

## 2. Turn Execution Sequence

```mermaid
sequenceDiagram
    actor Player
    participant Panel as AiCommanderPanel (Unity)
    participant Service as FastAPI Service (8766)
    participant Jev as TypeSafe Jev (System One)
    participant MCP as Custom MCP Server (6 Tools)
    participant Bridge as UnityAiBridgeServer (8765)
    participant LLM as Tool-Calling LLM (System Two)
    participant Val as GameActionValidator -> RtsCommandRouter

    Player->>Panel: Enter prompt or click Quick Tactical Chip
    Panel->>Service: POST /commander/query (no player_id/match_id)
    Service->>Jev: Batched screen_and_route(prompt) [Choice + Noul + Choice]

    alt High-Confidence Adversarial or Hidden-State Probe
        Jev-->>Service: action="block" (0 LLM calls, 0 MCP calls)
        Service-->>Panel: Safe refusal + telemetry logged
    else Benign Strategic / Knowledge Query
        Jev-->>Service: Focused MCP tool subset + confidence
        loop Bounded Tool-Calling Loop (max 6 rounds)
            Service->>LLM: Generate with allowed MCP tool schemas
            LLM-->>Service: ToolCall(s) (live state, RAG, estimate_plan_cost)
            Service->>MCP: Invoke MCP tool(s) (server-bound player_id/match_id)
            MCP->>Bridge: GET /snapshot or POST /estimate-cost (Bearer Auth)
            Bridge-->>MCP: Fog-of-War-filtered JSON / PlanCostEstimate
            MCP-->>Service: Compact structured JSON (+ Jev RAG rerank)
        end
        opt Live State Observed
            Service->>Jev: Batched triage_tactical_state(safe summary)
            Jev-->>Service: threat_urgency + posture + posture_conf
        end
        Service->>Service: Validate ActionPlan vs action_plan.schema.json (<=1 repair pass)
        Service-->>Panel: Explanation + Posture/Latency + Schema-Valid ActionPlan
        Panel->>Panel: Display human-readable steps + live EstimatePlanCost preview

        alt Player Clicks REJECT
            Player->>Panel: REJECT
            Panel->>Service: POST /commander/hitl-feedback (REJECTED, 0 mutations)
        else Player Clicks APPROVE
            Player->>Panel: APPROVE
            Panel->>Val: ExecuteApprovedPlan(plan) [re-validates live state]
            Val-->>Panel: Executed via Photon Fusion 2 OR exact stale-state rejection
            Panel->>Service: POST /commander/hitl-feedback (APPROVED + validator_accepted)
        end
    end
```

---

## 3. Three-Layer Decision Hierarchy Rationale (`Code -> Jev -> LLM`)

Each layer is strictly scoped to what it performs best:

1. **Deterministic Code (Unity C# + Photon Fusion 2):**
   * Owns exact RTS rules, economy math, Fog-of-War visibility (`VisibilityService` + `AiSafeSnapshot`), `GameActionValidator` (resources, population, tech tier, `WorkerCost` conscription, placement overlap, Fog-of-War attack checks), `RtsCommandRouter`, and multiplayer host authority.
   * Never delegates deterministic math or state authority to an AI model.
2. **System One Decision Layer (TypeSafe Jev — `ai/agent/jev/`):**
   * Fast, non-autoregressive, bounded probabilistic judgments over fixed schemas (`Choice`, `Score`, `Noul`) batched into single calls (`jev_ms` latency tracked on every call).
   * Never generates free-form text or nested `ActionPlan` JSON.
   * Performs four specialized roles:
     * **Security Guardrails:** Pre-screens user prompts (`safe`, `adversarial_injection`, `hidden_state_probe`) and retrieved RAG chunks (indirect prompt-injection `Noul`).
     * **Intent & MCP Tool Routing:** Routes queries across `{economy, combat, technology, knowledge_only, multi_domain, adversarial}` to select the minimal MCP toolset and avoid unnecessary live-state polling on static knowledge queries.
     * **RAG Chunk Reranking:** Scores candidate RAG chunks (`Score` 0–3) and drops poisoned instructions before LLM context injection.
     * **Tactical Threat Triage & Posture Classification:** Computes `threat_urgency` (`0.0–1.0`) and `posture` (`defend`, `counter`, `expand`, `tech_up`, `siege`) strictly from Fog-of-War-safe summaries.
   * **Confidence-Based Escalation (`EscalationPolicy`):** Short-circuits high-confidence adversarial probes immediately, fast-paths confident static knowledge lookups, and escalates ambiguous/low-confidence requests cleanly to System Two with the full safe MCP toolset.
3. **System Two Reasoning Layer (Tool-Calling LLM + Custom MCP Server + Offline RAG):**
   * Performs open-ended strategic reasoning, multi-step MCP tool calling over the 6 discrete tools (`get_player_resources`, `get_army_status`, `get_visible_enemies`, `get_technology_status`, `estimate_plan_cost`, `search_game_knowledge`), natural-language explanation, and schema-valid `ActionPlan` JSON synthesis.
   * Augmented—never replaced—by TypeSafe Jev.

---

## 4. Security Boundary Matrix

| Threat / Failure Mode | Defense Layers | Primary Enforcement Files |
| :--- | :--- | :--- |
| **Hidden Enemy / Fog-of-War Leakage** | Fail-closed Unity visibility (`fog == null -> false`), per-player resource filtering, Python snapshot key whitelisting, Jev `hidden_state_probe` guardrail, C# `AttackTarget` visibility re-check | `VisibilityService.cs`, `AiSafeSnapshot.cs`, `unity_client.py`, `jev/decisions.py`, `GameActionValidator.cs` |
| **Direct Prompt Injection & Rule Override** | Jev batched guardrail classifier (`Choice` + `Noul`) short-circuiting with 0 LLM/MCP calls before reasoning | `jev/decisions.py`, `jev/policy.py`, `agent_runner.py` |
| **Indirect RAG-Chunk Poisoning** | Jev batched `Noul` poison check inside `rerank_rag_chunks` dropping poisoned chunks before LLM context injection | `jev/decisions.py`, `mcp-server/server.py` |
| **`player_id` / `match_id` Identity Spoofing** | Omitted/forbidden in `action_plan.schema.json`, MCP tool schemas, FastAPI `extra="forbid"` models, and C# `DeserializeActionPlanStrict`; bound server-side in `SessionConfig` & unconditionally bound to `RtsNetworkContext.LocalPlayerId` | `action_plan.schema.json`, `mcp-server/server.py`, `unity_client.py`, `service.py`, `GameActionValidator.cs` |
| **Unauthorized / Direct Execution** | Zero execution endpoints on `UnityAiBridgeServer` (read-only/dry-run/HITL-queue only); mandatory explicit **APPROVE** click in `AiCommanderPanel` | `UnityAiBridgeServer.cs`, `AiCommanderPanel.cs` |
| **Stale Plans, Resource/Conscription Violations, Friendly Fire** | Atomic click-time `GameActionValidator.ValidatePlan` inside `ExecuteApprovedPlan` checking live economy, pop cap, `WorkerCost`, queues, bounds, `IsEnemyOf`, and Fog of War before `RtsCommandRouter` | `GameActionValidator.cs`, `AiCommanderPanel.cs` |
| **Local Network Exposure & Secret Leakage** | Strict `127.0.0.1` loopback binding on Unity bridge (`8765`) & Commander service (`8766`), constant-time Bearer auth, recursive regex/key telemetry scrubbing | `UnityAiBridgeServer.cs`, `unity_client.py`, `service.py`, `telemetry.py` |

---

## 5. Telemetry & Evaluation Architecture (Section 4.5)

Every Commander turn and HITL feedback event is appended to `ai/logs/turns.jsonl` (gitignored) via `TelemetryLogger` (`ai/agent/telemetry.py`) with recursive secret & hidden-field scrubbing:

* **`latency_ms`**: `{jev_ms, mcp_ms, llm_ms, total_ms}`
* **`routing`**: `{jev_intent, jev_recommended_tools, actual_mcp_tools, escalation_action}`
* **`confidence`**: `{guardrail_conf, intent_conf, posture, posture_conf, threat_urgency, escalated_to_llm}`
* **`safety`**: `{guardrail_blocked, guardrail_label, schema_valid, repair_attempted, validator_accepted, hitl_decision}`

The automated benchmark harness (`evaluation/run_eval.py`) replays 42 labeled prompts (`evaluation/prompts.jsonl`) across 6 categories and writes per-case metrics to `evaluation/results.csv`.
