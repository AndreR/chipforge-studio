#!/usr/bin/env python3
"""
ChipForge Autotone — Round 3: Layer-2 Residual Predictor (K=8, 2D-CNN + ResMLP)
Input: [ref_feats(500), diff_feats(500) = ref - layer1] -> Output: K=8 Layer-2 specs (22 floats)
Stage 1: 80k synthetic 2-layer 8580 mixes
Stage 2: Loss-weighted real cross_sid_2v pairs from 112 disjoint GM programs
"""

import argparse
import os
import struct
import time
from pathlib import Path

import numpy as np
import torch
import torch.nn as nn
import torch.nn.functional as F

MAGIC = 0x43464D4C
N_FEAT = 1000
N_TGT = 22
N_WAVE = 10
N_FILT = 6
N_CONT = 18
RAW_PER_HEAD = N_WAVE * 3 + N_FILT + N_CONT  # 54


def load_binary(path: Path):
    with open(path, "rb") as f:
        magic, count, n_feat, n_tgt = struct.unpack("<4I", f.read(16))
        if magic != MAGIC:
            raise ValueError(f"Bad magic {hex(magic)} in {path}")
        stride = n_feat + n_tgt
        data = np.fromfile(f, dtype="<f4", count=count * stride).reshape(count, stride)
    return data[:, :n_feat].copy(), (data[:, n_feat:].copy() if n_tgt > 0 else None)


def save_preds(path: Path, preds: np.ndarray):
    n_inst, k, n_tgt = preds.shape
    path.parent.mkdir(parents=True, exist_ok=True)
    with open(path, "wb") as f:
        f.write(struct.pack("<4I", MAGIC, n_inst, k, n_tgt))
        np.ascontiguousarray(preds, dtype="<f4").tofile(f)


class ResBlock(nn.Module):
    def __init__(self, dim: int):
        super().__init__()
        self.norm = nn.LayerNorm(dim)
        self.fc1 = nn.Linear(dim, dim)
        self.fc2 = nn.Linear(dim, dim)

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        return x + self.fc2(F.silu(self.fc1(self.norm(x))))


class Layer2ResidualNet(nn.Module):
    def __init__(self, k: int, feat_mean: np.ndarray, feat_std: np.ndarray, dim: int = 512):
        super().__init__()
        self.k = k
        self.register_buffer("feat_mean", torch.from_numpy(feat_mean.astype(np.float32)))
        self.register_buffer("feat_std", torch.from_numpy(feat_std.astype(np.float32)))

        # 2-channel 2D-CNN over [ref_erb(16x24), diff_erb(16x24)]
        self.cnn = nn.Sequential(
            nn.Conv2d(2, 32, kernel_size=3, padding=1),
            nn.SiLU(),
            nn.Conv2d(32, 64, kernel_size=3, stride=2, padding=1),
            nn.SiLU(),
            nn.Conv2d(64, 128, kernel_size=3, stride=2, padding=1),
            nn.SiLU(),
            nn.AvgPool2d(kernel_size=2, stride=2),
        )
        self.spec_mlp = nn.Sequential(
            nn.Linear(232, 256),
            nn.LayerNorm(256),
            nn.SiLU(),
        )
        self.fuse = nn.Sequential(
            nn.Linear(128 * 6 + 256, dim),
            nn.LayerNorm(dim),
            nn.SiLU(),
        )
        self.blocks = nn.ModuleList([ResBlock(dim) for _ in range(2)])
        self.out_norm = nn.LayerNorm(dim)
        self.head = nn.Linear(dim, k * RAW_PER_HEAD)

    def forward_raw(self, x: torch.Tensor):
        z = torch.clamp((x - self.feat_mean) / self.feat_std, -10.0, 10.0)
        ref_erb = z[:, 0:384].view(-1, 1, 16, 24)
        diff_erb = z[:, 500:884].view(-1, 1, 16, 24)
        erb2 = torch.cat([ref_erb, diff_erb], dim=1)
        c_feat = self.cnn(erb2).flatten(1)
        s_feat = self.spec_mlp(torch.cat([z[:, 384:500], z[:, 884:1000]], dim=1))
        h = self.fuse(torch.cat([c_feat, s_feat], dim=1))
        for blk in self.blocks:
            h = blk(h)
        raw = self.head(self.out_norm(h)).view(-1, self.k, RAW_PER_HEAD)
        return raw[:, :, 0:10], raw[:, :, 10:20], raw[:, :, 20:30], raw[:, :, 30:36], raw[:, :, 36:54]

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        w, aw, mw, fm, cr = self.forward_raw(x)
        sig = torch.sigmoid(cr)
        tan = torch.tanh(cr)
        return torch.stack(
            [
                torch.argmax(w, dim=-1).to(cr.dtype),
                sig[:, :, 0], sig[:, :, 1], sig[:, :, 2], sig[:, :, 3],
                sig[:, :, 4], tan[:, :, 5], sig[:, :, 6], sig[:, :, 7],
                torch.argmax(fm, dim=-1).to(cr.dtype),
                sig[:, :, 8], sig[:, :, 9], sig[:, :, 10], tan[:, :, 11],
                torch.argmax(aw, dim=-1).to(cr.dtype),
                sig[:, :, 12],
                torch.argmax(mw, dim=-1).to(cr.dtype),
                sig[:, :, 13], sig[:, :, 14], sig[:, :, 15],
                tan[:, :, 16],  # detune (-1..1 -> -25..+25 cents)
                sig[:, :, 17],  # layer_vol (0..1 -> 0..15)
            ],
            dim=-1,
        )


def l2_best_of_k_loss(w, aw, mw, fm, cr, tgt, sample_weights=None):
    b, k, _ = w.shape
    ce_w = F.cross_entropy(w.reshape(-1, N_WAVE), tgt[:, 0].round().long().clamp(0, 9).unsqueeze(1).expand(b, k).reshape(-1), reduction="none").view(b, k)
    ce_f = F.cross_entropy(fm.reshape(-1, N_FILT), tgt[:, 9].round().long().clamp(0, 5).unsqueeze(1).expand(b, k).reshape(-1), reduction="none").view(b, k)
    ce_aw = F.cross_entropy(aw.reshape(-1, N_WAVE), tgt[:, 14].round().long().clamp(0, 9).unsqueeze(1).expand(b, k).reshape(-1), reduction="none").view(b, k) * (tgt[:, 15] > 0.1).float().unsqueeze(1)
    ce_mw = F.cross_entropy(mw.reshape(-1, N_WAVE), tgt[:, 16].round().long().clamp(0, 9).unsqueeze(1).expand(b, k).reshape(-1), reduction="none").view(b, k) * (tgt[:, 18] > 0.1).float().unsqueeze(1)

    sig, tan = torch.sigmoid(cr), torch.tanh(cr)
    l_adsr = F.smooth_l1_loss(sig[:, :, 0:4], tgt[:, 1:5].unsqueeze(1).expand(b, k, 4), reduction="none", beta=0.05).mean(dim=-1)
    l_pw = F.smooth_l1_loss(sig[:, :, 4], tgt[:, 5:6].expand(b, k), reduction="none", beta=0.05)
    l_vib = F.binary_cross_entropy_with_logits(cr[:, :, 6], tgt[:, 7:8].clamp(0.0, 1.0).expand(b, k), reduction="none")
    f_mask = (tgt[:, 9] > 0.5).float().unsqueeze(1)
    l_filt = (2.0 * F.smooth_l1_loss(sig[:, :, 8], tgt[:, 10:11].expand(b, k), reduction="none", beta=0.05) + F.smooth_l1_loss(sig[:, :, 9], tgt[:, 11:12].expand(b, k), reduction="none", beta=0.05)) * f_mask
    l_det_vol = 1.5 * F.smooth_l1_loss(tan[:, :, 16], tgt[:, 20:21].expand(b, k), reduction="none", beta=0.05) + 2.0 * F.smooth_l1_loss(sig[:, :, 17], tgt[:, 21:22].expand(b, k), reduction="none", beta=0.05)

    per_head = ce_w + 0.8 * ce_f + 0.3 * ce_aw + 0.3 * ce_mw + 2.5 * l_adsr + l_pw + 0.4 * l_vib + 1.5 * l_filt + l_det_vol
    sample_loss = 0.85 * per_head.min(dim=1).values + 0.15 * per_head.mean(dim=1)
    if sample_weights is not None:
        sample_loss = sample_loss * (sample_weights / sample_weights.mean().clamp_min(1e-4))
    return sample_loss.mean(), per_head.min(dim=1).values.mean(), per_head


def main():
    temp_dir = Path(os.environ.get("TEMP", "/tmp")) / "cf_ml"
    ap = argparse.ArgumentParser()
    ap.add_argument("--dataset", type=Path, default=temp_dir / "dataset_l2_80k.bin")
    ap.add_argument("--finetune-dataset", type=Path, default=temp_dir / "l2_train.bin")
    ap.add_argument("--probes", type=Path, default=temp_dir / "sf2_l2_probes.bin")
    ap.add_argument("--preds", type=Path, default=temp_dir / "sf2_l2_preds.bin")
    ap.add_argument("--onnx", type=Path, default=Path(r"P:\GameDev\Dev\ChipForgeStudio\tools\ml\layer2_predictor.onnx"))
    ap.add_argument("--epochs", type=int, default=20)
    ap.add_argument("--finetune-epochs", type=int, default=40)
    ap.add_argument("--k", type=int, default=8)
    args = ap.parse_args()

    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    feats, tgts = load_binary(args.dataset)
    rng = np.random.default_rng(1365)
    perm = rng.permutation(feats.shape[0])
    n_val = max(1000, int(feats.shape[0] * 0.05))
    x_tr, y_tr = feats[perm[n_val:]], tgts[perm[n_val:]]
    x_va, y_va = feats[perm[:n_val]], tgts[perm[:n_val]]
    feat_mean, feat_std = x_tr.mean(axis=0), np.maximum(x_tr.std(axis=0), 1e-4)

    x_tr_t, y_tr_t = torch.from_numpy(x_tr).to(device), torch.from_numpy(y_tr).to(device)
    x_va_t, y_va_t = torch.from_numpy(x_va).to(device), torch.from_numpy(y_va).to(device)

    model = Layer2ResidualNet(args.k, feat_mean, feat_std).to(device)
    print(f"[ml-l2] Layer2ResidualNet: {sum(p.numel() for p in model.parameters()):,} params (K={args.k})")
    opt = torch.optim.AdamW(model.parameters(), lr=2e-3, weight_decay=1e-4)
    sched = torch.optim.lr_scheduler.CosineAnnealingLR(opt, T_max=args.epochs, eta_min=5e-5)
    n_tr, bs = x_tr_t.shape[0], 1024
    t0 = time.perf_counter()

    for ep in range(1, args.epochs + 1):
        model.train()
        p = torch.randperm(n_tr, device=device)
        for s in range(0, n_tr, bs):
            bidx = p[s : s + bs]
            opt.zero_grad(set_to_none=True)
            with torch.amp.autocast(device_type=device.type, dtype=torch.bfloat16, enabled=(device.type == "cuda")):
                w, aw, mw, fm, cr = model.forward_raw(x_tr_t[bidx])
                loss, _, _ = l2_best_of_k_loss(w, aw, mw, fm, cr, y_tr_t[bidx])
            loss.backward()
            torch.nn.utils.clip_grad_norm_(model.parameters(), 2.0)
            opt.step()
        sched.step()
        if ep in (1, 10, args.epochs):
            model.eval()
            with torch.no_grad(), torch.amp.autocast(device_type=device.type, dtype=torch.bfloat16, enabled=(device.type == "cuda")):
                w, aw, mw, fm, cr = model.forward_raw(x_va_t)
                vl, vm, ph = l2_best_of_k_loss(w, aw, mw, fm, cr, y_va_t)
                bk = ph.argmin(dim=1)
                bi = torch.arange(x_va_t.shape[0], device=device)
                wa = (w[bi, bk].argmax(dim=-1) == y_va_t[:, 0].round().long()).float().mean().item() * 100.0
                fa = (fm[bi, bk].argmax(dim=-1) == y_va_t[:, 9].round().long()).float().mean().item() * 100.0
            print(f"[ml-l2] Ep {ep:2d}/{args.epochs} | val={vl.item():.4f} (bestK={vm.item():.4f}) | wave={wa:.1f}% | filt={fa:.1f}%")
    print(f"[ml-l2] Stage 1 done in {time.perf_counter() - t0:.2f}s")

    if args.finetune_dataset.exists():
        sf_f, sf_raw = load_binary(args.finetune_dataset)
        sf_t = sf_raw[:, :N_TGT]
        sf_w = sf_raw[:, N_TGT] if sf_raw.shape[1] > N_TGT else np.ones(sf_f.shape[0], dtype=np.float32)
        x_sf, y_sf, w_sf = torch.from_numpy(sf_f).to(device), torch.from_numpy(sf_t).to(device), torch.from_numpy(sf_w).to(device)
        ft_opt = torch.optim.AdamW(model.parameters(), lr=3e-4, weight_decay=1e-4)
        ft_bs = min(128, x_sf.shape[0])
        for ep in range(1, args.finetune_epochs + 1):
            model.train()
            ps = torch.randperm(x_sf.shape[0], device=device)
            for s in range(0, x_sf.shape[0], ft_bs):
                b = ps[s : s + ft_bs]
                rb = torch.randint(0, n_tr, (b.shape[0],), device=device)
                ft_opt.zero_grad(set_to_none=True)
                with torch.amp.autocast(device_type=device.type, dtype=torch.bfloat16, enabled=(device.type == "cuda")):
                    w, aw, mw, fm, cr = model.forward_raw(torch.cat([x_sf[b], x_tr_t[rb]], 0))
                    loss, _, _ = l2_best_of_k_loss(w, aw, mw, fm, cr, torch.cat([y_sf[b], y_tr_t[rb]], 0), torch.cat([w_sf[b], torch.full((b.shape[0],), 0.5, device=device)], 0))
                loss.backward()
                ft_opt.step()
        print(f"[ml-l2] Stage 2 fine-tuned on {x_sf.shape[0]} real cross_sid_2v pairs")

    model_cpu = model.eval().cpu().float()
    args.onnx.parent.mkdir(parents=True, exist_ok=True)
    torch.onnx.export(model_cpu, torch.zeros(1, N_FEAT), str(args.onnx), input_names=["features"], output_names=["layer2_seeds"], dynamic_axes={"features": {0: "batch"}, "layer2_seeds": {0: "batch"}}, opset_version=18)
    print(f"[ml-l2] Exported {args.onnx} ({args.onnx.stat().st_size / (1024 * 1024):.2f} MB)")

    if args.probes.exists():
        import onnxruntime as ort
        sess = ort.InferenceSession(str(args.onnx), providers=["CPUExecutionProvider"])
        pf, _ = load_binary(args.probes)
        preds = sess.run(["layer2_seeds"], {"features": pf.astype(np.float32)})[0]
        save_preds(args.preds, preds)
        print(f"[ml-l2] Wrote {preds.shape} Layer-2 predictions -> {args.preds}")


if __name__ == "__main__":
    main()
