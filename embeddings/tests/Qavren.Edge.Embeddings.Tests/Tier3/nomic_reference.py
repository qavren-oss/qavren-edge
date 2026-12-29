"""Independent, file-only Plan 09 reference. Writes a new review fixture."""
import hashlib
import json
import sys
from pathlib import Path

import numpy as np
import onnxruntime as ort
import tokenizers

root, output = map(Path, sys.argv[1:])
if ort.__version__ != "1.30.0":
    raise RuntimeError("Match the .NET ONNX Runtime 1.30.0 pin before generating this fixture.")
files = {
    "onnx/model_quantized.onnx": "b4342336debaea79de872370664b0aaeb67dea4605513d00ee236ea871a81f27",
    "vocab.txt": "07eced375cec144d27c900241f3e339478dec958f92fddbc551f295c992038a3",
    "tokenizer.json": "d241a60d5e8f04cc1b2b3e9ef7a4921b27bf526d9f6050ab90f9267a1f9e5c66",
}
for name, expected in files.items():
    with (root / name).open("rb") as f:
        if hashlib.file_digest(f, "sha256").hexdigest() != expected:
            raise ValueError(f"Unexpected digest for {name}")

tokenizer = tokenizers.Tokenizer.from_file(str(root / "tokenizer.json"))
tokenizer.enable_padding(length=64)
session = ort.InferenceSession(str(root / "onnx/model_quantized.onnx"), providers=["CPUExecutionProvider"])
rows = []
for kind, text in [
    ("document", "The green roof absorbs rainfall during summer storms."),
    ("query", "Which roof collects rain?"),
    ("document", "Route P-17 connects the harbor to the museum."),
    ("query", "How do I travel from the port to the museum?"),
]:
    tokens = tokenizer.encode(f"search_{kind}: {text}")
    ids = np.array([tokens.ids], dtype=np.int64)
    mask = np.array([tokens.attention_mask], dtype=np.int64)
    hidden, = session.run(["last_hidden_state"], {
        "input_ids": ids, "attention_mask": mask, "token_type_ids": np.zeros_like(ids),
    })
    if hidden.shape != (1, 64, 768):
        raise ValueError(hidden.shape)
    # Mirror the pinned card with independent float32 reductions.
    weights = mask[0, :, None].astype(np.float32)
    mean = (hidden[0] * weights).sum(axis=0) / np.maximum(weights.sum(), 1e-9)
    normed = (mean - mean.mean()) / np.sqrt(mean.var() + 1e-5)
    row = {"kind": kind, "text": text}
    for width in (768, 512):
        vector = normed[:width]
        vector = vector / np.maximum(np.linalg.norm(vector), 1e-12)
        if not np.isclose(np.linalg.norm(vector), 1, rtol=1e-6):
            raise ValueError("Invalid reference vector")
        row[str(width)] = vector.tolist()
    rows.append(row)

with output.open("x", encoding="utf-8", newline="\n") as f:
    json.dump({
        "revision": "e9b6763023c676ca8431644204f50c2b100d9aab",
        "sha256": files,
        "versions": {"numpy": np.__version__, "ort": ort.__version__, "tokenizers": tokenizers.__version__},
        "vectors": rows,
    }, f, allow_nan=False, separators=(",", ":"))
    f.write("\n")
