"""Train Laya's self-supervised LeJEPA encoder (zero action labels used during training).

Reads `ai/laya/data/examples.jsonl` (and optional `distilled.jsonl`), standardizes
the 28 RTS features, trains the LeJEPA encoder with invariance + SIGReg loss, and
saves `ai/laya/laya.pt` (PyTorch) or `ai/laya/laya_model.json` (pure-Python fallback).

Usage:
    python ai/laya/laya_train.py
"""

from __future__ import annotations

import json
import sys
import time
from pathlib import Path
from typing import Any

HERE = Path(__file__).resolve().parent
REPO_ROOT = HERE.parents[1]
if str(REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT))

from ai.laya.laya_core import (  # noqa: E402
    HAS_TORCH,
    LayaModelBundle,
    compute_standardization,
    standardize_vectors,
    train_pure_python_lejepa,
)
from ai.laya.make_dataset import DEFAULT_DATA_DIR, DEFAULT_EXAMPLES_PATH, build_dataset  # noqa: E402
from ai.laya.rts_state import featurize  # noqa: E402


def load_training_states(data_dir: Path = DEFAULT_DATA_DIR) -> list[dict[str, Any]]:
    states: list[dict[str, Any]] = []
    for fname in ("examples.jsonl", "distilled.jsonl"):
        p = data_dir / fname
        if p.is_file():
            for line in p.read_text(encoding="utf-8").splitlines():
                line = line.strip()
                if line:
                    states.append(json.loads(line)["state"])
    return states


def train_laya(
    *,
    data_dir: Path = DEFAULT_DATA_DIR,
    model_dir: Path = HERE,
    epochs: int | None = None,
    seed: int = 42,
) -> tuple[LayaModelBundle, Path, dict[str, Any]]:
    t0 = time.perf_counter()
    if not (data_dir / "examples.jsonl").is_file():
        build_dataset(output_path=data_dir / "examples.jsonl")

    states = load_training_states(data_dir)
    if not states:
        raise RuntimeError(f"No training states found in {data_dir}")

    raw_x = [featurize(s) for s in states]
    mean, std = compute_standardization(raw_x)
    norm_x = standardize_vectors(raw_x, mean, std)
    n_in = len(raw_x[0])

    if HAS_TORCH:
        import torch
        from ai.laya.laya_core import TorchLayaEncoder, torch_lejepa_loss

        torch.manual_seed(seed)
        x_tensor = torch.tensor(norm_x, dtype=torch.float32)
        net = TorchLayaEncoder(n_in=n_in)
        opt = torch.optim.AdamW(net.parameters(), lr=3e-3, weight_decay=1e-4)
        n_epochs = epochs or 250
        batch_size = min(256, len(norm_x))
        inv_val, reg_val, loss_val = 0.0, 0.0, 0.0
        for _ep in range(n_epochs):
            perm = torch.randperm(len(x_tensor))
            for i in range(0, len(x_tensor), batch_size):
                batch = x_tensor[perm[i : i + batch_size]]
                if len(batch) < 4:
                    continue
                loss, inv_val, reg_val = torch_lejepa_loss(net, batch)
                opt.zero_grad()
                loss.backward()
                opt.step()
                loss_val = float(loss.item())
        net.eval()
        bundle = LayaModelBundle(
            backend="torch",
            encoder=net,
            mean=mean,
            std=std,
            n_in=n_in,
        )
        metrics = {
            "backend": "torch",
            "samples": len(states),
            "epochs": n_epochs,
            "loss": round(loss_val, 5),
            "invariance": round(inv_val, 5),
            "sigreg": round(reg_val, 5),
        }
    else:
        n_epochs = epochs or 30
        enc, loss_metrics = train_pure_python_lejepa(norm_x, epochs=n_epochs, seed=seed)
        bundle = LayaModelBundle(
            backend="pure_python",
            encoder=enc,
            mean=mean,
            std=std,
            n_in=n_in,
        )
        metrics = {
            "backend": "pure_python",
            "samples": len(states),
            "epochs": n_epochs,
            **loss_metrics,
        }

    saved_path = bundle.save(model_dir)
    metrics["train_seconds"] = round(time.perf_counter() - t0, 2)
    metrics["checkpoint"] = str(saved_path)
    return bundle, saved_path, metrics


def main() -> None:
    _, saved_path, metrics = train_laya()
    print(f"Trained Laya ({metrics['backend']}) on {metrics['samples']} states in {metrics['train_seconds']}s")
    print(f"Final loss={metrics['loss']} (inv={metrics['invariance']}, sigreg={metrics['sigreg']}) -> {saved_path}")


if __name__ == "__main__":
    main()
