"""Ensures torch/lib (cuBLAS 13 + cuDNN 9 DLLs) is on PATH before importing onnxruntime."""
import os
import torch


def get_ort():
    tlib = os.path.join(os.path.dirname(torch.__file__), "lib")
    if os.path.isdir(tlib):
        if hasattr(os, "add_dll_directory"):
            os.add_dll_directory(tlib)
        os.environ["PATH"] = tlib + os.pathsep + os.environ.get("PATH", "")
    import onnxruntime as ort
    return ort
