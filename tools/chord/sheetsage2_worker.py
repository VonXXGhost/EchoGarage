#!/usr/bin/env python3
"""EchoGarage local Tsumugi-Chords + SheetSage2-Refined chord/key/beat/section worker (ADR-039 Rev.3).

Modes:
  --mode prepare-models --output-dir <dir>   (alias: --mode merge-bf16)
      Download anime-song/SheetSage2-Refined (encoder + fast decoder-free beat/melody/chord/key/section heads)
      and anime-song/Tsumugi-Chords (16.9M 62-quality note-chord model + semi-Markov tables), honoring
      HF_ENDPOINT and HTTP(S)_PROXY. Strips the unused autoregressive BART decoder from sheetsage2/model.safetensors
      and casts encoder transformer weights to bfloat16 (preserving float32 MelFrontend buffers), shrinking
      on-disk footprint from ~2.8 GB to ~1.35 GB, then writes manifest.json.

  --mode check-env
      Fast probe reporting both `torch_ready` (PyTorch 2.8+ & torchaudio intact, allowing seamless upgrade
      from older EchoGarage chord installs without re-downloading 2.6 GB of PyTorch) and `ready` (all Route B
      packages including numba, soundfile, sheetsage2_refined, and tsumugi_chords importable).

  --mode verify --model-dir <dir>
      Verify Python runtime, CUDA device/VRAM, and all required offline model files.

  --mode serve --model-dir <dir>
      Persistent JSON-Lines stdin/stdout worker. Lazily loads the shared MERT-v2 encoder, SheetSage2-Refined
      decoder-free heads (beats/downbeats/meters, 9-mode keys, song sections), and Tsumugi-Chords (62 chord
      qualities + independent slash bass) on first analyze request (~4 s per 4-minute song on RTX 3060).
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

ENGINE_ID = "tsumugi-chords"
ENGINE_VERSION = 1
DEFAULT_REFINED_REPO = "anime-song/SheetSage2-Refined"
DEFAULT_TSUMUGI_REPO = "anime-song/Tsumugi-Chords"
TSUMUGI_SAMPLE_RATE = 25600
MERT_SAMPLE_RATE = 24000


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


def bars_to_downbeats(bars: list[dict[str, Any]] | None) -> list[dict[str, int]]:
    markers: list[dict[str, int]] = []
    if not bars:
        return markers
    for bar in bars:
        try:
            start_s = float(bar.get("start", -1.0))
            beats = int(bar.get("beats", 4) or 4)
            unit = int(bar.get("unit", 4) or 4)
        except (TypeError, ValueError):
            continue
        if start_s < 0:
            continue
        markers.append(
            {
                "t": int(round(start_s * 1000.0)),
                "n": max(1, beats),
                "d": max(1, unit),
            }
        )
    return markers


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


def parse_major_minor(version_str: str) -> tuple[int, int]:
    cleaned = version_str.split("+")[0].split("-")[0]
    parts = cleaned.split(".")
    try:
        return int(parts[0]), int(parts[1]) if len(parts) > 1 else 0
    except ValueError:
        return (0, 0)


def run_check_env() -> int:
    torch_ver = ""
    cuda_build = False
    cuda_available = False
    torch_ready = False
    missing: list[str] = []

    try:
        import torch
        import torchaudio  # noqa: F401

        torch_ver = str(getattr(torch, "__version__", ""))
        major, minor = parse_major_minor(torch_ver)
        cuda_build = "+cu" in torch_ver
        try:
            cuda_available = bool(torch.cuda.is_available())
        except Exception:
            cuda_available = False
        torch_ready = (major, minor) >= (2, 8)
    except Exception:
        missing.append("torch")

    required_deps = (
        "numpy",
        "scipy",
        "numba",
        "mir_eval",
        "safetensors",
        "soundfile",
        "huggingface_hub",
        "sheetsage2_refined",
        "tsumugi_chords",
    )
    for mod_name in required_deps:
        try:
            __import__(mod_name)
        except Exception:
            missing.append(mod_name)

    ready = torch_ready and len(missing) == 0
    emit(
        {
            "ready": ready,
            "torch_ready": torch_ready,
            "torch": torch_ver,
            "cuda_build": cuda_build,
            "cuda_available": cuda_available,
            "missing": missing,
            "error": "" if ready else (f"missing: {', '.join(missing)}" if missing else f"torch version too old ({torch_ver})"),
        }
    )
    return 0 if ready else 2


def required_refined_heads(sr_cfg: dict[str, Any]) -> list[str]:
    paths: list[str] = []
    for rel in (
        (sr_cfg.get("beat_tracker") or {}).get("head"),
        (sr_cfg.get("melody_tracker") or {}).get("head"),
        ((sr_cfg.get("rescoring") or {}).get("quality") or {}).get("head"),
        (sr_cfg.get("key_tracker") or {}).get("head"),
        (sr_cfg.get("section_tracker") or {}).get("head"),
    ):
        if isinstance(rel, str) and rel and rel not in paths:
            paths.append(rel)
    return paths


def required_tsumugi_files(tc_cfg: dict[str, Any]) -> list[str]:
    tracker = tc_cfg.get("chord_tracker") or {}
    paths: list[str] = []
    for key in ("model", "tables", "bigram"):
        rel = tracker.get(key)
        if isinstance(rel, str) and rel and rel not in paths:
            paths.append(rel)
    return paths


def strip_and_cast_encoder_bf16(src_path: Path, dst_path: Path) -> None:
    """Keep only encoder.* weights from sheetsage2/model.safetensors and cast non-frontend weights to bfloat16."""
    import torch
    from safetensors.torch import load_file, save_file

    raw = load_file(str(src_path), device="cpu")
    slim: dict[str, torch.Tensor] = {}
    for k, v in raw.items():
        if not k.startswith("encoder."):
            continue
        if k.startswith("encoder.frontend."):
            slim[k] = v.to(dtype=torch.float32).contiguous()
        elif v.is_floating_point():
            slim[k] = v.to(dtype=torch.bfloat16).contiguous()
        else:
            slim[k] = v.contiguous()
    del raw
    dst_path.parent.mkdir(parents=True, exist_ok=True)
    save_file(slim, str(dst_path))
    del slim


def run_prepare_models(output_dir: Path, refined_repo: str, tsumugi_repo: str) -> int:
    endpoint = os.environ.get("HF_ENDPOINT", "https://huggingface.co")
    proxy_active = bool(
        os.environ.get("HTTPS_PROXY")
        or os.environ.get("https_proxy")
        or os.environ.get("HTTP_PROXY")
        or os.environ.get("http_proxy")
    )
    staging_dir = output_dir.parent / f"model-staging-{os.getpid()}"
    try:
        emit({"type": "progress", "fraction": 0.04, "stage": "正在导入 PyTorch 与 HuggingFace 下载器…"})
        import torch
        from huggingface_hub import hf_hub_download

        if staging_dir.exists():
            shutil.rmtree(staging_dir, ignore_errors=True)
        refined_dst = staging_dir / "refined"
        tsumugi_dst = staging_dir / "tsumugi"
        refined_dst.mkdir(parents=True, exist_ok=True)
        tsumugi_dst.mkdir(parents=True, exist_ok=True)

        emit(
            {
                "type": "progress",
                "fraction": 0.08,
                "stage": f"正在从 {endpoint} 获取 {refined_repo} 配置与轻量推理头…",
            }
        )
        sr_cfg_src = Path(hf_hub_download(refined_repo, "config.json"))
        shutil.copy2(sr_cfg_src, refined_dst / "config.json")
        sr_cfg = json.loads(sr_cfg_src.read_text(encoding="utf-8"))

        head_files = required_refined_heads(sr_cfg)
        for idx, rel in enumerate(head_files, start=1):
            frac = 0.10 + 0.18 * (idx / max(1, len(head_files)))
            emit({"type": "progress", "fraction": round(frac, 3), "stage": f"正在下载帧级推理头 ({idx}/{len(head_files)})：{rel}…"})
            src = Path(hf_hub_download(refined_repo, rel))
            dst = refined_dst / rel
            dst.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(src, dst)

        emit({"type": "progress", "fraction": 0.30, "stage": f"正在下载 {tsumugi_repo} 62 品质和弦模型（约 68 MB）…"})
        tc_cfg_src = Path(hf_hub_download(tsumugi_repo, "config.json"))
        shutil.copy2(tc_cfg_src, tsumugi_dst / "config.json")
        tc_cfg = json.loads(tc_cfg_src.read_text(encoding="utf-8"))

        for rel in required_tsumugi_files(tc_cfg):
            src = Path(hf_hub_download(tsumugi_repo, rel))
            dst = tsumugi_dst / rel
            dst.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(src, dst)

        base_weights_rel = sr_cfg["base_weights"]
        emit(
            {
                "type": "progress",
                "fraction": 0.44,
                "stage": f"正在下载共享 MERT-v2 编码器权重（{base_weights_rel}，约 2.7 GB）…",
            }
        )
        base_weights_src = Path(hf_hub_download(refined_repo, base_weights_rel))

        emit({"type": "progress", "fraction": 0.84, "stage": "正在裁剪无用解码器并转换为 BF16 离线编码器（约 1.2 GB）…"})
        strip_and_cast_encoder_bf16(base_weights_src, refined_dst / base_weights_rel)

        manifest = {
            "engine_id": ENGINE_ID,
            "engine_version": ENGINE_VERSION,
            "refined_repo": refined_repo,
            "tsumugi_repo": tsumugi_repo,
            "dtype": "bf16-encoder+fp32-heads",
            "saved_at_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
            "torch_version": torch.__version__,
        }
        (staging_dir / "manifest.json").write_text(
            json.dumps(manifest, ensure_ascii=False, indent=2),
            encoding="utf-8",
        )

        emit({"type": "progress", "fraction": 0.96, "stage": "正在原子替换离线模型目录…"})
        backup_dir = output_dir.parent / f"model-old-{os.getpid()}"
        if backup_dir.exists():
            shutil.rmtree(backup_dir, ignore_errors=True)
        if output_dir.exists():
            output_dir.rename(backup_dir)
        try:
            staging_dir.rename(output_dir)
        except Exception:
            if backup_dir.exists() and not output_dir.exists():
                backup_dir.rename(output_dir)
            raise
        if backup_dir.exists():
            shutil.rmtree(backup_dir, ignore_errors=True)

        emit({"type": "progress", "fraction": 1.0, "stage": "Tsumugi-Chords + SheetSage2-Refined 离线模型就绪"})
        emit({"type": "done", "manifest": manifest})
        return 0
    except Exception as exc:
        if staging_dir.exists():
            shutil.rmtree(staging_dir, ignore_errors=True)
        chain = format_exception_chain(exc)
        emit(
            {
                "type": "error",
                "stage": "prepare-models",
                "endpoint": endpoint,
                "proxy_configured": proxy_active,
                "message": str(exc),
                "cause_chain": chain,
            }
        )
        sys.stderr.write(f"[prepare-models] endpoint={endpoint} proxy_configured={proxy_active}\n")
        sys.stderr.write(f"[prepare-models] error chain: {chain}\n")
        traceback.print_exc(file=sys.stderr)
        sys.stderr.flush()
        return 1


def run_verify(model_dir: Path) -> int:
    try:
        import numba  # noqa: F401
        import sheetsage2_refined  # noqa: F401
        import torch
        import torchaudio  # noqa: F401
        import tsumugi_chords  # noqa: F401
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
    refined_dir = model_dir / "refined"
    tsumugi_dir = model_dir / "tsumugi"
    sr_cfg_path = refined_dir / "config.json"
    tc_cfg_path = tsumugi_dir / "config.json"

    if not (manifest_path.is_file() and sr_cfg_path.is_file() and tc_cfg_path.is_file()):
        emit(
            {
                "ok": False,
                "cuda": cuda_ok,
                "device": device_name,
                "vram_mb": vram_mb,
                "error": "未找到完整的 Tsumugi-Chords + SheetSage2-Refined 离线模型清单。",
            }
        )
        return 2

    try:
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        if manifest.get("engine_id") != ENGINE_ID:
            emit(
                {
                    "ok": False,
                    "cuda": cuda_ok,
                    "device": device_name,
                    "vram_mb": vram_mb,
                    "error": f"当前为旧版引擎模型（{manifest.get('engine_id')}），请重新点击一键安装升级到 Tsumugi-Chords。",
                }
            )
            return 2

        sr_cfg = json.loads(sr_cfg_path.read_text(encoding="utf-8"))
        tc_cfg = json.loads(tc_cfg_path.read_text(encoding="utf-8"))
        missing_files: list[str] = []
        for rel in [sr_cfg["base_weights"], *required_refined_heads(sr_cfg)]:
            if not (refined_dir / rel).is_file():
                missing_files.append(f"refined/{rel}")
        for rel in required_tsumugi_files(tc_cfg):
            if not (tsumugi_dir / rel).is_file():
                missing_files.append(f"tsumugi/{rel}")
        if missing_files:
            emit(
                {
                    "ok": False,
                    "cuda": cuda_ok,
                    "device": device_name,
                    "vram_mb": vram_mb,
                    "error": f"离线模型缺少必要文件：{', '.join(missing_files[:4])}",
                }
            )
            return 2
    except Exception as exc:
        emit({"ok": False, "cuda": cuda_ok, "device": device_name, "vram_mb": vram_mb, "error": f"模型配置解析失败：{exc}"})
        return 2

    emit(
        {
            "ok": True,
            "engine_id": ENGINE_ID,
            "cuda": cuda_ok,
            "device": device_name,
            "vram_mb": vram_mb,
            "torch_version": torch.__version__,
            "model_dir": str(model_dir),
        }
    )
    return 0


class TsumugiPipeline:
    """Lazy-loaded shared-encoder pipeline: 1 MERT-v2 pass (beats/meters/keys/sections) + Tsumugi 62-quality chords."""

    def __init__(self, model_dir: Path, device: str) -> None:
        import numpy as np
        import torch
        from sheetsage2_refined.beats import HeadBeats, load_encoder
        from sheetsage2_refined.heads import load_head
        from sheetsage2_refined.keys import KEYS, HeadKeys, load_keys
        from sheetsage2_refined.pipeline import mode_bias
        from sheetsage2_refined.sections import HeadSections, load_sections
        from sheetsage2_refined.theory import MODES
        from tsumugi_chords.decode import ChordDecoder
        from tsumugi_chords.note_chords import load_note_chords

        self.device = torch.device(device)
        refined_dir = model_dir / "refined"
        tsumugi_dir = model_dir / "tsumugi"
        sr_cfg = json.loads((refined_dir / "config.json").read_text(encoding="utf-8"))
        tc_cfg = json.loads((tsumugi_dir / "config.json").read_text(encoding="utf-8"))

        if self.device.type == "cuda" and torch.cuda.is_bf16_supported():
            encoder = load_encoder(refined_dir / sr_cfg["base_weights"], "cpu")
            encoder = encoder.to(dtype=torch.bfloat16)
            encoder.frontend.to(dtype=torch.float32)
            encoder = encoder.to(self.device)
        else:
            encoder = load_encoder(refined_dir / sr_cfg["base_weights"], self.device)

        beat_head = load_head(refined_dir / sr_cfg["beat_tracker"]["head"], self.device)
        beats_tracker = HeadBeats(encoder, beat_head, self.device)
        melody_head = load_head(refined_dir / sr_cfg["melody_tracker"]["head"], self.device)
        self.chord_head = load_head(refined_dir / sr_cfg["rescoring"]["quality"]["head"], self.device)

        section_model, section_priors = load_sections(refined_dir / sr_cfg["section_tracker"]["head"], self.device)
        section_decoding = dict(sr_cfg["section_tracker"].get("decoding") or {})
        self.head_sections = HeadSections(beats_tracker, melody_head, section_model, section_priors, self.device, **section_decoding)

        key_model = load_keys(refined_dir / sr_cfg["key_tracker"]["head"], self.device)
        key_decoding = dict(sr_cfg["key_tracker"].get("decoding") or {})
        if key_decoding.get("local_weight") is not None:
            key_model.config["local_weight"] = key_decoding["local_weight"]
        per_mode = mode_bias(key_decoding.get("mode_tau", 0.0), sr_cfg.get("mode_counts"))
        key_bias = None if per_mode is None else np.array([per_mode[MODES.index(mode)] for _, mode in KEYS])
        self.head_keys = HeadKeys(
            self.head_sections,
            self.chord_head,
            key_model,
            self.device,
            key_decoding.get("boundary_weight", 1.0),
            key_bias,
            int(key_decoding.get("min_bars") or 1),
        )

        tc_tracker = tc_cfg["chord_tracker"]
        self.chord_net = load_note_chords(tsumugi_dir / tc_tracker["model"], self.device)
        self.chord_decoder = ChordDecoder(
            tsumugi_dir / tc_tracker["tables"],
            tsumugi_dir / tc_tracker["bigram"],
            tc_tracker["decoding"],
        )

    def analyze_pcm(
        self,
        pcm_path: str,
        sample_rate: int,
        channels: int,
        progress_cb,
    ) -> dict[str, Any]:
        import numpy as np
        import torch
        import torchaudio
        from tsumugi_chords.note_chords import song_logits

        raw = np.fromfile(pcm_path, dtype="<f4")
        ch = 2 if channels >= 2 else 1
        frame_count = raw.size // ch
        if frame_count < 1025:
            return {"chords": [], "keys": [], "downbeats": [], "sections": []}

        if ch == 2:
            stereo = torch.from_numpy(raw[: frame_count * 2].reshape(frame_count, 2).T.copy())
        else:
            mono_src = torch.from_numpy(raw[:frame_count].copy())
            stereo = mono_src.unsqueeze(0).expand(2, -1).contiguous()

        mono = stereo.mean(dim=0)
        mono_24k = (
            torchaudio.functional.resample(mono, sample_rate, MERT_SAMPLE_RATE)
            if sample_rate != MERT_SAMPLE_RATE
            else mono
        )
        stereo_25k6 = (
            torchaudio.functional.resample(stereo, sample_rate, TSUMUGI_SAMPLE_RATE)
            if sample_rate != TSUMUGI_SAMPLE_RATE
            else stereo
        )

        progress_cb(0.24, "正在编码共享声学特征（节拍 · 拍号 · 调式 · 段落）…")
        with torch.no_grad():
            frames = self.head_sections.frames(mono_24k, self.chord_head)

            progress_cb(0.46, "正在解析节拍网格、拍号、调性与曲式段落…")
            key_res = self.head_keys.keys(frames)
            sec_res = self.head_sections.sections(frames)

            beats = [float(b) for b in (key_res.get("beats") or [])]
            downbeats_s = [float(d) for d in (key_res.get("downbeats") or [])]
            keys_list = list(key_res.get("keys") or [])
            info = {
                "duration": float(frames.get("duration", len(mono_24k) / float(MERT_SAMPLE_RATE))),
                "beats": beats,
                "downbeats": downbeats_s,
                "keys": keys_list,
            }

            progress_cb(0.62, "正在运行 Tsumugi-Chords 62 品质和弦与低音识别…")
            logits = song_logits(self.chord_net, stereo_25k6, info)
            detail_p = torch.softmax(logits["detail"], -1).cpu().numpy()
            bass_p = torch.softmax(logits["bass"], -1).cpu().numpy()
            boundary_p = torch.sigmoid(logits["chord_boundary"]).cpu().numpy()

        progress_cb(0.86, "正在执行节拍网格半马尔可夫和弦解码…")
        decoder_beats = beats
        if len(decoder_beats) < 2:
            # 极短或无鼓点环境音轨可能少于 2 个节拍；给半马尔可夫解码器提供 120 BPM 兜底网格，避免 extended_beats 空数组崩溃。
            duration_s = max(1.0, info["duration"])
            decoder_beats = [round(i * 0.5, 4) for i in range(max(2, int(duration_s / 0.5) + 1))]
        decoded_chords = self.chord_decoder(detail_p, bass_p, boundary_p, decoder_beats, downbeats_s, keys_list)

        chord_rows = merge_consecutive_intervals(
            [(float(c.start), float(c.end), str(c.symbol or c.label or "N")) for c in decoded_chords]
        )
        key_rows = merge_consecutive_intervals(
            [(float(k["start"]), float(k["end"]), str(k["key"])) for k in keys_list]
        )
        section_rows = merge_consecutive_intervals(
            [(float(s["start"]), float(s["end"]), str(s["label"])) for s in (sec_res.get("sections") or [])]
        )
        downbeats = bars_to_downbeats(key_res.get("bars"))

        beat_ms = [int(round(b * 1000.0)) for b in beats if b >= 0]

        return {
            "chords": [{"s": s, "e": e, "c": c} for s, e, c in chord_rows],
            "keys": [{"s": s, "e": e, "k": k} for s, e, k in key_rows],
            "downbeats": downbeats,
            "beats": beat_ms,
            "sections": [{"s": s, "e": e, "l": lbl} for s, e, lbl in section_rows],
        }


def run_serve(model_dir: Path) -> int:
    os.environ.setdefault("HF_HUB_OFFLINE", "1")
    os.environ.setdefault("TRANSFORMERS_OFFLINE", "1")
    import torch

    torch.set_num_threads(min(4, max(1, os.cpu_count() or 1)))
    device = "cuda" if torch.cuda.is_available() else "cpu"
    device_desc = (
        f"CUDA · {torch.cuda.get_device_name(0)}"
        if device == "cuda"
        else "CPU（未检测到 CUDA 加速）"
    )
    pipeline: TsumugiPipeline | None = None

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
            emit({"type": "pong", "id": req_id, "loaded": pipeline is not None, "device": device_desc})
            continue

        if cmd == "shutdown":
            emit({"type": "bye", "id": req_id})
            break

        if cmd != "analyze":
            emit({"type": "error", "id": req_id, "message": f"未知命令：{cmd}"})
            continue

        pcm_path = req.get("pcm_path")
        sample_rate = int(req.get("sample_rate", TSUMUGI_SAMPLE_RATE))
        channels = int(req.get("channels", 1))
        if not pcm_path or not os.path.isfile(pcm_path):
            emit({"type": "error", "id": req_id, "message": f"音频临时文件不存在：{pcm_path}"})
            continue

        started = time.monotonic()
        try:
            if pipeline is None:
                emit({"type": "progress", "id": req_id, "fraction": 0.10, "stage": "正在加载 Tsumugi-Chords 与共享编码器到显存…"})
                pipeline = TsumugiPipeline(model_dir, device)

            def on_progress(frac: float, stage: str) -> None:
                emit({"type": "progress", "id": req_id, "fraction": round(min(0.98, frac), 3), "stage": stage})

            result = pipeline.analyze_pcm(pcm_path, sample_rate, channels, on_progress)
            elapsed_ms = int((time.monotonic() - started) * 1000)
            emit(
                {
                    "type": "result",
                    "id": req_id,
                    "device": device_desc,
                    "elapsed_ms": elapsed_ms,
                    **result,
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
    parser = argparse.ArgumentParser(description="EchoGarage Tsumugi-Chords + SheetSage2-Refined worker")
    parser.add_argument(
        "--mode",
        choices=("check-env", "prepare-models", "merge-bf16", "verify", "serve"),
        required=True,
    )
    parser.add_argument("--model-dir", type=Path)
    parser.add_argument("--output-dir", type=Path)
    parser.add_argument("--refined-repo", default=DEFAULT_REFINED_REPO)
    parser.add_argument("--tsumugi-repo", default=DEFAULT_TSUMUGI_REPO)
    args = parser.parse_args()

    if args.mode == "check-env":
        return run_check_env()

    if args.mode in ("prepare-models", "merge-bf16"):
        if not args.output_dir:
            parser.error("--output-dir is required for prepare-models")
        return run_prepare_models(args.output_dir, args.refined_repo, args.tsumugi_repo)

    if args.mode == "verify":
        if not args.model_dir:
            parser.error("--model-dir is required for verify")
        return run_verify(args.model_dir)

    if not args.model_dir:
        parser.error("--model-dir is required for serve")
    return run_serve(args.model_dir)


if __name__ == "__main__":
    raise SystemExit(main())
