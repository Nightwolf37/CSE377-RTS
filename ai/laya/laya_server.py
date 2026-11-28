"""Standalone Laya Decision Service (127.0.0.1:8000) matching professor lab API.

Exposes:
- `GET /health`
- `POST /decide` -> 3-head masked kNN voting (`production`, `workers`, `army`)
- `POST /teach`  -> instant live teaching persisted to `ai/laya/data/taught.jsonl`

Usage:
    uvicorn ai.laya.laya_server:app --host 127.0.0.1 --port 8000
"""

from __future__ import annotations

import sys
from pathlib import Path
from typing import Any

HERE = Path(__file__).resolve().parent
REPO_ROOT = HERE.parents[1]
if str(REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT))

from fastapi import FastAPI, HTTPException  # noqa: E402
from pydantic import BaseModel, Field  # noqa: E402

from ai.laya.laya_engine import LayaEngine  # noqa: E402


class DecideRequest(BaseModel):
    state: dict[str, Any]
    legalActions: dict[str, list[str]] | None = None
    useSoftMask: bool = True


class TeachRequest(BaseModel):
    state: dict[str, Any]
    moves: dict[str, str] | None = None
    head: str | None = None
    move: str | None = None
    note: str = Field(default="", max_length=500)


def create_laya_app(engine: LayaEngine | None = None) -> FastAPI:
    active_engine = engine or LayaEngine()
    app = FastAPI(title="CSE377-RTS Laya 3-Head Decision Service", version="1.0.0")
    app.state.engine = active_engine

    @app.get("/health")
    def health() -> dict[str, Any]:
        return active_engine.health()

    @app.post("/decide")
    def decide(req: DecideRequest) -> dict[str, Any]:
        return active_engine.decide(
            req.state,
            legal_actions=req.legalActions,
            use_soft_mask=req.useSoftMask,
        )

    @app.post("/teach")
    def teach(req: TeachRequest) -> dict[str, Any]:
        try:
            return active_engine.teach(
                state=req.state,
                moves=req.moves,
                head=req.head,
                move=req.move,
                note=req.note,
            )
        except ValueError as exc:
            raise HTTPException(status_code=400, detail=str(exc)) from exc

    return app


app = create_laya_app()
