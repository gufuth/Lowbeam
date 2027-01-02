"""Real PMRF blind face restoration on CUDA (ohayonguy/PMRF_blind_face_image_restoration)
using facexlib RetinaFace alignment for multi-face / full-frame photos, with CodeFormer fallback.
Exits cleanly with 0 MB idle VRAM.
"""
import argparse
import gc
import os
os.environ.setdefault("TORCHDYNAMO_DISABLE", "1")
import runpy
import sys
import types
import cv2
import numpy as np
import torch

PMRF_REPO = os.path.join(
    os.environ.get("LOCALAPPDATA", os.path.expanduser("~")),
    "Lowbeam", "Components", "Models", "PMRF", "repo",
)
TOOLS_ROOT = os.path.join(os.path.expanduser("~"), "Desktop", "PROJECT ZERO", "tools")
CODEFORMER_WRAPPER = os.path.join(TOOLS_ROOT, "enhance_wrappers", "codeformer.py")
FACEXLIB_ROOT = os.path.join(
    os.environ.get("LOCALAPPDATA", os.path.expanduser("~")),
    "Lowbeam", "Components", "Models", "PMRF", "facexlib_weights",
)


def _install_natten_shim():
    if "natten" in sys.modules:
        return
    try:
        import natten  # noqa: F401
        return
    except ImportError:
        pass

    import torch.nn.functional as F

    def _na2d_qk(q: torch.Tensor, k: torch.Tensor, kernel_size: int) -> torch.Tensor:
        # q, k: (n, nh, h, w, e)
        n, nh, h, w, e = q.shape
        pad = kernel_size // 2
        k_flat = k.reshape(n * nh, h, w, e).permute(0, 3, 1, 2)
        k_unf = F.unfold(k_flat, kernel_size=kernel_size, padding=pad)
        # k_unf: (n*nh, e*k*k, h*w) -> (n, nh, h, w, k*k, e)
        kk = kernel_size * kernel_size
        k_win = k_unf.view(n, nh, e, kk, h, w).permute(0, 1, 4, 5, 3, 2)
        return torch.einsum("nhwje,nhwjke->nhwjk", q.permute(0, 1, 2, 3, 4), k_win)

    def _na2d_av(a: torch.Tensor, v: torch.Tensor, kernel_size: int) -> torch.Tensor:
        # a: (n, nh, h, w, k*k), v: (n, nh, h, w, e)
        n, nh, h, w, e = v.shape
        pad = kernel_size // 2
        v_flat = v.reshape(n * nh, h, w, e).permute(0, 3, 1, 2)
        v_unf = F.unfold(v_flat, kernel_size=kernel_size, padding=pad)
        kk = kernel_size * kernel_size
        v_win = v_unf.view(n, nh, e, kk, h, w).permute(0, 1, 4, 5, 3, 2)
        return torch.einsum("nhwjk,nhwjke->nhwje", a, v_win)

    nat_mod = types.ModuleType("natten")
    nat_mod.has_fused_na = lambda: False
    nat_func = types.ModuleType("natten.functional")
    nat_func.na2d_qk = _na2d_qk
    nat_func.na2d_av = _na2d_av
    nat_mod.functional = nat_func
    sys.modules["natten"] = nat_mod
    sys.modules["natten.functional"] = nat_func


def _ensure_pmrf_imports():
    if not os.path.isdir(PMRF_REPO):
        raise FileNotFoundError(f"PMRF repo missing: {PMRF_REPO}")
    if PMRF_REPO not in sys.path:
        sys.path.insert(0, PMRF_REPO)
    _install_natten_shim()
    sys.modules.setdefault("wandb", types.ModuleType("wandb"))
    import torchmetrics.image as tmi
    if not hasattr(tmi, "FrechetInceptionDistance"):
        tmi.FrechetInceptionDistance = type("DummyFID", (), {"__init__": lambda self, *a, **k: None})
    if not hasattr(tmi, "InceptionScore"):
        tmi.InceptionScore = type("DummyIS", (), {"__init__": lambda self, *a, **k: None})


@torch.no_grad()
def _restore_face_512(model, device: torch.device, bgr_512: np.ndarray, steps: int) -> np.ndarray:
    rgb = cv2.cvtColor(bgr_512, cv2.COLOR_BGR2RGB)
    y = torch.from_numpy(rgb).permute(2, 0, 1).unsqueeze(0).to(device=device, dtype=torch.float32).div_(255.0)
    xhat = model.generate_reconstructions(y, y, None, steps, torch.device("cpu"))[0]
    out_rgb = (xhat[0].clamp(0.0, 1.0).permute(1, 2, 0).numpy() * 255.0).round().astype(np.uint8)
    return cv2.cvtColor(out_rgb, cv2.COLOR_RGB2BGR)


def try_pmrf(inp: str, out: str, steps: int = 25, upscale: int = 1) -> bool:
    try:
        _ensure_pmrf_imports()
        from facexlib.utils.face_restoration_helper import FaceRestoreHelper
        from lightning_models.mmse_rectified_flow import MMSERectifiedFlow
    except Exception as exc:
        print(f"PMRF unavailable ({exc}); falling back.", file=sys.stderr, flush=True)
        return False

    img = cv2.imread(inp, cv2.IMREAD_COLOR)
    if img is None:
        raise RuntimeError(f"Could not read image: {inp}")

    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    model = None
    try:
        print("PROGRESS 15|Loading PMRF face model…", flush=True)
        for local_only in (True, False):
            try:
                model = MMSERectifiedFlow.from_pretrained(
                    "ohayonguy/PMRF_blind_face_image_restoration",
                    local_files_only=local_only,
                ).to(device=device)
                break
            except Exception:
                continue
        if model is None:
            return False

        model.eval()
        model.freeze()

        os.makedirs(FACEXLIB_ROOT, exist_ok=True)
        helper = FaceRestoreHelper(
            upscale_factor=max(1, upscale),
            face_size=512,
            crop_ratio=(1, 1),
            det_model="retinaface_resnet50",
            save_ext="png",
            use_parse=True,
            device=device,
            model_rootpath=FACEXLIB_ROOT,
        )
        helper.clean_all()
        helper.read_image(img)
        helper.get_face_landmarks_5(only_center_face=False, eye_dist_threshold=5)
        helper.align_warp_face()

        print("PROGRESS 45|Restoring faces…", flush=True)
        if len(helper.cropped_faces) == 0:
            # Close-up portrait fallback when detector finds no full-face box
            h, w = img.shape[:2]
            resized = cv2.resize(img, (512, 512), interpolation=cv2.INTER_LANCZOS4)
            restored_512 = _restore_face_512(model, device, resized, steps)
            final_img = cv2.resize(restored_512, (w, h), interpolation=cv2.INTER_LANCZOS4)
        else:
            for cropped in helper.cropped_faces:
                restored_512 = _restore_face_512(model, device, cropped, steps)
                helper.add_restored_face(restored_512)
            helper.get_inverse_affine(None)
            final_img = helper.paste_faces_to_input_image()

        out_path = os.path.abspath(out)
        os.makedirs(os.path.dirname(out_path), exist_ok=True)
        _, ext = os.path.splitext(out_path)
        ext = ext or ".png"
        tmp_out = out_path + ".part" + ext
        print("PROGRESS 95|Saving restored faces…", flush=True)
        try:
            if not cv2.imwrite(tmp_out, final_img):
                raise RuntimeError(f"Failed to write output image: {tmp_out}")
            os.replace(tmp_out, out_path)
        finally:
            if os.path.exists(tmp_out):
                try:
                    os.remove(tmp_out)
                except OSError:
                    pass

        if torch.cuda.is_available():
            print(f"PEAK_VRAM_MB={torch.cuda.max_memory_allocated() / (1024 * 1024):.0f}", flush=True)
        return True
    finally:
        if model is not None:
            del model
        gc.collect()
        if torch.cuda.is_available():
            torch.cuda.empty_cache()


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    ap.add_argument("--output", required=True)
    ap.add_argument("--fidelity", type=float, default=0.55)
    ap.add_argument("--upscale", type=int, default=1)
    ap.add_argument("--steps", type=int, default=25)
    args = ap.parse_args()

    if try_pmrf(args.input, args.output, steps=args.steps, upscale=args.upscale):
        print("ENGINE=pmrf_cuda", flush=True)
        print("PROGRESS 100|Done", flush=True)
        return 0

    if not os.path.isfile(CODEFORMER_WRAPPER):
        raise FileNotFoundError(f"CodeFormer wrapper missing: {CODEFORMER_WRAPPER}")

    print("ENGINE=codeformer_cuda", flush=True)
    sys.argv = [
        CODEFORMER_WRAPPER,
        "--input", args.input,
        "--output", args.output,
        "--fidelity", str(args.fidelity),
        "--upscale", str(args.upscale),
    ]
    runpy.run_path(CODEFORMER_WRAPPER, run_name="__main__")
    print("PROGRESS 100|Done", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
