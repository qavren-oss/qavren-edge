"""Compare small verifier models on the generated and the constructed answers; run by hand, not in CI.

python score_models.py <stage> <model> [fp32]   stages: prepare, dev, held_out, curated, bench
python score_models.py report

Dev chooses evidence, claim form, token rule and threshold. Each model file gets one held-out pass.
Downloads, exports and results stay under artifacts/verifier-models.
"""

import json
import math
import re
import statistics
import sys
import time

import numpy as np
import onnxruntime as ort
from tokenizers import Tokenizer

import evaluate
import score_generated

ROOT = evaluate.ROOT / "artifacts" / "verifier-models"
CONSTRUCTED = evaluate.FIXTURE.with_name("answer-verification-constructed.json")
LETTUCE = ("Briefly answer the following question:\n{question}\nBear in mind that your response should be "
           "strictly based on the following {count} passages:\n{context}\nIn case the passages do not contain the "
           "necessary information to answer the question, please reply with: \"Unable to answer based on given "
           "passages.\"\noutput:")
HHEM = ("<pad> Determine if the hypothesis is true given the premise?\n\nPremise: {evidence}\n\n"
        "Hypothesis: {claim}")
MODERNBERT = ("config.json", "model.safetensors", "tokenizer.json")
MODELS = {
    "lettucedect-base": ("token", "KRLabsOrg/lettucedect-base-modernbert-en-v1", "bbd77832f52f9bd87546a3924c032467921f5c34", MODERNBERT),
    "tinylettuce-68m": ("token", "KRLabsOrg/tinylettuce-ettin-68m-en", "b4600806974fd5ad5808972f611e7f0a130bbde0", MODERNBERT),
    "guard-small": ("token", "Tamarillo/groundedness-guard-small", "29d8ca94cf80082eda2c4b8bd585e315060152e7", MODERNBERT),
    "hhem-2.1": ("hhem", "vectara/hallucination_evaluation_model", "de9a5e6ba9ba49531a022dba17e35ffeb2a6fad8", ("config.json", "model.safetensors")),
    "ettinx-nli-s": ("nli", "dleemiller/EttinX-nli-s", "db0dfbf65c68dcd4747f384257a44f18776be709", MODERNBERT),
}
# HHEM publishes weights only; its config names this model for the tokenizer and the layer sizes.
FLAN = ("google/flan-t5-base", "7bcac572ce56db69c1ea7c8af255c5d7c9672fc2", ("config.json", "tokenizer.json"))
ENTAILMENT = 1  # EttinX: 0 contradiction, 1 entailment, 2 neutral (its training data card)
EVIDENCE = ("joined", "passage", "window", "any")
CLAIMS = ("sentence", "whole", "question")
INT8 = ("int8", "int8channel", "int8block")  # dynamic per tensor, per channel, 8-bit weights in blocks


def split_of(question_id):
    return "dev" if int(question_id[4:6]) <= 12 else "held_out"


def rows():
    """Every answer that states a fact: the real ones, then the constructed ones."""
    questions = {}
    for scenario in json.loads(score_generated.FIXTURE.read_text(encoding="utf-8"))["scenarios"]:
        for question in scenario["questions"]:
            questions[question["id"]] = (question["text"], scenario["passages"])
    found = []
    for row in score_generated.rows():
        if row["label"] in evaluate.LABELS:
            found.append({"id": f"{row['question']}-{row['modelId'][0]}", "set": "real", "question_id": row["question"],
                          "label": row["label"], "text": row["text"], "change": row["label"]})
    for row in json.loads(CONSTRUCTED.read_text(encoding="utf-8"))["answers"]:
        found.append({"id": row["id"], "set": "constructed", "question_id": row["question"],
                      "label": row["label"], "text": row["answer"], "change": row["change"]})
    for row in found:
        row["question"], row["passages"] = questions[row["question_id"]]
        row["split"] = split_of(row["question_id"])
    return found


def evidence_units(passages, rule):
    """Each unit is a list of texts, because LettuceDetect numbers its passages."""
    if rule == "joined":
        return [passages]
    if rule == "passage":
        return [[p] for p in passages]
    if rule == "window":
        units = []
        for passage in passages:
            parts = [s for s in re.split(r"(?<=[.!?])\s+|\n", passage) if score_generated.has_words(s)]
            units += [[" ".join(parts[i:i + 2])] for i in range(max(1, len(parts) - 1))]
        return units
    return [u for r in ("joined", "passage", "window") for u in evidence_units(passages, r)]


def claims(text, form):
    if form == "sentence":
        return [s for s in evaluate.sentences(text) if score_generated.has_words(s)]
    return [evaluate.MARKER.sub("", text).strip()]


def softmax(logits):
    exp = np.exp(logits - logits.max(-1, keepdims=True))
    return exp / exp.sum(-1, keepdims=True)


def token_scores(logits):
    """Support probability from the answer tokens: worst token, and groundedness-guard's top-6 rule."""
    z = np.clip(logits[:, 1] - logits[:, 0], -40, 40)
    top = np.sort(z)[::-1][:6]
    smooth = (2 * top.max() + math.log(np.mean(np.exp(2 * top - 2 * top.max())))) / 2
    return {"max": float(1 / (1 + math.exp(z.max()))), "top6": float(1 / (1 + math.exp(smooth)))}


class Model:
    def __init__(self, name, file, spin=False):
        start = time.perf_counter()
        self.name, self.kind = name, MODELS[name][0]
        folder = "flan-t5-base" if self.kind == "hhem" else name
        self.tokenizer = Tokenizer.from_file(str(ROOT / "models" / folder / "tokenizer.json"))
        self.tokenizer.no_truncation()
        self.tokenizer.no_padding()
        self.aggregations = ("max", "top6") if self.kind == "token" else ("pair",)
        self.run = None
        if file:
            options = ort.SessionOptions()
            options.intra_op_num_threads, options.inter_op_num_threads = 4, 1
            # Spinning threads crawl when other jobs share the processor. It changes time only, not scores.
            options.add_session_config_entry("session.intra_op.allow_spinning", "1" if spin else "0")
            session = ort.InferenceSession(str(file), sess_options=options, providers=["CPUExecutionProvider"])
            self.run = lambda ids, mask: session.run(None, {"input_ids": ids, "attention_mask": mask})[0]
        self.load_seconds = time.perf_counter() - start
        self.cache, self.longest = {}, 0

    def encode(self, unit, claim, question):
        evidence = "\n".join(unit)
        if self.name.startswith(("lettuce", "tinylettuce")):
            context = "\n".join(f"passage {i}: {p}" for i, p in enumerate(unit, 1))
            return self.tokenizer.encode(LETTUCE.format(question=question, count=len(unit), context=context), claim)
        if self.kind == "token":
            return self.tokenizer.encode(f"{question}\n{evidence}" if question else evidence, claim)
        claim = f"{question} {claim}" if question else claim
        if self.kind == "hhem":
            return self.tokenizer.encode(HHEM.format(evidence=evidence, claim=claim))
        return self.tokenizer.encode(evidence, claim)

    def call(self, unit, claim, question):
        key = (tuple(unit), claim, question)
        if key not in self.cache:
            encoded = self.encode(unit, claim, question)
            self.longest = max(self.longest, len(encoded.ids))
            logits = self.run(np.asarray([encoded.ids], dtype=np.int64),
                              np.asarray([encoded.attention_mask], dtype=np.int64))[0]
            if self.kind == "token":
                answer = [i for i, (s, (a, b)) in enumerate(zip(encoded.sequence_ids, encoded.offsets)) if s == 1 and b > a]
                self.cache[key] = token_scores(logits[answer])
            else:
                self.cache[key] = {"pair": float(softmax(logits)[ENTAILMENT])}
        return self.cache[key]

    def score(self, row, rule, form, aggregation):
        ask = row["question"] if form == "question" or "lettuce" in self.name else None
        return min(max(self.call(unit, claim, ask)[aggregation] for unit in evidence_units(row["passages"], rule))
                   for claim in claims(row["text"], form))

    def settings(self):
        forms = CLAIMS[:2] if "lettuce" in self.name else CLAIMS
        return [(rule, form, aggregation) for rule in EVIDENCE for form in forms for aggregation in self.aggregations]


def path(name, variant):
    return ROOT / "onnx" / f"{name}.{variant}.onnx"


def results(name, variant, stage):
    return ROOT / "results" / f"{name}.{variant}.{stage}.json"


def save(target, data):
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text(json.dumps(data, indent=1), encoding="utf-8")


def fetch(folder, repo, revision, files):
    known = json.loads((evaluate.Path(__file__).with_name("models.sha256.json")).read_text(encoding="utf-8"))
    for name in files:
        target = ROOT / "models" / folder / name
        if not target.exists():
            target.parent.mkdir(parents=True, exist_ok=True)
            opener = evaluate.urllib.request.build_opener(evaluate.RestrictedRedirect())
            part = target.with_suffix(".part")
            with opener.open(f"https://huggingface.co/{repo}/resolve/{revision}/{name}", timeout=120) as source, part.open("wb") as out:
                while chunk := source.read(1 << 20):
                    out.write(chunk)
            part.replace(target)
        if evaluate.hashes(target)[0] != known[f"{folder}/{name}"]:
            raise ValueError(f"SHA-256 mismatch for {folder}/{name}; remove the file and retry")


def original(name):
    """The published weights in a stock transformers class. No remote code, no pickle."""
    import torch
    import transformers
    folder = ROOT / "models" / name
    if MODELS[name][0] == "hhem":
        from safetensors.torch import load_file
        config = transformers.T5Config.from_pretrained(ROOT / "models" / "flan-t5-base", num_labels=2)
        model = transformers.T5ForTokenClassification(config)
        weights = {k.removeprefix("t5."): v for k, v in load_file(folder / "model.safetensors").items()}
        missing, unexpected = model.load_state_dict(weights, strict=False)
        if unexpected or any("embed_tokens" not in k and "shared" not in k for k in missing):
            raise ValueError(f"HHEM weights do not fit: missing {missing}, unexpected {unexpected}")
    else:
        kind = (transformers.AutoModelForTokenClassification if MODELS[name][0] == "token"
                else transformers.AutoModelForSequenceClassification)
        model = kind.from_pretrained(folder, use_safetensors=True, attn_implementation="eager", dtype=torch.float32)

    class Logits(torch.nn.Module):
        def __init__(self):
            super().__init__()
            self.model = model

        def forward(self, input_ids, attention_mask):
            logits = self.model(input_ids=input_ids, attention_mask=attention_mask).logits
            return logits[:, 0, :] if MODELS[name][0] == "hhem" else logits  # HHEM reads the first token

    return Logits().eval()


def prepare(name):
    import onnx
    import torch
    from onnxruntime.quantization import QuantType, quantize_dynamic
    from onnxruntime.quantization.matmul_nbits_quantizer import MatMulNBitsQuantizer
    kind, *source = MODELS[name]
    fetch(name, *source)
    if kind == "hhem":
        fetch("flan-t5-base", *FLAN)
    model, fp32 = original(name), path(name, "fp32")
    fp32.parent.mkdir(parents=True, exist_ok=True)
    if not fp32.exists():
        ids, names = torch.randint(5, 1000, (1, 64)), ["input_ids", "attention_mask"]
        length = torch.export.Dim("length", min=2, max=4096)
        # The new exporter fails on T5 (a reshape it takes for a view), so HHEM uses the old one.
        shapes = ({"dynamo": False, "dynamic_axes": {n: {1: "length"} for n in names}} if kind == "hhem"
                  else {"dynamo": True, "dynamic_shapes": ({1: length}, {1: length}), "external_data": False})
        torch.onnx.export(model, (ids, torch.ones_like(ids)), str(fp32), input_names=names, output_names=["logits"],
                          opset_version=18, **shapes)
    dev = [x for x in rows() if x["split"] == "dev"]
    exported, reference = Model(name, fp32), Model(name, None)

    def run(ids, mask):
        with torch.no_grad():
            return model(torch.from_numpy(ids), torch.from_numpy(mask)).numpy()
    reference.run = run
    first = exported.settings()[2 if kind == "token" else 1]  # joined passages, whole answer
    gap = max(abs(exported.score(x, *first) - reference.score(x, *first)) for x in dev[::5])
    print(f"{name}: export against PyTorch on {len(dev[::5])} dev answers: largest difference {gap:.6f}")
    if gap > 0.001:
        raise ValueError("The export does not match the original")
    report = {"export_gap": gap, "fp32_bytes": fp32.stat().st_size}
    for variant in INT8:
        if not path(name, variant).exists():
            graph = onnx.load(fp32)
            del graph.graph.value_info[:]  # the exporter leaves stale shapes that stop the quantizer
            kinds = ["Gather"] if variant == "int8block" else ["MatMul", "Gather"]
            quantize_dynamic(graph, path(name, variant), weight_type=QuantType.QUInt8, op_types_to_quantize=kinds,
                             per_channel=variant == "int8channel")
            if variant == "int8block":
                blocks = MatMulNBitsQuantizer(onnx.load(path(name, variant)), bits=8, block_size=32, accuracy_level=4)
                blocks.process()
                blocks.model.save_model_to_file(str(path(name, variant)))
        small = Model(name, path(name, variant))
        differences = [abs(small.score(x, *first) - exported.score(x, *first)) for x in dev]
        report[variant] = {"bytes": path(name, variant).stat().st_size, "mean_difference": statistics.mean(differences),
                           "max_difference": max(differences)}
        print(f"{name}: {variant} {report[variant]}", flush=True)
        if statistics.mean(differences) <= 0.05:
            break
    report["chosen"] = min((v for v in INT8 if v in report), key=lambda v: report[v]["mean_difference"])
    save(results(name, "all", "prepare"), report)


def dev_choice(name, variant):
    model, dev = Model(name, path(name, variant)), [x for x in rows() if x["split"] == "dev"]
    table = []
    for order, setting in enumerate(model.settings()):
        scored = [(x, model.score(x, *setting)) for x in dev]
        (recall, minus_false, _), threshold = evaluate.choose_threshold(scored)
        table.append({"setting": setting, "threshold": threshold, "recall": recall, "false_support": -minus_false,
                      "key": (recall, minus_false, -order), "scores": {x["id"]: s for x, s in scored}})
        print(f"{name}.{variant} dev {'/'.join(setting)}: recall {recall:.3f}, false {-minus_false}, threshold {threshold:.6f}", flush=True)
    best = max(table, key=lambda x: x["key"])
    save(results(name, variant, "dev"), {"best": best, "all": [{k: v for k, v in x.items() if k != "scores"} for x in table],
                                         "longest_tokens": model.longest})


def frozen(name, variant):
    best = json.loads(results(name, variant, "dev").read_text(encoding="utf-8"))["best"]
    return best["setting"], best["threshold"]


def once(name, variant, stage, group):
    target = results(name, variant, stage)
    marker = target.with_suffix(".started")
    if target.exists():
        print(f"{target.name} exists and was not measured again; delete it after changing the fixtures or the model")
        return
    setting, threshold = frozen(name, variant)
    marker.open("x").close()  # a second held-out pass must be a deliberate act
    model, out = Model(name, path(name, variant)), []
    for row in group:
        start = time.perf_counter()
        score = model.score(row, *setting)
        out.append({"id": row["id"], "set": row["set"], "label": row["label"], "change": row["change"], "score": score,
                    "accepted": score >= threshold, "seconds": time.perf_counter() - start})
    save(target, {"setting": setting, "threshold": threshold, "longest_tokens": model.longest, "results": out})
    marker.unlink()


def curated():
    examples = json.loads(evaluate.FIXTURE.read_text(encoding="utf-8"))["examples"]
    # These pairs have no question, so the claim form "question" falls back to the whole answer.
    return [{"id": x["id"], "set": "curated", "label": x["label"], "change": x["class"], "text": x["answer"],
             "passages": x["passages"], "question": ""} for x in examples if x["split"] == "held_out"]


def bench(name, variant):
    empty = evaluate.peak()
    model = Model(name, path(name, variant), spin=True)
    setting, _ = frozen(name, variant)
    passages = [json.loads(score_generated.FIXTURE.read_text(encoding="utf-8"))["scenarios"][i]["passages"][0] for i in range(3)]
    row = {"passages": passages, "question": "What do the three notes say?",
           "text": "The south hive has two brood boxes. The program begins at 14:20. One batch takes 18 grams of pigment."}
    seconds = []
    for _ in range(6):
        model.cache.clear()
        start = time.perf_counter()
        model.score(row, *setting)
        seconds.append(time.perf_counter() - start)
    peak = evaluate.peak()
    data = {"load_seconds": model.load_seconds, "seconds": seconds[1:], "calls": len(model.cache),
            "peak_private_mib": (peak["private_commit"] - empty["private_commit"]) / 2**20,
            "other_cpu_percent": evaluate.psutil.cpu_percent(1.0)}
    save(results(name, variant, "bench"), data)
    print(name, variant, data)


def cell(group, supported):
    part = [x for x in group if (x["label"] == "supported") == supported]
    return f"{sum(x['accepted'] for x in part)}/{len(part)}; {evaluate.interval(sum(x['accepted'] for x in part), len(part))}" if part else "none"


def ranking(group):
    """No threshold involved: how often a supported answer outscores an unsupported one, and the recall
    a threshold picked on these same answers would reach. Describes the model; proves no setting."""
    good = [x["score"] for x in group if x["label"] == "supported"]
    bad = [x["score"] for x in group if x["label"] != "supported"]
    wins = sum((g > b) + 0.5 * (g == b) for g in good for b in bad)
    return f"AUC {wins / len(good) / len(bad):.3f}, best possible recall {evaluate.choose_threshold([(x, x['score']) for x in group])[0][0]:.3f}"


def report():
    for stage in ("held_out", "curated"):
        print(f"\n## {stage}\n| Model | Settings | Real: false support | Real: recall | Changed: false support | Reworded: recall |\n|---|---|---:|---:|---:|---:|")
        for name in MODELS:
            for variant in (*INT8, "fp32"):
                if results(name, variant, stage).exists():
                    data = json.loads(results(name, variant, stage).read_text(encoding="utf-8"))
                    real = [x for x in data["results"] if x["set"] != "constructed"]
                    made = [x for x in data["results"] if x["set"] == "constructed"]
                    print(f"| {name} {variant} | {'/'.join(data['setting'])} >= {data['threshold']:.4f} | {cell(real, False)} | "
                          f"{cell(real, True)} | {cell(made, False)} | {cell(made, True)} |")
                    print(f"<!-- {ranking(data['results'])}; median {statistics.median(x['seconds'] for x in data['results']):.3f} s per answer -->")
                    kinds = {}
                    for x in made:
                        kinds.setdefault(x["change"], []).append(x["accepted"])
                    if kinds:
                        print(f"<!-- accepted by change: {', '.join(f'{k} {sum(v)}/{len(v)}' for k, v in sorted(kinds.items()))} -->")
    print("\n## 8-bit against FP32, held-out decisions")
    for name in MODELS:
        files = [results(name, v, "held_out") for v in (*INT8, "fp32") if results(name, v, "held_out").exists()]
        if len(files) == 2:
            small, full = ({x["id"]: x["accepted"] for x in json.loads(f.read_text(encoding="utf-8"))["results"]} for f in files)
            print(f"{name}: same on {sum(small[k] == full[k] for k in small)} of {len(small)}")


def main():
    stage, name, variant = (sys.argv[1:] + ["", ""])[:3]
    if stage not in ("prepare", "report") and not variant:
        variant = json.loads(results(name, "all", "prepare").read_text(encoding="utf-8"))["chosen"]
    if stage == "report":
        report()
    elif stage == "prepare":
        prepare(name)
    elif stage == "dev":
        dev_choice(name, variant)
    elif stage == "held_out":
        once(name, variant, stage, [x for x in rows() if x["split"] == "held_out"])
    elif stage == "curated":
        once(name, variant, stage, curated())
    elif stage == "bench":
        bench(name, variant)
    else:
        raise SystemExit(__doc__)


if __name__ == "__main__":
    main()
