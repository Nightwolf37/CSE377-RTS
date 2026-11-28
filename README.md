# CSE-377 Agentic Multiplayer RTS (`Unity 6 + Photon Fusion 2 + Laya + MCP + LLM + RAG`)

An Age-of-Empires-inspired 1v1 multiplayer Real-Time Strategy (RTS) game built in **Unity 6** with **Photon Fusion 2** host-authoritative networking and a hybrid runtime **AI Strategic Commander** combining:

- **Laya 3-Head LeJEPA Engine (`ai/laya/`):** Self-supervised tabular encoder + masked kNN voting across 3 factorized RTS heads (`Production`, `Workers`, `Army`), delivering **~2–5 ms** CPU tactical decisions (22–42 ms live end-to-end in Unity), **100% legal action masking**, **in-game `T`-key live teaching** (`2×` vote weight, zero retraining), and **offline LLM distillation**.
- **Custom Python MCP Server (`ai/mcp-server/`):** 6 discrete, session-bound, Fog-of-War-safe tools (`get_player_resources`, `get_army_status`, `get_visible_enemies`, `get_technology_status`, `estimate_plan_cost`, `search_game_knowledge`).
- **Offline Deterministic RAG (`ai/rag/`):** Local SQLite FTS5 + TF-IDF hybrid index over authoritative unit, building, tech, and rule specs (32 chunks, zero external vector-DB dependencies).
- **Tool-Calling LLM Escalation & Chat (`ai/agent/`):** Provider-neutral client supporting local **Ollama** (`llama3.1:8b`), OpenAI, Gemini, Anthropic, and deterministic Mock mode for unfamiliar tactical states (`confidence < 0.60` or `novelty >= 0.25`), free-form commands, and static rules Q&A.
- **Strict Human-in-the-Loop (HITL) & Fog-of-War Security:** Fail-closed `VisibilityService`, zero direct execution on the Unity bridge, strict JSON Schema + C# `GameActionValidator`, and mandatory **APPROVE / REJECT** in `AiCommanderPanel` executing exclusively through `RtsCommandRouter -> Photon Fusion 2`.

---

## Repository Structure

```text
CSE377-RTS/
├── UnityRTS/                           # Unity 6 + Photon Fusion 2 project
│   └── Assets/Scripts/
│       ├── Core/                       # MatchManager, FogOfWarManager, EntityRegistry, JPS/FlowField
│       ├── Units/                      # UnitController, WorkerController, combat & counters
│       ├── Buildings/                  # BuildingController, FarmController, production/upgrades
│       ├── Economy/                    # PlayerEconomy, ResourceNode
│       ├── Networking/                 # RtsNetworkSession, RtsCommandRouter, Fusion sync
│       └── AI/                         # AiSafeSnapshot, VisibilityService, GameActionValidator,
│                                       # UnityAiBridgeServer, AiCommanderPanel, LayaStateProjector, LayaTeacher
├── ai/
│   ├── laya/                           # 3-head LeJEPA encoder, legal/soft masks, ActionPlan resolver,
│   │                                   # standalone :8000 server, offline LLM distillation, scenario eval
│   ├── mcp-server/                     # Custom MCP server (6 tools) + loopback UnityBridgeClient
│   ├── agent/                          # CommanderAgent, FastAPI service (:8766), guardrails, router, telemetry
│   │   └── schemas/action_plan.schema.json
│   ├── rag/                            # Knowledge files (units, technologies, rules) + SQLite FTS5 builder
│   └── tests/                          # 49 automated unit, integration, Laya, MCP, and security red-team tests
├── evaluation/                         # 42-prompt benchmark, run_eval.py, results.csv, security-tests.md
└── docs/
    ├── architecture.md                 # End-to-end architecture & security boundary matrix
    ├── setup.md                        # Full environment setup & runbook
    ├── demo-cheatsheet.md              # Step-by-step script for all 9 live demo scenarios + oral defense guide
    └── report/                         # IEEE conference paper draft (LaTeX + Markdown)
```

---

## Quick Start

### 1. Python Environment & Build Local Indexes
```powershell
python -m venv .venv
.\.venv\Scripts\Activate.ps1
pip install -r ai/requirements.txt

# Build offline SQLite FTS5 RAG index
python ai/rag/build_index.py

# Generate 1,290 legal 3-head RTS examples & train Laya LeJEPA encoder (~5-8s CPU)
python ai/laya/make_dataset.py
python ai/laya/laya_train.py
```

### 2. Launch the Hybrid Commander & Laya Service (`127.0.0.1:8766`)
```powershell
# With local Ollama (recommended for live demo)
$env:LLM_PROVIDER="ollama"
$env:LLM_MODEL="llama3.1:8b"
python ai/agent/service.py --host 127.0.0.1 --port 8766

# Optional: force pure MCP + LLM dynamic tool calling (useful for Demo Scenario 3)
python ai/agent/service.py --host 127.0.0.1 --port 8766 --disable-laya
```

### 3. Run in Unity 6 (Singleplayer or 1v1 Photon Fusion 2 / MPPM)
1. Open `UnityRTS/` in **Unity 6** (configure your local Photon App ID in `PhotonAppSettings.asset`, which is gitignored).
2. Press **Play** (Singleplayer or Host P0 + Client P1 via Multiplayer Play Mode — both instances work concurrently with isolated Fog of War via `X-Unity-Bridge-Port`).
3. Press **`F8`** to open the **AI Strategic Commander** panel; click quick tactical chips or ask any strategy/rules question, review live costs, and click **APPROVE** or **REJECT**.
4. Press **`T`** (or click **Teach [T]**) to pause and teach Laya the right legal 3-head move immediately (`2×` vote weight, zero retraining).

---

## Verification & Evaluation Summary

```powershell
# Offline unit, schema, guardrails, Laya core/hybrid/distillation, Commander, and red-team tests (43 tests)
python -m unittest -v ai/tests/test_rag.py ai/tests/test_action_plan_schema.py ai/tests/test_guardrails_router.py ai/tests/test_laya_core.py ai/tests/test_laya_hybrid.py ai/tests/test_laya_distillation.py ai/tests/test_commander_agent.py ai/tests/test_security_redteam.py

# Custom MCP server + loopback HTTP bridge tests (6 tests)
python -m unittest -v ai/tests/test_mcp_server.py

# Laya 3-head RTS evaluation (scenarios + Raw vs LeJEPA holdout accuracy)
python ai/laya/test_laya.py

# 42-case Commander benchmark (writes evaluation/results.csv)
python evaluation/run_eval.py
```

| Evaluation Mode | Cases | Intent Acc | Tool Precision / Recall | Laya Fast-Path | Guardrail Catch (FP) | Schema / Validator Valid | Latency (Mean / Median / Max) |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: |
| **Hybrid Laya + MCP + LLM** | 42 | 100.0% | 0.667 / 0.520 *(fast-path skips MCP)* | **64.3%** (`0` LLM calls) | 100.0% (`0` FP) | 100.0% / 100.0% (`26/26`) | 4.49 / 4.86 / 8.53 ms *(Laya: 2.06 ms)* |
| **Pure MCP + LLM (`--disable-laya`)** | 42 | 100.0% | **1.000 / 1.000** | 0.0% | 100.0% (`0` FP) | 100.0% / 100.0% (`27/27`) | 4.03 / 2.43 / 10.45 ms *(offline mock)* |

---

## Documentation
- [Architecture & Security Matrix](docs/architecture.md)
- [Full Setup & Runbook](docs/setup.md)
- [Live Demo Cheat-Sheet (All 9 Scenarios + Oral Defense)](docs/demo-cheatsheet.md)
- [Security Red-Team & Evaluation Report](evaluation/security-tests.md)
- [IEEE Conference Report (LaTeX)](docs/report/CSE377_RTS_IEEE_Report.tex) · [IEEE Report (Markdown)](docs/report/CSE377_RTS_IEEE_Report.md)
