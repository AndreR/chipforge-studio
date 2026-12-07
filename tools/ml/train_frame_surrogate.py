#!/usr/bin/env python3
"""
ChipForge Stage 2C Prototype: 1-Tap-Markov Frame-Level Forward Surrogate (BF16/FP16 MLP)
Trains on complete 16-tick trajectories rendered via reSID-fp + 16x24 ERB frontend,
then evaluates frame MAE, R^2, trajectory Spearman rank correlation, and RTX 4090 throughput.
"""

import argparse
import contextlib
import struct
import time
from pathlib import Path
import numpy as np
import torch
import torch.nn as nn
import torch.nn.functional as F

MAGIC = 0x43464653
FRAMES_PER_TRAJ = 16


def load_frame_dataset(path: Path):
    if not path.exists():
        raise FileNotFoundError(f"Dataset not found: {path}")
    with open(path, "rb") as f:
        header = f.read(16)
        if len(header) != 16:
            raise ValueError(f"Truncated header in {path}")
        magic, n_rows, n_in, n_out = struct.unpack("<4I", header)
        if magic != MAGIC:
            raise ValueError(f"Bad magic {hex(magic)}")
        if n_rows == 0 or n_in == 0 or n_out == 0:
            raise ValueError(f"Empty/invalid dataset shape: rows={n_rows}, n_in={n_in}, n_out={n_out}")
        stride = n_in + n_out
        arr = np.fromfile(f, dtype="<f4", count=n_rows * stride)
        if arr.size != n_rows * stride:
            raise ValueError(f"Truncated dataset {path}: expected {n_rows * stride} floats, got {arr.size}")
        arr = arr.reshape(n_rows, stride)
    x = arr[:, :n_in].copy()
    y = arr[:, n_in:].copy()
    return x, y, n_in, n_out


class FrameSurrogateMLP(nn.Module):
    def __init__(self, n_in: int, n_out: int, hidden: int = 256):
        super().__init__()
        self.net = nn.Sequential(
            nn.Linear(n_in, hidden),
            nn.SiLU(),
            nn.Linear(hidden, hidden),
            nn.SiLU(),
            nn.Linear(hidden, hidden),
            nn.SiLU(),
            nn.Linear(hidden, hidden),
            nn.SiLU(),
            nn.Linear(hidden, n_out),
        )

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        return torch.sigmoid(self.net(x))


def spearman_corr(a: np.ndarray, b: np.ndarray) -> float:
    ra = np.argsort(np.argsort(a)).astype(np.float64)
    rb = np.argsort(np.argsort(b)).astype(np.float64)
    ra -= ra.mean()
    rb -= rb.mean()
    denom = np.sqrt((ra * ra).sum() * (rb * rb).sum())
    return float((ra * rb).sum() / denom) if denom > 1e-12 else 0.0


def parse_args():
    default_data = Path(__file__).resolve().parent / "frame_traj_8580.bin"
    ap = argparse.ArgumentParser(description="Train Stage 2C 1-Tap-Markov frame forward surrogate")
    ap.add_argument("--data", type=Path, default=default_data, help=f"Training binary path (default: {default_data})")
    ap.add_argument("--epochs", type=int, default=35, help="Training epochs (default: 35)")
    ap.add_argument("--batch-size", type=int, default=16384, help="Batch size (default: 16384)")
    ap.add_argument("--hidden", type=int, default=512, help="Hidden layer width (default: 512)")
    ap.add_argument("--lr", type=float, default=3e-3, help="AdamW learning rate (default: 3e-3)")
    ap.add_argument("--device", default="auto", choices=["auto", "cuda", "cpu"], help="Torch device (default: auto)")
    return ap.parse_args()


def main():
    args = parse_args()
    x, y, n_in, n_out = load_frame_dataset(args.data)
    n_traj = len(x) // FRAMES_PER_TRAJ
    if n_traj < 2:
        raise ValueError(f"Need at least 2 trajectories ({2 * FRAMES_PER_TRAJ} frames), got {len(x)} frames")
    usable_rows = n_traj * FRAMES_PER_TRAJ
    x, y = x[:usable_rows], y[:usable_rows]
    print(f"Loaded {len(x)} frames ({n_traj} trajectories), n_in={n_in}, n_out={n_out}")

    # Split by trajectory (90% train, 10% val)
    split_traj = min(n_traj - 1, max(1, int(n_traj * 0.9)))
    split_row = split_traj * FRAMES_PER_TRAJ

    if args.device == "auto":
        device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    else:
        device = torch.device(args.device)
    use_amp = device.type == "cuda"
    amp_ctx = lambda: torch.amp.autocast("cuda", dtype=torch.bfloat16) if use_amp else contextlib.nullcontext()

    x_tr = torch.from_numpy(x[:split_row]).to(device)
    y_tr = torch.from_numpy(y[:split_row]).to(device)
    x_va = torch.from_numpy(x[split_row:]).to(device)
    y_va = torch.from_numpy(y[split_row:]).to(device)

    model = FrameSurrogateMLP(n_in, n_out, hidden=args.hidden).to(device)
    n_params = sum(p.numel() for p in model.parameters())
    print(f"Model: 4x{args.hidden} SiLU MLP ({n_params:,} params) on {device}")

    opt = torch.optim.AdamW(model.parameters(), lr=args.lr, weight_decay=1e-4)
    epochs = max(1, args.epochs)
    batch_size = max(1, args.batch_size)
    sched = torch.optim.lr_scheduler.CosineAnnealingLR(opt, T_max=epochs)

    t0 = time.perf_counter()
    for ep in range(1, epochs + 1):
        model.train()
        perm = torch.randperm(len(x_tr), device=device)
        tot_loss = 0.0
        n_batches = 0
        for i in range(0, len(x_tr), batch_size):
            idx = perm[i : i + batch_size]
            xb, yb = x_tr[idx], y_tr[idx]
            opt.zero_grad(set_to_none=True)
            with amp_ctx():
                pred = model(xb)
                loss = F.mse_loss(pred.float(), yb)
            loss.backward()
            opt.step()
            tot_loss += float(loss.item())
            n_batches += 1
        sched.step()
        if ep in (1, 5, 10, 20, 30, epochs):
            model.eval()
            with torch.no_grad(), amp_ctx():
                vp = model(x_va).float()
                v_mae = float((vp - y_va).abs().mean().item())
                v_mse = float(F.mse_loss(vp, y_va).item())
            print(f"Epoch {ep:2d}/{epochs} | train_mse={tot_loss/n_batches:.5f} | val_mae={v_mae:.5f} | val_mse={v_mse:.5f}")
    train_s = time.perf_counter() - t0
    print(f"Training done in {train_s:.2f}s")

    # Evaluate R^2 and Trajectory-level Spearman Rank Correlation
    model.eval()
    with torch.no_grad(), amp_ctx():
        vp = model(x_va).float().cpu().numpy()
    yt = y_va.cpu().numpy()

    ss_res = float(((vp - yt) ** 2).sum())
    ss_tot = float(((yt - yt.mean()) ** 2).sum())
    r2 = 1.0 - ss_res / ss_tot if ss_tot > 1e-12 else 0.0
    mae = float(np.abs(vp - yt).mean())
    print(f"Held-out Frame MAE={mae:.5f}, R^2={r2:.4f}")

    n_val_traj = len(vp) // FRAMES_PER_TRAJ
    if n_val_traj >= 4:
        vp_traj = vp[: n_val_traj * FRAMES_PER_TRAJ].reshape(n_val_traj, FRAMES_PER_TRAJ * n_out)
        yt_traj = yt[: n_val_traj * FRAMES_PER_TRAJ].reshape(n_val_traj, FRAMES_PER_TRAJ * n_out)

        n_cand = min(1000, n_val_traj // 2)
        n_targets = min(50, n_val_traj - n_cand)
        rng = np.random.default_rng(42)
        rhos = []
        cand_pool = yt_traj[:n_cand]
        cand_pred = vp_traj[:n_cand]
        target_indices = rng.choice(np.arange(n_cand, n_val_traj), size=n_targets, replace=False)
        for t_idx in target_indices:
            target = yt_traj[t_idx]
            # Asymmetric ERB loss (invented energy 3x)
            d_true = cand_pool - target
            l_true = np.where(d_true > 0, 3.0 * d_true * d_true, d_true * d_true).mean(axis=1)
            d_pred = cand_pred - target
            l_pred = np.where(d_pred > 0, 3.0 * d_pred * d_pred, d_pred * d_pred).mean(axis=1)
            rhos.append(spearman_corr(l_true, l_pred))
        print(f"Trajectory Spearman rho ({n_targets} targets x {n_cand} cands): mean={np.mean(rhos):.4f}, median={np.median(rhos):.4f}, min={np.min(rhos):.4f}")
    else:
        print(f"Skipping trajectory Spearman evaluation (need >= 4 val trajectories, got {n_val_traj})")

    # Benchmark FP16 throughput on CUDA: 100,000 frames (6,250 16-tick trajectories)
    if device.type == "cuda" and len(x_va) > 0:
        model_fp16 = model.half()
        bench_100k = x_va[:100_000].half()
        if len(bench_100k) < 100_000:
            bench_100k = bench_100k.repeat((100_000 // len(bench_100k)) + 1, 1)[:100_000]
        with torch.no_grad():
            for _ in range(5):
                _ = model_fp16(bench_100k)
            torch.cuda.synchronize()
            t_b = time.perf_counter()
            for _ in range(20):
                _ = model_fp16(bench_100k)
            torch.cuda.synchronize()
            dt_100k_ms = (time.perf_counter() - t_b) / 20.0 * 1000.0
        print(f"FP16 Inference Throughput: 100,000 frames in {dt_100k_ms:.3f} ms ({100_000 / (dt_100k_ms / 1000.0) / 1e6:.2f} M frames/s)")


if __name__ == "__main__":
    main()
