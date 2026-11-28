"""Local FastAPI/uvicorn Commander Service (127.0.0.1:8766) for Unity AiCommanderPanel.

Exposes:
- `GET /health`
- `POST /commander/query` -> executes one hybrid Jev + MCP + LLM turn for the
  session-bound local player (rejects any caller-supplied player_id / match_id).
- `POST /commander/hitl-feedback` -> records player APPROVED / REJECTED HITL
  decisions and Unity `GameActionValidator` outcomes to sanitized telemetry.

Usage:
    python ai/agent/service.py
    python ai/agent/service.py --mock-snapshot ai/mcp-server/fixtures/mid_game_cavalry_threat.json
"""

from __future__ import annotations

import argparse
import logging
import sys
import traceback
from pathlib import Path
from typing import Any, Literal

REPO_ROOT = Path(__file__).resolve().parents[2]
if str(REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT))

from fastapi import FastAPI, HTTPException  # noqa: E402
from pydantic import BaseModel, ConfigDict, Field  # noqa: E402

from ai.agent.agent_runner import CommanderAgent, _load_mcp_modules  # noqa: E402
from ai.agent.llm_providers import LlmProviderError  # noqa: E402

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


def create_app(agent: CommanderAgent | None = None) -> FastAPI:
    """Create the FastAPI Commander service bound to a CommanderAgent instance."""
    active_agent = agent or CommanderAgent.from_env()

    app = FastAPI(
        title="CSE-377 AI Strategic Commander Service",
        version="1.0.0",
        description=(
            "Localhost-only hybrid System One (TypeSafe Jev) + System Two "
            "(Tool-Calling LLM via MCP) service for the Unity 6 RTS AI Commander."
        ),
    )
    app.state.agent = active_agent

    @app.get("/health")
    def health() -> dict[str, Any]:
        return {
            "status": "ok",
            "llm_provider": active_agent.llm_client.provider,
            "llm_model": active_agent.llm_client.model,
            "jev_mode": active_agent.jev_client.config.mode,
            "unity_bridge_mode": "mock" if active_agent.bridge_client.is_mock_mode else "live",
            "telemetry_log": str(active_agent.telemetry.log_path),
        }

    @app.post("/commander/query")
    async def commander_query(req: CommanderQueryRequest) -> dict[str, Any]:
        if not req.prompt.strip():
            raise HTTPException(status_code=400, detail="prompt must not be empty.")
        uc_mod, _ = _load_mcp_modules()
        try:
            result = await active_agent.run_turn_async(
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
    parser = argparse.ArgumentParser(description="Run the CSE-377 AI Commander HTTP service.")
    parser.add_argument("--host", default=DEFAULT_HOST, help="Loopback bind host (default: 127.0.0.1)")
    parser.add_argument("--port", type=int, default=DEFAULT_PORT, help="Bind port (default: 8766)")
    parser.add_argument("--mock-snapshot", default=None, help="Optional mock AiSafeSnapshot JSON path")
    parser.add_argument("--llm-provider", default=None, help="LLM provider: openai|gemini|anthropic|ollama|mock")
    parser.add_argument("--jev-mode", default=None, help="Jev mode: live|mock")
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> None:
    import uvicorn

    args = parse_args(argv)
    if args.host not in _LOOPBACK_HOSTS:
        raise SystemExit("Refusing to bind Commander service to a non-loopback host.")

    agent = CommanderAgent.from_env(
        mock_snapshot=args.mock_snapshot,
        llm_provider=args.llm_provider,
        jev_mode=args.jev_mode,
    )
    app = create_app(agent)
    uvicorn.run(app, host=args.host, port=args.port)


if __name__ == "__main__":
    main()
