import argparse
import glob
import os
import shutil
import subprocess
import sys
import tempfile
import types
import numpy as np
import soundfile as sf
import torch

LOCAL_COMP = os.path.join(os.environ.get("LOCALAPPDATA", ""), "Lowbeam", "Components")
TOOLS_ROOT = os.path.join(os.path.expanduser("~"), "Desktop", "PROJECT ZERO", "tools")
AUDIO_MODELS_DIR = os.path.join(LOCAL_COMP, "AudioModels")
LOCAL_MSST_DIR = os.path.join(AUDIO_MODELS_DIR, "msst")
MSST_DIR = LOCAL_MSST_DIR if os.path.isdir(LOCAL_MSST_DIR) else os.path.join(TOOLS_ROOT, "msst")
LEGACY_MSST_WEIGHTS = os.path.join(TOOLS_ROOT, "msst", "weights")
FFMPEG_EXE = r"C:\ffmpeg\bin\ffmpeg.exe"
DEEPFILTER_EXE = os.path.join(LOCAL_COMP, "DeepFilter", "deep-filter.exe") if os.path.isfile(os.path.join(LOCAL_COMP, "DeepFilter", "deep-filter.exe")) else os.path.join(TOOLS_ROOT, "deepfilter", "deep-filter.exe")

BANDIT_CFG = os.path.join(LOCAL_MSST_DIR, "configs", "config_dnr_bandit_bsrnn_multi_mus64.yaml") if os.path.isfile(os.path.join(LOCAL_MSST_DIR, "configs", "config_dnr_bandit_bsrnn_multi_mus64.yaml")) else os.path.join(LEGACY_MSST_WEIGHTS, "config_dnr_bandit_bsrnn_multi_mus64.yaml")
BANDIT_CKPT = os.path.join(LOCAL_MSST_DIR, "weights", "model_bandit_plus_dnr_sdr_11.47.chpt") if os.path.isfile(os.path.join(LOCAL_MSST_DIR, "weights", "model_bandit_plus_dnr_sdr_11.47.chpt")) else os.path.join(LEGACY_MSST_WEIGHTS, "model_bandit_plus_dnr_sdr_11.47.chpt")
BANDIT_V2_CFG = os.path.join(LOCAL_MSST_DIR, "configs", "bandit_v2_multi_config.yaml")
BANDIT_V2_CKPT = os.path.join(LOCAL_MSST_DIR, "weights", "bandit_v2_multi.ckpt")


def find_stem_model(engine: str, mode: str) -> tuple[str, str, str] | None:
    def _pair(cfg_name: str, ckpt_name: str) -> tuple[str, str] | None:
        for d in (AUDIO_MODELS_DIR, LEGACY_MSST_WEIGHTS):
            c_path = os.path.join(d, cfg_name)
            w_path = os.path.join(d, ckpt_name)
            if os.path.isfile(c_path) and os.path.isfile(w_path):
                return c_path, w_path
        return None

    if engine in ("auto", "bs_roformer") and mode in ("instrumental", "speech_effects"):
        pair = _pair("model_bs_roformer_ep_317_sdr_12.9755.yaml", "model_bs_roformer_ep_317_sdr_12.9755.ckpt")
        if pair is not None:
            return "bs_roformer", pair[0], pair[1]

    if engine in ("auto", "sub_roformer") and mode in ("instrumental", "speech_effects"):
        pair = _pair("subroformer_base_4stem.yaml", "sub_roformer_base_4stem.ckpt")
        if pair is not None:
            return "sub_roformer", pair[0], pair[1]

    if engine == "sc_former":
        pair = _pair("scformer_fp16_musdb_moises_sdr_9.3759.yaml", "scformer_fp16_musdb_moises_sdr_9.3759.ckpt")
        if pair is not None:
            return "sc_former", pair[0], pair[1]

    if engine == "bandit_v2":
        if os.path.isfile(BANDIT_V2_CFG) and os.path.isfile(BANDIT_V2_CKPT):
            return "bandit_v2", BANDIT_V2_CFG, BANDIT_V2_CKPT
        if os.path.isfile(BANDIT_CFG) and os.path.isfile(BANDIT_CKPT):
            return "bandit", BANDIT_CFG, BANDIT_CKPT

    if engine in ("bandit_dnr", "bandit") and os.path.exists(BANDIT_CFG) and os.path.exists(BANDIT_CKPT):
        return "bandit", BANDIT_CFG, BANDIT_CKPT

    if engine in ("auto", "sub_roformer", "mel_band_roformer") and mode in ("instrumental", "speech_effects"):
        for d in (LEGACY_MSST_WEIGHTS, AUDIO_MODELS_DIR):
            if not os.path.isdir(d):
                continue
            ckpts = glob.glob(os.path.join(d, "*mel_band_roformer*.ckpt")) + glob.glob(os.path.join(d, "*mel_band_roformer*.pth"))
            cfgs = glob.glob(os.path.join(d, "*mel_band_roformer*.yaml")) + glob.glob(os.path.join(MSST_DIR, "configs", "*mel_band_roformer*.yaml"))
            if ckpts and cfgs:
                return "mel_band_roformer", cfgs[0], ckpts[0]

    return None


def extract_to_wav44k(input_path: str, wav_path: str, start: float, seconds: float | None, sr: int = 44100) -> None:
    ffmpeg = FFMPEG_EXE if os.path.exists(FFMPEG_EXE) else "ffmpeg"
    cmd = [ffmpeg, "-hide_banner", "-loglevel", "error", "-y"]
    if start > 0:
        cmd += ["-ss", f"{start:.3f}"]
    if seconds is not None and seconds > 0:
        cmd += ["-t", f"{seconds:.3f}"]
    cmd += ["-i", input_path, "-vn", "-ac", "2", "-ar", str(sr), "-c:a", "pcm_f32le", wav_path]
    res = subprocess.run(cmd, capture_output=True, text=True)
    if res.returncode != 0 or not os.path.exists(wav_path):
        raise RuntimeError(f"ffmpeg audio extract failed: {res.stderr.strip()}")


def run_deepfilter_on_wav(wav_in: str, wav_out: str, sr_out: int) -> None:
    if not os.path.exists(DEEPFILTER_EXE):
        return
    ffmpeg = FFMPEG_EXE if os.path.exists(FFMPEG_EXE) else "ffmpeg"
    with tempfile.TemporaryDirectory(prefix="lowbeam_df_") as tmp:
        mono48 = os.path.join(tmp, "in48.wav")
        df_dir = os.path.join(tmp, "out")
        os.makedirs(df_dir, exist_ok=True)
        subprocess.run(
            [ffmpeg, "-hide_banner", "-loglevel", "error", "-y", "-i", wav_in, "-ac", "1", "-ar", "48000", "-c:a", "pcm_s16le", mono48],
            check=True,
        )
        subprocess.run([DEEPFILTER_EXE, "-D", "-o", df_dir, mono48], cwd=os.path.dirname(DEEPFILTER_EXE), check=True)
        cleaned48 = os.path.join(df_dir, "in48.wav")
        if os.path.exists(cleaned48):
            subprocess.run(
                [ffmpeg, "-hide_banner", "-loglevel", "error", "-y", "-i", cleaned48, "-ac", "2", "-ar", str(sr_out), "-c:a", "pcm_f32le", wav_out],
                check=True,
            )


def load_msst_model(model_type: str, config_path: str, ckpt_path: str, device: torch.device):
    if MSST_DIR not in sys.path:
        sys.path.insert(0, MSST_DIR)
    from utils.settings import get_model_from_config
    from utils.model_utils import demix

    model, config = get_model_from_config(model_type, config_path)
    config.inference.num_overlap = 2
    state = torch.load(ckpt_path, map_location="cpu", weights_only=False)
    if isinstance(state, dict) and "state_dict" in state:
        state = state["state_dict"]
    elif isinstance(state, dict) and "state" in state:
        state = state["state"]
    model.load_state_dict(state, strict=False)
    model = model.to(device).eval()
    return model, config, demix


def _build_asr_voice_stem(
    raw_audio: np.ndarray,
    speech_fx: np.ndarray,
    music: np.ndarray,
    sr: int,
) -> tuple[np.ndarray, float]:
    """Blend separated speech+FX only where actual music is loud; keep raw audio where quiet speech lives."""
    total_samples = raw_audio.shape[0]
    if total_samples == 0:
        return raw_audio.astype(np.float32, copy=False), 0.0

    win = max(1, int(0.5 * sr))
    hop = max(1, int(0.1 * sr))
    raw_mono_sq = np.mean(np.square(raw_audio.astype(np.float32, copy=False)), axis=1)
    mus_mono_sq = np.mean(np.square(music.astype(np.float32, copy=False)), axis=1)

    csum_raw = np.concatenate(([0.0], np.cumsum(raw_mono_sq, dtype=np.float64)))
    csum_mus = np.concatenate(([0.0], np.cumsum(mus_mono_sq, dtype=np.float64)))

    starts = np.arange(0, total_samples, hop, dtype=np.int64)
    ends = np.minimum(total_samples, starts + win)
    lengths = np.maximum(1, ends - starts)

    raw_rms = np.sqrt(np.maximum(0.0, (csum_raw[ends] - csum_raw[starts]) / lengths))
    mus_rms = np.sqrt(np.maximum(0.0, (csum_mus[ends] - csum_mus[starts]) / lengths))

    music_db = 20.0 * np.log10(np.maximum(mus_rms, 1e-7))
    music_ratio = mus_rms / np.maximum(raw_rms, 1e-7)

    a_db = np.clip((music_db - (-34.0)) / 10.0, 0.0, 1.0)
    a_ratio = np.clip((music_ratio - 0.25) / 0.20, 0.0, 1.0)
    alpha_frame = (a_db * a_ratio).astype(np.float32)

    if alpha_frame.size >= 5:
        alpha_frame = np.convolve(alpha_frame, np.ones(5, dtype=np.float32) / 5.0, mode="same")

    active_pct = float(np.mean(alpha_frame > 0.1) * 100.0)
    if alpha_frame.size == 1:
        alpha = np.full((total_samples, 1), float(alpha_frame[0]), dtype=np.float32)
    else:
        frame_centers = np.minimum(total_samples - 1, starts + (win // 2)).astype(np.float64)
        sample_idx = np.arange(total_samples, dtype=np.float64)
        alpha = np.interp(sample_idx, frame_centers, alpha_frame).astype(np.float32).reshape(total_samples, 1)

    blended = alpha * speech_fx + (1.0 - alpha) * raw_audio
    return np.clip(blended, -1.0, 1.0).astype(np.float32, copy=False), active_pct


def _run_chunked_model(
    audio: np.ndarray,
    sr: int,
    model_type: str,
    cfg_path: str,
    ckpt_path: str,
    device: torch.device,
    chunk_sec: float,
    overlap_sec: float,
    progress_start: float = 5.0,
    progress_end: float = 95.0,
    tmp_dir: str | None = None,
) -> tuple[np.ndarray, np.ndarray, np.ndarray, int]:
    """Run one MSST model across audio in overlapping chunks, resampling if the model expects a different sample rate."""
    model, config, demix = load_msst_model(model_type, cfg_path, ckpt_path, device)
    try:
        model_sr = int(getattr(config.audio, "sample_rate", 44100))
        work_audio = audio
        if model_sr != sr:
            with tempfile.TemporaryDirectory(prefix="lowbeam_sr_", dir=tmp_dir) as sr_tmp:
                src_wav = os.path.join(sr_tmp, "src.wav")
                dst_wav = os.path.join(sr_tmp, f"dst_{model_sr}.wav")
                sf.write(src_wav, work_audio, sr, subtype="FLOAT")
                extract_to_wav44k(src_wav, dst_wav, 0.0, None, sr=model_sr)
                work_audio, file_sr = sf.read(dst_wav, dtype="float32", always_2d=True)
                if file_sr != model_sr:
                    raise RuntimeError(f"Expected {model_sr}Hz wav, got {file_sr}Hz")

        total_samples = work_audio.shape[0]
        channels = work_audio.shape[1]
        chunk_samples = max(int(chunk_sec * model_sr), model_sr * 10)
        overlap_samples = min(int(overlap_sec * model_sr), chunk_samples // 4)
        step_samples = chunk_samples - overlap_samples

        has_effects = model_type in ("bandit", "bandit_v2")
        speech_out = np.zeros((total_samples, channels), dtype=np.float32)
        effects_out = np.zeros((total_samples, channels), dtype=np.float32) if has_effects else None
        music_out = np.zeros((total_samples, channels), dtype=np.float32)
        weight_sum = np.zeros((total_samples, 1), dtype=np.float32)

        fade = np.hanning(2 * overlap_samples).astype(np.float32) if overlap_samples > 0 else None
        starts = list(range(0, max(1, total_samples), step_samples))
        if len(starts) > 1 and starts[-1] >= total_samples - overlap_samples:
            starts.pop()

        with torch.inference_mode():
            for idx, start in enumerate(starts):
                end = min(total_samples, start + chunk_samples)
                seg = work_audio[start:end].T  # (C, T)
                res = demix(config, model, seg, device, model_type=model_type, pbar=False)

                fx = None
                if isinstance(res, dict):
                    if "speech" in res:
                        s = res["speech"].T
                        m = res.get("music", np.zeros_like(res["speech"])).T
                        fx = res.get("effects", res.get("sfx", np.zeros_like(res["speech"]))).T
                    elif "vocals" in res:
                        s = res["vocals"].T
                        non_vocal = [v.T for k, v in res.items() if k != "vocals"]
                        m = sum(non_vocal) if non_vocal else (seg.T - s)
                    else:
                        first = next(iter(res.values())).T
                        s = first
                        m = seg.T - first
                else:
                    s = res.T
                    m = seg.T - s

                seg_len = end - start
                w = np.ones((seg_len, 1), dtype=np.float32)
                if fade is not None and overlap_samples > 0:
                    if idx > 0:
                        n = min(overlap_samples, seg_len)
                        w[:n, 0] *= fade[:n]
                    if end < total_samples:
                        n = min(overlap_samples, seg_len)
                        w[-n:, 0] *= fade[-n:]

                speech_out[start:end] += s[:seg_len] * w
                if effects_out is not None and fx is not None:
                    effects_out[start:end] += fx[:seg_len] * w
                music_out[start:end] += m[:seg_len] * w
                weight_sum[start:end] += w

                frac = (idx + 1) / max(1, len(starts))
                pct = min(95, int(progress_start + frac * (progress_end - progress_start)))
                print(f"PROGRESS {pct}", flush=True)
    finally:
        del model
        if torch.cuda.is_available():
            torch.cuda.empty_cache()

    mask = weight_sum[:, 0] > 1e-6
    inv_w = weight_sum[mask]
    speech_out[mask] /= inv_w
    if effects_out is not None:
        effects_out[mask] /= inv_w
    music_out[mask] /= inv_w
    del weight_sum

    if effects_out is not None:
        speech_fx_out = speech_out + effects_out
        del effects_out
    else:
        speech_fx_out = speech_out

    return speech_out, speech_fx_out, music_out, model_sr


def _resample_array(arr: np.ndarray, src_sr: int, dst_sr: int) -> np.ndarray:
    if src_sr == dst_sr:
        return arr
    with tempfile.TemporaryDirectory(prefix="lowbeam_rs_") as rs_tmp:
        src_wav = os.path.join(rs_tmp, "in.wav")
        dst_wav = os.path.join(rs_tmp, f"out_{dst_sr}.wav")
        sf.write(src_wav, arr, src_sr, subtype="FLOAT")
        extract_to_wav44k(src_wav, dst_wav, 0.0, None, sr=dst_sr)
        out, _ = sf.read(dst_wav, dtype="float32", always_2d=True)
        return out


def chunked_separate(
    wav_path: str,
    outdir: str,
    mode: str,
    chunk_sec: float,
    overlap_sec: float,
    use_deepfilter: bool,
    engine: str = "auto",
) -> None:
    os.makedirs(outdir, exist_ok=True)
    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")

    unison = engine == "bandit_roformer_unison"
    if unison:
        if os.path.isfile(BANDIT_V2_CFG) and os.path.isfile(BANDIT_V2_CKPT):
            model_type, cfg_path, ckpt_path = "bandit_v2", BANDIT_V2_CFG, BANDIT_V2_CKPT
        elif os.path.isfile(BANDIT_CFG) and os.path.isfile(BANDIT_CKPT):
            model_type, cfg_path, ckpt_path = "bandit", BANDIT_CFG, BANDIT_CKPT
        else:
            raise RuntimeError("Bandit weights are missing for unison mode.")
    else:
        model_type = "bandit"
        cfg_path, ckpt_path = BANDIT_CFG, BANDIT_CKPT
        picked = find_stem_model(engine, mode)
        if picked is not None:
            model_type, cfg_path, ckpt_path = picked
        elif os.path.isfile(BANDIT_CFG) and os.path.isfile(BANDIT_CKPT):
            if mode in ("instrumental", "speech_effects"):
                print("MODE_FALLBACK=bandit_dnr", flush=True)
        else:
            raise RuntimeError(f"No stem model weights found for engine={engine} mode={mode}.")

    print(f"ENGINE={'bandit_roformer_unison' if unison else model_type}", flush=True)
    audio, sr = sf.read(wav_path, dtype="float32", always_2d=True)

    if unison:
        # Pass 1: Bandit v2 (DnR v3, or Bandit+ fallback) strips background songs (music + singing), keeping speech and effects.
        speech_p1, speech_fx_p1, music_p1, out_sr = _run_chunked_model(
            audio, sr, model_type, cfg_path, ckpt_path, device, chunk_sec, overlap_sec, 5.0, 50.0
        )
        effects_p1 = speech_fx_p1 - speech_p1
        del speech_fx_p1

        bs_pair = find_stem_model("bs_roformer", "speech_effects")
        if bs_pair is not None:
            # Pass 2: BS-RoFormer 1297 scrubs any faint leftover beat/instrument bleed from Bandit's speech track
            # without touching room effects and without re-introducing singing (already removed in Pass 1).
            speech_clean, _, residual_beat, p2_sr = _run_chunked_model(
                speech_p1, out_sr, bs_pair[0], bs_pair[1], bs_pair[2], device, chunk_sec, overlap_sec, 50.0, 95.0
            )
            del speech_p1
            if p2_sr != out_sr:
                effects_p1 = _resample_array(effects_p1, out_sr, p2_sr)
                music_p1 = _resample_array(music_p1, out_sr, p2_sr)
                out_sr = p2_sr
            n_min = min(speech_clean.shape[0], effects_p1.shape[0], music_p1.shape[0], residual_beat.shape[0])
            speech_out = speech_clean[:n_min]
            speech_fx_out = speech_clean[:n_min] + effects_p1[:n_min]
            music_out = music_p1[:n_min] + residual_beat[:n_min]
            del effects_p1, music_p1, residual_beat
        else:
            speech_out = speech_p1
            speech_fx_out = speech_p1 + effects_p1
            music_out = music_p1
            del effects_p1
    else:
        speech_out, speech_fx_out, music_out, out_sr = _run_chunked_model(
            audio, sr, model_type, cfg_path, ckpt_path, device, chunk_sec, overlap_sec, 5.0, 95.0
        )

    if out_sr != sr or audio.shape[0] != speech_fx_out.shape[0]:
        resampled_raw = os.path.join(os.path.dirname(wav_path), f"mix_{out_sr}.wav")
        extract_to_wav44k(wav_path, resampled_raw, 0.0, None, sr=out_sr)
        audio, _ = sf.read(resampled_raw, dtype="float32", always_2d=True)
        n_min = min(audio.shape[0], speech_fx_out.shape[0], music_out.shape[0], speech_out.shape[0])
        audio = audio[:n_min]
        speech_out = speech_out[:n_min]
        speech_fx_out = speech_fx_out[:n_min]
        music_out = music_out[:n_min]

    sr = out_sr
    voice_path = os.path.join(outdir, "voice.wav")
    speech_fx_path = os.path.join(outdir, "speech_effects.wav")
    asr_voice_path = os.path.join(outdir, "asr_voice.wav")
    music_path = os.path.join(outdir, "music.wav")

    asr_voice_out, music_active_pct = _build_asr_voice_stem(audio, speech_fx_out, music_out, sr)
    del audio
    print(f"ASR_MUSIC_ACTIVE_PCT={music_active_pct:.1f}", flush=True)

    sf.write(voice_path, np.clip(speech_out, -1.0, 1.0), sr, subtype="PCM_16")
    sf.write(speech_fx_path, np.clip(speech_fx_out, -1.0, 1.0), sr, subtype="PCM_16")
    sf.write(asr_voice_path, asr_voice_out, sr, subtype="PCM_16")
    sf.write(music_path, np.clip(music_out, -1.0, 1.0), sr, subtype="PCM_16")
    del speech_out, speech_fx_out, asr_voice_out, music_out

    if use_deepfilter:
        df_tmp = os.path.join(outdir, "voice_df.wav")
        run_deepfilter_on_wav(voice_path, df_tmp, sr)
        if os.path.exists(df_tmp):
            shutil.move(df_tmp, voice_path)

    if torch.cuda.is_available():
        peak_mb = torch.cuda.max_memory_allocated() / (1024 * 1024)
        print(f"PEAK_VRAM_MB={peak_mb:.0f}", flush=True)
        torch.cuda.empty_cache()

    print("PROGRESS 100", flush=True)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--input", required=True)
    parser.add_argument("--outdir", required=True)
    parser.add_argument("--mode", choices=["speech_effects", "speech_only", "instrumental"], default="speech_effects")
    parser.add_argument("--start", type=float, default=0.0)
    parser.add_argument("--seconds", type=float, default=0.0)
    parser.add_argument("--chunk-sec", type=float, default=60.0)
    parser.add_argument("--overlap-sec", type=float, default=2.0)
    parser.add_argument("--deepfilter", action="store_true")
    parser.add_argument("--engine", choices=["auto", "bandit_v2", "bandit_dnr", "bandit_roformer_unison", "bs_roformer", "sub_roformer", "sc_former", "mel_band_roformer", "bandit"], default="auto")
    args = parser.parse_args()

    with tempfile.TemporaryDirectory(prefix="lowbeam_sep_") as tmp:
        wav44 = os.path.join(tmp, "mix44.wav")
        print("PROGRESS 2", flush=True)
        extract_to_wav44k(args.input, wav44, args.start, args.seconds if args.seconds > 0 else None)
        chunked_separate(wav44, args.outdir, args.mode, args.chunk_sec, args.overlap_sec, args.deepfilter, args.engine)

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
