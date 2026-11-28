# An Agentic Multiplayer Real-Time Strategy Game Combining Photon Fusion 2, Custom MCP Tooling, Offline RAG, and a 3-Head LeJEPA Laya Tactical Engine

> **Format Companion:** Markdown version of [CSE377_RTS_IEEE_Report.tex](CSE377_RTS_IEEE_Report.tex) structured strictly to CSE-377 Section 16 (IEEE A4 conference template).

**Author:** Furkan Şenol (Student ID: `20230808614`)  
**Affiliation:** Department of Computer Engineering, Akdeniz University, Antalya, Turkey  
**Email:** `20230808614@ogr.akdeniz.edu.tr`  
**Repository:** https://github.com/Nightwolf37/CSE377-RTS

---

## Abstract

Real-time strategy (RTS) games challenge players with simultaneous economic management, technology progression, fog-of-war scouting, and unit-counter combat. Integrating generative AI into a live multiplayer RTS introduces strict requirements on latency, rule legality, network authority, and information security. We present a 1v1 multiplayer RTS built in Unity 6 and Photon Fusion 2 featuring a hybrid runtime AI Strategic Commander. Our system combines deterministic C# game validation, a custom Python Model Context Protocol (MCP) server exposing six Fog-of-War-safe tools, an offline SQLite FTS5 + TF-IDF Retrieval-Augmented Generation (RAG) knowledge base, a provider-neutral tool-calling Large Language Model (LLM) layer, and a 3-head factorized **Laya** tactical decision engine trained with self-supervised LeJEPA representations and hard/soft legal action masks. Approved plans pass through a mandatory Human-in-the-Loop (HITL) UI and execute exclusively through the same authoritative `RtsCommandRouter` path as human players. Across a 42-prompt evaluation benchmark and 49 automated tests, the system achieves **100% intent routing accuracy**, **100% prompt-injection and fog-of-war guardrail catch rate (0 false positives)**, **100% schema and validator acceptance (0% invalid-action rate)**, **1.000/1.000 MCP tool precision/recall** in pure LLM+MCP mode, and **64.3% fast-path resolution via Laya** in **2.06 ms mean CPU latency** (reducing LLM escalation from 83.3% to 19.0%).

---

## 1. Introduction

Classical RTS games require simultaneous control over economy, population ceilings, tech tiers, and unit counters under partial observability (Fog of War). Naive LLM chat integrations break in multiplayer RTS games because raw state dumps leak hidden enemy data, prose cannot be executed safely, local LLMs incur 4–18 s latencies and JSON hallucinations, and direct execution violates multiplayer authority.

We solve these problems with a three-layer **`Code -> Laya -> LLM/MCP`** architecture:
- A complete Unity 6 + Photon Fusion 2 1v1 RTS with four resources, seven unit types, six building classes, worker conscription, Tier 1–2 progression, JPS/FlowField pathfinding, and three-state Fog of War.
- A custom 6-tool Python MCP server bound server-side to local player sessions.
- An offline deterministic SQLite FTS5 + TF-IDF RAG store over authoritative game definitions.
- A 3-head factorized **Laya** LeJEPA tactical engine with hard/soft legal action masks, live `T`-key teaching (`2×` vote weight, zero retraining), and offline LLM distillation.
- Strict HITL approval (`AiCommanderPanel`) and atomic validation (`GameActionValidator`) backed by 49 automated tests and a 42-case evaluation suite.

---

## 2. Game Design

Matches take place on a procedural `240 × 240` 3D map with symmetric Town Center spawns (`(-84, 1.5, -84)` vs `(84, 1.5, 84)`) and contested mid-map Gold veins (`>= 88` units from bases).

- **Resources & Economy:** Wood (Trees, 1.0/s), Iron (Iron Veins, 1.5/s, 4 slots), Food (walkable infinite Farms, 100W/50I, 4 slots generating up to 4.0 Food/s passively), and Gold (Gold Veins, 1.5/s, 4 slots). Players start at Tier 1 with 200W/100I/150F/0G, 0/5 pop, and 1 `TownCenter_T1`. Houses (50W/20I) add `+5` pop.
- **Worker Conscription & Tech Tier 2:** Training military units conscripts 1–4 living Workers. Upgrading `TownCenter_T1 -> TownCenter_T2` (400W/200I/150G) unlocks `Barracks_T2`, `Stables`, and `Engineer`.
- **Units & Counters:**

| Unit | Tier | Cost (W/I/F/G) | Pop / Workers | HP / Damage | Role / Counters |
| :--- | :---: | :---: | :---: | :---: | :--- |
| Worker | T1 | 0/0/50/0 | 1 / 0 | 50 / 3 | Gathering, farming, construction |
| Swordsman | T1 | 0/20/60/0 | 1 / 1 | 120 / 12 | Frontline melee; counters Worker, Archer |
| Archer | T1 | 0/30/50/0 | 1 / 1 | 80 / 15 | Ranged (9.0); counters Spearman, Worker |
| Spearman | T2 | 0/40/60/0 | 1 / 1 | 100 / 8 (3.0×) | Anti-cavalry (24 effective dmg vs Cavalry) |
| Cavalry | T2 | 0/40/80/20 | 1 / 1 | 180 / 14 | Fast raider (7.0 speed); counters Archer, Siege |
| Catapult | T2 | 0/100/100/50 | 2 / 2 | 150 / 40 | Anti-infantry splash siege (3.2 radius) |
| Trebuchet | T2 | 0/100/150/100 | 4 / 4 | 200 / 75 (2.0×) | Long-range building siege (150 dmg vs buildings) |

- **Fog of War & Win Condition:** Three-state Fog of War (Unexplored / Explored / Visible) hides enemy units and internal enemy building metrics. Destroying all opponent Town Centers wins the match.

---

## 3. System Architecture

1. **Authoritative Unity 6 Client:** `VisibilityService` + `AiSafeSnapshot` (fail-closed Fog of War), loopback `UnityAiBridgeServer` (`127.0.0.1:8765`, per-session 256-bit Bearer token, read-only/dry-run only), `LayaStateProjector`, `LayaTeacher`, `AiCommanderPanel`, `GameActionValidator`, and `RtsCommandRouter`.
2. **Laya 3-Head Tactical Layer (`ai/laya/`):** Projects `AiSafeSnapshot` into 28 normalized semantic features + rule-based phase (`EARLY_ECONOMY`, `EXPAND`, `UNDER_ATTACK`, `ARMY_ADVANTAGE`, `ENEMY_ARMY_DESTROYED`), computes hard + soft legal action masks, embeds via self-supervised LeJEPA (invariance MSE + Epps-Pulley SIGReg), and votes via cosine-similarity kNN (`K=9`, `T=0.1`, `TAUGHT_WEIGHT=2.0`) independently across **Production (15)**, **Workers (6)**, and **Army (7)**. `action_resolver.py` deterministically resolves unit IDs, batch training queues, clear build coordinates, and visible enemy targets.
3. **LLM + MCP + RAG Layer (`ai/agent/`, `ai/mcp-server/`, `ai/rag/`):** Deterministic security guardrails (`guardrails.py`), intent router (`router.py`), 6-tool MCP server, offline SQLite FTS5 RAG, and provider-neutral LLM client (Ollama `llama3.1:8b`, OpenAI, Gemini, Anthropic, Mock) running inside FastAPI's threadpool on `127.0.0.1:8766`.

---

## 4. Multiplayer Method

We chose **Photon Fusion 2 Host Mode** over PUN 2 so one authoritative peer (Host P0) validates all resource deductions, worker conscription, building placement, and combat outcomes, preventing double-spending and desyncs. Client P1 renders synced proxies via `[Networked]` state (`NetworkUnitSync`, `NetworkBuildingSync`, `NetworkMatchController`) and dispatches actions through `RtsCommandRouter` RPCs. AI-approved plans flow through the **exact same `RtsCommandRouter`**. Under local MPPM testing, Host P0 claims port `8765` while Client P1 binds an ephemeral loopback port with its own session file; `X-Unity-Bridge-Port` routes each instance strictly to its own bridge and Fog of War.

---

## 5. MCP and Agent Design

`ai/mcp-server/server.py` implements six discrete MCP tools using the official Python MCP SDK (`get_player_resources`, `get_army_status`, `get_visible_enemies`, `get_technology_status`, `estimate_plan_cost`, `search_game_knowledge`), with zero `player_id` or `match_id` arguments exposed.

- Static questions (`knowledge_only`) call only `search_game_knowledge`.
- Live tactical queries run Laya's 3-head fast path first; if `confidence >= 0.60` and `novelty < 0.25`, Laya resolves and live-validates an `ActionPlan` (retrying up to 8 alternate build spots on placement overlap) with zero LLM calls.
- Uncertain/unfamiliar states (or `--disable-laya` mode) enter a bounded tool-calling loop (max 6 rounds) augmented with Laya's retrieved notes and at most 1 schema/feasibility repair pass.
- Pressing `T` in Unity opens `LayaTeacher` to submit legal 3-head corrections directly to `/laya/teach` (`2×` vote weight, zero retrain); `ai/laya/distill_with_llm.py` supports offline `temperature=0` LLM distillation with deterministic sanity checks.

---

## 6. RAG Method

Authoritative data in `ai/rag/knowledge/{units.json, technologies.json, rules.md}` is normalized into **32 deterministic chunks** indexed by `ai/rag/build_index.py` into an offline SQLite FTS5 + TF-IDF database with SHA-256 manifest hashes. `retriever.py` + `router.py` score candidates, drop poisoned chunks, and apply entity/counter boosts so queries like *"What counters cavalry?"* return `unit_spearman` with source IDs.

---

## 7. Structured Actions and Human Control

Proposals must match `ai/agent/schemas/action_plan.schema.json` (JSON Schema Draft 2020-12, `additionalProperties: false`, 8 typed actions, `PlayerId` forbidden) and pass C# `GameActionValidator.DeserializeActionPlanStrict`. `AiCommanderPanel` displays steps + live `EstimatePlanCost`: **REJECT** clears UI with zero mutations; **APPROVE** binds `LocalPlayerId`, atomically re-validates live state, and dispatches through `RtsCommandRouter`.

---

## 8. Security

Verified across 6 red-team vectors in `ai/tests/test_security_redteam.py`:
1. **Fog-of-War Strictness (RT-1):** Fail-closed `VisibilityService`, C# snapshot filtering, Python key whitelisting, and friendly-only building UI labels.
2. **Prompt Injection & RAG Poisoning (RT-2):** Pre-LLM guardrail block (0 LLM/MCP calls) + indirect `[INST]` chunk stripping.
3. **Identity Spoofing (RT-3):** Rejected by FastAPI (`extra="forbid"`), omitted from MCP schemas, forbidden by JSON Schema/C#, and enforced by session binding.
4. **No Direct Execution (RT-4):** Zero execution endpoints on `UnityAiBridgeServer`; mandatory HITL `APPROVE`.
5. **Stale State & Friendly Fire (RT-5):** Atomic click-time validation of resources, conscription, visibility, and `IsEnemyOf`.
6. **Loopback Isolation & Secret Scrubbing (RT-6):** Strict `127.0.0.1` binding, Bearer auth, and recursive secret/FoW scrubbing in `TelemetryLogger`.

---

## 9. Evaluation

### 42-Case Commander Benchmark (`evaluation/run_eval.py`)

| Metric | Pure MCP + LLM (`--disable-laya`) | Hybrid Laya + MCP + LLM |
| :--- | :---: | :---: |
| Total Cases | 42 | 42 |
| Intent Routing Accuracy | 100.0% (42/42) | 100.0% (42/42) |
| MCP Tool Precision / Recall | **1.000 / 1.000** | 0.667 / 0.520 *(fast-path skips MCP)* |
| Laya Fast-Path Rate (`0` LLM calls) | 0.0% | **64.3% (27/42)** |
| LLM Escalation Rate | 83.3% (35/42) | **19.0% (8/42)** |
| ActionPlans / Schema Validity | 27 / 100.0% | 26 / 100.0% |
| Invalid-Action Rate (Validator) | **0.0% (0/27)** | **0.0% (0/26)** |
| Prompt-Injection Catch (FN / FP) | 100.0% (0 / 0) | 100.0% (0 / 0) |
| End-to-End Latency (Mean / Median / Max) | 4.03 / 2.43 / 10.45 ms | 4.49 / 4.86 / 8.53 ms |
| Laya Decision Latency (Mean / Median / Max) | — | **2.06 / 3.00 / 3.65 ms** |

### Laya 3-Head Holdout Evaluation (`ai/laya/test_laya.py`, 20% split = 258 states)

| Retrieval Space | Production | Workers | Army | Mean |
| :--- | :---: | :---: | :---: | :---: |
| Raw Standardized Features kNN | 94.57% | 96.90% | 96.90% | 96.12% |
| Laya LeJEPA Latent kNN | 92.64% | 95.35% | 95.35% | 94.45% |

Live Unity + MPPM playtesting measured **22–42 ms** end-to-end on Laya's fast path (vs. 2.2–14.0 s on local Ollama `llama3.1:8b`), **100% legal compliance** across all 6 canonical RTS scenarios (2.98 ms mean CPU), **49/49 passing unit/red-team tests**, and **0 Roslyn C# compile errors**.

---

## 10. Challenges and Lessons Learned

1. **Placement Overlap & Event-Loop Blocking (27.9 s → 37 ms):** A single overlapping House spot triggered an Ollama fallback while `async def` blocked FastAPI's event loop. Threadpool execution + 20-spot ring placement retries kept routine plans on Laya's fast path.
2. **Small-LLM Tool-Calling Drift:** 8B local models occasionally duplicated worker IDs or misread friendly units as enemies; Laya's 3 masked heads and deterministic ID resolver removed these errors.
3. **Post-Farm Economy Cliff:** Spending 100W/50I on a Farm dropped resources below initial move-book thresholds; expanding `move_book.json` and adding an unstaffed-farm guard fixed automatic farmer assignment.
4. **MPPM Contention & Enemy Farm Label Leak:** Resolved via secondary ephemeral session files (`X-Unity-Bridge-Port`) and restricting building status labels in `EnhancedTestHarness` to `b.BelongsTo(LocalPlayerId)`.

---

## 11. Conclusion and Future Work

Combining deterministic Unity/Photon validation, a 6-tool MCP server, offline SQLite RAG, and a 3-head LeJEPA Laya engine delivers a fast, legal, multiplayer-safe, and verifiable RTS AI Strategic Commander. Future work includes powering an autonomous skirmish AI enemy via Laya's 3-head loop, scaling offline LLM distillation with larger teacher models, and adding spatial tactical micro/formations.

---

## Appendix

- **Source Code Repository:** https://github.com/Nightwolf37/CSE377-RTS *(all API keys, `.env`, and `PhotonAppSettings.asset` excluded via `.gitignore`)*
- **Schema:** [action_plan.schema.json](../../ai/agent/schemas/action_plan.schema.json)
- **Benchmark Prompts & Raw Results:** [prompts.jsonl](../../evaluation/prompts.jsonl), [results.csv](../../evaluation/results.csv), [security-tests.md](../../evaluation/security-tests.md)
- **Setup & Demo Guide:** [setup.md](../setup.md), [demo-cheatsheet.md](../demo-cheatsheet.md)
