import argparse
import json
import os
import sys
import numpy as np
import soundfile as sf

# Plain-English AudioSet label mapping for CED (mispeech/ced-base)
LABEL_MAP = {
    "Music": "[Music]",
    "Singing": "[Singing]",
    "Humming": "[Humming]",
    "Whistling": "[Whistling]",
    "Footsteps": "[Footsteps]",
    "Walk, footsteps": "[Footsteps]",
    "Shuffle": "[Footsteps]",
    "Run": "[Running]",
    "Laughter": "[Laughter]",
    "Belly laugh": "[Laughter]",
    "Baby laughter": "[Laughter]",
    "Giggle": "[Giggling]",
    "Snicker": "[Giggling]",
    "Chuckle, chortle": "[Chuckling]",
    "Applause": "[Applause]",
    "Clapping": "[Clapping]",
    "Finger snapping": "[Finger snapping]",
    "Cheering": "[Cheering]",
    "Crying, sobbing": "[Crying]",
    "Baby cry, infant cry": "[Crying]",
    "Screaming": "[Screaming]",
    "Shout": "[Shouting]",
    "Yell": "[Shouting]",
    "Bellow": "[Shouting]",
    "Sigh": "[Sighing]",
    "Wail, moan": "[Moaning]",
    "Groan": "[Groaning]",
    "Grunt": "[Grunting]",
    "Whimper": "[Whimpering]",
    "Pant": "[Panting]",
    "Breathing": "[Heavy breathing]",
    "Gasp": "[Gasping]",
    "Whispering": "[Whispering]",
    "Wheeze": "[Wheezing]",
    "Slap, smack": "[Slapping / smacking]",
    "Whack, thwack": "[Smacking]",
    "Thump, thud": "[Thumping]",
    "Rub": "[Rubbing]",
    "Scratch": "[Scratching]",
    "Squish": "[Squishing]",
    "Slosh": "[Sloshing]",
    "Splash, splatter": "[Splashing]",
    "Rustle": "[Rustling]",
    "Zipper (clothing)": "[Zipper]",
    "Creak": "[Creaking]",
    "Squeak": "[Squeaking]",
    "Cough": "[Coughing]",
    "Throat clearing": "[Clearing throat]",
    "Sneeze": "[Sneezing]",
    "Sniff": "[Sniffing]",
    "Snort": "[Snorting]",
    "Snoring": "[Snoring]",
    "Chewing, mastication": "[Chewing]",
    "Biting": "[Chewing]",
    "Gargling": "[Gargling]",
    "Hiccup": "[Hiccup]",
    "Burping, eructation": "[Burping]",
    "Stomach rumble": "[Stomach rumble]",
    "Fart": "[Fart]",
    "Heart sounds, heartbeat": "[Heartbeat]",
    "Door": "[Door]",
    "Slam": "[Door slams]",
    "Knock": "[Knocking]",
    "Doorbell": "[Doorbell]",
    "Telephone bell ringing": "[Phone ringing]",
    "Rain": "[Rain]",
    "Thunder": "[Thunder]",
    "Thunderstorm": "[Thunder]",
    "Bark": "[Dog barking]",
    "Vehicle horn, car horn, honking": "[Car horn]",
    "Car": "[Car]",
    "Siren": "[Siren]",
    "Gunshot, gunfire": "[Gunshot]",
    "Explosion": "[Explosion]",
}


def compute_fbank(wav_16k: np.ndarray, n_mels: int = 64) -> np.ndarray:
    """Compute 64-bin log-mel spectrogram at 16 kHz (10 ms hop, 25 ms window)."""
    import torchaudio
    import torch

    waveform = torch.from_numpy(wav_16k).float().unsqueeze(0)
    fbank = torchaudio.compliance.kaldi.fbank(
        waveform,
        num_mel_bins=n_mels,
        sample_frequency=16000,
        frame_length=25.0,
        frame_shift=10.0,
        window_type="hanning",
    )
    return fbank.numpy()


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--input", required=True, help="16 kHz mono WAV")
    parser.add_argument("--model", required=True, help="Path to ced-base.onnx")
    parser.add_argument("--labels", required=False, help="Path to audioset class map JSON/CSV")
    parser.add_argument("--threshold", type=float, default=0.30)
    args = parser.parse_args()

    if not os.path.exists(args.model):
        print("[]")
        return 0

    from _ort_cuda import get_ort
    ort = get_ort()

    audio, sr = sf.read(args.input, dtype="float32")
    if audio.ndim > 1:
        audio = np.mean(audio, axis=1)
    if sr != 16000:
        raise ValueError(f"Expected 16000 Hz WAV, got {sr} Hz")

    providers = [p for p in ("CUDAExecutionProvider", "CPUExecutionProvider") if p in ort.get_available_providers()]
    sess = ort.InferenceSession(args.model, providers=providers)
    in_name = sess.get_inputs()[0].name

    labels: list[str] = []
    if args.labels and os.path.exists(args.labels):
        if args.labels.lower().endswith(".json"):
            labels = json.load(open(args.labels, encoding="utf-8"))
        else:
            with open(args.labels, encoding="utf-8") as f:
                for i, line in enumerate(f):
                    if i == 0 and "display_name" in line:
                        continue
                    parts = line.rstrip("\r\n").split(",", 2)
                    if len(parts) == 3:
                        labels.append(parts[2].strip('"'))

    chunk_samples = 16000 * 10
    hop_samples = 16000 * 5
    events = []
    for start in range(0, max(1, len(audio)), hop_samples):
        seg = audio[start : start + chunk_samples]
        if len(seg) < 1600:
            break
        if len(seg) < chunk_samples:
            seg = np.pad(seg, (0, chunk_samples - len(seg)))
        feats = compute_fbank(seg)[None, ...].astype(np.float32)  # (1, T, 64)
        logits = sess.run(None, {in_name: feats})[0][0]
        probs = 1.0 / (1.0 + np.exp(-logits))
        start_ms = int((start / 16000.0) * 1000)
        end_ms = int(((start + len(seg)) / 16000.0) * 1000)
        for idx in np.argsort(probs)[::-1][:5]:
            if probs[idx] < args.threshold:
                break
            raw_name = labels[idx] if idx < len(labels) else f"class_{idx}"
            caption = LABEL_MAP.get(raw_name)
            if caption:
                events.append({"start_ms": start_ms, "end_ms": end_ms, "label": caption, "score": float(probs[idx])})
                break

    print(json.dumps(events))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
