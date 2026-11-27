# CSE-377 AI Strategic Commander — Setup & Runbook

This guide walks through setting up the Unity 6 + Photon Fusion 2 RTS project, the Python AI stack (Offline RAG, Custom MCP Server, TypeSafe Jev System One, System Two Tool-Calling LLM, and FastAPI Commander Service), and running the automated test & evaluation suites.

---

## 1. Prerequisites

* **Unity 6** (tested with Unity `6000.3.26f1` + Universal Render Pipeline + Input System + Photon Fusion 2.x).
* **Python 3.10+** (verified on Python `3.15.2`).
* **Git** (clone with repository intact; Photon App ID and `.env` secrets are gitignored).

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

> **Offline Note:** Phase 1 RAG (`ai/rag/build_index.py` & `ai/rag/retriever.py`) uses only Python's standard library (`sqlite3` FTS5 + pure-Python BM25/TF-IDF) with zero external ML or compiled vector-DB wheels.

---

## 3. Build the Local Offline RAG Index

Build the deterministic SQLite FTS5 + manifest store inside `ai/rag/.index/` (gitignored):

```powershell
python ai/rag/build_index.py
```

Expected output prints JSON containing `chunk_count: 32` and deterministic SHA-256 digests (`chunks_sha256`, `db_sha256`, `manifest_sha256`).

---

## 4. Environment Variables Configuration

Create a local `.env` file (gitignored) or export variables in your shell before launching the AI services. **Never commit API keys or session tokens.**

| Variable | Default | Description |
| :--- | :--- | :--- |
| `JEV_MODE` | `mock` (if no key) / `live` | `live` calls TypeSafe Jev API; `mock` runs deterministic offline System One adapter |
| `JEV_API_KEY` (or `TYPESAFE_API_KEY`) | *(unset)* | API key for TypeSafe AI Jev (`JEV_MODE=live`) |
| `JEV_API_URL` | `https://api.typesafe.ai/v1/eval` | TypeSafe Jev evaluation endpoint |
| `JEV_MODEL` | `jev-latest` | TypeSafe Jev model identifier |
| `LLM_PROVIDER` | `mock` | System Two provider: `openai`, `gemini`, `anthropic`, `ollama`, or `mock` |
| `LLM_API_KEY` | *(unset)* | Shared LLM API key (or provider-specific `OPENAI_API_KEY`, `GEMINI_API_KEY`, `ANTHROPIC_API_KEY`) |
| `LLM_MODEL` | Provider default | Optional model override (e.g., `gpt-4o-mini`, `gemini-2.5-flash`, `claude-3-5-sonnet-latest`, `qwen2.5:7b`) |
| `OLLAMA_HOST` | `http://127.0.0.1:11434` | Local Ollama endpoint when `LLM_PROVIDER=ollama` |
| `UNITY_BRIDGE_URL` | `http://127.0.0.1:8765` | Loopback URL of Unity's `UnityAiBridgeServer` (auto-discovered from session file if omitted) |
| `UNITY_BRIDGE_TOKEN` | *(auto-generated)* | Optional shared bearer token (if unset, Unity generates a 32-byte random hex token and writes `%LOCALAPPDATA%/CSE377-RTS/unity_bridge_session.json`) |
| `UNITY_BRIDGE_PORT` | `8765` | Optional port override for `UnityAiBridgeServer` |
| `PLAYER_ID` | *(from session)* | Optional strict session-bound local player ID (`0` = Host/SP, `1` = Client) |
| `MATCH_ID` | *(from session)* | Optional strict session-bound match ID |
| `GUARDRAIL_BLOCK_THRESHOLD` | `0.70` | Minimum Jev confidence / violation probability to short-circuit adversarial queries |
| `ROUTE_CONFIDENCE_THRESHOLD` | `0.65` | Minimum Jev intent confidence for focused MCP routing (below escalates broadly) |
| `KNOWLEDGE_FASTPATH_THRESHOLD` | `0.80` | Minimum Jev confidence to route static knowledge queries solely to `search_game_knowledge` |
| `AI_TELEMETRY_LOG` | `ai/logs/turns.jsonl` | Path for sanitized Section 4.5 JSONL telemetry logs (gitignored) |

---

## 5. Launching the AI Services

### Option A — Local Commander Service (Used by Unity `AiCommanderPanel`)

**Live Unity Mode** (connects automatically to `UnityAiBridgeServer` via `UNITY_BRIDGE_TOKEN` or `%LOCALAPPDATA%/CSE377-RTS/unity_bridge_session.json`):

```powershell
# Example using deterministic mock Jev + mock LLM (no API keys required)
python ai/agent/service.py --host 127.0.0.1 --port 8766 --llm-provider mock --jev-mode mock

# Example using live TypeSafe Jev + OpenAI / Gemini / Anthropic
$env:JEV_MODE="live"
$env:JEV_API_KEY="your-jev-key"
$env:LLM_PROVIDER="gemini"
$env:GEMINI_API_KEY="your-gemini-key"
python ai/agent/service.py --host 127.0.0.1 --port 8766
```

**Offline Mock Snapshot Mode** (no Unity instance required):

```powershell
python ai/agent/service.py --mock-snapshot ai/mcp-server/fixtures/mid_game_cavalry_threat.json
```

### Option B — Standalone Custom MCP Server (6 Discrete Tools)

```powershell
# Stdio transport (live Unity bridge)
python ai/mcp-server/server.py

# Stdio transport (offline mock fixture)
python ai/mcp-server/server.py --mock-snapshot ai/mcp-server/fixtures/early_game_fog.json

# Streamable HTTP transport (loopback only)
python ai/mcp-server/server.py --transport streamable-http --host 127.0.0.1 --port 8770
```

---

## 6. Unity 6 & Photon Fusion 2 Setup

1. Open `UnityRTS/` in **Unity 6**.
2. Configure your local Photon Fusion 2 App ID in `Assets/Photon/Fusion/Resources/PhotonAppSettings.asset` (gitignored).
3. In the Unity Editor top menu:
   * Run **`RTS > Build Procedural Game Scene`** (creates `Assets/Scenes/GameScene.unity`, procedural 240x240 map, Fog of War, `RtsNetworkSession`, and `AiCommanderSystem` with `UnityAiBridgeServer` + `AiCommanderPanel`), **or**
   * Run **`RTS > Setup Photon Fusion Multiplayer (Prefabs & Scene)`** to update prefabs, rebuild Fusion's Prefab Table, and wire `RtsNetworkSession` + `AiCommanderSystem` into `GameScene.unity`.
4. Press **Play**:
   * **Singleplayer** or **Photon Host (Player 0)** / **Photon Client (Player 1)** via Multiplayer Play Mode (MPPM) or standalone build.
   * Click **AI Commander `[F8]`** in the top-right HUD (or press `F8`) to open the Commander panel.
   * If you want to play completely offline without the Python AI backend, either leave the backend off (graceful offline banner) or uncheck `enableBridge` / `enableAiCommander` on the `AiCommanderSystem` GameObject.
   * Review any proposed `ActionPlan` steps + live deterministic `EstimatePlanCost` preview, then click **APPROVE** (executes via `GameActionValidator` -> `RtsCommandRouter` -> Photon Fusion 2) or **REJECT** (zero game state mutations).

---

## 7. Running Unit Tests & the CSE-377 Evaluation Suite

```powershell
# Offline unit, schema, Jev, Commander, and security red-team suites
python -m unittest -v ai/tests/test_rag.py ai/tests/test_action_plan_schema.py ai/tests/test_jev_layer.py ai/tests/test_commander_agent.py ai/tests/test_security_redteam.py

# Custom MCP server + loopback HTTP bridge tests
python -m unittest -v ai/tests/test_mcp_server.py

# Automated 42-case benchmark evaluation (writes evaluation/results.csv)
python evaluation/run_eval.py
```

See [docs/architecture.md](architecture.md) for the full system architecture and [evaluation/security-tests.md](../evaluation/security-tests.md) for the security red-team report.
