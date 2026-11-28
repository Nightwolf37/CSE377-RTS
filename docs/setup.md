# CSE-377 AI Strategic Commander & Laya — Setup & Runbook

This guide walks through setting up the Unity 6 + Photon Fusion 2 RTS project, the Python AI stack (**Laya 3-Head LeJEPA Engine**, **Offline RAG**, **Custom MCP Server**, **Local Ollama / Cloud LLM**, and **FastAPI Commander Service**), live `T`-key teaching, offline LLM distillation, and running the automated test & evaluation suites.

---

## 1. Prerequisites

* **Unity 6** (tested with Unity `6000.3.26f1` + Universal Render Pipeline + Input System + Photon Fusion 2.x).
* **Python 3.10+** (verified on Python `3.15.2`; PyTorch is optional — `ai/laya/laya_core.py` automatically uses PyTorch `laya.pt` when installed and falls back to its pure-Python LeJEPA backend `laya_model.json` otherwise).
* **Optional Local LLM:** [Ollama](https://ollama.com) with `llama3.1:8b` (`ollama pull llama3.1:8b`) for escalated reasoning, free-form chat, and offline distillation.

---

## 2. Python Environment Setup

From the repository root (`CSE377-RTS/`):

```powershell
# Create and activate a virtual environment (Windows PowerShell)
python -m venv .venv
.\.venv\Scripts\Activate.ps1

# Install pinned dependencies
pip install -r ai/requirements.txt
```

> **Optional PyTorch Acceleration:** On Python 3.10–3.13, you may optionally run `pip install torch numpy` to train and serve Laya with the PyTorch `laya.pt` backend. Without `torch`, Laya automatically uses its mathematically equivalent pure-Python LeJEPA backend (`laya_model.json`) with ~2.3 ms CPU decision latency.

---

## 3. Build Offline RAG Index & Train Laya Encoder

```powershell
# 1. Build the deterministic SQLite FTS5 + TF-IDF RAG store (ai/rag/.index/)
python ai/rag/build_index.py

# 2. Generate 1,215 legal 3-head RTS examples from ai/laya/move_book.json
python ai/laya/make_dataset.py

# 3. Train Laya's self-supervised LeJEPA encoder (zero labels used, ~5s CPU)
python ai/laya/laya_train.py
```

### Optional: Offline LLM Knowledge Distillation ("Teacher -> Student")

```powershell
# Label synthetic RTS states offline with local Ollama (temperature=0) + sanity checks + retrain
python ai/laya/distill_with_llm.py --limit 100 --model llama3.1:8b --retrain

# Dry-run without Ollama (deterministic teacher verification)
python ai/laya/distill_with_llm.py --limit 40 --dry-run
```

---

## 4. Environment Variables Configuration

Create a local `.env` file (gitignored) or export variables in your shell before launching the AI services. **Never commit API keys or session tokens.**

| Variable | Default | Description |
| :--- | :--- | :--- |
| `LLM_PROVIDER` | `mock` | Escalation/Chat LLM provider: `ollama`, `openai`, `gemini`, `anthropic`, or `mock` |
| `LLM_API_KEY` | *(unset)* | Shared LLM API key (or `OPENAI_API_KEY`, `GEMINI_API_KEY`, `ANTHROPIC_API_KEY`) |
| `LLM_MODEL` | Provider default | Optional model override (e.g., `llama3.1:8b`, `gpt-4o-mini`, `gemini-2.5-flash`) |
| `OLLAMA_HOST` | `http://127.0.0.1:11434` | Local Ollama endpoint when `LLM_PROVIDER=ollama` |
| `UNITY_BRIDGE_URL` | `http://127.0.0.1:8765` | Loopback URL of Unity's `UnityAiBridgeServer` (auto-discovered from session file if omitted) |
| `UNITY_BRIDGE_TOKEN` | *(auto-generated)* | Optional shared bearer token (auto-read from `%LOCALAPPDATA%/CSE377-RTS/unity_bridge_session.json`) |
| `PLAYER_ID` | *(from session)* | Optional strict session-bound local player ID (`0` = Host/SP, `1` = Client) |
| `MATCH_ID` | *(from session)* | Optional strict session-bound match ID |
| `AI_TELEMETRY_LOG` | `ai/logs/turns.jsonl` | Path for sanitized JSONL telemetry logs (gitignored) |

---

## 5. Launching the AI Services

### Option A — Unified Hybrid Commander + Laya Service (Port `8766`, Used by Unity HUD)

```powershell
# Recommended: Hybrid Laya fast path (~2.3 ms) + Local Ollama escalation/chat
$env:LLM_PROVIDER="ollama"
$env:LLM_MODEL="llama3.1:8b"
python ai/agent/service.py --host 127.0.0.1 --port 8766

# Offline / Zero-LLM-Setup Mode (Laya + deterministic mock LLM)
python ai/agent/service.py --host 127.0.0.1 --port 8766 --llm-provider mock

# Offline Mock Snapshot Mode (no Unity instance required)
python ai/agent/service.py --mock-snapshot ai/mcp-server/fixtures/mid_game_cavalry_threat.json
```

Endpoints exposed on `127.0.0.1:8766`:
* `GET /health` and `GET /laya/health`
* `POST /commander/query` (hybrid Laya fast path + RAG-augmented LLM escalation)
* `POST /commander/advise-async` and `GET /commander/advise-async/{job_id}` (non-blocking background advisor)
* `POST /commander/hitl-feedback` (HITL `APPROVED` / `REJECTED` telemetry)
* `POST /laya/decide` and `POST /laya/teach` (direct 3-head decision & instant live teaching)

### Option B — Standalone Laya Service (Port `8000`) & Custom MCP Server

```powershell
# Standalone Laya server matching the lab API (GET /health, POST /decide, POST /teach)
uvicorn ai.laya.laya_server:app --host 127.0.0.1 --port 8000

# Standalone Custom MCP server (6 discrete RTS tools)
python ai/mcp-server/server.py
```

---

## 6. Unity 6 & Photon Fusion 2 Usage (HITL HUD + Live `T`-Key Teaching)

1. Open `UnityRTS/` in **Unity 6** and press **Play** (Singleplayer or Photon Host/Client via MPPM).
2. Press **`F8`** (or click **AI Commander `[F8]`**) to open `AiCommanderPanel`:
   * Click any quick tactical chip (**Assess Threat**, **Optimize Economy**, **Counter Visible Army**, **Plan T2 Upgrade**) for ~2.3 ms Laya 3-head recommendations, or ask any free-form / RTS rules question in the chat input.
   * Review the proposed `ActionPlan` + live deterministic `EstimatePlanCost`, then click **APPROVE** (executes via `GameActionValidator` -> `RtsCommandRouter` -> Photon Fusion 2) or **REJECT** (zero mutations).
3. Press **`T`** (or click **Teach [T]** in the HUD header) to open **`LayaTeacher`**:
   * Singleplayer pauses cleanly (`Time.timeScale = 0`); multiplayer stays synced while capturing the current Fog-of-War-safe state.
   * Pick the right legal move for **Production**, **Workers**, and **Army**, add an optional tactical note, and click **Save to Laya Memory (2x Weight)** — takes effect immediately with zero retraining.

---

## 7. Running Unit Tests & Evaluation Suites

```powershell
# Offline unit, schema, guardrails/router, Laya core, Laya hybrid, distillation, and red-team suites
python -m unittest -v ai/tests/test_rag.py ai/tests/test_action_plan_schema.py ai/tests/test_guardrails_router.py ai/tests/test_laya_core.py ai/tests/test_laya_hybrid.py ai/tests/test_laya_distillation.py ai/tests/test_commander_agent.py ai/tests/test_security_redteam.py

# Custom MCP server + loopback HTTP bridge tests
python -m unittest -v ai/tests/test_mcp_server.py

# Laya RTS scenario & Raw-vs-LeJEPA holdout accuracy benchmark
python ai/laya/test_laya.py

# Automated 42-case Commander benchmark (writes evaluation/results.csv)
python evaluation/run_eval.py
```

See [docs/architecture.md](architecture.md) for the full system architecture and [evaluation/security-tests.md](../evaluation/security-tests.md) for the security red-team report.
