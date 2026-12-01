"""Local Frame/Image OCR via RapidOCR ONNX (CUDAExecutionProvider when available) in .venv-vision.
Prints JSON {"engine":"rapidocr","text":"...","lines":[...],"elapsed_ms":...} to stdout and exits to 0 MB VRAM.
"""
import argparse
import json
import os
import time
import _ort_cuda  # noqa: F401 - register torch/lib CUDA DLLs before onnxruntime
from rapidocr import RapidOCR


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    args = ap.parse_args()

    inp = os.path.abspath(args.input)
    if not os.path.isfile(inp):
        raise FileNotFoundError(f"Image missing: {inp}")

    t0 = time.perf_counter()
    engine = RapidOCR()
    result = engine(inp)
    elapsed_ms = int(round((time.perf_counter() - t0) * 1000.0))

    lines: list[str] = []
    if result is not None:
        txts = getattr(result, "txts", None)
        if txts:
            lines = [str(t).strip() for t in txts if str(t).strip()]
        elif isinstance(result, tuple) and result[0]:
            lines = [str(item[1]).strip() for item in result[0] if len(item) >= 2 and str(item[1]).strip()]

    payload = {
        "engine": "rapidocr",
        "text": "\n".join(lines),
        "lines": lines,
        "elapsed_ms": elapsed_ms,
    }
    print(json.dumps(payload, ensure_ascii=False), flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
