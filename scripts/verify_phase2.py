import json
import os
import socket
import subprocess
import sys
import tempfile
import time
import urllib.request
import numpy as np
import soundfile as sf

TOOLS_ROOT = os.path.join(os.path.expanduser("~"), "Desktop", "PROJECT ZERO", "tools")
FFMPEG = r"C:\ffmpeg\bin\ffmpeg.exe"
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
AUDIO_PY = os.path.join(ROOT, ".venv-audio", "Scripts", "python.exe")
AUDIO_SEP = os.path.join(ROOT, "python", "audio_separate.py")
DEEPFILTER = os.path.join(TOOLS_ROOT, "deepfilter", "deep-filter.exe")
WHISPER_DIR = os.path.join(TOOLS_ROOT, "whispercpp")
FW_PY = os.path.join(TOOLS_ROOT, "fasterwhisper_venv", "Scripts", "python.exe")
FW_MODELS = os.path.join(TOOLS_ROOT, "fasterwhisper_models")
LLAMA_SERVER = os.path.join(os.path.expanduser("~"), ".lmstudio", "extensions", "backends", "llama.cpp-win-x86_64-nvidia-cuda12-avx2-2.83.0", "llama-server.exe")
GEMMA_GGUF = os.path.join(os.path.expanduser("~"), ".lmstudio", "models", "lmstudio-community", "gemma-4-12B-it-QAT-GGUF", "gemma-4-12B-it-QAT-Q4_0.gguf")


def synth_tts(text: str, out_wav: str, lang_hint: str = "") -> bool:
    ps = (
        "Add-Type -AssemblyName System.Speech; "
        "$s = New-Object System.Speech.Synthesis.SpeechSynthesizer; "
        "$s.SetOutputToWaveFile('" + out_wav.replace("'", "''") + "'); "
        "$s.Speak('" + text.replace("'", "''") + "'); "
        "$s.Dispose()"
    )
    r = subprocess.run(["powershell", "-NoProfile", "-Command", ps], capture_output=True, text=True)
    return r.returncode == 0 and os.path.exists(out_wav) and os.path.getsize(out_wav) > 1000


def make_music_bed(out_wav: str, seconds: float = 10.0, sr: int = 44100, amp: float = 0.25) -> None:
    t = np.linspace(0, seconds, int(sr * seconds), endpoint=False, dtype=np.float32)
    bed = (
        0.5 * np.sin(2 * np.pi * 110.0 * t)
        + 0.3 * np.sin(2 * np.pi * 164.81 * t)
        + 0.2 * np.sin(2 * np.pi * 220.0 * t)
    ) * amp
    stereo = np.stack([bed, bed], axis=1).astype(np.float32)
    sf.write(out_wav, stereo, sr, subtype="PCM_16")


def test_bandit_separation(work: str) -> None:
    print("=== TEST 1: Chunked Bandit+ DNR (speech_effects) ===")
    speech_wav = os.path.join(work, "speech.wav")
    assert synth_tts("The train leaves at seven thirty from platform four. Please keep your ticket ready.", speech_wav)
    subprocess.run([FFMPEG, "-hide_banner", "-loglevel", "error", "-y", "-i", speech_wav, "-ac", "2", "-ar", "44100", os.path.join(work, "speech44.wav")], check=True)
    sp, sr = sf.read(os.path.join(work, "speech44.wav"), dtype="float32")
    music_wav = os.path.join(work, "music_bed.wav")
    make_music_bed(music_wav, len(sp) / sr, sr=sr, amp=0.30)
    mu, _ = sf.read(music_wav, dtype="float32")
    n = min(len(sp), len(mu))
    mix = np.clip(sp[:n] + mu[:n], -1.0, 1.0)
    mix_wav = os.path.join(work, "mix.wav")
    sf.write(mix_wav, mix, sr, subtype="PCM_16")

    outdir = os.path.join(work, "sep_out")
    res = subprocess.run([AUDIO_PY, AUDIO_SEP, "--input", mix_wav, "--outdir", outdir, "--mode", "speech_effects"], capture_output=True, text=True)
    print(res.stdout.strip())
    if res.returncode != 0:
        print(res.stderr)
        raise RuntimeError("audio_separate.py failed")
    for fn in ("voice.wav", "speech_effects.wav", "music.wav"):
        p = os.path.join(outdir, fn)
        assert os.path.exists(p) and os.path.getsize(p) > 4096, f"Missing {fn}"
    print("Bandit+ DNR separation: PASS")


def test_deepfilter(work: str) -> None:
    print("\n=== TEST 2: DeepFilterNet3 ===")
    noisy = os.path.join(work, "noisy48.wav")
    sp = os.path.join(work, "speech.wav")
    subprocess.run([FFMPEG, "-hide_banner", "-loglevel", "error", "-y", "-i", sp, "-ac", "1", "-ar", "48000", noisy], check=True)
    df_out = os.path.join(work, "df_out")
    os.makedirs(df_out, exist_ok=True)
    res = subprocess.run([DEEPFILTER, "-D", "-o", df_out, noisy], cwd=os.path.dirname(DEEPFILTER), capture_output=True, text=True)
    assert res.returncode == 0 and os.path.exists(os.path.join(df_out, "noisy48.wav")), f"DeepFilter failed: {res.stderr}"
    print("DeepFilterNet3: PASS")


def test_whisper_cuda(work: str) -> None:
    print("\n=== TEST 3: Whisper (faster-whisper large-v3-turbo CUDA + Silero VAD & whispercpp) ===")
    assert os.path.exists(FW_PY) and os.path.exists(FW_MODELS), "fasterwhisper_venv/models missing"

    # 3a. 60s music-only hallucination check + English speech check with faster-whisper large-v3-turbo + Silero VAD
    music60 = os.path.join(work, "music60.wav")
    make_music_bed(music60, 60.0, sr=16000, amp=0.25)
    sp16 = os.path.join(work, "speech16.wav")
    subprocess.run([FFMPEG, "-hide_banner", "-loglevel", "error", "-y", "-i", os.path.join(work, "speech.wav"), "-ac", "1", "-ar", "16000", sp16], check=True)

    fw_script = (
        "from faster_whisper import WhisperModel; "
        f"m = WhisperModel('large-v3-turbo', device='cuda', compute_type='float16', download_root=r'{FW_MODELS}', local_files_only=True); "
        f"segs_m, _ = m.transcribe(r'{music60}', language='en', vad_filter=True, vad_parameters={{'threshold': 0.55}}, condition_on_previous_text=False, no_speech_threshold=0.6, compression_ratio_threshold=1.8, log_prob_threshold=-0.8, hallucination_silence_threshold=1.0); "
        "m_list = [s.text.strip() for s in segs_m]; "
        "print('MUSIC60_SEGS:', len(m_list), m_list); "
        "assert len(m_list) == 0, f'Hallucinated on 60s music-only: {m_list}'; "
        f"segs_s, _ = m.transcribe(r'{sp16}', language='en', vad_filter=True, condition_on_previous_text=False); "
        "s_list = [(round(s.start,2), round(s.end,2), s.text.strip()) for s in segs_s]; "
        "print('SPEECH_SEGS:', s_list); "
        "joined = ' '.join(t for _,_,t in s_list).lower(); "
        "assert 'train' in joined and 'platform' in joined"
    )
    r = subprocess.run([FW_PY, "-c", fw_script], capture_output=True, text=True)
    print(r.stdout.strip())
    if r.returncode != 0:
        print(r.stderr)
        raise RuntimeError("faster-whisper large-v3-turbo check failed")

    # 3b. Also verify whisper-cli.exe (ggml-base.en.bin) runs cleanly without --max-len 1
    wcli = os.path.join(WHISPER_DIR, "whisper-cli.exe")
    wmodel = os.path.join(WHISPER_DIR, "models", "ggml-base.en.bin")
    s_prefix = os.path.join(work, "wcli_out")
    r2 = subprocess.run([wcli, "--model", wmodel, "--file", sp16, "--language", "en", "--output-srt", "--output-file", s_prefix, "--no-prints", "--suppress-nst"], cwd=WHISPER_DIR, capture_output=True, text=True)
    assert r2.returncode == 0 and os.path.exists(s_prefix + ".srt"), f"whisper-cli failed: {r2.stderr}"
    print("whisper-cli.exe SRT:\n" + open(s_prefix + ".srt", encoding="utf-8", errors="replace").read().strip())
    print("Whisper fixed-VAD & hallucination check: PASS")


def test_ephemeral_llama(work: str) -> None:
    print("\n=== TEST 4: Ephemeral CUDA llama-server.exe (Gemma 4 12B QAT) ===")
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        port = s.getsockname()[1]

    cmd = [
        LLAMA_SERVER, "-m", GEMMA_GGUF,
        "--host", "127.0.0.1", "--port", str(port),
        "-ngl", "99", "-c", "8192", "-ctk", "q8_0", "-ctv", "q8_0", "-fa", "on", "--reasoning-budget", "0", "--no-webui"
    ]
    proc = subprocess.Popen(cmd, cwd=os.path.dirname(LLAMA_SERVER), stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    try:
        deadline = time.time() + 60
        while time.time() < deadline:
            if proc.poll() is not None:
                raise RuntimeError(f"llama-server exited early: {proc.returncode}")
            try:
                with urllib.request.urlopen(f"http://127.0.0.1:{port}/health", timeout=2) as resp:
                    if resp.status == 200:
                        break
            except Exception:
                time.sleep(0.3)
        else:
            raise TimeoutError("llama-server /health timeout")

        prompt = (
            "Translate each numbered subtitle line below into natural, accurate English.\n"
            "Output ONLY [1]..[3], one per line:\n"
            "[1] No pensé que realmente volverías esta noche.\n"
            "[2] Il pleut encore sur les pavés de Paris.\n"
            "[3] A gente sempre toma um café forte antes de abrir a loja."
        )
        body = json.dumps({
            "model": "local",
            "temperature": 0.1,
            "max_tokens": 256,
            "messages": [
                {"role": "system", "content": "You are a precise subtitle translator. Output only numbered English subtitle lines matching [1]..[N] exactly."},
                {"role": "user", "content": prompt},
            ],
        }).encode("utf-8")
        req = urllib.request.Request(f"http://127.0.0.1:{port}/v1/chat/completions", data=body, headers={"Content-Type": "application/json"})
        with urllib.request.urlopen(req, timeout=60) as resp:
            data = json.loads(resp.read().decode("utf-8"))
        reply = data["choices"][0]["message"]["content"].strip()
        print("Translated ES/FR/PT-BR -> EN:\n" + reply)
        assert "[1]" in reply and "[2]" in reply and "[3]" in reply
    finally:
        proc.kill()
        proc.wait(timeout=10)
    print("Ephemeral llama-server killed cleanly: PASS")


def main() -> int:
    with tempfile.TemporaryDirectory(prefix="lowbeam_p2_") as work:
        test_bandit_separation(work)
        test_deepfilter(work)
        test_whisper_cuda(work)
        test_ephemeral_llama(work)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
