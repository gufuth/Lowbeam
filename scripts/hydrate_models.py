"""Hydrates the 5 missing SOTA weights into %LOCALAPPDATA%/Lowbeam/Components cleanly.
Run once during setup/cutover; zero idle processes or background daemons.
"""
import os
import shutil
import sys
import urllib.request
from huggingface_hub import hf_hub_download, list_repo_files

LOCAL_APP = os.environ.get("LOCALAPPDATA", "")
MODELS_DIR = os.path.join(LOCAL_APP, "Lowbeam", "Components", "Models")
AUDIO_MODELS_DIR = os.path.join(LOCAL_APP, "Lowbeam", "Components", "AudioModels")


def ensure_dir(p: str) -> str:
    os.makedirs(p, exist_ok=True)
    return p


def download_hf_file(repo_id: str, filename: str, dest_path: str) -> bool:
    if os.path.isfile(dest_path) and os.path.getsize(dest_path) > 1024 * 100:
        print(f"SKIP existing: {dest_path}")
        return True
    ensure_dir(os.path.dirname(dest_path))
    try:
        cached = hf_hub_download(repo_id=repo_id, filename=filename)
        shutil.copy2(cached, dest_path)
        print(f"OK {repo_id}/{filename} -> {dest_path} ({os.path.getsize(dest_path) / 1048576:.1f} MB)")
        return True
    except Exception as ex:
        print(f"WARN {repo_id}/{filename}: {ex}")
        return False


def download_url(url: str, dest_path: str) -> bool:
    if os.path.isfile(dest_path) and os.path.getsize(dest_path) > 1024 * 50:
        print(f"SKIP existing: {dest_path}")
        return True
    ensure_dir(os.path.dirname(dest_path))
    try:
        req = urllib.request.Request(url, headers={"User-Agent": "Lowbeam/2.0"})
        with urllib.request.urlopen(req, timeout=120) as resp, open(dest_path, "wb") as f:
            shutil.copyfileobj(resp, f)
        print(f"OK {url} -> {dest_path} ({os.path.getsize(dest_path) / 1048576:.1f} MB)")
        return True
    except Exception as ex:
        print(f"WARN {url}: {ex}")
        return False


def hydrate_birefnet() -> bool:
    dest = os.path.join(MODELS_DIR, "BiRefNet", "birefnet.onnx")
    for repo, fname in [
        ("onnx-community/BiRefNet-ONNX", "onnx/model_fp16.onnx"),
        ("onnx-community/BiRefNet-ONNX", "onnx/model.onnx"),
        ("briaai/RMBG-2.0", "onnx/model_fp16.onnx"),
    ]:
        if download_hf_file(repo, fname, dest):
            return True
    return False


def hydrate_lama() -> bool:
    dest = os.path.join(MODELS_DIR, "LaMa", "lama.onnx")
    for repo, fname in [
        ("Carve/LaMa-ONNX", "lama_fp32.onnx"),
        ("Carve/LaMa-ONNX", "lama.onnx"),
    ]:
        if download_hf_file(repo, fname, dest):
            return True
    return False


def hydrate_upscale() -> bool:
    upscale_dir = ensure_dir(os.path.join(MODELS_DIR, "Upscale"))
    existing = [f for f in os.listdir(upscale_dir) if f.endswith((".pth", ".safetensors"))]
    if existing:
        print(f"SKIP existing upscale: {existing[0]}")
        return True
    candidates = [
        ("Phips/2xNomosUni_span_multijpg", "2xNomosUni_span_multijpg.safetensors"),
        ("Phips/2xNomosUni_span_multijpg", "2xNomosUni_span_multijpg.pth"),
        ("Kim2091/2x-RealPLKSR", "2x-RealPLKSR.pth"),
        ("Kim2091/2x-RealPLKSR", "2xRealPLKSR.pth"),
        ("uwg/upscaler", "ESRGAN/2xNomosUni_span_multijpg.pth"),
        ("lokCX/4x-Ultrasharp", "4x-UltraSharp.pth"),
    ]
    for repo, fname in candidates:
        dest = os.path.join(upscale_dir, os.path.basename(fname))
        if download_hf_file(repo, fname, dest):
            return True
    return False


def hydrate_rife() -> bool:
    import zipfile
    rife_dir = ensure_dir(os.path.join(MODELS_DIR, "RIFE", "rife-v4.26"))
    pkl = os.path.join(rife_dir, "train_log", "flownet.pkl")
    if os.path.isfile(pkl):
        print("SKIP existing RIFE v4.26")
        return True
    try:
        cached = hf_hub_download(repo_id="anon0077/RIFE-Models", filename="RIFE_v4.26.zip")
        with zipfile.ZipFile(cached) as z:
            z.extractall(rife_dir)
        print(f"OK RIFE v4.26 -> {rife_dir}")
        return os.path.isfile(pkl)
    except Exception as ex:
        print(f"WARN RIFE v4.26: {ex}")
        return False


def hydrate_roformer() -> bool:
    ensure_dir(AUDIO_MODELS_DIR)
    ckpt_dest = os.path.join(AUDIO_MODELS_DIR, "model_mel_band_roformer_ep_3005_sdr_11.4360.ckpt")
    cfg_dest = os.path.join(AUDIO_MODELS_DIR, "config_vocals_mel_band_roformer.yaml")
    ok_ckpt = download_url(
        "https://github.com/TRvlvr/model_repo/releases/download/all_public_uvr_models/model_mel_band_roformer_ep_3005_sdr_11.4360.ckpt",
        ckpt_dest,
    ) or download_hf_file(
        "KimberleyJensen/MelBandRoformer-Vocals",
        "MelBandRoformer.ckpt",
        ckpt_dest,
    )
    ok_cfg = download_url(
        "https://raw.githubusercontent.com/TRvlvr/application_data/main/mdx_model_data/mdx_c_configs/model_mel_band_roformer_ep_3005_sdr_11.4360.yaml",
        cfg_dest,
    ) or download_url(
        "https://raw.githubusercontent.com/ZFTurbo/Music-Source-Separation-Training/main/configs/KimberleyJensen/config_vocals_mel_band_roformer_kj.yaml",
        cfg_dest,
    )
    return ok_ckpt and ok_cfg


def main() -> int:
    results = {
        "birefnet": hydrate_birefnet(),
        "lama": hydrate_lama(),
        "upscale": hydrate_upscale(),
        "rife_v426": hydrate_rife(),
        "mel_band_roformer": hydrate_roformer(),
    }
    print("HYDRATION_SUMMARY:", results)
    return 0 if all(results.values()) else 1


if __name__ == "__main__":
    raise SystemExit(main())
