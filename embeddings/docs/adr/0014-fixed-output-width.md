# 14. Fix the output width at generator registration

Date: 2026-12-27

## Status

Accepted for the evaluation contract. Smaller production widths remain conditional.

## Context

The [SP2 design](https://github.com/qavren-oss/qavren-edge/blob/main/embeddings/docs/superpowers/specs/2026-09-11-sp2-embeddings-vectorstore-design.md)
excluded Matryoshka truncation. VectorData can omit generation options and
SQLite fixes vector width when creating a collection. A per-query choice
could silently select an incompatible document space.

## Decision

Bind one immutable output width to a registered generator, its query sibling
and its collection. Keep the preset dimension as the graph stride. Optional
per-call dimensions can only repeat the registered width. Preserve 768 for
Nomic v1.5 int8 by default and existing widths for every other preset.

The [pinned model card](https://huggingface.co/nomic-ai/nomic-embed-text-v1.5/blob/e9b6763023c676ca8431644204f50c2b100d9aab/README.md)
reports 768, 512, 256, 128 and 64 dimensions. Its local example selects
512, the sole candidate here. Apply the document or query prefix before
tokenization. Average unmasked tokens, including special tokens, with the
count clamped to at least `1e-9`. Apply [layer normalization](https://docs.pytorch.org/docs/2.9/generated/torch.nn.functional.layer_norm.html)
across all 768 coordinates using population variance and `1e-5` epsilon.
Keep the leading 512 coordinates, then [L2 normalize](https://docs.pytorch.org/docs/2.9/generated/torch.nn.functional.normalize.html)
with a `1e-12` norm floor. The 512-token sequence cap is independent.

## Consequences

Profiles with different widths require separate collection identities and
a staged rebuild before switching an existing index. The graph, vocabulary
and inference workload remain the same. Only the evaluation harness may
experiment with 512. The 2026-12-27 study retained the original 768-wide
preset. Its tokenizer treats underscores within task prefixes as WordPiece
continuations. The reference tokenizer splits them as punctuation. The
test-only control reproduced the independent vectors, but changing the
production tokenizer would invalidate existing vectors at either width.

Update, 2026-12-30: the production tokenizer now splits underscores like the
reference, under the new embedding revision `onnx-v2`. The shipped 768-wide
preset reproduces the independent vectors. The width decision is unchanged.
