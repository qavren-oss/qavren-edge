# Tier 3 — the real-model lane

## Independent Nomic width study

Keep the Nomic fixture separate from MiniLM. Use a local copy of
[revision e9b6763](https://huggingface.co/nomic-ai/nomic-embed-text-v1.5/tree/e9b6763023c676ca8431644204f50c2b100d9aab)
with `onnx/model_quantized.onnx` (int8), `vocab.txt` and `tokenizer.json`.
The latter is only for independent tokenization. The script verifies all three
digests, runs locally and refuses to overwrite an existing file.
Review new vectors separately from any tokenizer or production changes.

Run from the repository root with `QAVREN_EDGE_NOMIC_MODEL_DIR` set to that
directory. The reference used Python 3.14.8, NumPy 2.4.4, tokenizers 0.23.1
and CPU onnxruntime 1.30.0. Matching the .NET runtime matters even on one CPU.

```powershell
$dir = $env:QAVREN_EDGE_NOMIC_MODEL_DIR
python embeddings/tests/Qavren.Edge.Embeddings.Tests/Tier3/nomic_reference.py $dir "$dir/nomic-reference.json"
$env:QAVREN_EDGE_TIER3 = "1"
dotnet run --project ingestion/tests/Qavren.Edge.Ingestion.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0 -- -class Qavren.Edge.Ingestion.Tests.Tier3.NomicStudyTests
```

Each text in `nomic_reference.py` runs alone, prefixed and padded to 64 tokens.
The file contains both widths for two document and two query inputs. It stays
in the local staging directory. Review SHA-256 on the Ryzen 7 5825U host was
`5c87c137a26c817e6e8ce7bb9f96eeff33127b667ab911ab426a6620607cda7d`.
The controlled .NET comparison requires cosine distance at most 0.0001
and norm within 0.00001 of one. The study isolates the underscore in both
prefixes, which 1.0.x needed to match the reference tokenizer. The shipped
preset now matches without it, and `Shipping_preset_matches_reference` checks that.
See [Plan 09](../../../../docs/superpowers/plans/2026-12-25-roadmap/09-embedding-widths.md)
for the decision and reproduction steps.

## MiniLM


- **`QAVREN_EDGE_MODEL_DIR` is what turns this tier on.** `ci.yml`'s nightly `model-tests` job sets
  it to the directory holding `onnx/model_qint8_arm64.onnx` and `vocab.txt`; a developer sets it by
  hand to opt in. Unset, `ModelAvailable.Yes` is false and all three facts skip — evaluated at
  runtime, so a skipped lane loads no model and downloads nothing.
- **Nightly, never on a PR.** The job runs on `schedule:` and manual dispatch only and is not in `ci-gate`'s `needs`.
  Every other lane — three host legs and four device lanes — takes the skip path.
- **The cache key is the model's SHA-256**, `4278337fd0ff3c68bfb6291042cad8ab363e1d9fbc43dcb499fe91c871902474`
  for the graph and `07eced375cec144d27c900241f3e339478dec958f92fddbc551f295c992038a3` for
  `vocab.txt` — not a URL and not a date, so a moved revision or a poisoned cache is a loud failure
  rather than a silent substitution. `Tier3Host` registers a `FileOnnxModelSource` over that staged
  directory and therefore never registers the Hugging Face source at all: these tests cannot
  download.
- **Regenerating `reference-vectors.json` is a PR of its own.** It is the only committed artifact
  here a reviewer cannot read, so a regeneration carries its reason in the PR body and never rides
  along with a change to the pooling, the tokenizer or a preset. `QAVREN_EDGE_WRITE_REFERENCE`
  refuses to overwrite an existing file — deleting it first is the deliberate act:

```powershell
Remove-Item "embeddings\tests\Qavren.Edge.Embeddings.Tests\Tier3\reference-vectors.json"
$env:QAVREN_EDGE_MODEL_DIR = "C:\Users\steve\AppData\Local\Temp\qedge-model"
$env:QAVREN_EDGE_WRITE_REFERENCE = "1"
dotnet run --project "embeddings\tests\Qavren.Edge.Embeddings.Tests\Qavren.Edge.Embeddings.Tests.csproj" `
  -c Release -f net10.0 -p:TargetFrameworks=net10.0 -- -class Qavren.Edge.Embeddings.Tests.Tier3.RealModelFacts
```

Stage the model into `QAVREN_EDGE_MODEL_DIR` first with the same two `curl` fetches and the same
`sha256sum -c` check `model-tests` runs, against HF revision
`1110a243fdf4706b3f48f1d95db1a4f5529b4d41`.

- **The baseline is a kernel class, not a truth.** The int8 graph's MatMuls take different
  integer kernels per CPU: AVX2 without VNNI (AMD Zen 3, this repo's development box and GitHub's
  AMD runners) saturates where AVX-512 VNNI (GitHub's Intel runners) and NEON (every Apple and
  Android target) do not. The committed baseline was generated on 2026-09-11 on an AMD Ryzen 7
  5825U; that class reproduces it to 1e-16, Apple M4 lands 6.1e-3 to 1.04e-2 away across all
  twelve sentences, and the first Intel nightly draw (run 35096205710) landed 8.3e-3 away and
  failed the original 1e-3 tolerance after six AMD draws had passed it. `CosineTolerance` is
  2e-2 for that reason, the failure message prints the whole twelve-sentence profile with the
  architecture, `ci.yml`'s `Runner CPU` step prints the model name and int8 flags of the machine
  the nightly drew, and `TheRoofPairStaysNearestNeighboursOnEveryCpu` asserts the one invariant
  no kernel class can move. A regenerated baseline records its class in `generatedOn`.
