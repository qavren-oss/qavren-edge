import collections
import json
import unittest

import evaluate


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


if __name__ == "__main__":
    unittest.main()
