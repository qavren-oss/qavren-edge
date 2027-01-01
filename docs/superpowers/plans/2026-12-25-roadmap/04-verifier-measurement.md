# Answer-verifier measurement

## Question and recommendation

Can a small local model tell whether an answer is supported by its passages?
**Measure more first.** The INT8 results meet the fixed bar, but the sample is small
and artificial. Before building an interface, test answers written by a real
on-device model against the passages it was shown.

## Candidate

We measured [`cross-encoder/nli-deberta-v3-xsmall`](https://huggingface.co/cross-encoder/nli-deberta-v3-xsmall)
at commit `a150876415327c80daeff35ca6f68f5ed8cf5c24`. Its model card declares
Apache-2.0. The base model is MIT. SNLI is CC-BY-SA 4.0; parts of MultiNLI are
CC-BY-SA 3.0. Whether an app may redistribute the weights remains an open licensing
question; the card does not settle it. This measurement distributed no model.

The inspected [`-c` alternative](https://huggingface.co/MoritzLaurer/deberta-v3-base-zeroshot-v2.0-c)
also uses MultiNLI and is a binary classifier, not the requested three-way NLI.
No qualifying, share-alike-free alternative was established.
Microsoft.ML.Tokenizers 2.0.1 includes SentencePiece unigram, not tested with this model.

| Asset at pinned commit | Bytes | SHA-256 |
|---|---:|---|
| `onnx/model_quint8_avx2.onnx` | 87,377,068 | `21b14751a95520953bfcc607ceeb617de7cbeaeb6d60f4c8966716c743985337` |
| `onnx/model.onnx` | 284,200,859 | `7105da41f625c42eca24e9465ec99150d02a80e644659d7a1daa93a6357155d4` |
| `tokenizer.json` | 8,656,624 | `5124ef2ead1a10a717703bc436de7f353da76d6340e4587719b42b1693707964` |

The ONNX hashes match the pinned Hugging Face LFS metadata. The tokenizer is a
Git blob, not LFS; its pinned Git object ID and recorded SHA-256 were verified.
INT8 and the tokenizer fit the size goal; FP32 is a comparison, not a shipping file.
The test used Python 3.14.8 and ONNX Runtime 1.30.0.

## Method and fixed bar

[The fixture](../../../../chat/tests/fixtures/answer-verification.json) has 160
repo-authored pairs: 80 dev and 80 held-out, with 20 per label in each split.
Each scenario has four labeled answer variants, all kept in the same split; no
passage or answer text is shared between splits. The same author wrote the new
passages and answers and judged all labels; none changed after inference. A later
independent review read all 160 pairs and agreed with every supported or not-supported
judgement. One finer label is debatable: `av-10-insufficient_evidence` ("must" where the
passage says "may") could be called contradicted. It is a dev pair and not supported
either way, so no result changes. Cases include
numbers, units, dates, negation, modality, swapped names, multi-passage support,
tables, superseded versions, long passages and multi-sentence answers.

The [script](../../../../chat/tools/verifier-eval/README.md) scores every answer
sentence against every passage and their join. On dev only, it chooses among
individual, joined and either-passage aggregation and tunes the entailment
threshold for maximum supported recall with at most 5% false support.
It tunes the word-overlap baseline the same way. The marker baseline accepts
every answer because each has a valid marker. Each model variant had one
held-out pass. INT8 and FP32 both selected joined passages; their dev thresholds
were 0.207282 and 0.125629 respectively. The overlap threshold exceeded 1, so it
rejected every answer. The script caches held-out results to prevent a second pass;
scenario and word-overlap reporting was added afterwards, without rerunning inference.

The fixed bar: at most 5% false support, at least 80% supported recall, and at most
one second for three sentences against three passages with four threads.

## Results

| Method | False support / not-supported, 95% Wilson CI | Supported recall, 95% Wilson CI |
|---|---:|---:|
| Valid marker | 60/60; 100.0% (94.0-100.0%) | 20/20; 100.0% (83.9-100.0%) |
| Word overlap | 0/60; 0.0% (0.0-6.0%) | 0/20; 0.0% (0.0-16.1%) |
| INT8 | 2/60; 3.3% (0.9-11.4%) | 18/20; 90.0% (69.9-97.2%) |
| FP32 | 2/60; 3.3% (0.9-11.4%) | 18/20; 90.0% (69.9-97.2%) |

The INT8 point estimates meet the bar. The nominal intervals allow a false-support
rate above 5% and recall below 80%; they do not prove the bar. The intervals
assume independent pairs, but the 80 held-out pairs come from 20 scenarios with
four variants each, so they may be too narrow. Both model variants judged all four
answers correctly in 16/20 scenarios. The two false supports fell in two scenarios,
and the two missed supported answers fell in two other scenarios.

| Label | Dev word share | Held-out word share | Marker accepted | Overlap accepted | INT8 accepted | FP32 accepted |
|---|---:|---:|---:|---:|---:|---:|
| supported | 145/172; 84.3% | 143/162; 88.3% | 20/20 | 0/20 | 18/20 | 18/20 |
| contradicted | 138/170; 81.2% | 129/164; 78.7% | 20/20 | 0/20 | 1/20 | 1/20 |
| partially supported | 142/219; 64.8% | 143/229; 62.4% | 20/20 | 0/20 | 1/20 | 1/20 |
| insufficient evidence | 48/100; 48.0% | 43/108; 39.8% | 20/20 | 0/20 | 0/20 | 0/20 |

Word share is the fraction of answer words in the passages, pooled by label;
matching ignores case and markers but includes common words. Supported answers
closely repeat the passages; insufficient-evidence
answers are short claims about absent information. Real generated answers may
paraphrase, combine or shorten evidence, making this set easier than actual use.

| Hard-case class | Count | Marker errors | Overlap errors | INT8 errors | FP32 errors |
|---|---:|---:|---:|---:|---:|
| date | 8 | 6 | 2 | 1 | 1 |
| long, multi-sentence | 8 | 6 | 2 | 1 | 1 |
| modality | 8 | 6 | 2 | 0 | 0 |
| multi-passage | 8 | 6 | 2 | 1 | 1 |
| negation | 8 | 6 | 2 | 0 | 0 |
| number | 8 | 6 | 2 | 0 | 0 |
| swapped names | 8 | 6 | 2 | 0 | 0 |
| table | 8 | 6 | 2 | 1 | 1 |
| unit | 8 | 6 | 2 | 0 | 0 |
| version | 8 | 6 | 2 | 0 | 0 |

| Variant | Load | Median 3x3 latency | Calls/s | Peak private delta | Peak working-set delta |
|---|---:|---:|---:|---:|---:|
| INT8 | 1.422 s | 0.132 s | 59.07 | 359.1 MiB | 358.5 MiB |
| FP32 | 1.828 s | 0.127 s | 53.61 | 626.6 MiB | 572.0 MiB |

The three timing samples include tokenization and 12 model calls. The machine was
an AMD Ryzen 7 5825U; this was not an isolated benchmark. Peak process memory is
above a separate empty Python process with the same imports, and includes Python
and tokenizer overhead as well as native allocations. Neither variant truncated
an input. INT8 and FP32 made the same held-out decisions, but their absolute
entailment-probability difference under the same aggregation averaged 0.010544
and reached 0.161967.

Both variants made the same four mistakes:

| Pair | Mistake |
|---|---|
| `av-26-supported` | False rejection: the first rehearsal date was stated. |
| `av-33-partially_supported` | False support: the kit location followed from both passages, but its contents were not listed. |
| `av-35-contradicted` | False support: the table says the lantern is ready, not waiting. |
| `av-39-supported` | False rejection: all three claims were stated in the long notice. |

The INT8 file measured is the publisher's build for x64 processors with AVX2. Phones
would need its ARM64 build, a different file whose scores can differ, so measure that one
before choosing a threshold.

Not measured: phones, other languages, real user answers, tokenizer compatibility
with this model in .NET, or the effect of different processors and runtime versions.
