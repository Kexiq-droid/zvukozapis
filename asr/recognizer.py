"""CPU-only Russian TinyASR adapter. All assets live next to this module."""

import os
from pathlib import Path

os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["HF_HUB_DISABLE_TELEMETRY"] = "1"
os.environ["ORT_DISABLE_TELEMETRY"] = "1"

import numpy as np
import onnx_asr
import onnxruntime as ort


class Recognizer:
    def __init__(self) -> None:
        folder = Path(__file__).resolve().parent / "model"
        required = ("config.json", "tokens.json", "encoder.int4.onnx",
                    "decoder.int4.onnx", "joiner.int4.onnx")
        if not all((folder / name).is_file() for name in required):
            raise FileNotFoundError("Не хватает файлов TinyASR. Проверьте папку asr/model.")
        opts = ort.SessionOptions()
        # With this INT4 graph, re-optimizing on each short-lived process
        # delays the first caption without materially improving throughput.
        opts.graph_optimization_level = ort.GraphOptimizationLevel.ORT_DISABLE_ALL
        opts.intra_op_num_threads = min(3, os.cpu_count() or 1)
        opts.inter_op_num_threads = 1
        opts.add_session_config_entry("session.intra_op.allow_spinning", "0")
        opts.add_session_config_entry("session.inter_op.allow_spinning", "0")
        self._model = onnx_asr.load_model(
            path=folder, quantization="int4", sess_options=opts,
            providers=["CPUExecutionProvider"],
        )

    def recognize(self, samples: np.ndarray) -> str:
        """Decode a single mono float32 utterance sampled at 16 kHz."""
        audio = np.ascontiguousarray(samples, dtype=np.float32)
        if audio.ndim != 1 or audio.size > 640_000:
            raise ValueError("Ожидается монофрагмент длительностью до 40 секунд.")
        if not audio.size or not np.any(audio):
            return ""
        if audio.size < 8_000:
            audio = np.pad(audio, (0, 8_000 - audio.size))
        return self._model.recognize(audio, sample_rate=16_000, language="ru").strip()
