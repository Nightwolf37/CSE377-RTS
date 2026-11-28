"""Laya LeJEPA self-supervised tabular encoder (PyTorch primary + pure-Python fallback).

Matches the professor's exact LeJEPA architecture (`laya_core.py` in lab materials):
- PyTorch backend (used automatically when `torch` is installed):
    backbone: n_in -> 128 -> 128 -> 64 (GELU, L2-normalized embedding)
    projector: 64 -> 128 (BatchNorm1d + GELU) -> 16
    loss: (1 - 0.05) * invariance_mse + 0.05 * SIGReg(Epps-Pulley, 256 random projections)
    checkpoint: `laya.pt`
- Pure-Python backend (automatic zero-dependency fallback when `torch` is absent, e.g. Python 3.15):
    backbone: n_in -> 48 -> 32 (GELU, L2-normalized embedding)
    projector: 32 -> 16 (linear projection)
    loss: exact multi-view invariance MSE + Epps-Pulley 1-D SIGReg + AdamW backprop
    checkpoint: `laya_model.json`
"""

from __future__ import annotations

import json
import math
import random
from pathlib import Path
from typing import Any, Mapping, Sequence

try:
    import torch
    import torch.nn as nn
    import torch.nn.functional as F

    HAS_TORCH = True
except ImportError:  # pragma: no cover - exercised when torch is not installed
    torch = None  # type: ignore[assignment]
    nn = None  # type: ignore[assignment]
    F = None  # type: ignore[assignment]
    HAS_TORCH = False


# ---------------------------------------------------------------------------
# PyTorch LeJEPA implementation (exact professor lab recipe)
# ---------------------------------------------------------------------------

if HAS_TORCH:

    class TorchLayaEncoder(nn.Module):
        def __init__(self, n_in: int, emb_dim: int = 64, proj_dim: int = 16) -> None:
            super().__init__()
            self.n_in = n_in
            self.emb_dim = emb_dim
            self.proj_dim = proj_dim
            self.backbone = nn.Sequential(
                nn.Linear(n_in, 128),
                nn.GELU(),
                nn.Linear(128, 128),
                nn.GELU(),
                nn.Linear(128, emb_dim),
            )
            self.proj = nn.Sequential(
                nn.Linear(emb_dim, 128),
                nn.BatchNorm1d(128),
                nn.GELU(),
                nn.Linear(128, proj_dim),
            )

        def forward(self, x: Any) -> tuple[Any, Any]:
            emb = self.backbone(x)
            return emb, self.proj(emb)

        def embed(self, x: Any) -> Any:
            return F.normalize(self.backbone(x), dim=-1)

    def torch_make_views(x: Any, n_views: int = 4, noise: float = 0.05, mask_p: float = 0.2) -> list[Any]:
        views = []
        for _ in range(n_views):
            v = x + noise * torch.randn_like(x)
            v = v * (torch.rand_like(v) > mask_p).float()
            views.append(v)
        return views

    def torch_sigreg_loss(z: Any, n_dirs: int = 256, n_knots: int = 17, t_max: float = 3.0) -> Any:
        A = F.normalize(torch.randn(z.shape[-1], n_dirs, device=z.device), dim=0)
        p = z @ A
        t = torch.linspace(-t_max, t_max, n_knots, device=z.device)
        w = torch.full((n_knots,), 2 * t_max / (n_knots - 1), device=z.device)
        w[0] *= 0.5
        w[-1] *= 0.5
        a = p.unsqueeze(-1) * t
        err = (a.cos().mean(0) - (-0.5 * t**2).exp()) ** 2 + a.sin().mean(0) ** 2
        return (err * (-0.5 * t**2).exp() * w).sum(-1).mean() * z.shape[0]

    def torch_lejepa_loss(net: TorchLayaEncoder, x: Any, lamb: float = 0.05) -> tuple[Any, float, float]:
        projs = torch.stack([net(v)[1] for v in torch_make_views(x)])
        inv = (projs.mean(0) - projs).pow(2).mean()
        reg = sum(torch_sigreg_loss(p) for p in projs) / len(projs)
        return (1 - lamb) * inv + lamb * reg, float(inv.item()), float(reg.item())


# ---------------------------------------------------------------------------
# Pure-Python LeJEPA implementation (zero external ML deps, fast CPU)
# ---------------------------------------------------------------------------

def _gelu(x: float) -> float:
    # Fast tanh approximation matching torch.nn.GELU
    c = 0.7978845608028654  # sqrt(2 / pi)
    inner = c * (x + 0.044715 * x * x * x)
    t = math.tanh(max(-20.0, min(20.0, inner)))
    return 0.5 * x * (1.0 + t)


def _gelu_grad(x: float) -> float:
    c = 0.7978845608028654
    x2 = x * x
    inner = c * (x + 0.044715 * x * x2)
    t = math.tanh(max(-20.0, min(20.0, inner)))
    sech2 = 1.0 - t * t
    return 0.5 * (1.0 + t) + 0.5 * x * sech2 * c * (1.0 + 3.0 * 0.044715 * x2)


def _l2_normalize(vec: list[float]) -> list[float]:
    norm = math.sqrt(sum(v * v for v in vec))
    if norm <= 1e-12:
        return [0.0 for _ in vec]
    inv = 1.0 / norm
    return [v * inv for v in vec]


def cosine_similarity(a: Sequence[float], b: Sequence[float]) -> float:
    return sum(x * y for x, y in zip(a, b))


class PurePythonLayaEncoder:
    """Pure-Python LeJEPA tabular encoder (n_in -> hidden -> emb_dim, proj -> proj_dim)."""

    def __init__(
        self,
        n_in: int,
        hidden_dim: int = 48,
        emb_dim: int = 32,
        proj_dim: int = 16,
        seed: int = 42,
    ) -> None:
        self.n_in = n_in
        self.hidden_dim = hidden_dim
        self.emb_dim = emb_dim
        self.proj_dim = proj_dim

        rng = random.Random(seed)
        self.w1 = self._init_matrix(hidden_dim, n_in, rng)
        self.b1 = [0.0] * hidden_dim
        self.w2 = self._init_matrix(emb_dim, hidden_dim, rng)
        self.b2 = [0.0] * emb_dim
        self.wp = self._init_matrix(proj_dim, emb_dim, rng)
        self.bp = [0.0] * proj_dim

    @staticmethod
    def _init_matrix(rows: int, cols: int, rng: random.Random) -> list[list[float]]:
        scale = math.sqrt(2.0 / max(1, cols))
        return [[rng.gauss(0.0, scale) for _ in range(cols)] for _ in range(rows)]

    def forward_single(self, x: Sequence[float]) -> tuple[list[float], list[float], list[float], list[float]]:
        h1_pre = [
            sum(w * xi for w, xi in zip(row, x)) + b
            for row, b in zip(self.w1, self.b1)
        ]
        h1 = [_gelu(v) for v in h1_pre]
        emb = [
            sum(w * hi for w, hi in zip(row, h1)) + b
            for row, b in zip(self.w2, self.b2)
        ]
        proj = [
            sum(w * ei for w, ei in zip(row, emb)) + b
            for row, b in zip(self.wp, self.bp)
        ]
        return h1_pre, h1, emb, proj

    def embed_single(self, x: Sequence[float]) -> list[float]:
        h1 = [
            _gelu(sum(w * xi for w, xi in zip(row, x)) + b)
            for row, b in zip(self.w1, self.b1)
        ]
        emb = [
            sum(w * hi for w, hi in zip(row, h1)) + b
            for row, b in zip(self.w2, self.b2)
        ]
        return _l2_normalize(emb)

    def embed_batch(self, xs: Sequence[Sequence[float]]) -> list[list[float]]:
        return [self.embed_single(x) for x in xs]

    def to_dict(self) -> dict[str, Any]:
        return {
            "backend": "pure_python",
            "n_in": self.n_in,
            "hidden_dim": self.hidden_dim,
            "emb_dim": self.emb_dim,
            "proj_dim": self.proj_dim,
            "w1": self.w1,
            "b1": self.b1,
            "w2": self.w2,
            "b2": self.b2,
            "wp": self.wp,
            "bp": self.bp,
        }

    @classmethod
    def from_dict(cls, data: Mapping[str, Any]) -> PurePythonLayaEncoder:
        enc = cls(
            n_in=int(data["n_in"]),
            hidden_dim=int(data["hidden_dim"]),
            emb_dim=int(data["emb_dim"]),
            proj_dim=int(data["proj_dim"]),
        )
        enc.w1 = [[float(v) for v in row] for row in data["w1"]]
        enc.b1 = [float(v) for v in data["b1"]]
        enc.w2 = [[float(v) for v in row] for row in data["w2"]]
        enc.b2 = [float(v) for v in data["b2"]]
        enc.wp = [[float(v) for v in row] for row in data["wp"]]
        enc.bp = [float(v) for v in data["bp"]]
        return enc


def _make_pure_views(
    batch: Sequence[Sequence[float]],
    rng: random.Random,
    n_views: int = 2,
    noise: float = 0.05,
    mask_p: float = 0.15,
) -> list[list[list[float]]]:
    views: list[list[list[float]]] = []
    for _ in range(n_views):
        v_batch: list[list[float]] = []
        for row in batch:
            v_row = [
                0.0 if rng.random() < mask_p else (val + rng.gauss(0.0, noise))
                for val in row
            ]
            v_batch.append(v_row)
        views.append(v_batch)
    return views


def _epps_pulley_1d_loss_and_grad(
    projs: Sequence[Sequence[float]],
    rng: random.Random,
    n_dirs: int = 16,
) -> tuple[float, list[list[float]]]:
    """Sketched Isotropic Gaussian Regularization (SIGReg) via Epps-Pulley test + analytic gradient."""
    n = len(projs)
    d = len(projs[0])
    knots = (-2.4, -1.6, -0.8, 0.0, 0.8, 1.6, 2.4)
    dt = 0.8
    weights = [dt * (0.5 if i in (0, len(knots) - 1) else 1.0) * math.exp(-0.5 * t * t) for i, t in enumerate(knots)]
    target_cos = [math.exp(-0.5 * t * t) for t in knots]

    grad = [[0.0] * d for _ in range(n)]
    total_loss = 0.0
    inv_n = 1.0 / max(1, n)
    scale_dir = 1.0 / max(1, n_dirs)

    for _ in range(n_dirs):
        raw_dir = [rng.gauss(0.0, 1.0) for _ in range(d)]
        direction = _l2_normalize(raw_dir)
        p = [sum(z_j * a_j for z_j, a_j in zip(z, direction)) for z in projs]

        dp = [0.0] * n
        dir_loss = 0.0
        for t, w, tc in zip(knots, weights, target_cos):
            cos_vals = [math.cos(pi * t) for pi in p]
            sin_vals = [math.sin(pi * t) for pi in p]
            m_cos = sum(cos_vals) * inv_n
            m_sin = sum(sin_vals) * inv_n
            err_c = m_cos - tc
            err_s = m_sin
            dir_loss += (err_c * err_c + err_s * err_s) * w
            coeff = 2.0 * w * t * scale_dir
            for i in range(n):
                dp[i] += coeff * (-err_c * sin_vals[i] + err_s * cos_vals[i])

        total_loss += dir_loss * n * scale_dir
        for i in range(n):
            dpi = dp[i]
            g_row = grad[i]
            for j in range(d):
                g_row[j] += dpi * direction[j]

    return total_loss, grad


def train_pure_python_lejepa(
    xs: Sequence[Sequence[float]],
    *,
    epochs: int = 35,
    batch_size: int = 32,
    lr: float = 3e-3,
    weight_decay: float = 1e-4,
    lamb: float = 0.05,
    seed: int = 42,
) -> tuple[PurePythonLayaEncoder, dict[str, float]]:
    """Train PurePythonLayaEncoder self-supervised with LeJEPA invariance + SIGReg loss."""
    n_samples = len(xs)
    n_in = len(xs[0])
    enc = PurePythonLayaEncoder(n_in=n_in, seed=seed)
    rng = random.Random(seed)

    # AdamW state
    def zeros_like_2d(m: list[list[float]]) -> list[list[float]]:
        return [[0.0] * len(row) for row in m]

    m_w1, v_w1 = zeros_like_2d(enc.w1), zeros_like_2d(enc.w1)
    m_b1, v_b1 = [0.0] * enc.hidden_dim, [0.0] * enc.hidden_dim
    m_w2, v_w2 = zeros_like_2d(enc.w2), zeros_like_2d(enc.w2)
    m_b2, v_b2 = [0.0] * enc.emb_dim, [0.0] * enc.emb_dim
    m_wp, v_wp = zeros_like_2d(enc.wp), zeros_like_2d(enc.wp)
    m_bp, v_bp = [0.0] * enc.proj_dim, [0.0] * enc.proj_dim

    step = 0
    beta1, beta2, eps = 0.9, 0.999, 1e-8
    last_inv, last_reg, last_loss = 0.0, 0.0, 0.0
    indices = list(range(n_samples))

    for _epoch in range(epochs):
        rng.shuffle(indices)
        # Bound per-epoch mini-batches for predictable CPU speed (~1-3s total)
        epoch_batches = min(8, max(1, n_samples // batch_size))
        for b_idx in range(epoch_batches):
            start = (b_idx * batch_size) % n_samples
            batch_ids = [indices[(start + k) % n_samples] for k in range(min(batch_size, n_samples))]
            batch = [xs[i] for i in batch_ids]
            views = _make_pure_views(batch, rng, n_views=2)

            # Forward both views
            caches = [[enc.forward_single(x) for x in v] for v in views]
            projs_by_view = [[c[3] for c in vc] for vc in caches]
            n_b = len(batch)
            d_p = enc.proj_dim

            # Invariance MSE loss + gradient wrt proj
            mean_proj = [
                [0.5 * (projs_by_view[0][i][j] + projs_by_view[1][i][j]) for j in range(d_p)]
                for i in range(n_b)
            ]
            inv_loss = 0.0
            d_projs = [[[0.0] * d_p for _ in range(n_b)] for _ in range(2)]
            inv_scale = 2.0 / (2 * n_b * d_p)
            for v_idx in range(2):
                for i in range(n_b):
                    for j in range(d_p):
                        diff = projs_by_view[v_idx][i][j] - mean_proj[i][j]
                        inv_loss += diff * diff
                        d_projs[v_idx][i][j] += (1.0 - lamb) * inv_scale * diff
            inv_loss /= (2 * n_b * d_p)

            # SIGReg loss + gradient wrt proj
            reg_loss = 0.0
            for v_idx in range(2):
                r_l, r_g = _epps_pulley_1d_loss_and_grad(projs_by_view[v_idx], rng, n_dirs=12)
                reg_loss += 0.5 * r_l
                for i in range(n_b):
                    for j in range(d_p):
                        d_projs[v_idx][i][j] += 0.5 * lamb * r_g[i][j]

            # Backprop through wp -> w2 -> w1
            gw1 = zeros_like_2d(enc.w1)
            gb1 = [0.0] * enc.hidden_dim
            gw2 = zeros_like_2d(enc.w2)
            gb2 = [0.0] * enc.emb_dim
            gwp = zeros_like_2d(enc.wp)
            gbp = [0.0] * enc.proj_dim

            for v_idx in range(2):
                v_inputs = views[v_idx]
                v_cache = caches[v_idx]
                for i in range(n_b):
                    x_i = v_inputs[i]
                    h1_pre, h1, emb, _ = v_cache[i]
                    dp_i = d_projs[v_idx][i]

                    d_emb = [0.0] * enc.emb_dim
                    for r in range(enc.proj_dim):
                        dr = dp_i[r]
                        gbp[r] += dr
                        wp_r = enc.wp[r]
                        gwp_r = gwp[r]
                        for c in range(enc.emb_dim):
                            gwp_r[c] += dr * emb[c]
                            d_emb[c] += dr * wp_r[c]

                    d_h1 = [0.0] * enc.hidden_dim
                    for r in range(enc.emb_dim):
                        dr = d_emb[r]
                        gb2[r] += dr
                        w2_r = enc.w2[r]
                        gw2_r = gw2[r]
                        for c in range(enc.hidden_dim):
                            gw2_r[c] += dr * h1[c]
                            d_h1[c] += dr * w2_r[c]

                    for r in range(enc.hidden_dim):
                        dr = d_h1[r] * _gelu_grad(h1_pre[r])
                        gb1[r] += dr
                        gw1_r = gw1[r]
                        for c in range(n_in):
                            gw1_r[c] += dr * x_i[c]

            # AdamW update
            step += 1
            bc1 = 1.0 - beta1**step
            bc2 = 1.0 - beta2**step
            for param, grad, m, v in (
                (enc.w1, gw1, m_w1, v_w1),
                (enc.w2, gw2, m_w2, v_w2),
                (enc.wp, gwp, m_wp, v_wp),
            ):
                for r in range(len(param)):
                    pr, gr, mr, vr = param[r], grad[r], m[r], v[r]
                    for c in range(len(pr)):
                        g = max(-5.0, min(5.0, gr[c]))
                        mr[c] = beta1 * mr[c] + (1.0 - beta1) * g
                        vr[c] = beta2 * vr[c] + (1.0 - beta2) * g * g
                        m_hat = mr[c] / bc1
                        v_hat = vr[c] / bc2
                        pr[c] = pr[c] * (1.0 - lr * weight_decay) - lr * m_hat / (math.sqrt(v_hat) + eps)

            for param, grad, m, v in (
                (enc.b1, gb1, m_b1, v_b1),
                (enc.b2, gb2, m_b2, v_b2),
                (enc.bp, gbp, m_bp, v_bp),
            ):
                for r in range(len(param)):
                    g = max(-5.0, min(5.0, grad[r]))
                    m[r] = beta1 * m[r] + (1.0 - beta1) * g
                    v[r] = beta2 * v[r] + (1.0 - beta2) * g * g
                    param[r] -= lr * (m[r] / bc1) / (math.sqrt(v[r] / bc2) + eps)

            last_inv = inv_loss
            last_reg = reg_loss
            last_loss = (1.0 - lamb) * inv_loss + lamb * reg_loss

    return enc, {
        "loss": round(last_loss, 5),
        "invariance": round(last_inv, 5),
        "sigreg": round(last_reg, 5),
    }


# ---------------------------------------------------------------------------
# Unified Checkpoint Wrapper (PyTorch or Pure Python)
# ---------------------------------------------------------------------------

def compute_standardization(xs: Sequence[Sequence[float]]) -> tuple[list[float], list[float]]:
    n = max(1, len(xs))
    d = len(xs[0])
    mean = [sum(row[j] for row in xs) / n for j in range(d)]
    std = []
    for j in range(d):
        var = sum((row[j] - mean[j]) ** 2 for row in xs) / n
        std.append(max(1e-6, math.sqrt(var)))
    return mean, std


def standardize_vectors(
    xs: Sequence[Sequence[float]],
    mean: Sequence[float],
    std: Sequence[float],
) -> list[list[float]]:
    return [
        [(val - m) / s for val, m, s in zip(row, mean, std)]
        for row in xs
    ]


class LayaModelBundle:
    """Backend-agnostic Laya LeJEPA encoder + standardization stats."""

    def __init__(
        self,
        *,
        backend: str,
        encoder: Any,
        mean: list[float],
        std: list[float],
        n_in: int,
    ) -> None:
        self.backend = backend
        self.encoder = encoder
        self.mean = mean
        self.std = std
        self.n_in = n_in

    def embed_features(self, raw_vectors: Sequence[Sequence[float]]) -> list[list[float]]:
        if not raw_vectors:
            return []
        normed = standardize_vectors(raw_vectors, self.mean, self.std)
        if self.backend == "torch" and HAS_TORCH:
            with torch.no_grad():
                x = torch.tensor(normed, dtype=torch.float32)
                z = self.encoder.embed(x)
                return z.cpu().tolist()
        return self.encoder.embed_batch(normed)

    def save(self, model_dir: Path) -> Path:
        model_dir.mkdir(parents=True, exist_ok=True)
        if self.backend == "torch" and HAS_TORCH:
            pt_path = model_dir / "laya.pt"
            torch.save(
                {
                    "backend": "torch",
                    "state_dict": self.encoder.state_dict(),
                    "mean": torch.tensor(self.mean, dtype=torch.float32),
                    "std": torch.tensor(self.std, dtype=torch.float32),
                    "n_in": self.n_in,
                },
                pt_path,
            )
            return pt_path
        json_path = model_dir / "laya_model.json"
        payload = {
            "backend": "pure_python",
            "n_in": self.n_in,
            "mean": self.mean,
            "std": self.std,
            "encoder": self.encoder.to_dict(),
        }
        json_path.write_text(json.dumps(payload), encoding="utf-8")
        return json_path

    @classmethod
    def load(cls, model_dir: Path) -> LayaModelBundle:
        pt_path = model_dir / "laya.pt"
        json_path = model_dir / "laya_model.json"
        if HAS_TORCH and pt_path.is_file():
            ckpt = torch.load(pt_path, weights_only=True)
            n_in = int(ckpt["n_in"])
            net = TorchLayaEncoder(n_in=n_in)
            net.load_state_dict(ckpt["state_dict"])
            net.eval()
            return cls(
                backend="torch",
                encoder=net,
                mean=ckpt["mean"].tolist(),
                std=ckpt["std"].tolist(),
                n_in=n_in,
            )
        if json_path.is_file():
            data = json.loads(json_path.read_text(encoding="utf-8"))
            enc = PurePythonLayaEncoder.from_dict(data["encoder"])
            return cls(
                backend="pure_python",
                encoder=enc,
                mean=[float(v) for v in data["mean"]],
                std=[float(v) for v in data["std"]],
                n_in=int(data["n_in"]),
            )
        raise FileNotFoundError(
            f"No Laya checkpoint found in {model_dir} (expected laya.pt or laya_model.json). "
            "Run `python ai/laya/laya_train.py` first."
        )
