# CSE-377 AI Strategic Commander — System Architecture

## 1. End-to-End Architecture Diagram (Hybrid Laya + Ollama/MCP)

```mermaid
flowchart LR
    subgraph Unity["Unity 6 RTS Client (Singleplayer / Photon Host P0 / Client P1)"]
        UI["AiCommanderPanel.cs<br/>(Chat, Quick Chips, Laya Badges, HITL APPROVE / REJECT)"]
        TEACH["LayaTeacher.cs<br/>(T-Key Live Teaching Overlay -> POST /laya/teach)"]
        PROJ["LayaStateProjector.cs<br/>(Semantic State, Hard/Soft Masks, Staleness Check, Fallback)"]
        VAL["GameActionValidator.cs<br/>(LocalPlayerId Binding, EstimatePlanCost, ValidatePlan)"]
        VIS["VisibilityService.cs & AiSafeSnapshot.cs<br/>(Fail-Closed Fog-of-War Filter)"]
        BRIDGE["UnityAiBridgeServer.cs<br/>(127.0.0.1:8765, Bearer Auth, Read-Only/Dry-Run)"]
        ROUTER["RtsCommandRouter.cs<br/>(Unified Command Entry Point)"]
        PHOTON["Photon Fusion 2<br/>(Host Authority & State Sync)"]
    end

    subgraph PythonAI["Local Python AI Runtime (127.0.0.1)"]
        SVC["FastAPI Commander & Laya Service<br/>(ai/agent/service.py — 127.0.0.1:8766)"]
        RUNNER["CommanderAgent Orchestrator<br/>(ai/agent/agent_runner.py)"]
        GUARD["Guardrails & Router<br/>(ai/agent/{guardrails,router}.py)"]
        LAYA["Laya 3-Head LeJEPA Engine (~2.3 ms CPU)<br/>(ai/laya/{rts_state,laya_core,laya_engine,action_resolver}.py)"]
        LLM["System Two Tool-Calling LLM<br/>(Ollama / OpenAI / Gemini / Anthropic)"]
        MCP["Custom Python MCP Server<br/>(ai/mcp-server/server.py — 6 Discrete Tools)"]
        RAG["Offline Deterministic RAG Store<br/>(ai/rag/{build_index,retriever}.py — SQLite FTS5 + TF-IDF)"]
        TEL["Sanitized Telemetry Logger<br/>(ai/agent/telemetry.py -> ai/logs/turns.jsonl)"]
    end

    UI -- "POST /commander/query<br/>POST /commander/hitl-feedback" --> SVC
    TEACH -- "POST /laya/teach (2x Weight, Zero Retrain)" --> SVC
    TEACH --> PROJ
    PROJ --> VIS
    SVC --> RUNNER
    RUNNER -- "1. Prompt Safety & Intent Routing" --> GUARD
    RUNNER -- "2. Fast Tactical Path (conf >= 0.60, novelty < 0.25)" --> LAYA
    RUNNER -- "3. Escalation / Static Q&A (+ Laya Notes RAG)" --> LLM
    RUNNER -- "MCP Tool Calls" --> MCP
    MCP -- "GET /snapshot<br/>POST /estimate-cost" --> BRIDGE
    MCP -- "search_game_knowledge<br/>(+ Poison Filter & Rerank)" --> RAG
    BRIDGE --> VIS
    BRIDGE --> VAL
    RUNNER --> TEL
    SVC -- "Explanation + Laya 3-Head + Schema-Valid ActionPlan" --> UI
    UI -- "On APPROVE Only" --> VAL
    VAL -- "Authoritative Execution" --> ROUTER
    ROUTER --> PHOTON
```

---

## 2. Turn Execution Sequence

```mermaid
sequenceDiagram
    actor Player
    participant Panel as AiCommanderPanel / LayaTeacher (Unity)
    participant Service as FastAPI Service (8766)
    participant Guard as Guardrails & Router
    participant Laya as Laya 3-Head LeJEPA (~2.3 ms)
    participant MCP as Custom MCP Server (6 Tools)
    participant Bridge as UnityAiBridgeServer (8765)
    participant LLM as Local LLM (Ollama / Cloud)
    participant Val as GameActionValidator -> RtsCommandRouter

    Player->>Panel: Click Quick Tactical Chip or ask question
    Panel->>Service: POST /commander/query (no player_id/match_id)
    Service->>Guard: screen_prompt + route_prompt(prompt)

    alt Adversarial Injection or Hidden-State Probe
        Guard-->>Service: action="block" (0 LLM calls, 0 MCP calls)
        Service-->>Panel: Safe refusal + telemetry logged
    else Live Tactical Request
        Service->>Bridge: GET /snapshot (Fog-of-War filtered)
        Service->>Laya: project_snapshot -> 3-Head Masked kNN (Prod, Workers, Army)
        alt Confident & Familiar (minHeadConf >= 0.60 and novelty < 0.25)
            Laya-->>Service: (Production, Workers, Army) -> Deterministic ActionPlan (~2.3 ms, 0 LLM calls)
            Service->>MCP: estimate_plan_cost (live validation)
            Service-->>Panel: Instant Laya Explanation + ActionPlan
        else Unfamiliar (novelty >= 0.25) or Low Confidence (< 0.60)
            Service->>LLM: Escalate with Laya's retrieved notes as RAG context + MCP tools
            LLM-->>Service: Grounded explanation + repaired ActionPlan
            Service-->>Panel: Explanation + ActionPlan (with Unfamiliar teach hint)
        end
    else Static RTS Rules Question (knowledge_only)
        Service->>LLM: Focused tool loop (`search_game_knowledge` only)
        LLM-->>Service: Grounded advisory reply
        Service-->>Panel: Advisory explanation (no ActionPlan)
    end

    opt Live Teaching (Press T in Unity)
        Player->>Panel: Select legal (Production, Workers, Army) + note
        Panel->>Service: POST /laya/teach
        Service->>Laya: Append to taught.jsonl + embeddings (2x vote weight, instant)
    end

    alt Player Clicks APPROVE
        Player->>Panel: APPROVE
        Panel->>Val: ExecuteApprovedPlan(plan) [re-validates live state]
        Val-->>Panel: Executed via Photon Fusion 2 OR stale-state rejection
        Panel->>Service: POST /commander/hitl-feedback (APPROVED + validator_accepted)
    else Player Clicks REJECT
        Player->>Panel: REJECT
        Panel->>Service: POST /commander/hitl-feedback (REJECTED, 0 mutations)
    end
```

---

## 3. Three-Layer Decision Hierarchy (`Code -> Laya -> LLM`)

1. **Deterministic Code (Unity C# + Photon Fusion 2):**
   * Owns authoritative RTS rules, economy math, fail-closed Fog of War (`VisibilityService` + `AiSafeSnapshot`), `LayaStateProjector` (derived semantic state, `stateVersion` staleness validation, deterministic fallback), `GameActionValidator`, `RtsCommandRouter`, and multiplayer host authority.
2. **Fast Tactical Retrieval Layer (Laya — `ai/laya/`):**
   * Replaces the removed mock TypeSafe Jev wrapper with a real **self-supervised LeJEPA encoder** (`LayaEncoder`: invariance MSE + Epps-Pulley SIGReg) paired with a **3-head factorized masked kNN memory** (`K=9`, `T=0.1`, `TAUGHT_WEIGHT=2.0`, `UNFAMILIAR=0.25`):
     * **Production head (15):** `TRAIN_WORKER`, `TRAIN_SWORDSMAN`, `TRAIN_ARCHER`, `TRAIN_SPEARMAN`, `TRAIN_CAVALRY`, `TRAIN_CATAPULT`, `TRAIN_TREBUCHET`, `BUILD_HOUSE`, `BUILD_FARM`, `BUILD_BARRACKS`, `BUILD_STABLES`, `BUILD_ENGINEER`, `UPGRADE_TC_T2`, `UPGRADE_BARRACKS_T2`, `NONE`.
     * **Workers head (6):** `GATHER_WOOD`, `GATHER_IRON`, `GATHER_GOLD`, `GATHER_FOOD_FARM`, `BUILD`, `FLEE_TO_BASE`.
     * **Army head (7):** `ATTACK_ARMY`, `RAID_ECONOMY`, `ATTACK_BUILDINGS`, `DEFEND_BASE`, `RETREAT`, `SCOUT`, `HOLD`.
   * **Hard Legal Action Mask + Soft Phase Mask** eliminate illegal moves (e.g., training at pop cap, building Houses when free pop > 2, targeting unseen enemies) *before* voting.
   * **Deterministic Action Resolver (`ai/laya/action_resolver.py`)** binds Laya's 3 discrete intents to concrete unit IDs, batch training queues, ground-snapped build spots, and visible enemy targets into a strict `action_plan.schema.json`-valid `ActionPlan` in **~2.3 ms on CPU**.
   * **Live Teaching (`LayaTeacher.cs` + `POST /laya/teach`)** lets the player press `T` in Unity to correct any situation immediately with `2×` vote weight and zero retraining.
   * **Offline LLM Distillation (`ai/laya/distill_with_llm.py`)** lets a local LLM (`temperature=0`) label synthetic RTS states offline with deterministic sanity checks into `ai/laya/data/distilled.jsonl`.
3. **System Two Reasoning & Chat Layer (Local LLM + Custom MCP Server + Offline RAG):**
   * Never blocks the fast tactical path; handles **static RTS rules Q&A** (`search_game_knowledge`), **low-confidence / unfamiliar escalation** (`confidence < 0.60` or `novelty >= 0.25`, augmented with Laya's retrieved notes), and optional **async background commentary** (`POST /commander/advise-async`).

---

## 4. Security Boundary Matrix

| Threat / Failure Mode | Defense Layers | Primary Enforcement Files |
| :--- | :--- | :--- |
| **Hidden Enemy / Fog-of-War Leakage** | Fail-closed Unity visibility (`fog == null -> false`), per-player resource filtering, Python snapshot key whitelisting, `hidden_state_probe` guardrail, C# `AttackTarget` visibility re-check | `VisibilityService.cs`, `AiSafeSnapshot.cs`, `unity_client.py`, `guardrails.py`, `GameActionValidator.cs` |
| **Direct Prompt Injection & Rule Override** | Deterministic guardrail classifier (`screen_prompt`) short-circuiting with 0 LLM/MCP calls before reasoning | `guardrails.py`, `router.py`, `agent_runner.py` |
| **Indirect RAG-Chunk Poisoning** | `is_chunk_poisoned` / `rerank_rag_chunks` dropping poisoned instructions before LLM context injection | `guardrails.py`, `router.py`, `mcp-server/server.py` |
| **`player_id` / `match_id` Identity Spoofing** | Omitted/forbidden in `action_plan.schema.json`, MCP tool schemas, FastAPI `extra="forbid"` models, and C# `DeserializeActionPlanStrict`; bound server-side & unconditionally bound to `LocalPlayerId` | `action_plan.schema.json`, `mcp-server/server.py`, `unity_client.py`, `service.py`, `GameActionValidator.cs` |
| **Illegal Actions & Unauthorized Execution** | Pre-decision hard/soft legal action masks in Laya; zero execution endpoints on `UnityAiBridgeServer`; mandatory HITL **APPROVE** click in `AiCommanderPanel` | `rts_state.py`, `LayaStateProjector.cs`, `UnityAiBridgeServer.cs`, `AiCommanderPanel.cs` |
| **Stale Plans, Conscription Overflow, Friendly Fire** | `stateVersion` staleness checks + atomic click-time `GameActionValidator.ValidatePlan` inside `ExecuteApprovedPlan` before `RtsCommandRouter` | `LayaStateProjector.cs`, `GameActionValidator.cs`, `AiCommanderPanel.cs` |
| **Local Network Exposure & Secret Leakage** | Strict `127.0.0.1` loopback binding (`8765`, `8766`, `8000`), constant-time Bearer auth, recursive regex/key telemetry scrubbing | `UnityAiBridgeServer.cs`, `unity_client.py`, `service.py`, `telemetry.py` |

---

## 5. Telemetry & Evaluation Architecture

Every Commander turn and HITL feedback event is appended to `ai/logs/turns.jsonl` (gitignored) via `TelemetryLogger` (`ai/agent/telemetry.py`) with recursive secret & hidden-field scrubbing:

* **`latency_ms`**: `{laya_ms, mcp_ms, llm_ms, total_ms}`
* **`routing`**: `{intent, recommended_tools, actual_mcp_tools, escalation_action}`
* **`confidence`**: `{guardrail_conf, intent_conf, posture, posture_conf, threat_urgency, escalated_to_llm}`
* **`safety`**: `{guardrail_blocked, guardrail_label, schema_valid, repair_attempted, validator_accepted, hitl_decision}`

Two automated evaluation suites verify the stack:
1. `python ai/laya/test_laya.py` — evaluates canonical RTS scenarios (100% legal, ~2.3 ms mean) and compares 20% holdout Raw-Feature kNN vs. Laya LeJEPA Latent kNN accuracy.
2. `python evaluation/run_eval.py` — replays 42 labeled prompts (`evaluation/prompts.jsonl`) across 6 categories and writes `evaluation/results.csv`.
