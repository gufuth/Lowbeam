"""SDH sound-event tagger using mispeech/ced-base ONNX + rhythmic impact acoustic detector."""
from __future__ import annotations

import argparse
import json
import os
import sys

import numpy as np
import soundfile as sf

# Plain-English AudioSet label mapping for CED (mispeech/ced-base).
# Excludes sneeze/snort/burp/fart/hiccup/stomach-rumble/gargle to prevent intimate-scene false positives.
LABEL_MAP: dict[str, tuple[str, float]] = {
    "Music": ("[Music]", 0.45),
    "Background music": ("[Music]", 0.45),
    "Theme music": ("[Music]", 0.45),
    "Soundtrack music": ("[Music]", 0.45),
    "Singing": ("[Singing]", 0.45),
    "Humming": ("[Humming]", 0.45),
    "Whistling": ("[Whistling]", 0.45),
    "Footsteps": ("[Footsteps]", 0.35),
    "Walk, footsteps": ("[Footsteps]", 0.35),
    "Shuffle": ("[Footsteps]", 0.38),
    "Run": ("[Running]", 0.40),
    "Laughter": ("[Laughter]", 0.38),
    "Belly laugh": ("[Laughter]", 0.38),
    "Baby laughter": ("[Laughter]", 0.38),
    "Giggle": ("[Giggling]", 0.38),
    "Snicker": ("[Giggling]", 0.38),
    "Chuckle, chortle": ("[Chuckling]", 0.38),
    "Applause": ("[Applause]", 0.45),
    "Clapping": ("[Clapping]", 0.40),
    "Finger snapping": ("[Finger snapping]", 0.45),
    "Cheering": ("[Cheering]", 0.45),
    "Crying, sobbing": ("[Crying]", 0.40),
    "Baby cry, infant cry": ("[Crying]", 0.40),
    "Screaming": ("[Screaming]", 0.45),
    "Shout": ("[Shouting]", 0.45),
    "Yell": ("[Shouting]", 0.45),
    "Bellow": ("[Shouting]", 0.45),
    "Sigh": ("[Sighing]", 0.34),
    "Wail, moan": ("[Moaning]", 0.28),
    "Groan": ("[Groaning]", 0.28),
    "Grunt": ("[Grunting]", 0.32),
    "Whimper": ("[Whimpering]", 0.30),
    "Pant": ("[Panting]", 0.30),
    "Breathing": ("[Heavy breathing]", 0.32),
    "Gasp": ("[Gasping]", 0.32),
    "Whispering": ("[Whispering]", 0.38),
    "Wheeze": ("[Wheezing]", 0.38),
    "Slap, smack": ("[Slapping]", 0.26),
    "Whack, thwack": ("[Slapping]", 0.28),
    "Thump, thud": ("[Thumping]", 0.30),
    "Rub": ("[Rubbing]", 0.38),
    "Scratch": ("[Scratching]", 0.42),
    "Squish": ("[Squishing]", 0.35),
    "Slosh": ("[Sloshing]", 0.42),
    "Splash, splatter": ("[Splashing]", 0.45),
    "Rustle": ("[Rustling]", 0.42),
    "Zipper (clothing)": ("[Zipper]", 0.40),
    "Creak": ("[Creaking]", 0.38),
    "Squeak": ("[Squeaking]", 0.42),
    "Cough": ("[Coughing]", 0.48),
    "Throat clearing": ("[Clearing throat]", 0.45),
    "Sniff": ("[Sniffing]", 0.45),
    "Snoring": ("[Snoring]", 0.45),
    "Chewing, mastication": ("[Chewing]", 0.48),
    "Biting": ("[Chewing]", 0.48),
    "Heartbeat": ("[Heartbeat]", 0.45),
    "Heart sounds, heartbeat": ("[Heartbeat]", 0.45),
    "Door": ("[Door]", 0.48),
    "Slam": ("[Door slams]", 0.55),
    "Knock": ("[Knocking]", 0.50),
    "Doorbell": ("[Doorbell]", 0.45),
    "Telephone bell ringing": ("[Phone ringing]", 0.45),
    "Rain": ("[Rain]", 0.45),
    "Thunder": ("[Thunder]", 0.55),
    "Thunderstorm": ("[Thunder]", 0.55),
    "Bark": ("[Dog barking]", 0.55),
    "Vehicle horn, car horn, honking": ("[Car horn]", 0.55),
    "Siren": ("[Siren]", 0.45),
    "Gunshot, gunfire": ("[Gunshot]", 0.65),
    "Explosion": ("[Explosion]", 0.65),
}


def detect_rhythmic_impacts(
    audio: np.ndarray,
    sr: int = 16000,
    music_probs_by_sec: dict[int, float] | None = None,
    speech_probs_by_sec: dict[int, float] | None = None,
) -> list[dict]:
    """Detect sustained rhythmic skin-on-skin slapping and body/bed thumping bursts locally."""
    if len(audio) < sr * 2:
        return []

    win, hop = 320, 160  # 20ms window, 10ms hop (100 fps)
    n = (len(audio) - win) // hop
    if n < 350:
        return []

    frames = np.lib.stride_tricks.sliding_window_view(audio.astype(np.float32, copy=False), win)[::hop][:n]
    frames = frames * np.hanning(win).astype(np.float32)
    spec = np.abs(np.fft.rfft(frames, axis=1))
    freqs = np.fft.rfftfreq(win, 1.0 / sr)

    low_band = (freqs >= 70) & (freqs <= 420)
    slap_band = (freqs >= 550) & (freqs <= 4000)

    low_e = np.mean(spec[:, low_band], axis=1)
    slap_e = np.mean(spec[:, slap_band], axis=1)

    low_flux = np.maximum(0.0, np.diff(low_e, prepend=low_e[0]))
    slap_flux = np.maximum(0.0, np.diff(slap_e, prepend=slap_e[0]))

    win_frames = 350  # 3.5s
    hop_frames = 175  # 1.75s
    events: list[dict] = []

    def _check_cadence(fx: np.ndarray, min_p95: float) -> tuple[bool, float]:
        med = float(np.median(fx)) + 1e-6
        p95 = float(np.percentile(fx, 95))
        if p95 < min_p95 or (p95 / med) < 3.2:
            return False, p95
        th = max(min_p95 * 0.85, med * 3.2)
        peaks: list[int] = []
        i = 1
        while i < len(fx) - 1:
            if fx[i] > th and fx[i] >= fx[i - 1] and fx[i] >= fx[i + 1]:
                peaks.append(i)
                i += 17  # >= 170ms refractory
            else:
                i += 1
        if len(peaks) < 4:
            return False, p95
        diffs = np.diff(peaks)
        med_d = float(np.median(diffs))
        if not (17 <= med_d <= 90):
            return False, p95
        consistent = int(np.sum(np.abs(diffs - med_d) <= max(6.0, 0.28 * med_d)))
        ok = (consistent >= 3) and ((consistent / len(diffs)) >= 0.55)
        return ok, p95

    for s_f in range(0, n - win_frames + 1, hop_frames):
        sec_mid = int((s_f + win_frames // 2) / 100.0)
        if music_probs_by_sec and music_probs_by_sec.get(sec_mid, 0.0) >= 0.30:
            continue
        if speech_probs_by_sec and speech_probs_by_sec.get(sec_mid, 0.0) >= 0.55:
            continue

        slap_ok, slap_p95 = _check_cadence(slap_flux[s_f : s_f + win_frames], 0.045)
        low_ok, low_p95 = _check_cadence(low_flux[s_f : s_f + win_frames], 0.055)

        start_ms = int(s_f * 10)
        end_ms = int((s_f + win_frames) * 10)
        if slap_ok and (slap_p95 / max(low_p95, 1e-6)) >= 0.42:
            events.append({"start_ms": start_ms, "end_ms": end_ms, "label": "[Slapping]", "score": float(min(0.95, 0.55 + slap_p95))})
        elif low_ok:
            events.append({"start_ms": start_ms, "end_ms": end_ms, "label": "[Thumping]", "score": float(min(0.95, 0.55 + low_p95))})

    return events


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--input", required=True, help="16 kHz mono WAV")
    parser.add_argument("--model", required=True, help="Path to ced-base.onnx")
    parser.add_argument("--labels", required=False, help="Path to audioset class map JSON/CSV")
    args = parser.parse_args()

    if not os.path.exists(args.model):
        print("[]")
        return 0

    sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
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
            with open(args.labels, encoding="utf-8") as f:
                labels = json.load(f)
        else:
            with open(args.labels, encoding="utf-8") as f:
                for i, line in enumerate(f):
                    if i == 0 and "display_name" in line:
                        continue
                    parts = line.rstrip("\r\n").split(",", 2)
                    if len(parts) == 3:
                        labels.append(parts[2].strip('"'))

    music_idx = labels.index("Music") if "Music" in labels else -1
    speech_idx = labels.index("Speech") if "Speech" in labels else -1
    music_by_sec: dict[int, float] = {}
    speech_by_sec: dict[int, float] = {}

    chunk_samples = 16000 * 2  # 2.0s windows
    hop_samples = 16000 * 1    # 1.0s hop
    events: list[dict] = []

    for start in range(0, max(1, len(audio)), hop_samples):
        seg = audio[start : start + chunk_samples]
        if len(seg) < 4000:
            break
        if len(seg) < chunk_samples:
            seg = np.pad(seg, (0, chunk_samples - len(seg)))
        raw_out = sess.run(None, {in_name: seg[None, :].astype(np.float32)})[0][0]
        if np.all((raw_out >= 0.0) & (raw_out <= 1.0)):
            probs = raw_out
        else:
            probs = 1.0 / (1.0 + np.exp(-raw_out))

        sec_mid = int((start + len(seg) // 2) / 16000.0)
        if music_idx >= 0:
            music_by_sec[sec_mid] = max(music_by_sec.get(sec_mid, 0.0), float(probs[music_idx]))
        if speech_idx >= 0:
            speech_by_sec[sec_mid] = max(speech_by_sec.get(sec_mid, 0.0), float(probs[speech_idx]))

        start_ms = int((start / 16000.0) * 1000)
        end_ms = int(((start + len(seg)) / 16000.0) * 1000)
        emitted: set[str] = set()
        for idx in np.argsort(probs)[::-1][:10]:
            raw_name = labels[idx] if idx < len(labels) else f"class_{idx}"
            mapped = LABEL_MAP.get(raw_name)
            if not mapped:
                continue
            caption, min_th = mapped
            if float(probs[idx]) < min_th or caption in emitted:
                continue
            emitted.add(caption)
            events.append({"start_ms": start_ms, "end_ms": end_ms, "label": caption, "score": float(probs[idx])})

    events.extend(detect_rhythmic_impacts(audio, sr=16000, music_probs_by_sec=music_by_sec, speech_probs_by_sec=speech_by_sec))
    events.sort(key=lambda e: e["start_ms"])
    print(json.dumps(events))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
