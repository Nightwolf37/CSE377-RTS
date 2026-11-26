"""Deterministic offline hybrid retriever (SQLite FTS5 BM25 + TF-IDF cosine)."""

from __future__ import annotations

import json
import math
import re
import sqlite3
from collections import Counter
from pathlib import Path
from typing import Any

DEFAULT_INDEX_DIR = Path(__file__).resolve().parent / ".index"
VALID_CATEGORIES = frozenset({"units", "buildings", "technologies", "economy", "rules"})

_DOMAIN_SYNONYMS: dict[str, tuple[str, ...]] = {
    "tc": ("town", "center", "towncenter"),
    "t2": ("tier", "2", "tier2"),
    "t1": ("tier", "1", "tier1"),
    "counter": ("counter", "counters", "anti", "weak"),
    "counters": ("counter", "counters", "anti", "weak"),
    "siege": ("catapult", "trebuchet", "splash", "destroyer", "siege"),
    "conscription": ("workercost", "worker", "despawn", "conscription"),
    "conscript": ("workercost", "worker", "despawn", "conscription"),
    "conscripts": ("workercost", "worker", "despawn", "conscription"),
    "cav": ("cavalry",),
    "treb": ("trebuchet",),
    "spear": ("spearman",),
    "pike": ("spearman",),
    "pikeman": ("spearman",),
    "fow": ("fog", "vision", "visibility"),
    "fog": ("fog", "vision", "visibility"),
    "pop": ("population", "house"),
    "cost": ("cost", "wood", "iron", "food", "gold"),
    "costs": ("cost", "wood", "iron", "food", "gold"),
    "upgrade": ("upgrade", "tier"),
}


_STOPWORDS = frozenset(
    {
        "a",
        "an",
        "and",
        "are",
        "as",
        "at",
        "be",
        "by",
        "do",
        "does",
        "for",
        "from",
        "how",
        "in",
        "is",
        "it",
        "of",
        "on",
        "or",
        "that",
        "the",
        "this",
        "to",
        "what",
        "when",
        "where",
        "which",
        "who",
        "why",
        "with",
    }
)


def _tokenize(text: str) -> list[str]:
    if not text:
        return []
    # Split camelCase / PascalCase boundaries before extracting alphanumeric tokens.
    separated = re.sub(r"([a-z0-9])([A-Z])", r"\1 \2", text)
    separated = re.sub(r"([A-Z]+)([A-Z][a-z])", r"\1 \2", separated)
    return [
        tok
        for tok in re.findall(r"[a-z0-9]+", separated.lower())
        if tok not in _STOPWORDS
    ]


def _expand_query_tokens(raw_tokens: list[str]) -> dict[str, float]:
    weights: dict[str, float] = {}
    for tok in raw_tokens:
        weights[tok] = max(weights.get(tok, 0.0), 1.0)
        for syn in _DOMAIN_SYNONYMS.get(tok, ()):
            weights[syn] = max(weights.get(syn, 0.0), 0.65)
    return weights


def _fts_query_string(token_weights: dict[str, float]) -> str:
    safe_tokens = sorted(tok for tok in token_weights if tok.isalnum())
    if not safe_tokens:
        return ""
    return " OR ".join(f'"{tok}"' for tok in safe_tokens)


def search_knowledge(
    query: str,
    category: str | None = None,
    top_k: int = 5,
    *,
    index_dir: str | Path | None = None,
) -> list[dict[str, Any]]:
    """Query the local RAG index with deterministic BM25 + TF-IDF hybrid scoring.

    Args:
        query: Natural-language or keyword query string.
        category: Optional category filter (``units``, ``buildings``,
            ``technologies``, ``economy``, ``rules``).
        top_k: Maximum number of results to return.
        index_dir: Optional override directory containing ``knowledge.db``.

    Returns:
        List of matching chunks ordered by descending deterministic hybrid score,
        each with keys ``doc_id``, ``category``, ``entity_name``, ``tier``,
        ``content``, ``metadata``, and ``score``.
    """
    idx_dir = Path(index_dir) if index_dir is not None else DEFAULT_INDEX_DIR
    db_path = idx_dir / "knowledge.db"
    if not db_path.is_file():
        raise FileNotFoundError(
            f"RAG index not found at '{db_path}'. Run 'python ai/rag/build_index.py' first."
        )

    if top_k <= 0 or not isinstance(query, str):
        return []

    raw_tokens = _tokenize(query)
    if not raw_tokens:
        return []

    normalized_category: str | None = None
    if category is not None:
        if not isinstance(category, str):
            return []
        normalized_category = category.strip().lower()
        if normalized_category not in VALID_CATEGORIES:
            return []

    token_weights = _expand_query_tokens(raw_tokens)
    fts_expr = _fts_query_string(token_weights)
    if not fts_expr:
        return []

    conn = sqlite3.connect(f"{db_path.resolve().as_uri()}?mode=ro", uri=True)
    try:
        rows = conn.execute(
            """
            SELECT doc_id, category, entity_name, tier, aliases, content, metadata_json
            FROM chunks
            ORDER BY doc_id ASC
            """
        ).fetchall()
        if not rows:
            return []

        bm25_scores: dict[str, float] = {}
        try:
            fts_rows = conn.execute(
                """
                SELECT doc_id, bm25(chunks_fts, 0.0, 0.4, 2.5, 1.8, 1.0) AS raw_bm25
                FROM chunks_fts
                WHERE chunks_fts MATCH ?
                """,
                (fts_expr,),
            ).fetchall()
            for doc_id, raw_bm25 in fts_rows:
                bm25_pos = max(0.0, -float(raw_bm25))
                bm25_scores[doc_id] = bm25_pos / (bm25_pos + 3.0)
        except sqlite3.OperationalError:
            bm25_scores = {}
    finally:
        conn.close()

    total_docs = len(rows)
    doc_tf_maps: dict[str, Counter[str]] = {}
    doc_entity_tokens: dict[str, set[str]] = {}
    doc_freq: Counter[str] = Counter()

    for doc_id, _cat, entity_name, _tier, aliases, content, _meta_json in rows:
        tf_counts: Counter[str] = Counter()
        ent_toks = _tokenize(entity_name)
        doc_entity_tokens[doc_id] = set(ent_toks)
        for tok in ent_toks:
            tf_counts[tok] += 4
        for tok in _tokenize(aliases):
            tf_counts[tok] += 2
        for tok in _tokenize(content):
            tf_counts[tok] += 1
        doc_tf_maps[doc_id] = tf_counts
        for tok in tf_counts:
            doc_freq[tok] += 1

    idf_map: dict[str, float] = {
        tok: math.log((total_docs + 1.0) / (df + 1.0)) + 1.0
        for tok, df in doc_freq.items()
    }
    default_idf = math.log((total_docs + 1.0) / 1.0) + 1.0

    q_weights: dict[str, float] = {}
    for tok, q_wt in token_weights.items():
        q_weights[tok] = q_wt * idf_map.get(tok, default_idf)
    q_norm = math.sqrt(sum(val * val for val in q_weights.values()))

    results: list[dict[str, Any]] = []
    for doc_id, cat, entity_name, tier, _aliases, content, metadata_json in rows:
        if normalized_category is not None and cat != normalized_category:
            continue

        tf_counts = doc_tf_maps[doc_id]
        doc_vec: dict[str, float] = {}
        doc_sq_sum = 0.0
        for tok, count in tf_counts.items():
            w = (1.0 + math.log(count)) * idf_map[tok]
            doc_vec[tok] = w
            doc_sq_sum += w * w
        doc_norm = math.sqrt(doc_sq_sum)

        cos_sim = 0.0
        if q_norm > 0.0 and doc_norm > 0.0:
            dot = sum(q_w * doc_vec[tok] for tok, q_w in q_weights.items() if tok in doc_vec)
            cos_sim = max(0.0, min(1.0, dot / (q_norm * doc_norm)))

        bm25_norm = bm25_scores.get(doc_id, 0.0)
        ent_set = doc_entity_tokens[doc_id]
        entity_hit = 0.0
        if ent_set and cos_sim > 0.0:
            entity_hit = min(
                1.0,
                sum(token_weights.get(tok, 0.0) for tok in ent_set) / len(ent_set),
            )
        score = round(0.40 * bm25_norm + 0.50 * cos_sim + 0.10 * entity_hit, 6)
        if score <= 0.0:
            continue

        results.append(
            {
                "doc_id": doc_id,
                "category": cat,
                "entity_name": entity_name,
                "tier": int(tier),
                "content": content,
                "metadata": json.loads(metadata_json),
                "score": float(score),
            }
        )

    results.sort(key=lambda item: (-item["score"], item["doc_id"]))
    return results[:top_k]
