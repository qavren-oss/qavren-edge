"""Score the verifier once on the real on-device answers; run by hand, not in CI.

The settings come from the curated dev set (evaluate.py) and are not tuned here.
"""

import json
import re
import statistics
import time

import evaluate

FIXTURE = evaluate.FIXTURE.with_name("answer-verification-generated.json")
MODEL_FILE = "onnx/model_quint8_avx2.onnx"
THRESHOLD = 0.207282


def visible(answer):
    """The part an app should show: the thinking text is not an answer."""
    if "</think>" in answer:
        return answer.split("</think>", 1)[1].strip()
    return "" if "<think>" in answer else answer.strip()


def has_words(text):
    return bool(re.search(r"\w", evaluate.MARKER.sub("", text)))


def rows():
    for scenario in json.loads(FIXTURE.read_text(encoding="utf-8"))["scenarios"]:
        for question in scenario["questions"]:
            for answer in question["answers"]:
                yield {**answer, "question": question["id"], "passages": scenario["passages"],
                       "text": visible(answer["answer"])}


def best_evidence(scorer, row, sentences):
    """Looked at after the measurement: does shorter evidence help?"""
    evidence = ["\n".join(row["passages"]), *row["passages"]]
    if sentences:
        evidence += [s for p in row["passages"] for s in re.split(r"(?<=[.!?])\s+|\n", p) if has_words(s)]
    return min(max(scorer.call(e, claim) for e in evidence)
               for claim in evaluate.sentences(row["text"]) if has_words(claim))


def table(name, group):
    bad = [x for x in group if x["label"] != "supported"]
    good = [x for x in group if x["label"] == "supported"]
    cells = [f"{sum(x['accepted'] for x in part)}/{len(part)}; "
             f"{evaluate.interval(sum(x['accepted'] for x in part), len(part))}" if part else "none"
             for part in (bad, good)]
    print(f"| {name} | {cells[0]} | {cells[1]} |")


def main():
    evaluate.FILES = {k: v for k, v in evaluate.FILES.items() if k in (MODEL_FILE, "tokenizer.json")}
    evaluate.assets()
    scorer = evaluate.Scorer(evaluate.ASSETS / MODEL_FILE)
    scored, seconds = [], []
    for row in rows():
        if not has_words(row["text"]):
            continue
        start = time.perf_counter()
        premise = "\n".join(row["passages"])
        row["score"] = min(scorer.call(premise, s) for s in evaluate.sentences(row["text"]))
        seconds.append(time.perf_counter() - start)
        row["accepted"] = row["score"] >= THRESHOLD
        scored.append(row)
    claims = [x for x in scored if x["label"] in evaluate.LABELS]
    refusals = [x for x in scored if x["label"] == "refusal"]
    print("\n| Answers that state a fact | False support / not-supported | Supported recall |")
    print("|---|---:|---:|")
    table("All", claims)
    for model in sorted({x["modelId"] for x in claims}):
        table(model, [x for x in claims if x["modelId"] == model])
    table("Also says something is missing", [x for x in claims if x["absence"] != "none"])
    table("No such statement", [x for x in claims if x["absence"] == "none"])
    for name, sentences in (("Afterwards: single passages too", False), ("Afterwards: single sentences too", True)):
        table(name, [{**x, "accepted": best_evidence(scorer, x, sentences) >= THRESHOLD} for x in claims])
    print(f"\nRefusals called supported: {sum(x['accepted'] for x in refusals)}/{len(refusals)}")
    print(f"Seconds per answer: median {statistics.median(seconds):.3f}, max {max(seconds):.3f}")
    print(f"Truncated pairs: {scorer.truncated}\n\nMistakes:")
    for x in claims:
        if x["accepted"] != (x["label"] == "supported"):
            kind = "false support" if x["accepted"] else "false rejection"
            print(f"- {x['question']} {x['modelId']} ({kind}, {x['score']:.3f}, {x['label']}): {x['text'][:200]!r}")


if __name__ == "__main__":
    main()
