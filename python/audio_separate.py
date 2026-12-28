import argparse
import contextlib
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


def _build_asr_voice_stem_streaming(
    raw_wav: str,
    speech_fx_wav: str,
    music_wav: str,
    asr_out_wav: str,
    block_sec: float = 60.0,
) -> float:
    """Stream-blend separated speech+FX only where actual music is loud; keeps RAM under ~30 MB even on 3h films."""
    total_active = 0.0
    total_frames_counted = 0
    with sf.SoundFile(raw_wav, "r") as f_raw, sf.SoundFile(speech_fx_wav, "r") as f_fx, sf.SoundFile(music_wav, "r") as f_mus:
        sr = f_raw.samplerate
        ch = f_raw.channels
        n_total = min(len(f_raw), len(f_fx), len(f_mus))
        block = max(sr * 10, int(block_sec * sr))
        with sf.SoundFile(asr_out_wav, "w", samplerate=sr, channels=ch, subtype="PCM_16") as f_out:
            pos = 0
            while pos < n_total:
                n = min(block, n_total - pos)
                raw_b = f_raw.read(n, dtype="float32", always_2d=True)
                fx_b = f_fx.read(n, dtype="float32", always_2d=True)
                mus_b = f_mus.read(n, dtype="float32", always_2d=True)
                m = min(raw_b.shape[0], fx_b.shape[0], mus_b.shape[0])
                if m == 0:
                    break
                blended, active_pct = _build_asr_voice_stem(raw_b[:m], fx_b[:m], mus_b[:m], sr)
                f_out.write(blended)
                total_active += active_pct * m
                total_frames_counted += m
                pos += m
    return (total_active / max(1, total_frames_counted)) if total_frames_counted > 0 else 0.0


def _stream_resample_wav(src_wav: str, dst_wav: str, dst_sr: int) -> str:
    with sf.SoundFile(src_wav, "r") as f:
        if f.samplerate == dst_sr:
            return src_wav
    extract_to_wav44k(src_wav, dst_wav, 0.0, None, sr=dst_sr)
    return dst_wav


def _stream_add_wavs(wav_a: str, wav_b: str, out_wav: str, block_sec: float = 60.0) -> None:
    with sf.SoundFile(wav_a, "r") as fa, sf.SoundFile(wav_b, "r") as fb:
        sr = fa.samplerate
        ch = fa.channels
        n_total = min(len(fa), len(fb))
        block = max(sr * 10, int(block_sec * sr))
        with sf.SoundFile(out_wav, "w", samplerate=sr, channels=ch, subtype="PCM_16") as fout:
            pos = 0
            while pos < n_total:
                n = min(block, n_total - pos)
                a = fa.read(n, dtype="float32", always_2d=True)
                b = fb.read(n, dtype="float32", always_2d=True)
                m = min(a.shape[0], b.shape[0])
                if m == 0:
                    break
                fout.write(np.clip(a[:m] + b[:m], -1.0, 1.0))
                pos += m


def _run_chunked_model_to_disk(
    in_wav: str,
    speech_wav: str,
    effects_wav: str | None,
    music_wav: str,
    model_type: str,
    cfg_path: str,
    ckpt_path: str,
    device: torch.device,
    chunk_sec: float,
    overlap_sec: float,
    progress_start: float = 5.0,
    progress_end: float = 95.0,
    tmp_dir: str | None = None,
) -> int:
    """Stream-separate WAV chunk-by-chunk directly to disk (<150 MB RAM even on 3-hour movies)."""
    model, config, demix = load_msst_model(model_type, cfg_path, ckpt_path, device)
    try:
        model_sr = int(getattr(config.audio, "sample_rate", 44100))
        work_wav = in_wav
        rs_tmp_dir = None
        with sf.SoundFile(in_wav, "r") as f_chk:
            if f_chk.samplerate != model_sr:
                rs_tmp_dir = tempfile.mkdtemp(prefix="lowbeam_sr_", dir=tmp_dir)
                work_wav = os.path.join(rs_tmp_dir, f"in_{model_sr}.wav")
                extract_to_wav44k(in_wav, work_wav, 0.0, None, sr=model_sr)

        try:
            with sf.SoundFile(work_wav, "r") as fin:
                total_samples = len(fin)
                channels = fin.channels
                chunk_samples = max(int(chunk_sec * model_sr), model_sr * 10)
                overlap_samples = min(int(overlap_sec * model_sr), chunk_samples // 4)
                step_samples = chunk_samples - overlap_samples

                starts = list(range(0, max(1, total_samples), step_samples))
                if len(starts) > 1 and starts[-1] >= total_samples - overlap_samples:
                    starts.pop()

                has_effects = model_type in ("bandit", "bandit_v2") and effects_wav is not None
                ramp = np.linspace(0.0, 1.0, overlap_samples, dtype=np.float32).reshape(-1, 1) if overlap_samples > 0 else None

                prev_s_tail: np.ndarray | None = None
                prev_fx_tail: np.ndarray | None = None
                prev_m_tail: np.ndarray | None = None

                with contextlib.ExitStack() as stack:
                    f_speech = stack.enter_context(sf.SoundFile(speech_wav, "w", samplerate=model_sr, channels=channels, subtype="FLOAT"))
                    f_effects = stack.enter_context(sf.SoundFile(effects_wav, "w", samplerate=model_sr, channels=channels, subtype="FLOAT")) if has_effects else None
                    f_music = stack.enter_context(sf.SoundFile(music_wav, "w", samplerate=model_sr, channels=channels, subtype="FLOAT"))
                    with torch.inference_mode():
                        for idx, start in enumerate(starts):
                            end = min(total_samples, start + chunk_samples)
                            seg_len = end - start
                            fin.seek(start)
                            seg_2d = fin.read(seg_len, dtype="float32", always_2d=True)
                            if seg_2d.shape[0] == 0:
                                continue
                            res = demix(config, model, seg_2d.T, device, model_type=model_type, pbar=False)

                            fx = None
                            if isinstance(res, dict):
                                if "speech" in res:
                                    s = res["speech"].T
                                    m = res.get("music", np.zeros_like(res["speech"])).T
                                    fx = res.get("effects", res.get("sfx", np.zeros_like(res["speech"]))).T
                                elif "vocals" in res:
                                    s = res["vocals"].T
                                    non_vocal = [v.T for k, v in res.items() if k != "vocals"]
                                    m = sum(non_vocal) if non_vocal else (seg_2d - s)
                                else:
                                    first = next(iter(res.values())).T
                                    s = first
                                    m = seg_2d - first
                            else:
                                s = res.T
                                m = seg_2d - s

                            s = s[:seg_len].astype(np.float32, copy=False)
                            m = m[:seg_len].astype(np.float32, copy=False)
                            if has_effects:
                                fx = (fx[:seg_len] if fx is not None else np.zeros_like(s)).astype(np.float32, copy=False)

                            if idx > 0 and prev_s_tail is not None and ramp is not None:
                                ov = min(prev_s_tail.shape[0], s.shape[0], overlap_samples)
                                r = ramp[:ov]
                                f_speech.write(prev_s_tail[:ov] * (1.0 - r) + s[:ov] * r)
                                f_music.write(prev_m_tail[:ov] * (1.0 - r) + m[:ov] * r)
                                if f_effects is not None and prev_fx_tail is not None and fx is not None:
                                    f_effects.write(prev_fx_tail[:ov] * (1.0 - r) + fx[:ov] * r)
                                body_start = ov
                            else:
                                body_start = 0

                            is_last = idx == len(starts) - 1
                            if is_last or overlap_samples <= 0 or (s.shape[0] - body_start) <= overlap_samples:
                                f_speech.write(s[body_start:])
                                f_music.write(m[body_start:])
                                if f_effects is not None and fx is not None:
                                    f_effects.write(fx[body_start:])
                                prev_s_tail = prev_fx_tail = prev_m_tail = None
                            else:
                                body_end = s.shape[0] - overlap_samples
                                f_speech.write(s[body_start:body_end])
                                f_music.write(m[body_start:body_end])
                                if f_effects is not None and fx is not None:
                                    f_effects.write(fx[body_start:body_end])
                                prev_s_tail = s[body_end:].copy()
                                prev_m_tail = m[body_end:].copy()
                                prev_fx_tail = fx[body_end:].copy() if (f_effects is not None and fx is not None) else None

                            frac = (idx + 1) / max(1, len(starts))
                            pct = min(95, int(progress_start + frac * (progress_end - progress_start)))
                            print(f"PROGRESS {pct}", flush=True)
        finally:
            if rs_tmp_dir and os.path.isdir(rs_tmp_dir):
                shutil.rmtree(rs_tmp_dir, ignore_errors=True)
        return model_sr
    finally:
        del model
        if torch.cuda.is_available():
            torch.cuda.empty_cache()


def _stream_convert_pcm16(src_wav: str, dst_wav: str, block_sec: float = 60.0) -> None:
    with sf.SoundFile(src_wav, "r") as fin:
        sr = fin.samplerate
        ch = fin.channels
        block = max(sr * 10, int(block_sec * sr))
        with sf.SoundFile(dst_wav, "w", samplerate=sr, channels=ch, subtype="PCM_16") as fout:
            while True:
                buf = fin.read(block, dtype="float32", always_2d=True)
                if buf.shape[0] == 0:
                    break
                fout.write(np.clip(buf, -1.0, 1.0))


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

    voice_path = os.path.join(outdir, "voice.wav")
    speech_fx_path = os.path.join(outdir, "speech_effects.wav")
    asr_voice_path = os.path.join(outdir, "asr_voice.wav")
    music_path = os.path.join(outdir, "music.wav")

    with tempfile.TemporaryDirectory(prefix="lowbeam_stream_") as work_tmp:
        p1_speech = os.path.join(work_tmp, "p1_speech.wav")
        p1_fx = os.path.join(work_tmp, "p1_fx.wav")
        p1_music = os.path.join(work_tmp, "p1_music.wav")

        if unison:
            out_sr = _run_chunked_model_to_disk(
                wav_path, p1_speech, p1_fx, p1_music,
                model_type, cfg_path, ckpt_path, device, chunk_sec, overlap_sec, 5.0, 50.0, tmp_dir=work_tmp
            )
            bs_pair = find_stem_model("bs_roformer", "speech_effects")
            if bs_pair is not None:
                p2_speech = os.path.join(work_tmp, "p2_speech.wav")
                p2_beat = os.path.join(work_tmp, "p2_beat.wav")
                p2_sr = _run_chunked_model_to_disk(
                    p1_speech, p2_speech, None, p2_beat,
                    bs_pair[0], bs_pair[1], bs_pair[2], device, chunk_sec, overlap_sec, 50.0, 95.0, tmp_dir=work_tmp
                )
                fx_matched = _stream_resample_wav(p1_fx, os.path.join(work_tmp, f"fx_{p2_sr}.wav"), p2_sr)
                mus_matched = _stream_resample_wav(p1_music, os.path.join(work_tmp, f"mus_{p2_sr}.wav"), p2_sr)
                _stream_convert_pcm16(p2_speech, voice_path)
                _stream_add_wavs(p2_speech, fx_matched, speech_fx_path)
                _stream_add_wavs(mus_matched, p2_beat, music_path)
                out_sr = p2_sr
            else:
                _stream_convert_pcm16(p1_speech, voice_path)
                _stream_add_wavs(p1_speech, p1_fx, speech_fx_path)
                _stream_convert_pcm16(p1_music, music_path)
        else:
            has_fx = model_type in ("bandit", "bandit_v2")
            out_sr = _run_chunked_model_to_disk(
                wav_path, p1_speech, p1_fx if has_fx else None, p1_music,
                model_type, cfg_path, ckpt_path, device, chunk_sec, overlap_sec, 5.0, 95.0, tmp_dir=work_tmp
            )
            _stream_convert_pcm16(p1_speech, voice_path)
            if has_fx:
                _stream_add_wavs(p1_speech, p1_fx, speech_fx_path)
            else:
                shutil.copyfile(voice_path, speech_fx_path)
            _stream_convert_pcm16(p1_music, music_path)

        raw_matched = _stream_resample_wav(wav_path, os.path.join(work_tmp, f"raw_{out_sr}.wav"), out_sr)
        music_active_pct = _build_asr_voice_stem_streaming(raw_matched, speech_fx_path, music_path, asr_voice_path)
        print(f"ASR_MUSIC_ACTIVE_PCT={music_active_pct:.1f}", flush=True)

    sr = out_sr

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
        # Extract directly at 48 kHz for native 48 kHz models (Bandit v2 / SubRoformer) so high frequencies aren't lost to 44.1 kHz downsampling!
        native_sr = 48000 if args.engine in ("bandit_v2", "bandit_roformer_unison", "sub_roformer") else 44100
        wav_in = os.path.join(tmp, f"mix_{native_sr}.wav")
        print("PROGRESS 2", flush=True)
        extract_to_wav44k(args.input, wav_in, args.start, args.seconds if args.seconds > 0 else None, sr=native_sr)
        chunked_separate(wav_in, args.outdir, args.mode, args.chunk_sec, args.overlap_sec, args.deepfilter, args.engine)

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
