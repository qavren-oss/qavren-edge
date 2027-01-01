import collections
import json
from pathlib import Path
import re
import unittest

import numpy as np

import evaluate
import score_generated
import score_models


class EvaluationTests(unittest.TestCase):
    def test_sentences_ignore_citation_markers(self):
        self.assertEqual(evaluate.sentences("One. Two. Three. [1]"), ["One.", "Two.", "Three."])

    def test_threshold_obeys_false_support_limit(self):
        supported = [({"label": "supported"}, x) for x in (0.9, 0.8)]
        negatives = [({"label": "contradicted"}, 0.95)] + [
            ({"label": "insufficient_evidence"}, 0.1)
        ] * 19
        _, threshold = evaluate.choose_threshold(supported + negatives)
        self.assertEqual(threshold, 0.8)
        self.assertEqual(sum(score >= threshold for _, score in negatives), 1)

    def test_word_overlap_counts_occurrences_without_citations(self):
        example = {"passages": ["The blue pot."], "answer": "The pot is blue, blue. [1]"}
        self.assertEqual(evaluate.word_overlap_counts(example), (4, 5))

    def test_only_hugging_face_https_redirects_are_allowed(self):
        self.assertTrue(evaluate.allowed_url("https://us.aws.cdn.hf.co/file"))
        self.assertFalse(evaluate.allowed_url("http://huggingface.co/file"))
        self.assertFalse(evaluate.allowed_url("https://huggingface.co.example.org/file"))

    def test_fixture_has_balanced_scenario_disjoint_splits(self):
        examples = json.loads(evaluate.FIXTURE.read_text(encoding="utf-8"))["examples"]
        self.assertGreaterEqual(len(examples), 160)
        self.assertEqual(len(examples), len({x["id"] for x in examples}))
        counts = collections.Counter((x["split"], x["label"]) for x in examples)
        self.assertEqual(set(counts), {(split, label) for split in ("dev", "held_out")
                                       for label in evaluate.LABELS})
        self.assertEqual(len(set(counts.values())), 1)
        categories = collections.Counter((x["split"], x["class"]) for x in examples)
        self.assertEqual(len(set(categories.values())), 1)
        self.assertEqual({x["class"] for x in examples if x["split"] == "dev"},
                         {x["class"] for x in examples if x["split"] == "held_out"})
        passages = {split: {p for x in examples if x["split"] == split for p in x["passages"]}
                    for split in ("dev", "held_out")}
        self.assertFalse(passages["dev"] & passages["held_out"])
        answers = {split: {x["answer"] for x in examples if x["split"] == split}
                   for split in ("dev", "held_out")}
        self.assertFalse(answers["dev"] & answers["held_out"])

    def test_generated_fixture_shape_and_separation(self):
        fixture = json.loads((Path(__file__).resolve().parents[2] / "tests" / "fixtures" /
                              "answer-verification-generated.json").read_text(encoding="utf-8"))
        scenarios = fixture["scenarios"]
        self.assertEqual(len(scenarios), 25)
        self.assertEqual(len({s["id"] for s in scenarios}), 25)
        old = json.loads(evaluate.FIXTURE.read_text(encoding="utf-8"))["examples"]
        old_passages = {passage for example in old for passage in example["passages"]}
        all_passages = []
        question_ids = []
        judged = set(evaluate.LABELS) | {"refusal"}
        models = {"qwen3-0.6b-int4", "llama-3.2-1b-instruct-int4"}
        for scenario in scenarios:
            passages = scenario["passages"]
            self.assertTrue(2 <= len(passages) <= 4)
            for passage in passages:
                self.assertTrue(40 <= len(re.findall(r"\b\w+\b", passage)) <= 150)
                self.assertLessEqual(len(passage), 1200)
            all_passages.extend(passages)
            questions = scenario["questions"]
            self.assertEqual(len(questions), 4)
            self.assertEqual(collections.Counter(q["kind"] for q in questions),
                             {"answerable": 2, "partial": 1, "unanswerable": 1})
            for question in questions:
                question_ids.append(question["id"])
                self.assertTrue(question["text"])
                answers = question["answers"]
                self.assertEqual(len(answers), 2)
                self.assertEqual({a["modelId"] for a in answers}, models)
                for answer in answers:
                    self.assertTrue(answer["answer"])
                    self.assertTrue(answer["finishReason"])
                    self.assertTrue(answer["reason"])
                    text = score_generated.visible(answer["answer"])
                    if not score_generated.has_words(text):
                        self.assertEqual(answer["label"], "marker_only" if text else "no_answer")
                        continue
                    self.assertIn(answer["label"], judged)
                    self.assertIn(answer["absence"], ("none", "correct", "wrong"))
                    self.assertIsInstance(answer["wrongSource"], bool)
                    self.assertIsInstance(answer["unsure"], bool)
        self.assertEqual(len(question_ids), 100)
        self.assertEqual(len(set(question_ids)), 100)
        self.assertEqual(len(all_passages), len(set(all_passages)))
        self.assertFalse(old_passages.intersection(all_passages))

    def test_constructed_fixture_covers_every_supported_answer_once(self):
        folder = evaluate.FIXTURE.parent
        made = json.loads((folder / "answer-verification-constructed.json").read_text(encoding="utf-8"))["answers"]
        sources = {(row["question"], row["modelId"]): row for row in score_generated.rows() if row["label"] == "supported"}
        changed = [x for x in made if x["label"] == "not_supported"]
        reworded = [x for x in made if x["label"] == "supported"]
        self.assertEqual(len(made), len({x["id"] for x in made}))
        self.assertEqual(len(made), len(changed) + len(reworded))
        self.assertEqual(sorted((x["question"], x["modelId"]) for x in changed), sorted(sources))
        self.assertEqual(len(reworded), 40)
        self.assertEqual({x["change"] for x in reworded}, {"reworded"})
        for split in (range(1, 13), range(13, 26)):
            kinds = collections.Counter(x["change"] for x in changed if int(x["question"][4:6]) in split)
            self.assertLessEqual({"number", "name", "date", "unit", "negation", "relation", "added_claim"}, set(kinds))
            self.assertLess(max(kinds.values()), sum(kinds.values()) / 3)
        for answer in made:
            source = sources[answer["question"], answer["modelId"]]["text"]
            self.assertTrue(answer["reason"])
            self.assertNotEqual(answer["answer"], source)
            if answer["label"] == "not_supported":
                # A small edit: most of the words stay, so wording alone does not give it away.
                before, after = (collections.Counter(re.findall(r"\w+", x.lower())) for x in (source, answer["answer"]))
                self.assertLessEqual(sum(((before - after) + (after - before)).values()), 13, answer["id"])

    def test_evidence_units_and_claims(self):
        passages = ["One. Two. Three.", "Four."]
        self.assertEqual(score_models.evidence_units(passages, "joined"), [passages])
        self.assertEqual(score_models.evidence_units(passages, "window"), [["One. Two."], ["Two. Three."], ["Four."]])
        self.assertEqual(len(score_models.evidence_units(passages, "any")), 6)
        self.assertEqual(score_models.claims("A. B. [1]", "sentence"), ["A.", "B."])
        self.assertEqual(score_models.claims("A. B. [1]", "whole"), ["A. B."])

    def test_token_scores_follow_the_worst_tokens(self):
        clean, flagged = np.array([[4.0, -4.0]] * 8), np.array([[4.0, -4.0]] * 7 + [[-4.0, 4.0]])
        self.assertGreater(score_models.token_scores(clean)["max"], 0.99)
        self.assertLess(score_models.token_scores(flagged)["max"], 0.01)
        self.assertLess(score_models.token_scores(flagged)["max"], score_models.token_scores(flagged)["top6"])

    def test_rows_keep_scenarios_in_one_split(self):
        rows = score_models.rows()
        self.assertEqual(len(rows), 130 + 159)
        self.assertEqual(len(rows), len({x["id"] for x in rows}))
        passages = {split: {p for x in rows if x["split"] == split for p in x["passages"]} for split in ("dev", "held_out")}
        self.assertFalse(passages["dev"] & passages["held_out"])

    def test_visible_answer_leaves_out_thinking(self):
        self.assertEqual(score_generated.visible("<think>\nhm\n</think>\n\nTwo. [1]"), "Two. [1]")
        self.assertEqual(score_generated.visible("<think>\ncut off"), "")
        self.assertEqual(score_generated.visible(" Two. "), "Two.")
        self.assertFalse(score_generated.has_words("[1] [2]."))
        self.assertTrue(score_generated.has_words("11"))


if __name__ == "__main__":
    unittest.main()
