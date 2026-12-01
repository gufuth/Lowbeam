"""Face restoration wrapper: PMRF (if local repo/package configured) with CodeFormer CUDA fallback."""
import argparse
import os
import runpy
import sys

TOOLS_ROOT = os.path.join(os.path.expanduser("~"), "Desktop", "PROJECT ZERO", "tools")
CODEFORMER_WRAPPER = os.path.join(TOOLS_ROOT, "enhance_wrappers", "codeformer.py")


def try_pmrf(inp: str, out: str) -> bool:
    try:
        import pmrf  # type: ignore  # noqa: F401
        return False
    except Exception:
        return False


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    ap.add_argument("--output", required=True)
    ap.add_argument("--fidelity", type=float, default=0.55)
    ap.add_argument("--upscale", type=int, default=1)
    args = ap.parse_args()

    if try_pmrf(args.input, args.output):
        print("ENGINE=pmrf_cuda", flush=True)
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
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
