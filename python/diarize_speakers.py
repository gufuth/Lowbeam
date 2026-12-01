"""Local Speaker Diarization via Silero VAD + SpeechBrain ECAPA-VOXCELEB (CUDA) + Cosine Agglomerative Clustering.
Outputs JSON {"engine":"ecapa_cuda","speakers":N,"segments":[{"start_ms":...,"end_ms":...,"speaker":"Speaker 1"},...]}.
Exits cleanly to 0 MB idle VRAM.
"""
import argparse
import json
import os
import subprocess
import tempfile
import numpy as np
import soundfile as sf
import torch
from scipy.cluster.hierarchy import fcluster, linkage
from scipy.spatial.distance import pdist
from silero_vad import get_speech_timestamps, load_silero_vad

FFMPEG = r"C:\ffmpeg\bin\ffmpeg.exe"


def _extract_16k_mono(input_path: str, wav_path: str) -> None:
    ffmpeg = FFMPEG if os.path.exists(FFMPEG) else "ffmpeg"
    subprocess.run(
        [ffmpeg, "-hide_banner", "-loglevel", "error", "-y", "-i", input_path, "-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_f32le", wav_path],
        check=True,
    )


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    ap.add_argument("--threshold", type=float, default=0.58)
    args = ap.parse_args()

    inp = os.path.abspath(args.input)
    if not os.path.isfile(inp):
        raise FileNotFoundError(f"Audio missing: {inp}")

    device = "cuda" if torch.cuda.is_available() else "cpu"
    with tempfile.TemporaryDirectory(prefix="lowbeam_diar_") as tmp:
        wav16 = os.path.join(tmp, "audio16.wav")
        _extract_16k_mono(inp, wav16)
        audio, sr = sf.read(wav16, dtype="float32")
        if audio.ndim > 1:
            audio = audio.mean(axis=1)

        if len(audio) < int(0.4 * sr):
            print(json.dumps({"engine": f"ecapa_{device}", "speakers": 0, "segments": []}), flush=True)
            return 0

        vad_model = load_silero_vad()
        vad_segs = get_speech_timestamps(
            audio, vad_model, sampling_rate=sr,
            min_speech_duration_ms=400, min_silence_duration_ms=250, max_speech_duration_s=6.0,
        )
        if not vad_segs:
            print(json.dumps({"engine": f"ecapa_{device}", "speakers": 0, "segments": []}), flush=True)
            return 0

        from speechbrain.inference.speaker import EncoderClassifier
        from speechbrain.utils.fetching import LocalStrategy
        ecapa_dir = os.path.join(os.environ.get("LOCALAPPDATA", ""), "Lowbeam", "Components", "AudioModels", "SpeechBrain_ECAPA")
        os.makedirs(ecapa_dir, exist_ok=True)
        classifier = EncoderClassifier.from_hparams(
            source="speechbrain/spkrec-ecapa-voxceleb",
            savedir=ecapa_dir,
            local_strategy=LocalStrategy.COPY,
            run_opts={"device": device},
        )

        embeddings = []
        valid_segs = []
        with torch.inference_mode():
            for seg in vad_segs:
                s = int(seg["start"])
                e = int(seg["end"])
                chunk = audio[s:e]
                if len(chunk) < int(0.35 * sr):
                    continue
                wav_t = torch.from_numpy(chunk).unsqueeze(0).to(device)
                emb = classifier.encode_batch(wav_t).squeeze().float().cpu().numpy()
                norm = np.linalg.norm(emb)
                if norm > 1e-8:
                    emb = emb / norm
                embeddings.append(emb)
                valid_segs.append((int(round(s * 1000.0 / sr)), int(round(e * 1000.0 / sr))))

        if torch.cuda.is_available():
            torch.cuda.empty_cache()

        if not valid_segs:
            print(json.dumps({"engine": f"ecapa_{device}", "speakers": 0, "segments": []}), flush=True)
            return 0

        if len(valid_segs) == 1:
            labels = [1]
        else:
            X = np.vstack(embeddings)
            dist = pdist(X, metric="cosine")
            Z = linkage(dist, method="average")
            raw_labels = fcluster(Z, t=args.threshold, criterion="distance")
            # Re-number speakers in order of first appearance (Speaker 1, Speaker 2, ...)
            remap: dict[int, int] = {}
            labels = []
            for lbl in raw_labels:
                if int(lbl) not in remap:
                    remap[int(lbl)] = len(remap) + 1
                labels.append(remap[int(lbl)])

        merged: list[dict] = []
        for (st_ms, en_ms), spk in zip(valid_segs, labels):
            spk_name = f"Speaker {spk}"
            if merged and merged[-1]["speaker"] == spk_name and st_ms - merged[-1]["end_ms"] <= 650:
                merged[-1]["end_ms"] = en_ms
            else:
                merged.append({"start_ms": st_ms, "end_ms": en_ms, "speaker": spk_name})

        num_speakers = len({m["speaker"] for m in merged})
        print(json.dumps({"engine": f"ecapa_{device}", "speakers": num_speakers, "segments": merged}), flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
