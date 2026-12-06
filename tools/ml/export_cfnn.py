#!/usr/bin/env python3
"""
Export ChipForge SeedPredictorV3Net from ONNX to compact CFNN v1 binary format.
Weights are stored as IEEE-754 float16 (LE); biases, LayerNorm params, and
feature normalization stats are stored as float32 (LE).
"""

import argparse
import struct
from pathlib import Path

import numpy as np
import onnx
from onnx import numpy_helper

CFNN_MAGIC = 0x43464E4E
CFNN_VERSION = 1
RAW_PER_HEAD = 54


def _write_f16(f, arr: np.ndarray):
    np.ascontiguousarray(arr, dtype="<f2").tofile(f)


def _write_f32(f, arr: np.ndarray):
    np.ascontiguousarray(arr, dtype="<f4").tofile(f)


def export_cfnn_from_onnx(onnx_path: Path, cfnn_path: Path) -> Path:
    model = onnx.load(str(onnx_path))
    inits = {
        init.name: numpy_helper.to_array(init).astype(np.float32)
        for init in model.graph.initializer
    }

    feat_mean = inits["feat_mean"]
    feat_std = inits["feat_std"]
    n_feat = int(feat_mean.shape[0])
    dim = int(inits["out_norm.weight"].shape[0])
    head_out = int(inits["head.weight"].shape[0])
    if head_out % RAW_PER_HEAD != 0:
        raise ValueError(f"head.weight out_features={head_out} not divisible by {RAW_PER_HEAD}")
    k = head_out // RAW_PER_HEAD

    expected_shapes = [
        ("feat_mean", (n_feat,)),
        ("feat_std", (n_feat,)),
        ("cnn.0.weight", (32, 1, 3, 3)),
        ("cnn.0.bias", (32,)),
        ("cnn.2.weight", (64, 32, 3, 3)),
        ("cnn.2.bias", (64,)),
        ("cnn.4.weight", (128, 64, 3, 3)),
        ("cnn.4.bias", (128,)),
        ("spec_mlp.0.weight", (256, n_feat - 384)),
        ("spec_mlp.0.bias", (256,)),
        ("spec_mlp.1.weight", (256,)),
        ("spec_mlp.1.bias", (256,)),
        ("fuse.0.weight", (dim, 128 * 6 + 256)),
        ("fuse.0.bias", (dim,)),
        ("fuse.1.weight", (dim,)),
        ("fuse.1.bias", (dim,)),
    ]
    for b in range(3):
        expected_shapes.extend([
            (f"blocks.{b}.norm.weight", (dim,)),
            (f"blocks.{b}.norm.bias", (dim,)),
            (f"blocks.{b}.fc1.weight", (dim, dim)),
            (f"blocks.{b}.fc1.bias", (dim,)),
            (f"blocks.{b}.fc2.weight", (dim, dim)),
            (f"blocks.{b}.fc2.bias", (dim,)),
        ])
    expected_shapes.extend([
        ("out_norm.weight", (dim,)),
        ("out_norm.bias", (dim,)),
        ("head.weight", (k * RAW_PER_HEAD, dim)),
        ("head.bias", (k * RAW_PER_HEAD,)),
    ])

    for name, shape in expected_shapes:
        if name not in inits:
            raise KeyError(f"Missing initializer '{name}' in {onnx_path}")
        if tuple(inits[name].shape) != shape:
            raise ValueError(f"Initializer '{name}' has shape {inits[name].shape}, expected {shape}")

    cfnn_path.parent.mkdir(parents=True, exist_ok=True)
    with open(cfnn_path, "wb") as f:
        f.write(struct.pack("<5I", CFNN_MAGIC, CFNN_VERSION, k, n_feat, dim))
        _write_f32(f, feat_mean)
        _write_f32(f, feat_std)

        # CNN
        for idx in (0, 2, 4):
            _write_f16(f, inits[f"cnn.{idx}.weight"])
            _write_f32(f, inits[f"cnn.{idx}.bias"])

        # Spec MLP
        _write_f16(f, inits["spec_mlp.0.weight"])
        _write_f32(f, inits["spec_mlp.0.bias"])
        _write_f32(f, inits["spec_mlp.1.weight"])
        _write_f32(f, inits["spec_mlp.1.bias"])

        # Fuse
        _write_f16(f, inits["fuse.0.weight"])
        _write_f32(f, inits["fuse.0.bias"])
        _write_f32(f, inits["fuse.1.weight"])
        _write_f32(f, inits["fuse.1.bias"])

        # 3x ResBlock
        for b in range(3):
            _write_f32(f, inits[f"blocks.{b}.norm.weight"])
            _write_f32(f, inits[f"blocks.{b}.norm.bias"])
            _write_f16(f, inits[f"blocks.{b}.fc1.weight"])
            _write_f32(f, inits[f"blocks.{b}.fc1.bias"])
            _write_f16(f, inits[f"blocks.{b}.fc2.weight"])
            _write_f32(f, inits[f"blocks.{b}.fc2.bias"])

        # Output norm + head
        _write_f32(f, inits["out_norm.weight"])
        _write_f32(f, inits["out_norm.bias"])
        _write_f16(f, inits["head.weight"])
        _write_f32(f, inits["head.bias"])

    return cfnn_path


def main():
    default_dir = Path(r"P:\GameDev\Dev\ChipForgeStudio\tools\ml")
    ap = argparse.ArgumentParser()
    ap.add_argument("--onnx", type=Path, default=default_dir / "seed_predictor.onnx")
    ap.add_argument("--out", type=Path, default=default_dir / "seed_predictor.cfnn")
    args = ap.parse_args()

    out = export_cfnn_from_onnx(args.onnx, args.out)
    size_mb = out.stat().st_size / (1024.0 * 1024.0)
    print(f"[cfnn] Exported {out} ({out.stat().st_size} bytes, {size_mb:.2f} MB)")


if __name__ == "__main__":
    main()
