#!/usr/bin/env python3
"""
ChipForge Autotone — Round 3: 2D-CNN + ResMLP Seed Predictor (K=24, Multi-Row WT, Loss-Weighted)
Stage 1: 400k HVSC-informed synthetic 8580 patches (BF16 Tensor Cores)
Stage 2: Loss-weighted Dual-SF2 (MuseScore + FluidR3, 112 disjoint GMs) + 50% replay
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
N_FEAT = 500
N_TGT = 22
N_WAVE = 10
N_FILT = 6

# Multi-row WT target (22 floats):
# [0]=sust_wave, [1..4]=ADSR, [5]=pt_init, [6]=pt_att_delta(-1..1), [7]=has_vib, [8]=ring_mod_ratio,
# [9]=filt_mode, [10]=filt_cutoff, [11]=filt_res, [12]=filt_env_ticks, [13]=filt_env_step(-1..1),
# [14]=att_wave, [15]=att_ticks, [16]=mid_wave, [17]=mid_note_off, [18]=mid_ticks,
# [19]=wt_loop_flag, [20]=detune(-1..1), [21]=layer_vol
N_CONT = 18  # 14..17 + 19..21 + continuous 1..8, 10..13, 15, 17, 18, 19, 20, 21
RAW_PER_HEAD = N_WAVE * 3 + N_FILT + N_CONT  # 30 + 6 + 18 = 54


def load_binary(path: Path):
    with open(path, "rb") as f:
        magic, count, n_feat, n_tgt = struct.unpack("<4I", f.read(16))
        if magic != MAGIC:
            raise ValueError(f"Bad magic {hex(magic)} in {path}")
        stride = n_feat + n_tgt
        data = np.fromfile(f, dtype="<f4", count=count * stride).reshape(count, stride)
    feats = data[:, :n_feat].copy()
    tgts = data[:, n_feat:].copy() if n_tgt > 0 else None
    return feats, tgts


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


class SeedPredictorV3Net(nn.Module):
    def __init__(self, n_feat: int, k: int, feat_mean: np.ndarray, feat_std: np.ndarray, dim: int = 512):
        super().__init__()
        self.k = k
        self.register_buffer("feat_mean", torch.from_numpy(feat_mean.astype(np.float32)))
        self.register_buffer("feat_std", torch.from_numpy(feat_std.astype(np.float32)))

        # 2D-CNN over erb_grid_16x24 (16 time frames x 24 ERB bands)
        self.cnn = nn.Sequential(
            nn.Conv2d(1, 32, kernel_size=3, padding=1),
            nn.SiLU(),
            nn.Conv2d(32, 64, kernel_size=3, stride=2, padding=1),
            nn.SiLU(),
            nn.Conv2d(64, 128, kernel_size=3, stride=2, padding=1),
            nn.SiLU(),
            nn.AvgPool2d(kernel_size=2, stride=2),
        )
        # Spectrum/scalar branch over remaining 116 features
        self.spec_mlp = nn.Sequential(
            nn.Linear(n_feat - 384, 256),
            nn.LayerNorm(256),
            nn.SiLU(),
        )
        self.fuse = nn.Sequential(
            nn.Linear(128 * 6 + 256, dim),
            nn.LayerNorm(dim),
            nn.SiLU(),
        )
        self.blocks = nn.ModuleList([ResBlock(dim) for _ in range(3)])
        self.out_norm = nn.LayerNorm(dim)
        self.head = nn.Linear(dim, k * RAW_PER_HEAD)

    def forward_raw(self, x: torch.Tensor):
        z = torch.clamp((x - self.feat_mean) / self.feat_std, -10.0, 10.0)
        erb = z[:, :384].view(-1, 1, 16, 24)
        c_feat = self.cnn(erb).flatten(1)
        s_feat = self.spec_mlp(z[:, 384:])
        h = self.fuse(torch.cat([c_feat, s_feat], dim=1))
        for blk in self.blocks:
            h = blk(h)
        raw = self.head(self.out_norm(h)).view(-1, self.k, RAW_PER_HEAD)
        return (
            raw[:, :, 0:10],     # sust_wave
            raw[:, :, 10:20],    # att_wave
            raw[:, :, 20:30],    # mid_wave
            raw[:, :, 30:36],    # filt_mode
            raw[:, :, 36:54],    # cont_18
        )

    def decode_heads(self, w, aw, mw, fm, cr) -> torch.Tensor:
        w_cls = torch.argmax(w, dim=-1).to(cr.dtype)
        aw_cls = torch.argmax(aw, dim=-1).to(cr.dtype)
        mw_cls = torch.argmax(mw, dim=-1).to(cr.dtype)
        fm_cls = torch.argmax(fm, dim=-1).to(cr.dtype)
        sig = torch.sigmoid(cr)
        tan = torch.tanh(cr)
        return torch.stack(
            [
                w_cls,           # 0: sust_wave
                sig[:, :, 0],    # 1: att
                sig[:, :, 1],    # 2: dec
                sig[:, :, 2],    # 3: sus
                sig[:, :, 3],    # 4: rel
                sig[:, :, 4],    # 5: pt_init
                tan[:, :, 5],    # 6: pt_att_delta (-1..1)
                sig[:, :, 6],    # 7: has_vib
                sig[:, :, 7],    # 8: ring_mod_ratio
                fm_cls,          # 9: filt_mode
                sig[:, :, 8],    # 10: filt_cutoff
                sig[:, :, 9],    # 11: filt_res
                sig[:, :, 10],   # 12: filt_env_ticks
                tan[:, :, 11],   # 13: filt_env_step (-1..1)
                aw_cls,          # 14: att_wave
                sig[:, :, 12],   # 15: att_ticks
                mw_cls,          # 16: mid_wave
                sig[:, :, 13],   # 17: mid_note_off
                sig[:, :, 14],   # 18: mid_ticks
                sig[:, :, 15],   # 19: wt_loop_flag
                tan[:, :, 16],   # 20: detune (-1..1)
                sig[:, :, 17],   # 21: layer_vol
            ],
            dim=-1,
        )

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        w, aw, mw, fm, cr = self.forward_raw(x)
        return self.decode_heads(w, aw, mw, fm, cr)


def compute_best_of_k_loss(w, aw, mw, fm, cr, tgt, sample_weights=None):
    b, k, _ = w.shape
    w_tgt = tgt[:, 0].round().long().clamp(0, N_WAVE - 1).unsqueeze(1).expand(b, k)
    fm_tgt = tgt[:, 9].round().long().clamp(0, N_FILT - 1).unsqueeze(1).expand(b, k)
    aw_tgt = tgt[:, 14].round().long().clamp(0, N_WAVE - 1).unsqueeze(1).expand(b, k)
    mw_tgt = tgt[:, 16].round().long().clamp(0, N_WAVE - 1).unsqueeze(1).expand(b, k)

    ce_w = F.cross_entropy(w.reshape(-1, N_WAVE), w_tgt.reshape(-1), reduction="none").view(b, k)
    ce_f = F.cross_entropy(fm.reshape(-1, N_FILT), fm_tgt.reshape(-1), reduction="none").view(b, k)
    ce_aw = F.cross_entropy(aw.reshape(-1, N_WAVE), aw_tgt.reshape(-1), reduction="none").view(b, k)
    ce_aw = ce_aw * (tgt[:, 15] > 0.1).float().unsqueeze(1)
    ce_mw = F.cross_entropy(mw.reshape(-1, N_WAVE), mw_tgt.reshape(-1), reduction="none").view(b, k)
    ce_mw = ce_mw * (tgt[:, 18] > 0.1).float().unsqueeze(1)

    sig = torch.sigmoid(cr)
    tan = torch.tanh(cr)

    l_adsr = F.smooth_l1_loss(sig[:, :, 0:4], tgt[:, 1:5].unsqueeze(1).expand(b, k, 4), reduction="none", beta=0.05).mean(dim=-1)
    w_id = tgt[:, 0].round().long()
    pw_mask = ((w_id == 3) | (w_id == 4) | (w_id == 5) | (w_id == 6) | (w_id == 9)).float().unsqueeze(1)
    l_pw = (
        F.smooth_l1_loss(sig[:, :, 4], tgt[:, 5:6].expand(b, k), reduction="none", beta=0.05)
        + 0.5 * F.smooth_l1_loss(tan[:, :, 5], tgt[:, 6:7].expand(b, k), reduction="none", beta=0.05)
    ) * pw_mask
    l_vib = F.binary_cross_entropy_with_logits(cr[:, :, 6], tgt[:, 7:8].clamp(0.0, 1.0).expand(b, k), reduction="none")
    rm_mask = ((w_id == 8) | (w_id == 9)).float().unsqueeze(1)
    l_rm = F.smooth_l1_loss(sig[:, :, 7], tgt[:, 8:9].expand(b, k), reduction="none", beta=0.05) * rm_mask
    f_mask = (tgt[:, 9] > 0.5).float().unsqueeze(1)
    l_filt = (
        2.0 * F.smooth_l1_loss(sig[:, :, 8], tgt[:, 10:11].expand(b, k), reduction="none", beta=0.05)
        + F.smooth_l1_loss(sig[:, :, 9], tgt[:, 11:12].expand(b, k), reduction="none", beta=0.05)
        + 0.5 * F.smooth_l1_loss(sig[:, :, 10], tgt[:, 12:13].expand(b, k), reduction="none", beta=0.05)
        + 0.5 * F.smooth_l1_loss(tan[:, :, 11], tgt[:, 13:14].expand(b, k), reduction="none", beta=0.05)
    ) * f_mask

    l_wt_pat = (
        0.5 * F.smooth_l1_loss(sig[:, :, 12], tgt[:, 15:16].expand(b, k), reduction="none", beta=0.05)
        + 0.4 * F.smooth_l1_loss(sig[:, :, 13], tgt[:, 17:18].expand(b, k), reduction="none", beta=0.05) * (tgt[:, 18] > 0.1).float().unsqueeze(1)
        + 0.5 * F.smooth_l1_loss(sig[:, :, 14], tgt[:, 18:19].expand(b, k), reduction="none", beta=0.05)
        + 0.3 * F.binary_cross_entropy_with_logits(cr[:, :, 15], tgt[:, 19:20].clamp(0.0, 1.0).expand(b, k), reduction="none")
    )

    per_head = 1.0 * ce_w + 0.8 * ce_f + 0.35 * ce_aw + 0.35 * ce_mw + 3.0 * l_adsr + 1.5 * l_pw + 0.5 * l_vib + 1.5 * l_rm + 1.5 * l_filt + l_wt_pat
    min_per_sample = per_head.min(dim=1).values
    mean_per_sample = per_head.mean(dim=1)
    sample_loss = 0.85 * min_per_sample + 0.15 * mean_per_sample
    if sample_weights is not None:
        w_norm = sample_weights / sample_weights.mean().clamp_min(1e-4)
        sample_loss = sample_loss * w_norm
    return sample_loss.mean(), min_per_sample.mean(), per_head


def main():
    temp_dir = Path(os.environ.get("TEMP", "/tmp")) / "cf_ml"
    ap = argparse.ArgumentParser()
    ap.add_argument("--dataset", type=Path, default=temp_dir / "dataset_400k.bin")
    ap.add_argument("--finetune-dataset", type=Path, default=temp_dir / "sf2_train.bin")
    ap.add_argument("--probes", nargs="+", type=Path, default=[temp_dir / "sf2_probes.bin"])
    ap.add_argument("--preds", nargs="+", type=Path, default=[temp_dir / "sf2_preds.bin"])
    ap.add_argument("--onnx", type=Path, default=Path(r"P:\GameDev\Dev\ChipForgeStudio\tools\ml\seed_predictor.onnx"))
    ap.add_argument("--epochs", type=int, default=25)
    ap.add_argument("--finetune-epochs", type=int, default=45)
    ap.add_argument("--finetune-lr", type=float, default=3e-4)
    ap.add_argument("--batch-size", type=int, default=1024)
    ap.add_argument("--k", type=int, default=24)
    args = ap.parse_args()

    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    print(f"[ml-v3] Device: {device} ({torch.cuda.get_device_name(0) if device.type == 'cuda' else 'CPU'})")
    torch.backends.cuda.matmul.allow_tf32 = True
    torch.backends.cudnn.allow_tf32 = True

    feats, tgts = load_binary(args.dataset)
    n_total = feats.shape[0]
    rng = np.random.default_rng(1364)
    perm = rng.permutation(n_total)
    n_val = max(2000, int(n_total * 0.05))
    val_idx, tr_idx = perm[:n_val], perm[n_val:]

    x_tr, y_tr = feats[tr_idx], tgts[tr_idx]
    x_va, y_va = feats[val_idx], tgts[val_idx]
    feat_mean = x_tr.mean(axis=0)
    feat_std = np.maximum(x_tr.std(axis=0), 1e-4)

    x_tr_t = torch.from_numpy(x_tr).to(device)
    y_tr_t = torch.from_numpy(y_tr).to(device)
    x_va_t = torch.from_numpy(x_va).to(device)
    y_va_t = torch.from_numpy(y_va).to(device)

    model = SeedPredictorV3Net(N_FEAT, args.k, feat_mean, feat_std, dim=512).to(device)
    print(f"[ml-v3] SeedPredictorV3Net (2D-CNN + ResMLP): {sum(p.numel() for p in model.parameters()):,} params (K={args.k})")

    opt = torch.optim.AdamW(model.parameters(), lr=2e-3, weight_decay=1e-4)
    sched = torch.optim.lr_scheduler.CosineAnnealingLR(opt, T_max=args.epochs, eta_min=5e-5)
    n_tr, bs = x_tr_t.shape[0], args.batch_size
    t_train = time.perf_counter()

    for ep in range(1, args.epochs + 1):
        model.train()
        idx_perm = torch.randperm(n_tr, device=device)
        tr_sum, n_b = 0.0, 0
        for s in range(0, n_tr, bs):
            bidx = idx_perm[s : s + bs]
            opt.zero_grad(set_to_none=True)
            with torch.amp.autocast(device_type=device.type, dtype=torch.bfloat16, enabled=(device.type == "cuda")):
                w, aw, mw, fm, cr = model.forward_raw(x_tr_t[bidx])
                loss, _, _ = compute_best_of_k_loss(w, aw, mw, fm, cr, y_tr_t[bidx])
            loss.backward()
            torch.nn.utils.clip_grad_norm_(model.parameters(), 2.0)
            opt.step()
            tr_sum += float(loss.item())
            n_b += 1
        sched.step()
        if ep == 1 or ep % 5 == 0 or ep == args.epochs:
            model.eval()
            with torch.no_grad(), torch.amp.autocast(device_type=device.type, dtype=torch.bfloat16, enabled=(device.type == "cuda")):
                w, aw, mw, fm, cr = model.forward_raw(x_va_t)
                v_loss, v_min, per_head = compute_best_of_k_loss(w, aw, mw, fm, cr, y_va_t)
                bk = per_head.argmin(dim=1)
                bi = torch.arange(x_va_t.shape[0], device=device)
                w_acc = (w[bi, bk].argmax(dim=-1) == y_va_t[:, 0].round().long()).float().mean().item() * 100.0
                fm_acc = (fm[bi, bk].argmax(dim=-1) == y_va_t[:, 9].round().long()).float().mean().item() * 100.0
            print(f"[ml-v3] Ep {ep:2d}/{args.epochs} | tr={tr_sum/n_b:.4f} | val={v_loss.item():.4f} (bestK={v_min.item():.4f}) | wave={w_acc:.1f}% | filt={fm_acc:.1f}%")

    print(f"[ml-v3] Stage 1 pretraining done in {time.perf_counter() - t_train:.2f}s")

    if args.finetune_dataset is not None and args.finetune_dataset.exists():
        sf_feats, sf_raw = load_binary(args.finetune_dataset)
        sf_tgts = sf_raw[:, :N_TGT]
        sf_weights = sf_raw[:, N_TGT] if sf_raw.shape[1] > N_TGT else np.ones(sf_feats.shape[0], dtype=np.float32)

        n_sf = sf_feats.shape[0]
        perm_sf = rng.permutation(n_sf)
        n_sf_val = max(128, int(n_sf * 0.08))
        sf_va_idx, sf_tr_idx = perm_sf[:n_sf_val], perm_sf[n_sf_val:]

        x_sf_tr = torch.from_numpy(sf_feats[sf_tr_idx]).to(device)
        y_sf_tr = torch.from_numpy(sf_tgts[sf_tr_idx]).to(device)
        w_sf_tr = torch.from_numpy(sf_weights[sf_tr_idx]).to(device)
        x_sf_va = torch.from_numpy(sf_feats[sf_va_idx]).to(device)
        y_sf_va = torch.from_numpy(sf_tgts[sf_va_idx]).to(device)

        print(f"[ml-v3] Stage 2 Loss-Weighted Dual-SF2 Fine-Tune: {x_sf_tr.shape[0]} train / {x_sf_va.shape[0]} val (mean_w={float(w_sf_tr.mean()):.3f})")
        ft_opt = torch.optim.AdamW(model.parameters(), lr=args.finetune_lr, weight_decay=1e-4)
        ft_sched = torch.optim.lr_scheduler.CosineAnnealingLR(ft_opt, T_max=args.finetune_epochs, eta_min=2e-5)
        ft_bs = min(256, x_sf_tr.shape[0])
        t_ft = time.perf_counter()
        for ep in range(1, args.finetune_epochs + 1):
            model.train()
            p_sf = torch.randperm(x_sf_tr.shape[0], device=device)
            ft_sum, ft_cnt = 0.0, 0
            for s in range(0, x_sf_tr.shape[0], ft_bs):
                sf_b = p_sf[s : s + ft_bs]
                rep_b = torch.randint(0, n_tr, (sf_b.shape[0],), device=device)
                xb = torch.cat([x_sf_tr[sf_b], x_tr_t[rep_b]], dim=0)
                yb = torch.cat([y_sf_tr[sf_b], y_tr_t[rep_b]], dim=0)
                wb = torch.cat([w_sf_tr[sf_b], torch.full((sf_b.shape[0],), 0.5, device=device)], dim=0)
                ft_opt.zero_grad(set_to_none=True)
                with torch.amp.autocast(device_type=device.type, dtype=torch.bfloat16, enabled=(device.type == "cuda")):
                    w, aw, mw, fm, cr = model.forward_raw(xb)
                    loss, _, _ = compute_best_of_k_loss(w, aw, mw, fm, cr, yb, wb)
                loss.backward()
                torch.nn.utils.clip_grad_norm_(model.parameters(), 2.0)
                ft_opt.step()
                ft_sum += float(loss.item())
                ft_cnt += 1
            ft_sched.step()
            if ep == 1 or ep % 15 == 0 or ep == args.finetune_epochs:
                model.eval()
                with torch.no_grad(), torch.amp.autocast(device_type=device.type, dtype=torch.bfloat16, enabled=(device.type == "cuda")):
                    w, aw, mw, fm, cr = model.forward_raw(x_sf_va)
                    v_loss, v_min, per_head = compute_best_of_k_loss(w, aw, mw, fm, cr, y_sf_va)
                    bk = per_head.argmin(dim=1)
                    bi = torch.arange(x_sf_va.shape[0], device=device)
                    w_acc = (w[bi, bk].argmax(dim=-1) == y_sf_va[:, 0].round().long()).float().mean().item() * 100.0
                    fm_acc = (fm[bi, bk].argmax(dim=-1) == y_sf_va[:, 9].round().long()).float().mean().item() * 100.0
                print(f"[ml-v3] FT {ep:2d}/{args.finetune_epochs} | tr={ft_sum/ft_cnt:.4f} | sf2_val={v_loss.item():.4f} (bestK={v_min.item():.4f}) | wave={w_acc:.1f}% | filt={fm_acc:.1f}%")
        print(f"[ml-v3] Stage 2 fine-tuning done in {time.perf_counter() - t_ft:.2f}s")

    model_cpu = model.eval().cpu().float()
    args.onnx.parent.mkdir(parents=True, exist_ok=True)
    torch.onnx.export(
        model_cpu,
        torch.zeros(1, N_FEAT, dtype=torch.float32),
        str(args.onnx),
        input_names=["features"],
        output_names=["seeds"],
        dynamic_axes={"features": {0: "batch"}, "seeds": {0: "batch"}},
        opset_version=18,
    )
    print(f"[ml-v3] Exported {args.onnx} ({args.onnx.stat().st_size / (1024 * 1024):.2f} MB)")

    from export_cfnn import export_cfnn_from_onnx
    cfnn_path = args.onnx.with_suffix(".cfnn")
    export_cfnn_from_onnx(args.onnx, cfnn_path)
    print(f"[ml-v3] Exported {cfnn_path} ({cfnn_path.stat().st_size / (1024 * 1024):.2f} MB)")

    import onnxruntime as ort
    sess = ort.InferenceSession(str(args.onnx), providers=["CPUExecutionProvider"])
    for bsz in (1, 16):
        inp = x_va[:bsz].astype(np.float32)
        for _ in range(10):
            sess.run(["seeds"], {"features": inp})
        t_lat = time.perf_counter()
        for _ in range(100):
            sess.run(["seeds"], {"features": inp})
        print(f"[ml-v3] Latency ONNX CPU (batch={bsz}, K={args.k}): {(time.perf_counter() - t_lat) * 1000.0 / 100:.3f} ms")

    for p_in, p_out in zip(args.probes, args.preds):
        if p_in.exists():
            pf, _ = load_binary(p_in)
            preds = sess.run(["seeds"], {"features": pf.astype(np.float32)})[0]
            save_preds(p_out, preds)
            print(f"[ml-v3] Wrote {preds.shape} predictions -> {p_out}")


if __name__ == "__main__":
    main()
