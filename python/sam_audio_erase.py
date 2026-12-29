"""Meta SAM-Audio (Segment Anything for Audio) Lite-Mode text-prompted sound eraser & isolator.

Uses official Meta `sam_audio` + `sam_audio_infer` Lite Mode (strips unused ~7 GB vision encoder,
rankers, and span predictor) in bfloat16 with 25s chunked crossfading so `facebook/sam-audio-base`
runs in ~4-5 GB VRAM (small ~4 GB, large ~7 GB) on a 12 GB RTX 4070 SUPER with 0 MB idle VRAM.

Supports:
- `--action remove`  -> outputs `residual` (erases the described sound, e.g. "rapping", "singing")
- `--action isolate` -> outputs `target` (keeps ONLY the described sound)
- `--live-wav`       -> writes a 48 kHz WAV directly for live track attachment inside Lowbeam
- `--self-test`      -> verifies runtime imports & Lite-Mode stubs without downloading gated weights
"""
from __future__ import annotations

import argparse
import gc
import json
import os
import shutil
import subprocess
import sys
import tempfile
import types
from pathlib import Path

FFMPEG = r"C:\ffmpeg\bin\ffmpeg.exe"
FFPROBE = r"C:\ffmpeg\bin\ffprobe.exe"
LOCAL_CACHE_DIR = os.path.join(
    os.environ.get("LOCALAPPDATA", ""),
    "Lowbeam",
    "Components",
    "Models",
    "SAM-Audio",
)
MODEL_REPO_MAP = {
    "small": "facebook/sam-audio-small",
    "base": "facebook/sam-audio-base",
    "large": "facebook/sam-audio-large",
}


def _install_audio_only_stubs() -> None:
    """Stub unused multimodal vision/video/ranker packages so audio-only Lite Mode
    runs cleanly on Windows without requiring torchcodec DLLs, ImageBind, or CLAP."""
    import importlib.machinery
    import torch
    import transformers  # Load real transformers before stubbing optional vision modules

    def _ensure_pkg(name: str) -> types.ModuleType:
        if name in sys.modules:
            return sys.modules[name]
        parts = name.split(".")
        parent = None
        cur_name = ""
        for idx, part in enumerate(parts):
            cur_name = f"{cur_name}.{part}" if cur_name else part
            mod = sys.modules.get(cur_name)
            if mod is None:
                mod = types.ModuleType(cur_name)
                mod.__spec__ = importlib.machinery.ModuleSpec(cur_name, loader=None, is_package=(idx < len(parts) - 1))
                if idx < len(parts) - 1:
                    mod.__path__ = []
                sys.modules[cur_name] = mod
                if parent is not None:
                    setattr(parent, part, mod)
            parent = mod
        return sys.modules[name]

    # 1. torchcodec.decoders (only used for video/mp4 decoding inside SAMAudioProcessor; we pass WAV tensors)
    if "torchcodec" not in sys.modules:
        try:
            __import__("torchcodec.decoders")
        except Exception:
            dec_mod = _ensure_pkg("torchcodec.decoders")
            dec_mod.AudioDecoder = type("AudioDecoder", (), {})
            dec_mod.VideoDecoder = type("VideoDecoder", (), {})

    # 2. perception_models `core.*` (only used for vision_encoder & span_predictor, stripped in Lite Mode)
    if "core.audio_visual_encoder" not in sys.modules:
        try:
            __import__("core.audio_visual_encoder")
        except Exception:
            ave = _ensure_pkg("core.audio_visual_encoder")
            ave.__path__ = []
            ave_cfg = _ensure_pkg("core.audio_visual_encoder.config")
            ave_tf = _ensure_pkg("core.audio_visual_encoder.transformer")
            ve_pe = _ensure_pkg("core.vision_encoder.pe")

            class _DummyPEAudioFrame(torch.nn.Module):
                @classmethod
                def from_config(cls, *args, **kwargs):
                    return cls()

            class _DummyTransform:
                @classmethod
                def from_config(cls, *args, **kwargs):
                    return cls()

            class _DummyTransformerConfig:
                def __init__(self, **kwargs):
                    for k, v in kwargs.items():
                        setattr(self, k, v)

            class _DummyVisionEncoder(torch.nn.Module):
                def __init__(self, *args, **kwargs):
                    super().__init__()

                @classmethod
                def from_config(cls, *args, **kwargs):
                    return cls()

            ave.PEAudioFrame = _DummyPEAudioFrame
            ave.PEAudioFrameTransform = _DummyTransform
            ave_cfg.TransformerConfig = _DummyTransformerConfig
            ave_tf.BaseModelOutputWithPooling = type("BaseModelOutputWithPooling", (), {})
            ave_tf.Transformer = _DummyVisionEncoder
            def _dummy_getattr(name: str):
                if name.startswith("__") and name.endswith("__"):
                    raise AttributeError(name)
                return _DummyVisionEncoder

            ave_tf.__getattr__ = _dummy_getattr
            ve_pe.VisionTransformer = _DummyVisionEncoder
            ve_pe.CLIP = _DummyVisionEncoder
            ve_pe.__getattr__ = _dummy_getattr

    # 3. Optional ranker, vision, & training-logger deps — unused in audio-only inference Lite Mode
    for mod_name, attrs in (
        ("torchvision", {}),
        ("torchvision.transforms", {"InterpolationMode": type("InterpolationMode", (), {"BICUBIC": "bicubic"})}),
        ("imagebind.models.imagebind_model", {"imagebind_huge": lambda *a, **k: None, "ModalityType": type("ModalityType", (), {})}),
        ("imagebind.data", {}),
        ("laion_clap", {"CLAP_Module": type("CLAP_Module", (), {})}),
        ("audiobox_aesthetics.infer", {"AesPredictor": type("AesPredictor", (), {})}),
        ("torch.utils.tensorboard", {"SummaryWriter": type("SummaryWriter", (), {})}),
    ):
        if mod_name not in sys.modules:
            try:
                __import__(mod_name)
            except Exception:
                m = _ensure_pkg(mod_name)
                for k, v in attrs.items():
                    setattr(m, k, v)


def _patch_vision_encoder_lite(sam_audio_mod) -> None:
    """Replace PerceptionEncoder with a zero-parameter stub so Lite Mode never downloads
    or allocates ~2 GB of vision encoder weights during audio-only loading."""
    import importlib
    import torch
    model_mod = sys.modules.get("sam_audio.model.model") or importlib.import_module("sam_audio.model.model")

    class _ZeroVisionEncoder(torch.nn.Module):
        def __init__(self, cfg):
            super().__init__()
            self.dim = getattr(cfg, "dim", 1024)
            self.batch_size = getattr(cfg, "batch_size", 300)

        def forward(self, *args, **kwargs):
            return None

    model_mod.PerceptionEncoder = _ZeroVisionEncoder


def _load_sam_audio_lite(model_size: str, hf_token: str | None, device: str):
    import torch
    from huggingface_hub import snapshot_download
    from huggingface_hub.utils import GatedRepoError, HfHubHTTPError
    from sam_audio import SAMAudio, SAMAudioProcessor
    from sam_audio_infer.lite import LiteModelConfig, create_lite_model

    _patch_vision_encoder_lite(SAMAudio)
    repo_id = MODEL_REPO_MAP.get(model_size, MODEL_REPO_MAP["base"])
    os.makedirs(LOCAL_CACHE_DIR, exist_ok=True)
    local_dir = os.path.join(LOCAL_CACHE_DIR, repo_id.replace("/", "__"))

    token = (hf_token or os.environ.get("HF_TOKEN") or "").strip() or None
    ckpt_file = os.path.join(local_dir, "checkpoint.pt")
    cfg_file = os.path.join(local_dir, "config.json")

    if not (os.path.isfile(ckpt_file) and os.path.isfile(cfg_file)):
        print(f"PROGRESS 12|Downloading {repo_id} (first run only)…", flush=True)
        try:
            snapshot_download(
                repo_id=repo_id,
                local_dir=local_dir,
                token=token,
                allow_patterns=["config.json", "checkpoint.pt", "*.json", "*.txt", "*.model"],
            )
        except (GatedRepoError, HfHubHTTPError) as ex:
            status_code = getattr(getattr(ex, "response", None), "status_code", None)
            if status_code in (401, 403) or isinstance(ex, GatedRepoError):
                raise RuntimeError(
                    f"Meta SAM-Audio ({repo_id}) requires accepting Meta's free license on Hugging Face "
                    f"(https://huggingface.co/{repo_id}) and saving your Hugging Face Read Token in Lowbeam Settings."
                ) from ex
            raise

    vram_hint = {"small": "~3-4 GB", "base": "~3.5-5 GB", "large": "~6-7 GB"}.get(model_size, "~4-5 GB")
    print(f"PROGRESS 24|Loading SAM-Audio Lite ({model_size}, {vram_hint} VRAM)…", flush=True)
    with open(cfg_file, "r", encoding="utf-8") as fin:
        raw_cfg = json.load(fin)
    # Disable unused rankers & span predictor before model construction so zero extra weights are allocated.
    raw_cfg["visual_ranker"] = None
    raw_cfg["text_ranker"] = None
    raw_cfg["span_predictor"] = None

    cfg = SAMAudio.config_cls(**raw_cfg)
    model = SAMAudio(cfg)
    state_dict = torch.load(ckpt_file, weights_only=True, map_location="cpu")
    # Filter out vision_encoder / ranker / span_predictor weights cleanly.
    filtered_sd = {
        k: v for k, v in state_dict.items()
        if not k.startswith(("vision_encoder.", "visual_ranker.", "text_ranker.", "span_predictor."))
    }
    del state_dict
    model.load_state_dict(filtered_sd, strict=False)
    del filtered_sd

    model = create_lite_model(model, LiteModelConfig.aggressive())
    dtype = torch.bfloat16 if device == "cuda" else torch.float32
    model = model.to(device=device, dtype=dtype)
    model.eval()

    processor = SAMAudioProcessor.from_pretrained(local_dir)
    return model, processor


def _has_real_video(inp: str) -> bool:
    try:
        res = subprocess.run(
            [
                FFPROBE, "-v", "error", "-select_streams", "v",
                "-show_entries", "stream=codec_type,disposition=attached_pic",
                "-of", "csv=p=0", inp,
            ],
            capture_output=True, text=True, check=False,
        )
        for line in res.stdout.splitlines():
            parts = [p.strip().lower() for p in line.split(",")]
            if parts and parts[0] == "video" and (len(parts) < 2 or parts[1] != "1"):
                return True
    except Exception:
        pass
    return False


def _remux_with_audio(inp: str, wav_path: str, out_path: str, start: float, duration: float | None, has_video: bool) -> None:
    os.makedirs(os.path.dirname(os.path.abspath(out_path)), exist_ok=True)
    if not has_video or out_path.lower().endswith(".wav"):
        tmp_out = out_path + ".part.wav"
        shutil.copy2(wav_path, tmp_out)
        shutil.move(tmp_out, out_path)
        return

    tmp_out = out_path + ".part.mp4"
    ss_args = ["-ss", f"{start:.3f}"] if start > 0.01 else []
    dur_args = ["-t", f"{duration:.3f}"] if duration and duration > 0 else []

    def _run_mux(vcodec_args: list[str]) -> int:
        cmd = [
            FFMPEG, "-hide_banner", "-loglevel", "error", "-y",
            *ss_args, *dur_args, "-i", inp,
            "-i", wav_path,
            "-map", "0:v:0", "-map", "1:a:0",
            *vcodec_args,
            "-c:a", "aac", "-b:a", "192k", "-shortest", "-movflags", "+faststart",
            tmp_out,
        ]
        return subprocess.run(cmd, check=False).returncode

    try:
        rc = _run_mux(["-c:v", "copy", "-avoid_negative_ts", "make_zero"])
        if rc != 0 or not os.path.isfile(tmp_out) or os.path.getsize(tmp_out) < 1024:
            if os.path.isfile(tmp_out):
                os.remove(tmp_out)
            rc = _run_mux(["-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2", "-c:v", "h264_nvenc", "-preset", "p5", "-cq", "18", "-pix_fmt", "yuv420p"])
        if rc != 0 or not os.path.isfile(tmp_out) or os.path.getsize(tmp_out) < 1024:
            if os.path.isfile(tmp_out):
                os.remove(tmp_out)
            rc = _run_mux(["-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2", "-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p"])
        if rc != 0 or not os.path.isfile(tmp_out) or os.path.getsize(tmp_out) < 1024:
            raise RuntimeError("Could not mux SAM-Audio output back onto video.")
        shutil.move(tmp_out, out_path)
    finally:
        if os.path.isfile(tmp_out):
            try:
                os.remove(tmp_out)
            except OSError:
                pass


def main() -> int:
    ap = argparse.ArgumentParser(description="Meta SAM-Audio Lite text-prompted sound eraser & isolator.")
    ap.add_argument("--input", default="")
    ap.add_argument("--output", default="")
    ap.add_argument("--prompt", default="rapping")
    ap.add_argument("--action", choices=["remove", "isolate"], default="remove")
    ap.add_argument("--model-size", choices=["small", "base", "large"], default="base")
    ap.add_argument("--start", type=float, default=0.0)
    ap.add_argument("--duration", type=float, default=0.0)
    ap.add_argument("--live-wav", action="store_true", help="Save 48 kHz WAV directly for live attachment inside Lowbeam.")
    ap.add_argument("--self-test", action="store_true", help="Verify Lite-Mode imports and stubs cleanly.")
    args = ap.parse_args()

    _install_audio_only_stubs()

    if args.self_test:
        import torch
        from sam_audio import SAMAudio, SAMAudioProcessor
        from sam_audio_infer import separate_audio
        from sam_audio_infer.lite import LiteModelConfig
        assert SAMAudio is not None and SAMAudioProcessor is not None and separate_audio is not None
        assert LiteModelConfig.aggressive().remove_vision_encoder is True
        print(f"SAM_AUDIO_SELF_TEST_OK cuda={torch.cuda.is_available()}", flush=True)
        return 0

    inp = os.path.abspath(args.input)
    out_path = os.path.abspath(args.output)
    prompt = (args.prompt or "").strip().lower()
    if not os.path.isfile(inp):
        raise FileNotFoundError(f"Input media not found: {inp}")
    if not prompt:
        raise ValueError("Enter a short description of the sound (for example: rapping, singing, sirens).")

    import torch
    import soundfile as sf
    from sam_audio_infer.inference import separate_audio

    device = "cuda" if torch.cuda.is_available() else "cpu"
    if device == "cuda":
        torch.cuda.reset_peak_memory_stats()

    start = max(0.0, float(args.start))
    dur = float(args.duration) if args.duration and args.duration > 0 else None

    with tempfile.TemporaryDirectory(prefix="lowbeam_samaudio_") as tmp:
        in_wav = os.path.join(tmp, "input_48k.wav")
        out_wav = os.path.join(tmp, "result_48k.wav")

        print("PROGRESS 5|Extracting 48 kHz audio…", flush=True)
        cmd_ext = [FFMPEG, "-hide_banner", "-loglevel", "error", "-y"]
        if start > 0.01:
            cmd_ext += ["-ss", f"{start:.3f}"]
        if dur:
            cmd_ext += ["-t", f"{dur:.3f}"]
        cmd_ext += ["-i", inp, "-vn", "-ac", "1", "-ar", "48000", "-c:a", "pcm_s16le", in_wav]
        subprocess.run(cmd_ext, check=True)
        if not os.path.isfile(in_wav) or os.path.getsize(in_wav) < 1024:
            raise RuntimeError("This file has no readable audio track in the selected section.")

        model, processor = _load_sam_audio_lite(args.model_size, os.environ.get("HF_TOKEN"), device)
        try:
            verb = "Erasing" if args.action == "remove" else "Isolating"
            wav_np, wav_sr = sf.read(in_wav, dtype="float32", always_2d=False)
            if wav_np.ndim > 1:
                wav_np = wav_np.mean(axis=1)
            chunk_sec = 25.0
            overlap_sec = 0.5
            chunk_len = int(chunk_sec * wav_sr)
            overlap_len = int(overlap_sec * wav_sr)
            step_len = max(1, chunk_len - overlap_len)
            total_len = len(wav_np)

            if total_len <= chunk_len + overlap_len:
                print(f"PROGRESS 42|{verb} \"{prompt}\" with Meta SAM-Audio…", flush=True)
                wav_tensor = torch.from_numpy(wav_np).unsqueeze(0)
                res = separate_audio(
                    model=model,
                    processor=processor,
                    audio_input=wav_tensor,
                    description=prompt,
                    device=device,
                    dtype="bfloat16" if device == "cuda" else "float32",
                    chunk_duration=25.0,
                    cleanup_between_chunks=True,
                    verbose=False,
                )
                chosen = res.residual if args.action == "remove" else res.target
                arr = chosen.detach().float().cpu().numpy()
                if arr.ndim == 2 and arr.shape[0] < arr.shape[1]:
                    arr = arr.T
                arr = arr.clip(-1.0, 1.0)
                out_sr = res.sample_rate
            else:
                starts = [0]
                while starts[-1] + chunk_len < total_len:
                    nxt = starts[-1] + step_len
                    if nxt + chunk_len >= total_len:
                        final_s = max(starts[-1] + 1, total_len - chunk_len)
                        if final_s > starts[-1]:
                            starts.append(final_s)
                        break
                    starts.append(nxt)
                import numpy as np
                out_acc = np.zeros(total_len, dtype=np.float32)
                wt_acc = np.zeros(total_len, dtype=np.float32)
                out_sr = wav_sr
                n_chunks = len(starts)
                for idx, s_idx in enumerate(starts):
                    e_idx = min(total_len, s_idx + chunk_len)
                    pct = 34 + int(round((idx / max(1, n_chunks)) * 50))
                    print(f"PROGRESS {pct}|{verb} \"{prompt}\" (chunk {idx + 1}/{n_chunks})…", flush=True)
                    seg_t = torch.from_numpy(wav_np[s_idx:e_idx].copy()).unsqueeze(0)
                    res = separate_audio(
                        model=model,
                        processor=processor,
                        audio_input=seg_t,
                        description=prompt,
                        device=device,
                        dtype="bfloat16" if device == "cuda" else "float32",
                        chunk_duration=None,
                        cleanup_between_chunks=True,
                        verbose=False,
                    )
                    out_sr = res.sample_rate
                    chosen = res.residual if args.action == "remove" else res.target
                    seg_out = chosen.detach().float().cpu().numpy().reshape(-1)
                    seg_n = min(len(seg_out), e_idx - s_idx)
                    seg_out = seg_out[:seg_n]
                    w = np.ones(seg_n, dtype=np.float32)
                    if idx > 0:
                        prev_end = min(total_len, starts[idx - 1] + chunk_len)
                        ov_in = min(max(0, prev_end - s_idx), seg_n // 3)
                        if ov_in > 0:
                            w[:ov_in] *= np.linspace(0.0, 1.0, ov_in, dtype=np.float32)
                    if idx < n_chunks - 1:
                        ov_out = min(max(0, e_idx - starts[idx + 1]), seg_n // 3)
                        if ov_out > 0:
                            w[-ov_out:] *= np.linspace(1.0, 0.0, ov_out, dtype=np.float32)
                    out_acc[s_idx:s_idx + seg_n] += seg_out * w
                    wt_acc[s_idx:s_idx + seg_n] += w
                    del res, chosen, seg_t
                    if device == "cuda":
                        torch.cuda.empty_cache()
                mask = wt_acc > 1e-6
                arr = np.zeros(total_len, dtype=np.float32)
                arr[mask] = out_acc[mask] / wt_acc[mask]
                arr = arr.clip(-1.0, 1.0)
            sf.write(out_wav, arr, out_sr, subtype="PCM_16")
            peak_mb = int(torch.cuda.max_memory_allocated() / (1024 * 1024)) if device == "cuda" else 0
            print(f"PEAK_VRAM_MB={peak_mb}", flush=True)
        finally:
            del model
            del processor
            gc.collect()
            if device == "cuda":
                torch.cuda.empty_cache()

        print("PROGRESS 88|Saving cleaned copy…", flush=True)
        has_vid = False if args.live_wav else _has_real_video(inp)
        _remux_with_audio(inp, out_wav, out_path, start, dur, has_vid)
        print("PROGRESS 100|Done", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
