"""Local FastAPI/uvicorn Commander Service (127.0.0.1:8766) for Unity AiCommanderPanel & LayaTeacher.

Exposes:
- `GET /health`
- `POST /commander/query` -> hybrid Laya fast path (~5 ms) + RAG-augmented LLM escalation
  (runs in FastAPI's worker threadpool so slow LLM calls never block concurrent turns/clients)
- `POST /commander/hitl-feedback` -> records player APPROVED / REJECTED HITL outcomes
- `POST /commander/advise-async` -> non-blocking background LLM strategic advisor job
- `GET /commander/advise-async/{job_id}` -> poll background advisor commentary
- `GET /laya/health` -> Laya memory / backend / taught count
- `POST /laya/decide` -> direct 3-head masked kNN decision (live snapshot or explicit state)
- `POST /laya/teach` -> instant zero-retrain live teaching persisted to `taught.jsonl`

MPPM Multi-Instance Support (Host P0 + Client P1 on one machine):
- Unity clients may send `X-Unity-Bridge-Port: <local_loopback_port>`.
- The server NEVER accepts caller-supplied tokens, `player_id`, or `match_id`; it only
  routes to a local loopback bridge whose cryptographic session file already exists in
  `%LOCALAPPDATA%/CSE377-RTS/unity_bridge_session[_<port>].json`, preserving strict
  per-player Fog-of-War isolation for both Host P0 and Client P1 concurrently.
"""

from __future__ import annotations

import argparse
import logging
import sys
import threading
import traceback
import uuid
from pathlib import Path
from typing import Any, Literal

REPO_ROOT = Path(__file__).resolve().parents[2]
if str(REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT))

from fastapi import FastAPI, Header, HTTPException  # noqa: E402
from pydantic import BaseModel, ConfigDict, Field  # noqa: E402

from ai.agent.agent_runner import CommanderAgent, _load_mcp_modules  # noqa: E402
from ai.agent.llm_providers import LlmProviderError  # noqa: E402
from ai.laya.rts_state import project_snapshot_to_laya_state  # noqa: E402

logger = logging.getLogger("cse377.commander.service")

DEFAULT_HOST = "127.0.0.1"
DEFAULT_PORT = 8766
_LOOPBACK_HOSTS = frozenset({"127.0.0.1", "localhost", "::1"})


class CommanderQueryRequest(BaseModel):
    """Strict query payload forbidding caller-supplied player_id / match_id."""

    model_config = ConfigDict(extra="forbid")

    prompt: str = Field(..., min_length=1, max_length=4000)
    forward_to_unity: bool = False


class HitlFeedbackRequest(BaseModel):
    """HITL approval/rejection feedback posted by Unity AiCommanderPanel."""

    model_config = ConfigDict(extra="forbid")

    turn_id: str = Field(..., min_length=1, max_length=128)
    plan_id: str | None = Field(default=None, max_length=128)
    hitl_decision: Literal["APPROVED", "REJECTED"]
    validator_accepted: bool | None = None
    validator_reason: str | None = Field(default=None, max_length=1000)
    execution_results: list[str] = Field(default_factory=list)


class LayaDecideRequest(BaseModel):
    """Direct Laya 3-head decision request (forbids identity spoofing)."""

    model_config = ConfigDict(extra="forbid")

    state: dict[str, Any] | None = None
    legalActions: dict[str, list[str]] | None = None
    useSoftMask: bool = True
    use_live_snapshot: bool = False


class LayaTeachRequest(BaseModel):
    """Live teaching request posted by Unity LayaTeacher (`T` key / HUD button)."""

    model_config = ConfigDict(extra="forbid")

    state: dict[str, Any] | None = None
    moves: dict[str, str] | None = None
    head: str | None = None
    move: str | None = None
    note: str = Field(default="", max_length=500)


def create_app(agent: CommanderAgent | None = None) -> FastAPI:
    """Create the FastAPI Commander + Laya service bound to a CommanderAgent instance."""
    active_agent = agent or CommanderAgent.from_env()
    async_jobs: dict[str, dict[str, Any]] = {}
    jobs_lock = threading.Lock()
    port_agents: dict[int, CommanderAgent] = {}
    port_agents_lock = threading.Lock()

    def _resolve_agent_for_port(bridge_port_header: str | None) -> CommanderAgent:
        """Resolve an isolated per-port CommanderAgent for local MPPM instances (Host P0 / Client P1)."""
        if (
            not bridge_port_header
            or active_agent.bridge_client.is_mock_mode
            or active_agent.bridge_client.config.player_id is not None
        ):
            return active_agent

        try:
            port = int(bridge_port_header.strip())
        except ValueError:
            return active_agent

        if port < 1024 or port > 65535:
            return active_agent

        # Fast check if this port already matches the primary agent's URL
        primary_url = getattr(active_agent.bridge_client, "_bridge_url", None) or ""
        if primary_url.endswith(f":{port}"):
            return active_agent

        with port_agents_lock:
            existing = port_agents.get(port)
            if existing is not None:
                return existing

        uc_mod, _ = _load_mcp_modules()
        session_path = uc_mod.find_session_file_for_port(port)
        if session_path is None:
            logger.warning("No local session file found for X-Unity-Bridge-Port=%s; using primary bridge.", port)
            return active_agent

        secondary_bridge = uc_mod.UnityBridgeClient.from_env(session_file=session_path)
        secondary_agent = CommanderAgent(
            bridge_client=secondary_bridge,
            llm_client=active_agent.llm_client,
            laya_engine=active_agent.laya_engine,
            use_laya=active_agent.use_laya,
            telemetry=active_agent.telemetry,
        )
        with port_agents_lock:
            port_agents[port] = secondary_agent
        logger.info("Bound MPPM secondary CommanderAgent to %s (%s)", secondary_bridge._bridge_url, session_path.name)
        return secondary_agent

    app = FastAPI(
        title="CSE-377 AI Strategic Commander & Laya Service",
        version="2.2.0",
        description=(
            "Localhost-only hybrid Laya (3-head LeJEPA + masked kNN + live teaching) "
            "and Ollama/MCP service for the Unity 6 RTS AI Commander."
        ),
    )
    app.state.agent = active_agent

    @app.get("/health")
    def health() -> dict[str, Any]:
        laya_info = active_agent.laya_engine.health() if active_agent.laya_engine is not None else None
        return {
            "status": "ok",
            "llm_provider": active_agent.llm_client.provider,
            "llm_model": active_agent.llm_client.model,
            "unity_bridge_mode": "mock" if active_agent.bridge_client.is_mock_mode else "live",
            "telemetry_log": str(active_agent.telemetry.log_path),
            "laya_enabled": active_agent.use_laya and active_agent.laya_engine is not None,
            "laya": laya_info,
            "mppm_bound_ports": sorted(port_agents.keys()),
        }

    @app.get("/laya/health")
    def laya_health() -> dict[str, Any]:
        if active_agent.laya_engine is None:
            raise HTTPException(status_code=503, detail="Laya engine is disabled.")
        return active_agent.laya_engine.health()

    @app.post("/laya/decide")
    def laya_decide(
        req: LayaDecideRequest,
        x_unity_bridge_port: str | None = Header(default=None, alias="X-Unity-Bridge-Port"),
    ) -> dict[str, Any]:
        target_agent = _resolve_agent_for_port(x_unity_bridge_port)
        if target_agent.laya_engine is None:
            raise HTTPException(status_code=503, detail="Laya engine is disabled.")
        if req.use_live_snapshot or req.state is None:
            uc_mod, _ = _load_mcp_modules()
            try:
                snap = target_agent.bridge_client.get_snapshot()
            except uc_mod.BridgeClientError as exc:
                raise HTTPException(status_code=503, detail=f"Unity bridge error: {exc}") from exc
            state, decision = target_agent.laya_engine.decide_from_snapshot(
                snap, use_soft_mask=req.useSoftMask
            )
            return {"state": state, **decision}
        return target_agent.laya_engine.decide(
            req.state,
            legal_actions=req.legalActions,
            use_soft_mask=req.useSoftMask,
        )

    @app.post("/laya/teach")
    def laya_teach(
        req: LayaTeachRequest,
        x_unity_bridge_port: str | None = Header(default=None, alias="X-Unity-Bridge-Port"),
    ) -> dict[str, Any]:
        target_agent = _resolve_agent_for_port(x_unity_bridge_port)
        if target_agent.laya_engine is None:
            raise HTTPException(status_code=503, detail="Laya engine is disabled.")
        state = req.state
        if state is None:
            uc_mod, _ = _load_mcp_modules()
            try:
                snap = target_agent.bridge_client.get_snapshot()
            except uc_mod.BridgeClientError as exc:
                raise HTTPException(status_code=503, detail=f"Unity bridge error: {exc}") from exc
            state = project_snapshot_to_laya_state(snap)
        try:
            return target_agent.laya_engine.teach(
                state=state,
                moves=req.moves,
                head=req.head,
                move=req.move,
                note=req.note,
            )
        except ValueError as exc:
            raise HTTPException(status_code=400, detail=str(exc)) from exc

    @app.post("/commander/query")
    def commander_query(
        req: CommanderQueryRequest,
        x_unity_bridge_port: str | None = Header(default=None, alias="X-Unity-Bridge-Port"),
    ) -> dict[str, Any]:
        """Synchronous route executed in FastAPI's threadpool so slow LLM calls never block the event loop."""
        if not req.prompt.strip():
            raise HTTPException(status_code=400, detail="prompt must not be empty.")
        target_agent = _resolve_agent_for_port(x_unity_bridge_port)
        uc_mod, _ = _load_mcp_modules()
        try:
            result = target_agent.run_turn(
                req.prompt.strip(),
                forward_to_unity=req.forward_to_unity,
            )
            return result.to_response_dict()
        except uc_mod.BridgeClientError as exc:
            logger.warning("Unity bridge error during /commander/query: %s", exc)
            raise HTTPException(status_code=503, detail=f"Unity bridge error: {exc}") from exc
        except LlmProviderError as exc:
            logger.warning("LLM provider error during /commander/query: %s", exc)
            raise HTTPException(status_code=502, detail=f"LLM provider error: {exc}") from exc
        except Exception as exc:
            traceback.print_exc()
            raise HTTPException(
                status_code=500,
                detail=f"{type(exc).__name__}: {exc}",
            ) from exc

    @app.post("/commander/advise-async")
    def commander_advise_async(
        req: CommanderQueryRequest,
        x_unity_bridge_port: str | None = Header(default=None, alias="X-Unity-Bridge-Port"),
    ) -> dict[str, Any]:
        """Non-blocking background LLM strategic commentary (never stalls real-time decisions)."""
        target_agent = _resolve_agent_for_port(x_unity_bridge_port)
        job_id = f"adv-{uuid.uuid4().hex[:10]}"
        with jobs_lock:
            async_jobs[job_id] = {"job_id": job_id, "status": "running", "result": None, "error": None}

        def _worker() -> None:
            try:
                llm_agent = CommanderAgent(
                    bridge_client=target_agent.bridge_client,
                    llm_client=target_agent.llm_client,
                    laya_engine=target_agent.laya_engine,
                    use_laya=False,
                    telemetry=target_agent.telemetry,
                )
                res = llm_agent.run_turn(req.prompt.strip(), forward_to_unity=False)
                with jobs_lock:
                    async_jobs[job_id] = {
                        "job_id": job_id,
                        "status": "completed",
                        "result": res.to_response_dict(),
                        "error": None,
                    }
            except Exception as exc:  # pragma: no cover - error path
                with jobs_lock:
                    async_jobs[job_id] = {
                        "job_id": job_id,
                        "status": "failed",
                        "result": None,
                        "error": f"{type(exc).__name__}: {exc}",
                    }

        threading.Thread(target=_worker, daemon=True).start()
        return {"job_id": job_id, "status": "running"}

    @app.get("/commander/advise-async/{job_id}")
    def commander_advise_async_status(job_id: str) -> dict[str, Any]:
        with jobs_lock:
            job = async_jobs.get(job_id)
        if job is None:
            raise HTTPException(status_code=404, detail=f"Unknown advisor job {job_id!r}.")
        return job

    @app.post("/commander/hitl-feedback")
    def commander_hitl_feedback(req: HitlFeedbackRequest) -> dict[str, Any]:
        record = active_agent.telemetry.log_hitl_feedback(
            turn_id=req.turn_id,
            plan_id=req.plan_id,
            hitl_decision=req.hitl_decision,
            validator_accepted=req.validator_accepted,
            validator_reason=req.validator_reason,
            execution_results=req.execution_results,
        )
        return {
            "recorded": True,
            "turn_id": record["turn_id"],
            "hitl_decision": record["safety"]["hitl_decision"],
            "validator_accepted": record["safety"]["validator_accepted"],
        }

    return app


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Run the CSE-377 AI Commander + Laya HTTP service.")
    parser.add_argument("--host", default=DEFAULT_HOST, help="Loopback bind host (default: 127.0.0.1)")
    parser.add_argument("--port", type=int, default=DEFAULT_PORT, help="Bind port (default: 8766)")
    parser.add_argument("--mock-snapshot", default=None, help="Optional mock AiSafeSnapshot JSON path")
    parser.add_argument("--llm-provider", default=None, help="LLM provider: openai|gemini|anthropic|ollama|mock")
    parser.add_argument("--disable-laya", action="store_true", help="Disable Laya fast path and always use LLM")
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> None:
    import uvicorn

    args = parse_args(argv)
    if args.host not in _LOOPBACK_HOSTS:
        raise SystemExit("Refusing to bind Commander service to a non-loopback host.")

    agent = CommanderAgent.from_env(
        mock_snapshot=args.mock_snapshot,
        llm_provider=args.llm_provider,
        use_laya=not args.disable_laya,
    )
    app = create_app(agent)
    uvicorn.run(app, host=args.host, port=args.port)


if __name__ == "__main__":
    main()
