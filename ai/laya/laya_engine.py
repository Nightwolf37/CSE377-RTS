"""3-Head Masked kNN Retrieval & Live Teaching Engine for CSE377-RTS Laya.

Implements the professor's runtime decision loop (`laya.md` & `laya_server.py`):
- Embeds compact 28-feature RTS state through trained LeJEPA encoder
- Computes cosine similarity against memory (`examples.jsonl` + `distilled.jsonl` + `taught.jsonl`)
- Computes global `novelty = 1 - max(sim)` (`>= 0.25` -> unfamiliar)
- Independently votes on each of the 3 heads (`production`, `workers`, `army`)
  strictly restricted to that head's legal action mask (`K = 9`, `T = 0.1`,
  `TAUGHT_WEIGHT = 2.0`)
- Flags `should_escalate = (min_conf < 0.60) or (novelty >= 0.25)` for Hybrid LLM fallback
- Live `teach()` appends to `taught.jsonl` and in-memory embeddings immediately (zero retrain)
"""

from __future__ import annotations

import json
import math
import time
from pathlib import Path
from typing import Any, Mapping, Sequence

from ai.laya.laya_core import LayaModelBundle, cosine_similarity
from ai.laya.laya_train import train_laya
from ai.laya.make_dataset import DEFAULT_DATA_DIR
from ai.laya.rts_state import (
    ACTIONS_BY_HEAD,
    HEADS,
    classify_phase,
    featurize,
    hard_legal_actions,
    project_snapshot_to_laya_state,
    soft_legal_actions,
)

HERE = Path(__file__).resolve().parent

DEFAULT_K = 9
DEFAULT_TEMPERATURE = 0.1
DEFAULT_TAUGHT_WEIGHT = 2.0
DEFAULT_UNFAMILIAR_THRESHOLD = 0.25
DEFAULT_CONFIDENCE_THRESHOLD = 0.60


def _softmax_sims(sims: Sequence[float], temperature: float) -> list[float]:
    if not sims:
        return []
    t = max(1e-6, float(temperature))
    m = max(sims)
    exps = [math.exp((s - m) / t) for s in sims]
    total = sum(exps)
    return [e / total for e in exps]


def _normalize_memory_moves(item: Mapping[str, Any]) -> dict[str, str]:
    moves = item.get("moves")
    if isinstance(moves, Mapping):
        return {h: str(moves[h]) for h in HEADS if h in moves and moves[h]}
    # Single-head taught entry compatibility
    head = item.get("head")
    move = item.get("move")
    if isinstance(head, str) and head in HEADS and isinstance(move, str) and move:
        return {head: move}
    return {}


class LayaEngine:
    """In-memory 3-head LeJEPA retrieval engine with instant zero-retrain teaching."""

    def __init__(
        self,
        *,
        model_dir: Path = HERE,
        data_dir: Path = DEFAULT_DATA_DIR,
        k: int = DEFAULT_K,
        temperature: float = DEFAULT_TEMPERATURE,
        taught_weight: float = DEFAULT_TAUGHT_WEIGHT,
        unfamiliar_threshold: float = DEFAULT_UNFAMILIAR_THRESHOLD,
        confidence_threshold: float = DEFAULT_CONFIDENCE_THRESHOLD,
        auto_train_if_missing: bool = True,
    ) -> None:
        self.model_dir = Path(model_dir)
        self.data_dir = Path(data_dir)
        self.k = max(1, int(k))
        self.temperature = float(temperature)
        self.taught_weight = float(taught_weight)
        self.unfamiliar_threshold = float(unfamiliar_threshold)
        self.confidence_threshold = float(confidence_threshold)

        try:
            self.bundle = LayaModelBundle.load(self.model_dir)
        except FileNotFoundError:
            if not auto_train_if_missing:
                raise
            self.bundle, _, _ = train_laya(data_dir=self.data_dir, model_dir=self.model_dir)

        self.memory: list[dict[str, Any]] = []
        self.embeddings: list[list[float]] = []
        self._last_state_by_player: dict[int, dict[str, Any]] = {}
        self.reload_memory()

    def reload_memory(self) -> int:
        self.memory = []
        for fname in ("examples.jsonl", "distilled.jsonl", "taught.jsonl"):
            p = self.data_dir / fname
            if p.is_file():
                for line in p.read_text(encoding="utf-8").splitlines():
                    line = line.strip()
                    if not line:
                        continue
                    rec = json.loads(line)
                    rec["_moves"] = _normalize_memory_moves(rec)
                    self.memory.append(rec)

        if self.memory:
            raw_feats = [featurize(m["state"]) for m in self.memory]
            self.embeddings = self.bundle.embed_features(raw_feats)
        else:
            self.embeddings = []
        return len(self.memory)

    @property
    def taught_count(self) -> int:
        return sum(1 for m in self.memory if str(m.get("id", "")).startswith("taught"))

    def health(self) -> dict[str, Any]:
        return {
            "status": "ok",
            "backend": self.bundle.backend,
            "memory": len(self.memory),
            "taught": self.taught_count,
            "distilled": sum(1 for m in self.memory if m.get("source") == "llm_distilled"),
            "heads": list(HEADS),
        }

    def decide(
        self,
        state: Mapping[str, Any],
        *,
        legal_actions: Mapping[str, Sequence[str]] | None = None,
        use_soft_mask: bool = True,
    ) -> dict[str, Any]:
        """Vote independently on Production, Workers, and Army heads within legal masks."""
        t0 = time.perf_counter()
        state_copy = dict(state)
        phase = str(state_copy.get("phase") or classify_phase(state_copy))
        state_copy["phase"] = phase
        state_version = int(state_copy.get("stateVersion", 1))

        if legal_actions is not None:
            resolved_legal = {
                h: [str(a) for a in (legal_actions.get(h) or []) if str(a) in ACTIONS_BY_HEAD[h]]
                for h in HEADS
            }
            # Fallback to computed hard mask if caller omitted any head
            computed_hard = hard_legal_actions(state_copy)
            for h in HEADS:
                if not resolved_legal[h]:
                    resolved_legal[h] = computed_hard[h]
        else:
            hard = hard_legal_actions(state_copy)
            resolved_legal = soft_legal_actions(state_copy, hard) if use_soft_mask else hard

        z = self.bundle.embed_features([featurize(state_copy)])[0]
        sims = [cosine_similarity(emb, z) for emb in self.embeddings]
        max_sim = max(sims) if sims else 0.0
        novelty = round(max(0.0, 1.0 - max_sim), 3)
        is_unfamiliar = novelty >= self.unfamiliar_threshold

        heads_out: dict[str, dict[str, Any]] = {}
        retrieved_notes: list[str] = []

        for head in HEADS:
            legal_set = set(resolved_legal[head])
            candidates = [
                (sims[i], i, self.memory[i]["_moves"][head])
                for i in range(len(self.memory))
                if head in self.memory[i]["_moves"] and self.memory[i]["_moves"][head] in legal_set
            ]

            if not candidates:
                fallback_action = resolved_legal[head][0]
                heads_out[head] = {
                    "action": fallback_action,
                    "confidence": 0.0,
                    "neighbors": [],
                    "agree": 0,
                    "k": 0,
                    "reason": f"No stored {head} example matched legal mask; fallback to {fallback_action}.",
                    "legalActions": list(resolved_legal[head]),
                }
                continue

            candidates.sort(key=lambda item: (-item[0], item[1]))
            top = candidates[: min(self.k, len(candidates))]
            weights = _softmax_sims([c[0] for c in top], self.temperature)

            votes: dict[str, float] = {}
            for (_sim, mem_idx, move), w in zip(top, weights):
                is_taught = str(self.memory[mem_idx].get("id", "")).startswith("taught")
                boost = self.taught_weight if is_taught else 1.0
                votes[move] = votes.get(move, 0.0) + w * boost

            action = max(votes, key=lambda m: (votes[m], m))
            total_vote = sum(votes.values())
            conf = round(votes[action] / total_vote, 3) if total_vote > 0 else 0.0
            best_idx = next(mem_idx for (_sim, mem_idx, move) in top if move == action)
            agree = sum(1 for (_sim, _idx, move) in top if move == action)
            note = str(self.memory[best_idx].get("note") or f"{head}={action}")
            reason = f"{note} ({agree}/{len(top)} similar situations agree)"
            if is_unfamiliar:
                reason = f"Unfamiliar situation (novelty={novelty:.2f}). Closest: {note}"

            if note not in retrieved_notes:
                retrieved_notes.append(note)

            heads_out[head] = {
                "action": action,
                "confidence": conf,
                "neighbors": [str(self.memory[mem_idx].get("id", mem_idx)) for (_s, mem_idx, _m) in top],
                "agree": agree,
                "k": len(top),
                "reason": reason,
                "legalActions": list(resolved_legal[head]),
            }

        head_confs = [heads_out[h]["confidence"] for h in HEADS]
        overall_conf = round(sum(head_confs) / len(head_confs), 3)
        min_conf = min(head_confs)
        should_escalate = is_unfamiliar or (overall_conf < self.confidence_threshold)

        latency_ms = round((time.perf_counter() - t0) * 1000.0, 3)
        return {
            "stateVersion": state_version,
            "phase": phase,
            "heads": heads_out,
            "actions": {h: heads_out[h]["action"] for h in HEADS},
            "confidence": overall_conf,
            "minHeadConfidence": min_conf,
            "novelty": novelty,
            "isUnfamiliar": is_unfamiliar,
            "shouldEscalate": should_escalate,
            "retrievedNotes": retrieved_notes,
            "latencyMs": latency_ms,
        }

    def decide_from_snapshot(
        self,
        snapshot: Mapping[str, Any],
        *,
        use_soft_mask: bool = True,
    ) -> tuple[dict[str, Any], dict[str, Any]]:
        """Project an `AiSafeSnapshot` (tracking per-player recentEvents) and run 3-head decision."""
        player_id = int(snapshot.get("PlayerId", 0))
        prev = self._last_state_by_player.get(player_id)
        state = project_snapshot_to_laya_state(snapshot, prev_state=prev)
        self._last_state_by_player[player_id] = state
        decision = self.decide(state, use_soft_mask=use_soft_mask)
        return state, decision

    def teach(
        self,
        *,
        state: Mapping[str, Any],
        moves: Mapping[str, str] | None = None,
        head: str | None = None,
        move: str | None = None,
        note: str = "",
    ) -> dict[str, Any]:
        """Store a live-taught example immediately (zero retraining, 2.0x vote weight)."""
        normalized_moves: dict[str, str] = {}
        if moves:
            for h, m in moves.items():
                if h not in HEADS:
                    raise ValueError(f"Unknown Laya head {h!r}; expected one of {HEADS}.")
                if m not in ACTIONS_BY_HEAD[h]:
                    raise ValueError(f"Unknown action {m!r} for head {h!r}.")
                normalized_moves[h] = m
        elif head and move:
            if head not in HEADS:
                raise ValueError(f"Unknown Laya head {head!r}; expected one of {HEADS}.")
            if move not in ACTIONS_BY_HEAD[head]:
                raise ValueError(f"Unknown action {move!r} for head {head!r}.")
            normalized_moves[head] = move
        else:
            raise ValueError("Provide either `moves={head: action}` or both `head` and `move`.")

        state_copy = dict(state)
        state_copy["phase"] = str(state_copy.get("phase") or classify_phase(state_copy))
        ex_id = f"taught-{len(self.memory):04d}"
        summary_str = ", ".join(f"{h}={m}" for h, m in normalized_moves.items())
        record = {
            "id": ex_id,
            "source": "taught",
            "moves": normalized_moves,
            "note": note.strip() or f"Taught in game: {summary_str}",
            "state": state_copy,
        }

        self.data_dir.mkdir(parents=True, exist_ok=True)
        taught_path = self.data_dir / "taught.jsonl"
        with taught_path.open("a", encoding="utf-8", newline="\n") as fh:
            fh.write(json.dumps(record, ensure_ascii=False) + "\n")

        mem_entry = dict(record)
        mem_entry["_moves"] = dict(normalized_moves)
        self.memory.append(mem_entry)
        self.embeddings.append(self.bundle.embed_features([featurize(state_copy)])[0])

        return {
            "stored": ex_id,
            "moves": normalized_moves,
            "memory": len(self.memory),
            "taught": self.taught_count,
        }
