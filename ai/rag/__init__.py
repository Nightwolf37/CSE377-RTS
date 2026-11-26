"""Local offline RAG knowledge base and deterministic retriever for CSE377-RTS."""

from __future__ import annotations

from typing import Any

__all__ = ["build_index", "search_knowledge"]


def __getattr__(name: str) -> Any:
    if name == "build_index":
        from .build_index import build_index

        return build_index
    if name == "search_knowledge":
        from .retriever import search_knowledge

        return search_knowledge
    raise AttributeError(f"module {__name__!r} has no attribute {name!r}")
