import argparse
import importlib
import os
import runpy
import sys
import types


TOOLS_ROOT = os.path.join(os.path.expanduser("~"), "Desktop", "PROJECT ZERO", "tools")


def verify_cuda(expected_gpu: str = "4070 SUPER") -> None:
    import torch

    print(f"torch={torch.__version__} cuda_available={torch.cuda.is_available()}")
    assert torch.cuda.is_available(), "torch.cuda.is_available() is False"
    name = torch.cuda.get_device_name(0)
    print(f"gpu={name}")
    assert expected_gpu in name, f"Expected '{expected_gpu}' in GPU name '{name}'"

    a = torch.randn((1024, 1024), device="cuda", dtype=torch.float32)
    b = torch.randn((1024, 1024), device="cuda", dtype=torch.float32)
    c = a @ b
    torch.cuda.synchronize()
    assert c.shape == (1024, 1024)

    a16 = a.to(torch.bfloat16)
    b16 = b.to(torch.bfloat16)
    c16 = a16 @ b16
    torch.cuda.synchronize()
    assert c16.shape == (1024, 1024)
    print("cuda_matmul=PASS (fp32+bf16)")

    import onnxruntime as ort

    providers = ort.get_available_providers()
    print(f"ort={ort.__version__} providers={providers}")
    assert "CUDAExecutionProvider" in providers, f"CUDAExecutionProvider missing: {providers}"


def verify_vision() -> None:
    verify_cuda()
    modules = [
        "torchvision",
        "cv2",
        "numpy",
        "scipy",
        "PIL",
        "einops",
        "timm",
        "transformers",
        "safetensors",
        "spandrel",
        "kornia",
        "ptflops",
        "lpips",
        "skimage",
        "imageio",
        "av",
        "yaml",
        "addict",
        "yapf",
    ]
    for mod in modules:
        importlib.import_module(mod)
    print(f"vision_imports=PASS ({len(modules)} modules)")

    # Tool repo smoke tests
    # 1. DarkIR
    darkir_dir = os.path.join(TOOLS_ROOT, "DarkIR")
    sys.path.insert(0, darkir_dir)
    from archs import create_model  # noqa: F401
    sys.path.pop(0)
    print("smoke_darkir=PASS")

    # 2. Restormer
    restormer_arch = os.path.join(TOOLS_ROOT, "Restormer", "basicsr", "models", "archs", "restormer_arch.py")
    ns = runpy.run_path(restormer_arch)
    assert "Restormer" in ns
    print("smoke_restormer=PASS")

    # 3. DDColor (with torchvision shim)
    import torchvision.transforms.functional as tvf
    shim = types.ModuleType("torchvision.transforms.functional_tensor")
    shim.rgb_to_grayscale = tvf.rgb_to_grayscale
    sys.modules["torchvision.transforms.functional_tensor"] = shim
    ddcolor_dir = os.path.join(TOOLS_ROOT, "DDColor")
    sys.path.insert(0, ddcolor_dir)
    import ddcolor  # noqa: F401
    sys.path.pop(0)
    print("smoke_ddcolor=PASS")

    # 4. CodeFormer (clear DDColor's vendored basicsr from sys.modules first)
    for k in [m for m in list(sys.modules) if m == "basicsr" or m.startswith("basicsr.")]:
        del sys.modules[k]
    codeformer_dir = os.path.join(TOOLS_ROOT, "CodeFormer")
    bv = types.ModuleType("basicsr.version")
    bv.__version__ = "1.3.2"
    bv.__gitsha__ = "0"
    sys.modules["basicsr.version"] = bv
    sys.path.insert(0, codeformer_dir)
    import basicsr.archs.codeformer_arch  # noqa: F401
    sys.path.pop(0)
    print("smoke_codeformer=PASS")

    # 5. ProPainter
    propainter_dir = os.path.join(TOOLS_ROOT, "propainter")
    sys.path.insert(0, propainter_dir)
    import model.propainter  # noqa: F401
    sys.path.pop(0)
    print("smoke_propainter=PASS")


def verify_audio() -> None:
    verify_cuda()
    modules = [
        "torchaudio",
        "numpy",
        "scipy",
        "soundfile",
        "librosa",
        "einops",
        "yaml",
        "omegaconf",
        "ml_collections",
        "beartype",
        "rotary_embedding_torch",
        "hyper_connections",
        "spafe",
        "pytorch_lightning",
        "torchmetrics",
        "pyloudnorm",
        "pedalboard",
        "transformers",
        "pandas",
    ]
    for mod in modules:
        importlib.import_module(mod)
    print(f"audio_imports=PASS ({len(modules)} modules)")

    # Tool repo smoke test: msst
    msst_dir = os.path.join(TOOLS_ROOT, "msst")
    sys.path.insert(0, msst_dir)
    import models.bs_roformer.mel_band_roformer  # noqa: F401
    import models.bandit.core.model  # noqa: F401
    sys.path.pop(0)
    print("smoke_msst=PASS")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--mode", choices=["vision", "audio"], required=True)
    args = parser.parse_args()
    if args.mode == "vision":
        verify_vision()
    else:
        verify_audio()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
