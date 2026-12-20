#!/usr/bin/env python3
"""EchoGarage local SheetSage2 chord/key/downbeat worker (ADR-039).

Modes:
  --mode merge-bf16 --output-dir <dir>
      Download m-a-p/SheetSage2 and its MERT-v2-FullSong parent (honoring HF_ENDPOINT
      and HTTP(S)_PROXY), merge LoRA adapters, cast weights to bfloat16 (preserving
      float32 mel frontend buffers via SheetSage2's custom _apply), save a standalone
      offline model directory, and write manifest.json.

  --mode check-env
      Fast probe confirming torch (2.8.0), torchaudio, transformers (4.45.2), and all
      SheetSage2 Python dependencies are importable inside .venv for resume installs.

  --mode verify --model-dir <dir>
      Verify torch, CUDA device/VRAM, and offline model files.

  --mode serve --model-dir <dir>
      Persistent JSON-Lines stdin/stdout worker. Lazily loads the merged BF16 model on
      first analyze request and runs prompts=["timestamp", "downbeat_meter", "key", "chord_full"]
      (skipping vocal/instrumental melody transcription for 2-3x faster inference).
"""

from __future__ import annotations

import argparse
import json
import os
import shutil
import sys
import time
import traceback
from pathlib import Path
from typing import Any

ENGINE_ID = "sheetsage2-bf16"
ENGINE_VERSION = 2
TARGET_SAMPLE_RATE = 24000
CHORD_PROMPTS = ["timestamp", "downbeat_meter", "structure", "key", "chord_full"]


def emit(obj: dict[str, Any]) -> None:
    sys.stdout.write(json.dumps(obj, ensure_ascii=False) + "\n")
    sys.stdout.flush()


def parse_lab_intervals(text: str | None) -> list[tuple[float, float, str]]:
    rows: list[tuple[float, float, str]] = []
    if not text:
        return rows
    for line in text.splitlines():
        line = line.strip()
        if not line:
            continue
        parts = line.split("\t")
        if len(parts) < 3:
            continue
        try:
            start = float(parts[0])
            end = float(parts[1])
            label = parts[2].strip()
        except ValueError:
            continue
        if end > start and label:
            rows.append((start, end, label))
    return rows


def parse_downbeats(beat_lab: str | None) -> list[dict[str, int]]:
    markers: list[dict[str, int]] = []
    if not beat_lab:
        return markers
    for line in beat_lab.splitlines():
        line = line.strip()
        if not line:
            continue
        parts = line.split("\t")
        if len(parts) < 4:
            continue
        try:
            time_sec = float(parts[0])
            beat_in_bar = int(parts[1])
            numerator = int(parts[2])
            denominator = int(parts[3])
        except ValueError:
            continue
        if beat_in_bar == 1 and time_sec >= 0:
            markers.append(
                {
                    "t": int(round(time_sec * 1000.0)),
                    "n": max(1, numerator),
                    "d": max(1, denominator),
                }
            )
    return markers


def merge_consecutive_intervals(
    rows: list[tuple[float, float, str]],
) -> list[tuple[int, int, str]]:
    merged: list[tuple[int, int, str]] = []
    for start_s, end_s, label in rows:
        s_ms = max(0, int(round(start_s * 1000.0)))
        e_ms = max(s_ms, int(round(end_s * 1000.0)))
        if e_ms <= s_ms:
            continue
        if merged and merged[-1][2] == label and abs(merged[-1][1] - s_ms) <= 15:
            prev_s, _, _ = merged[-1]
            merged[-1] = (prev_s, e_ms, label)
        else:
            merged.append((s_ms, e_ms, label))
    return merged


def format_exception_chain(exc: BaseException) -> str:
    """Walk __cause__ / __context__ to surface root network/SSL/proxy errors."""
    parts: list[str] = []
    seen: set[int] = set()
    cur: BaseException | None = exc
    while cur is not None and id(cur) not in seen and len(parts) < 8:
        seen.add(id(cur))
        msg = " ".join(str(cur).split())
        if len(msg) > 260:
            msg = msg[:257] + "..."
        entry = f"{type(cur).__name__}: {msg}" if msg else type(cur).__name__
        if not parts or parts[-1] != entry:
            parts.append(entry)
        cur = cur.__cause__ if cur.__cause__ is not None else cur.__context__
    return " <- ".join(parts)


def run_check_env() -> int:
    required = (
        "torch",
        "torchaudio",
        "transformers",
        "huggingface_hub",
        "safetensors",
        "numpy",
        "scipy",
        "mir_eval",
        "pretty_midi",
        "mido",
    )
    loaded: dict[str, Any] = {}
    for mod_name in required:
        try:
            loaded[mod_name] = __import__(mod_name)
        except Exception as exc:
            emit({"ready": False, "missing": mod_name, "error": format_exception_chain(exc)})
            return 2

    torch_ver = str(getattr(loaded["torch"], "__version__", ""))
    transformers_ver = str(getattr(loaded["transformers"], "__version__", ""))
    if not torch_ver.startswith("2.8.0") or transformers_ver != "4.45.2":
        emit(
            {
                "ready": False,
                "torch": torch_ver,
                "transformers": transformers_ver,
                "error": f"version mismatch (torch={torch_ver}, transformers={transformers_ver})",
            }
        )
        return 2

    cuda_available = False
    try:
        cuda_available = bool(loaded["torch"].cuda.is_available())
    except Exception:
        cuda_available = False

    emit(
        {
            "ready": True,
            "torch": torch_ver,
            "cuda_build": "+cu" in torch_ver,
            "cuda_available": cuda_available,
            "transformers": transformers_ver,
        }
    )
    return 0


def run_merge_bf16(output_dir: Path, repo_id: str) -> int:
    endpoint = os.environ.get("HF_ENDPOINT", "https://huggingface.co")
    proxy_active = bool(
        os.environ.get("HTTPS_PROXY")
        or os.environ.get("https_proxy")
        or os.environ.get("HTTP_PROXY")
        or os.environ.get("http_proxy")
    )
    try:
        emit({"type": "progress", "fraction": 0.05, "stage": "正在导入 PyTorch 与 Transformers…"})
        import torch
        from transformers import AutoModel

        output_dir.mkdir(parents=True, exist_ok=True)
        emit(
            {
                "type": "progress",
                "fraction": 0.12,
                "stage": f"正在从 {endpoint} 下载并加载 {repo_id} 与 MERT-v2-FullSong…",
            }
        )

        model = AutoModel.from_pretrained(repo_id, trust_remote_code=True)
        model.eval()

        emit({"type": "progress", "fraction": 0.78, "stage": "正在合并 LoRA 权重并转换为 BF16 离线模型…"})
        # SheetSage2's MERT2MelFrontend._apply preserves float32 mel buffers automatically.
        model = model.to(dtype=torch.bfloat16)

        emit({"type": "progress", "fraction": 0.88, "stage": "正在保存离线模型文件…"})
        model.save_pretrained(str(output_dir), safe_serialization=True)

        # Ensure every lazy-imported Python module (pipeline_sheetsage2.py, exports_sheetsage2.py, etc.)
        # is bundled directly inside output_dir so the merged model remains 100% self-contained
        # after hf-cache is deleted.
        try:
            from huggingface_hub import snapshot_download

            code_snapshot = Path(
                snapshot_download(
                    repo_id,
                    allow_patterns=[
                        "*.py",
                        "processor_config.json",
                        "LICENSE",
                        "THIRD_PARTY_NOTICES.md",
                    ],
                )
            )
            for src in code_snapshot.iterdir():
                if not src.is_file():
                    continue
                if src.name == "config.json":
                    continue
                if src.suffix in (".py", ".json", ".md") or src.name == "LICENSE":
                    dst = output_dir / src.name
                    if not dst.exists():
                        shutil.copy2(src, dst)
        except Exception as exc:
            emit({"type": "progress", "fraction": 0.94, "stage": f"补充离线代码模块提示：{exc}"})

        manifest = {
            "engine_id": ENGINE_ID,
            "engine_version": ENGINE_VERSION,
            "source_repo": repo_id,
            "dtype": "bfloat16",
            "saved_at_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
            "torch_version": torch.__version__,
        }
        (output_dir / "manifest.json").write_text(
            json.dumps(manifest, ensure_ascii=False, indent=2),
            encoding="utf-8",
        )
        emit({"type": "progress", "fraction": 1.0, "stage": "离线 BF16 模型合并完成"})
        emit({"type": "done", "manifest": manifest})
        return 0
    except Exception as exc:
        chain = format_exception_chain(exc)
        emit(
            {
                "type": "error",
                "stage": "merge-bf16",
                "endpoint": endpoint,
                "proxy_configured": proxy_active,
                "message": str(exc),
                "cause_chain": chain,
            }
        )
        sys.stderr.write(f"[merge-bf16] endpoint={endpoint} proxy_configured={proxy_active}\n")
        sys.stderr.write(f"[merge-bf16] error chain: {chain}\n")
        traceback.print_exc(file=sys.stderr)
        sys.stderr.flush()
        return 1


def run_verify(model_dir: Path) -> int:
    try:
        import torch
        import transformers
    except Exception as exc:
        emit({"ok": False, "error": f"Python 依赖导入失败：{exc}"})
        return 1

    cuda_ok = bool(torch.cuda.is_available())
    device_name = torch.cuda.get_device_name(0) if cuda_ok else "CPU"
    vram_mb = (
        int(torch.cuda.get_device_properties(0).total_memory // (1024 * 1024))
        if cuda_ok
        else 0
    )

    manifest_path = model_dir / "manifest.json"
    config_path = model_dir / "config.json"
    weights_ok = (model_dir / "model.safetensors").is_file() or (
        model_dir / "model.safetensors.index.json"
    ).is_file()
    code_ok = (model_dir / "modeling_sheetsage2.py").is_file() and (
        model_dir / "pipeline_sheetsage2.py"
    ).is_file()
    if not manifest_path.is_file() or not config_path.is_file() or not weights_ok or not code_ok:
        emit(
            {
                "ok": False,
                "cuda": cuda_ok,
                "device": device_name,
                "vram_mb": vram_mb,
                "error": "未找到完整的 SheetSage2 离线模型文件（缺少权重、配置或推理模块）。",
            }
        )
        return 2

    emit(
        {
            "ok": True,
            "cuda": cuda_ok,
            "device": device_name,
            "vram_mb": vram_mb,
            "torch_version": torch.__version__,
            "transformers_version": transformers.__version__,
            "model_dir": str(model_dir),
        }
    )
    return 0


def run_serve(model_dir: Path) -> int:
    os.environ.setdefault("HF_HUB_OFFLINE", "1")
    os.environ.setdefault("TRANSFORMERS_OFFLINE", "1")
    import numpy as np
    import torch
    from transformers import AutoModel

    torch.set_num_threads(min(4, max(1, os.cpu_count() or 1)))
    device = "cuda" if torch.cuda.is_available() else "cpu"
    device_desc = (
        f"CUDA · {torch.cuda.get_device_name(0)}"
        if device == "cuda"
        else "CPU（未检测到 CUDA 加速）"
    )
    model = None

    emit({"type": "ready", "device": device_desc, "cuda": device == "cuda"})

    for raw_line in sys.stdin:
        line = raw_line.strip()
        if not line:
            continue
        try:
            req = json.loads(line)
        except json.JSONDecodeError as exc:
            emit({"type": "error", "id": "", "message": f"无效请求 JSON：{exc}"})
            continue

        cmd = req.get("cmd")
        req_id = str(req.get("id", ""))

        if cmd == "ping":
            emit({"type": "pong", "id": req_id, "loaded": model is not None, "device": device_desc})
            continue

        if cmd == "shutdown":
            emit({"type": "bye", "id": req_id})
            break

        if cmd != "analyze":
            emit({"type": "error", "id": req_id, "message": f"未知命令：{cmd}"})
            continue

        pcm_path = req.get("pcm_path")
        sample_rate = int(req.get("sample_rate", TARGET_SAMPLE_RATE))
        if not pcm_path or not os.path.isfile(pcm_path):
            emit({"type": "error", "id": req_id, "message": f"音频临时文件不存在：{pcm_path}"})
            continue

        started = time.monotonic()
        try:
            if model is None:
                emit({"type": "progress", "id": req_id, "fraction": 0.08, "stage": "正在加载 SheetSage2 离线模型到显存…"})
                # Load merged standalone model completely offline.
                loaded = AutoModel.from_pretrained(
                    str(model_dir),
                    trust_remote_code=True,
                    local_files_only=True,
                )
                loaded.eval()
                if device == "cuda":
                    loaded = loaded.to(device="cuda", dtype=torch.bfloat16)
                else:
                    loaded = loaded.to(device="cpu", dtype=torch.float32)
                model = loaded

            emit({"type": "progress", "id": req_id, "fraction": 0.18, "stage": "正在读取音频特征…"})
            waveform = np.fromfile(pcm_path, dtype="<f4")
            if waveform.size < 1025:
                emit(
                    {
                        "type": "result",
                        "id": req_id,
                        "device": device_desc,
                        "elapsed_ms": int((time.monotonic() - started) * 1000),
                        "chords": [],
                        "keys": [],
                        "downbeats": [],
                        "sections": [],
                    }
                )
                continue

            total_windows = 1
            current_window = 1
            duration_s = waveform.size / float(sample_rate)
            est_tokens = max(250, int(duration_s * 7.2))

            def on_progress(info: dict[str, Any]) -> None:
                nonlocal total_windows, current_window
                stage_name = str(info.get("stage", ""))
                if stage_name == "encoding":
                    current_window = int(info.get("window", 1))
                    total_windows = max(1, int(info.get("windows", 1)))
                    frac = 0.22 + 0.18 * ((current_window - 1) / total_windows)
                    emit(
                        {
                            "type": "progress",
                            "id": req_id,
                            "fraction": round(min(0.95, frac), 3),
                            "stage": f"正在编码音频特征（窗口 {current_window}/{total_windows}）…",
                        }
                    )
                elif stage_name == "decoding":
                    tokens = int(info.get("tokens", 0))
                    win_frac = min(0.95, tokens / float(est_tokens))
                    base = 0.22 + 0.72 * ((current_window - 1 + win_frac) / total_windows)
                    emit(
                        {
                            "type": "progress",
                            "id": req_id,
                            "fraction": round(min(0.96, base), 3),
                            "stage": f"正在解析和弦与调性（窗口 {current_window}/{total_windows}）…",
                        }
                    )

            run_dtype = "bf16" if device == "cuda" else "fp32"
            with torch.inference_mode():
                result = model.transcribe(
                    waveform,
                    sampling_rate=sample_rate,
                    prompts=CHORD_PROMPTS,
                    dtype=run_dtype,
                    progress=on_progress,
                )

            labs = result.get("labs") or {}
            chord_rows = merge_consecutive_intervals(parse_lab_intervals(labs.get("chord")))
            key_rows = merge_consecutive_intervals(parse_lab_intervals(labs.get("key")))
            structure_rows = merge_consecutive_intervals(parse_lab_intervals(labs.get("structure")))
            downbeats = parse_downbeats(labs.get("beat"))

            elapsed_ms = int((time.monotonic() - started) * 1000)
            emit(
                {
                    "type": "result",
                    "id": req_id,
                    "device": device_desc,
                    "elapsed_ms": elapsed_ms,
                    "chords": [{"s": s, "e": e, "c": c} for s, e, c in chord_rows],
                    "keys": [{"s": s, "e": e, "k": k} for s, e, k in key_rows],
                    "downbeats": downbeats,
                    "sections": [{"s": s, "e": e, "l": lbl} for s, e, lbl in structure_rows],
                }
            )
        except Exception as exc:
            tb = traceback.format_exc()
            emit({"type": "error", "id": req_id, "message": str(exc), "trace": tb[-1200:]})
        finally:
            if device == "cuda":
                try:
                    torch.cuda.empty_cache()
                except Exception:
                    pass

    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="EchoGarage SheetSage2 chord worker")
    parser.add_argument("--mode", choices=("check-env", "merge-bf16", "verify", "serve"), required=True)
    parser.add_argument("--model-dir", type=Path)
    parser.add_argument("--output-dir", type=Path)
    parser.add_argument("--repo", default="m-a-p/SheetSage2")
    args = parser.parse_args()

    if args.mode == "check-env":
        return run_check_env()

    if args.mode == "merge-bf16":
        if not args.output_dir:
            parser.error("--output-dir is required for merge-bf16")
        return run_merge_bf16(args.output_dir, args.repo)

    if args.mode == "verify":
        if not args.model_dir:
            parser.error("--model-dir is required for verify")
        return run_verify(args.model_dir)

    if not args.model_dir:
        parser.error("--model-dir is required for serve")
    return run_serve(args.model_dir)


if __name__ == "__main__":
    raise SystemExit(main())
