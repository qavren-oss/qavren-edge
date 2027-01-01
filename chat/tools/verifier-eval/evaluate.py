"""Reproduce the answer-verification measurement; run by hand, not in CI."""

import hashlib
import json
import math
from pathlib import Path
import platform
import re
import statistics
import subprocess
import sys
import time
import urllib.parse
import urllib.request

import numpy as np
import onnxruntime as ort
import psutil
from tokenizers import Tokenizer


ROOT = Path(__file__).resolve().parents[3]
ASSETS = ROOT / "artifacts" / "verifier-model"
FIXTURE = ROOT / "chat" / "tests" / "fixtures" / "answer-verification.json"
CACHE = ROOT / "artifacts" / "verifier-results"
MODEL = "cross-encoder/nli-deberta-v3-xsmall"
REVISION = "a150876415327c80daeff35ca6f68f5ed8cf5c24"
TOKENIZER_SHA256 = "5124ef2ead1a10a717703bc436de7f353da76d6340e4587719b42b1693707964"
# Initial measurement at 13d3ebf; later changes add reporting, not inference.
MEASURED_SCRIPT_SHA256 = "82b3a6e50293c78441083b1e1f6cd136648dd36761cbf052b97a008c63951c13"
FILES = {
    "onnx/model.onnx": (284200859, "sha256", "7105da41f625c42eca24e9465ec99150d02a80e644659d7a1daa93a6357155d4"),
    "onnx/model_quint8_avx2.onnx": (87377068, "sha256", "21b14751a95520953bfcc607ceeb617de7cbeaeb6d60f4c8966716c743985337"),
    "tokenizer.json": (8656624, "git-sha1", "12cc2e86bad0e731393847b017b32a7405ebd4f8"),
}
LABELS = ("supported", "contradicted", "partially_supported", "insufficient_evidence")
MARKER = re.compile(r"\[\d+\]")
WORD = re.compile(r"[a-z0-9]+")


def allowed_url(url):
    parsed = urllib.parse.urlparse(url)
    host = parsed.hostname or ""
    return parsed.scheme == "https" and (
        host == "huggingface.co" or host.endswith(".huggingface.co")
        or host == "hf.co" or host.endswith(".hf.co")
    )


class RestrictedRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        if not allowed_url(newurl):
            raise ValueError(f"Disallowed redirect: {urllib.parse.urlparse(newurl).hostname}")
        return super().redirect_request(req, fp, code, msg, headers, newurl)


def hashes(path):
    sha256 = hashlib.sha256()
    git_sha1 = hashlib.sha1(f"blob {path.stat().st_size}\0".encode())
    with path.open("rb") as stream:
        while chunk := stream.read(1024 * 1024):
            sha256.update(chunk)
            git_sha1.update(chunk)
    return sha256.hexdigest(), git_sha1.hexdigest()


def assets():
    opener = urllib.request.build_opener(RestrictedRedirect())
    for name, (size, kind, expected) in FILES.items():
        dest = ASSETS / name
        dest.parent.mkdir(parents=True, exist_ok=True)
        if not dest.exists():
            url = f"https://huggingface.co/{MODEL}/resolve/{REVISION}/{name}"
            print(f"Downloading {name}...", file=sys.stderr, flush=True)
            with opener.open(url, timeout=120) as response, dest.with_suffix(".part").open("wb") as out:
                while chunk := response.read(1024 * 1024):
                    out.write(chunk)
            dest.with_suffix(".part").replace(dest)
        sha256, git_sha1 = hashes(dest)
        actual = sha256 if kind == "sha256" else git_sha1
        if (dest.stat().st_size != size or actual != expected
                or (name == "tokenizer.json" and sha256 != TOKENIZER_SHA256)):
            raise ValueError(f"Size or pinned {kind} mismatch for {name}; remove the bad file and retry")
        print(f"Asset: {name} | {size} bytes | SHA-256 {sha256} | verified {kind}", flush=True)


def sentences(answer):
    text = MARKER.sub("", answer).strip()
    parts = [s.strip() for s in re.split(r"(?<=[.!?])\s+", text) if s.strip()]
    if not parts:
        raise ValueError("Answer has no sentences")
    return parts


def tokens(text):
    return set(WORD.findall(text.lower()))


def overlap(example):
    available = tokens(" ".join(example["passages"]))
    scores = []
    for sentence in sentences(example["answer"]):
        terms = tokens(sentence)
        if not terms:
            raise ValueError("Answer sentence has no words")
        scores.append(len(terms & available) / len(terms))
    return min(scores)


def word_overlap_counts(example):
    available = tokens(" ".join(example["passages"]))
    words = WORD.findall(MARKER.sub("", example["answer"]).lower())
    return sum(word in available for word in words), len(words)


def choose_threshold(scored):
    # Maximize dev sensitivity subject to at most 5% false support.
    # Break ties toward fewer false positives, then the stricter threshold.
    candidates = sorted({score for _, score in scored} | {math.nextafter(1.0, math.inf)})
    best = None
    for threshold in candidates:
        positives = [score >= threshold for item, score in scored if item["label"] == "supported"]
        negatives = [score >= threshold for item, score in scored if item["label"] != "supported"]
        if sum(negatives) / len(negatives) <= 0.05:
            key = (sum(positives) / len(positives), -sum(negatives), threshold)
            if best is None or key > best[0]:
                best = (key, threshold)
    return best


def peak():
    info = psutil.Process().memory_info()
    return {"working_set": info.peak_wset, "private_commit": info.peak_pagefile}


class Scorer:
    def __init__(self, path):
        start = time.perf_counter()
        self.tokenizer = Tokenizer.from_file(str(ASSETS / "tokenizer.json"))
        self.tokenizer.enable_truncation(max_length=512, strategy="only_first")
        options = ort.SessionOptions()
        options.intra_op_num_threads = 4
        options.inter_op_num_threads = 1
        self.session = ort.InferenceSession(str(path), sess_options=options, providers=["CPUExecutionProvider"])
        self.names = {x.name for x in self.session.get_inputs()}
        self.load_seconds = time.perf_counter() - start
        self.calls = 0
        self.call_seconds = 0.0
        self.truncated = 0

    def call(self, premise, claim):
        start = time.perf_counter()
        encoded = self.tokenizer.encode(premise, claim)
        self.truncated += bool(encoded.overflowing)
        arrays = {
            "input_ids": np.asarray([encoded.ids], dtype=np.int64),
            "attention_mask": np.asarray([encoded.attention_mask], dtype=np.int64),
            "token_type_ids": np.asarray([encoded.type_ids], dtype=np.int64),
        }
        logits = self.session.run(None, {name: arrays[name] for name in self.names})[0][0]
        exp = np.exp(logits - np.max(logits))
        probabilities = exp / exp.sum()
        self.calls += 1
        self.call_seconds += time.perf_counter() - start
        return float(probabilities[1])

    def features(self, example):
        passage_scores, joined_scores = [], []
        for sentence in sentences(example["answer"]):
            individual = [self.call(passage, sentence) for passage in example["passages"]]
            joined = self.call("\n".join(example["passages"]), sentence)
            passage_scores.append(max(individual))
            joined_scores.append(joined)
        return {
            "individual": min(passage_scores),
            "joined": min(joined_scores),
            "either": min(max(a, b) for a, b in zip(passage_scores, joined_scores, strict=True)),
        }


def worker(model_name):
    examples = json.loads(FIXTURE.read_text(encoding="utf-8"))["examples"]
    dev = [x for x in examples if x["split"] == "dev"]
    held = [x for x in examples if x["split"] == "held_out"]
    scorer = Scorer(ASSETS / model_name)
    dev_features = []
    for i, example in enumerate(dev, 1):
        dev_features.append((example, scorer.features(example)))
        if i % 20 == 0:
            print(f"{model_name}: dev {i}/{len(dev)}", file=sys.stderr, flush=True)
    choices = []
    for rule in ("individual", "joined", "either"):
        best, threshold = choose_threshold([(x, features[rule]) for x, features in dev_features])
        choices.append((best, rule, threshold))
    _, rule, threshold = max(choices)
    print(f"{model_name}: fixed dev rule {rule}, threshold {threshold}", file=sys.stderr, flush=True)
    CACHE.mkdir(parents=True, exist_ok=True)
    key = Path(model_name).stem
    marker = CACHE / f"{key}.held-out-started"
    with marker.open("x", encoding="utf-8") as stream:
        stream.write("The held-out pass has started. Do not silently run it again.\n")
    results = []
    for i, example in enumerate(held, 1):
        features = scorer.features(example)
        results.append({"id": example["id"], "features": features, "supported": features[rule] >= threshold})
        if i % 20 == 0:
            print(f"{model_name}: held_out {i}/{len(held)}", file=sys.stderr, flush=True)
    # Three sentences times three separate passages and their join: twelve model calls.
    benchmark = {
        "passages": ["The blue kettle is on the shelf.", "The east room has two windows.",
                     "The wooden table is near the door."],
        "answer": "The kettle is blue. The east room has two windows. The table is near the door.",
    }
    scorer.features(benchmark)
    timings = []
    for _ in range(3):
        start = time.perf_counter()
        scorer.features(benchmark)
        timings.append(time.perf_counter() - start)
    result = {
        "rule": rule, "threshold": threshold, "results": results,
        "load_seconds": scorer.load_seconds, "peak": peak(),
        "calls": scorer.calls, "calls_per_second": scorer.calls / scorer.call_seconds,
        "benchmark_seconds": timings, "truncated_pairs": scorer.truncated,
        "fixture_sha256": hashlib.sha256(FIXTURE.read_bytes()).hexdigest(),
        "script_sha256": hashlib.sha256(Path(__file__).read_bytes()).hexdigest(),
    }
    (CACHE / f"{key}.json").write_text(json.dumps(result, indent=2), encoding="utf-8")
    return result


def interval(successes, count):
    z = 1.959963984540054
    p = successes / count
    denom = 1 + z * z / count
    center = (p + z * z / (2 * count)) / denom
    half = z * math.sqrt(p * (1 - p) / count + z * z / (4 * count * count)) / denom
    return f"{100 * p:.1f}% ({100 * (center - half):.1f}-{100 * (center + half):.1f}%)"


def results_table(name, held, predictions):
    supported = [x for x in held if x["label"] == "supported"]
    not_supported = [x for x in held if x["label"] != "supported"]
    fp = sum(predictions[x["id"]] for x in not_supported)
    tp = sum(predictions[x["id"]] for x in supported)
    print(f"| {name} | {fp}/{len(not_supported)}; {interval(fp, len(not_supported))} | "
          f"{tp}/{len(supported)}; {interval(tp, len(supported))} |")


def main():
    if len(sys.argv) > 1:
        if sys.argv[1] == "--empty":
            print(json.dumps(peak()))
        elif sys.argv[1] == "--worker":
            print(json.dumps(worker(sys.argv[2]), allow_nan=True))
        else:
            raise ValueError("Unknown argument")
        return
    if ort.__version__ != "1.30.0":
        raise RuntimeError(f"Expected onnxruntime 1.30.0, got {ort.__version__}")
    assets()
    examples = json.loads(FIXTURE.read_text(encoding="utf-8"))["examples"]
    dev = [x for x in examples if x["split"] == "dev"]
    held = [x for x in examples if x["split"] == "held_out"]
    print(f"\nRuntime: Python {platform.python_version()}, ONNX Runtime {ort.__version__}")
    print(f"Fixture: {len(examples)} pairs; dev {len(dev)}, held-out {len(held)}")
    for split, group in (("dev", dev), ("held-out", held)):
        print(f"{split} labels: " + ", ".join(f"{label} {sum(x['label'] == label for x in group)}" for label in LABELS))
    _, overlap_threshold = choose_threshold([(x, overlap(x)) for x in dev])
    CACHE.mkdir(parents=True, exist_ok=True)
    empty_path = CACHE / "empty-process.json"
    if empty_path.exists():
        empty = json.loads(empty_path.read_text(encoding="utf-8"))
    else:
        empty = json.loads(subprocess.check_output([sys.executable, __file__, "--empty"], text=True))
        empty_path.write_text(json.dumps(empty), encoding="utf-8")
    models = {}
    for name, file in (("INT8", "onnx/model_quint8_avx2.onnx"), ("FP32", "onnx/model.onnx")):
        key = Path(file).stem
        cached = CACHE / f"{key}.json"
        marker = CACHE / f"{key}.held-out-started"
        if cached.exists():
            result = json.loads(cached.read_text(encoding="utf-8"))
            current_script = hashlib.sha256(Path(__file__).read_bytes()).hexdigest()
            if (result["fixture_sha256"] != hashlib.sha256(FIXTURE.read_bytes()).hexdigest()
                    or result["script_sha256"] not in (current_script, MEASURED_SCRIPT_SHA256)):
                raise RuntimeError(f"Cached {name} pass does not match the fixture or script; do not silently repeat held-out")
            print(f"{name}: using the recorded held-out pass", file=sys.stderr, flush=True)
        else:
            if marker.exists():
                raise RuntimeError(f"{name} held-out pass was started without a complete result; do not silently repeat it")
            result = json.loads(subprocess.check_output([sys.executable, __file__, "--worker", file], text=True))
        models[name] = result
    predictions = {
        "Valid marker": {x["id"]: True for x in held},
        "Word overlap": {x["id"]: overlap(x) >= overlap_threshold for x in held},
    }
    for name, model in models.items():
        predictions[name] = {x["id"]: x["supported"] for x in model["results"]}
    print("\n## Held-out results (95% Wilson intervals)")
    print("| Method | False support / not-supported | Supported recall |")
    print("|---|---:|---:|")
    for name, pred in predictions.items():
        results_table(name, held, pred)
    print(f"\nWord overlap dev threshold: {overlap_threshold:.17g}")
    print("\n## Models")
    print("| Model | Dev rule | Threshold | Load s | Median 3x3 s | Calls/s | Peak private delta MiB | Peak working-set delta MiB | Truncated |")
    print("|---|---|---:|---:|---:|---:|---:|---:|---:|")
    for name, model in models.items():
        print(f"| {name} | {model['rule']} | {model['threshold']:.6f} | {model['load_seconds']:.3f} | "
              f"{statistics.median(model['benchmark_seconds']):.3f} | {model['calls_per_second']:.2f} | "
              f"{(model['peak']['private_commit'] - empty['private_commit']) / 2**20:.1f} | "
              f"{(model['peak']['working_set'] - empty['working_set']) / 2**20:.1f} | {model['truncated_pairs']} |")
        print(f"{name} benchmark seconds: {', '.join(f'{v:.3f}' for v in model['benchmark_seconds'])}")
    print("\n## Held-out accepted by label")
    print("| Label | Count | Valid marker | Word overlap | INT8 | FP32 |")
    print("|---|---:|---:|---:|---:|---:|")
    for label in LABELS:
        group = [x for x in held if x["label"] == label]
        counts = [sum(predictions[name][x["id"]] for x in group) for name in predictions]
        print(f"| {label} | {len(group)} | " + " | ".join(str(x) for x in counts) + " |")
    print("\n## Answer word occurrences found in passages")
    print("| Label | Dev | Held-out |")
    print("|---|---:|---:|")
    for label in LABELS:
        fields = []
        for split in ("dev", "held_out"):
            counts = [word_overlap_counts(x) for x in examples if x["split"] == split and x["label"] == label]
            matched = sum(x[0] for x in counts)
            total = sum(x[1] for x in counts)
            fields.append(f"{matched}/{total}; {100 * matched / total:.1f}%")
        print(f"| {label} | " + " | ".join(fields) + " |")
    print("\n## Held-out scenarios")
    print("| Method | All four correct | Scenarios with false support | Scenarios with false rejection |")
    print("|---|---:|---:|---:|")
    for name, pred in predictions.items():
        groups = {}
        for example in held:
            groups.setdefault(example["id"].rsplit("-", 1)[0], []).append(example)
        all_correct = sum(all(pred[x["id"]] == (x["label"] == "supported") for x in group)
                          for group in groups.values())
        false_support = sum(any(pred[x["id"]] and x["label"] != "supported" for x in group)
                            for group in groups.values())
        false_rejection = sum(any(not pred[x["id"]] and x["label"] == "supported" for x in group)
                              for group in groups.values())
        print(f"| {name} | {all_correct}/{len(groups)} | {false_support}/{len(groups)} | "
              f"{false_rejection}/{len(groups)} |")
    print("\n## Held-out errors by hard-case class")
    print("| Class | Count | Valid marker | Word overlap | INT8 | FP32 |")
    print("|---|---:|---:|---:|---:|---:|")
    for category in sorted({x["class"] for x in held}):
        group = [x for x in held if x["class"] == category]
        counts = [sum(predictions[name][x["id"]] != (x["label"] == "supported") for x in group)
                  for name in predictions]
        print(f"| {category} | {len(group)} | " + " | ".join(str(x) for x in counts) + " |")
    print("\n## Model mistakes")
    for example in held:
        wrong = [name for name in models if predictions[name][example["id"]] != (example["label"] == "supported")]
        if wrong:
            kind = "false rejection" if example["label"] == "supported" else "false support"
            print(f"- {example['id']} ({', '.join(wrong)}): {kind}; {example['reason']}")
    disagreements = sum(predictions["INT8"][x["id"]] != predictions["FP32"][x["id"]] for x in held)
    print(f"\nINT8/FP32 held-out decision disagreements: {disagreements}/{len(held)}")
    quant = {x["id"]: x for x in models["INT8"]["results"]}
    full = {x["id"]: x for x in models["FP32"]["results"]}
    differences = [abs(quant[x["id"]]["features"]["either"] - full[x["id"]]["features"]["either"])
                   for x in held]
    print(f"INT8/FP32 absolute probability difference using the same 'either' aggregation: "
          f"mean {statistics.mean(differences):.6f}, max {max(differences):.6f}")


if __name__ == "__main__":
    main()
