# Answer-verifier measurement

## Question and recommendation

Can a small local model tell whether an answer is supported by its passages?
**No. Do not build it with any small model we could find and ship.** Six were measured, and
none came close on answers written by our own on-device chat presets, where the bar asks for
80% of correct answers recognized with at most 5% false support:

- The first model met the bar on short, hand-written examples (2026-12-31) but recognized
  17% of the correct real answers (2027-01-01).
- Five newer models, four of them made for checking generated answers, recognized 19% to 40%
  (third measurement, 2027-01-01). No threshold fixes that.

Use plain code for what it can find: empty answers and bare citation markers were more common
than unsupported answers (35 against 11 of 200). Look at this again only for a model trained on
answers like ours, or when a larger model fits the device.

## First candidate

We measured [`cross-encoder/nli-deberta-v3-xsmall`](https://huggingface.co/cross-encoder/nli-deberta-v3-xsmall)
at commit `a150876415327c80daeff35ca6f68f5ed8cf5c24`. Its model card declares
Apache-2.0. The base model is MIT. SNLI is CC-BY-SA 4.0; parts of MultiNLI are
CC-BY-SA 3.0. The card does not settle whether an app may redistribute the weights.
The project owner accepted that on 2027-01-01. This measurement distributed no model.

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

## Second measurement: real answers, 2027-01-01

[The fixture](../../../../chat/tests/fixtures/answer-verification-generated.json) has 25
new scenarios of two passages (median 89 words together) with four questions each,
answered by both chat presets through the RAG pipeline: 200 answers.

| What the preset returned | Qwen3 0.6B | Llama 3.2 1B |
|---|---:|---:|
| States a fact, all of it supported | 61 | 58 |
| States a fact, not fully supported | 4 | 7 |
| Only says it cannot answer | 23 | 12 |
| Only a citation marker such as `[1]` | 1 | 23 |
| No visible answer after the thinking text | 11 | 0 |

Labels judge the visible answer, after `</think>`. Two labelers from different vendors
worked blind and agreed on 163 of 165 answers. The other two were settled from the
passages before the verifier ran. Model, rule and threshold stayed as chosen on the
first dev set, and the scoring rules were written down before any label was seen.

| Answers that state a fact | False support, 95% Wilson CI | Supported recall, 95% Wilson CI |
|---|---:|---:|
| All | 3/11; 27.3% (9.7-56.6%) | 20/119; 16.8% (11.2-24.5%) |
| Llama 3.2 1B | 2/7 | 16/58; 27.6% (17.8-40.2%) |
| Qwen3 0.6B | 1/4 | 4/61; 6.6% (2.6-15.7%) |

It also called 5 of 35 refusals supported. Median time was 0.039 s per answer.

**Why it fails.** The evidence is longer. In the first set an answer had a median of 15.5
words of evidence. "The afternoon program begins at 14:20" scores 0.99 against the one
sentence that says so, 0.89 against its passage, and 0.003 against both passages joined.

Shorter evidence helps, but not enough. This was tried afterwards on the same answers,
so it describes them and does not prove a setting:

| Evidence per claim | False support | Supported recall |
|---|---:|---:|
| Joined passages (the measured rule) | 3/11 | 20/119; 16.8% |
| Best of joined and single passages | 4/11 | 43/119; 36.1% |
| Best of those and single sentences | 5/11 | 72/119; 60.5% |

**What this means.** Given the right passages, 119 of the 130 answers that state a fact
were fully supported. A verifier would flag many good answers to find a few bad ones.
Empty answers and bare markers were more common (35 of 200), and plain code finds those.
With only 11 unsupported answers, the false-support rate is a rough number. Retrieval was
not part of this: every question got its two passages.

## Third measurement: newer models, 2027-01-01

**Question.** Does any other small model do better on evidence of real size? We looked for
models under about 200 MB at 8 bits that read at least 1,000 tokens of English, run in ONNX
Runtime, and whose publishers declare no non-commercial terms. That does not settle their
training data, see [Licences](#licences). Five were measured. **None passed.**

**Answers used.** The 130 real answers that state a fact, plus
[159 constructed ones](../../../../chat/tests/fixtures/answer-verification-constructed.json):
each of the 119 supported answers with one change the passages do not support, and 40
supported answers in other words. They were written and read by hand before any model ran.
Scenarios 1 to 12 were used to choose settings, 13 to 25 only for the result.

**Rules, fixed before the first run.** On dev, each model chose its evidence (all passages
joined, one passage, two neighboring sentences, or the best of these), what counts as one claim
(a sentence, the whole answer, or the answer with its question), and a threshold with at most 5%
false support. Then one held-out pass. To pass: at most 5% false support and at least 80% recall,
on the real and on the constructed answers separately, within one second.

### Held-out result

| Model | 8-bit file | Real: false support | Real: recall | Changed: false support | Reworded: recall | Time |
|---|---:|---:|---:|---:|---:|---:|
| EttinX-nli-s | 77 MB | 2/5; 40.0% (11.8-76.9%) | 25/63; 39.7% (28.5-52.0%) | 3/63; 4.8% (1.6-13.1%) | 6/20; 30.0% (14.5-51.9%) | 0.44 s |
| HHEM 2.1 | 123 MB | 1/5; 20.0% (3.6-62.4%) | 20/63; 31.7% (21.6-44.0%) | 5/63; 7.9% (3.4-17.3%) | 4/20; 20.0% (8.1-41.6%) | 3.92 s |
| groundedness-guard-small | 150 MB | 2/5; 40.0% (11.8-76.9%) | 16/63; 25.4% (16.3-37.3%) | 1/63; 1.6% (0.3-8.5%) | 6/20; 30.0% (14.5-51.9%) | 0.89 s |
| TinyLettuce 68M | 77 MB | 1/5; 20.0% (3.6-62.4%) | 16/63; 25.4% (16.3-37.3%) | 12/63; 19.0% (11.2-30.4%) | 4/20; 20.0% (8.1-41.6%) | 0.95 s |
| LettuceDetect base | 170 MB | 0/5; 0.0% (0.0-43.4%) | 12/63; 19.0% (11.2-30.4%) | 5/63; 7.9% (3.4-17.3%) | 3/20; 15.0% (5.2-36.0%) | 2.04 s |

Brackets are 95% Wilson intervals. They treat answers as independent, but several come from
one scenario, so they may be too narrow. Five real unsupported answers are too few to measure
a rate; the changed answers carry that question. Even the top of every recall interval on real
answers is far below 80%.

Time is the median of five runs for three sentences against three passages of about 48 words
with four threads on the Ryzen 7 5825U. Other jobs took 4 to 15% of the processor just after
each run, and 35% after EttinX.

**A better threshold does not help.** Looking back over all 151 held-out answers together, with
the threshold picked on those same answers, no model gets past 33% recall at 5% false support. A supported answer
outscores an unsupported one 73% of the time for EttinX, 71% for HHEM, 65% for
groundedness-guard, 62% for LettuceDetect and 56% for TinyLettuce. A coin gives 50%.

**Other settings do not help either.** The settings chosen on dev could hide a better result:
four models saw at most one passage at a time, and only LettuceDetect and TinyLettuce saw the
question. So every model was scored again on the held-out answers with every setting, also all
passages joined and the question added, and with the best threshold picked on those same answers.
That is the most each could reach, not a result to expect:

| Model | All 83 supported answers | The 63 real ones |
|---|---:|---:|
| EttinX-nli-s | 37% | 40% |
| groundedness-guard-small | 31% | 32% |
| HHEM 2.1 | 27% | 29% |
| LettuceDetect base | 23% | 27% |
| TinyLettuce 68M | 19% | 21% |

**What they get wrong.** This was looked at afterwards, on EttinX. It recognized 18 of 31 plain
answers, but 7 of 32 that mention their source ("as stated in source [2]"), which our
presets often do. Removing such phrases might help; that was not tried, and 18 of 31 is still
below the bar. It also rejected answers that combine two sentences ("the 1,600-metre course starts
at 09:30", 0.003) and accepted a wrong date (0.978).

### The two best models

| | EttinX-nli-s | HHEM 2.1 |
|---|---:|---:|
| Chosen on dev | two sentences, whole answer, 0.8085 | best of all evidence, each sentence, 0.9420 |
| 8-bit / FP32 file | 77.3 / 276.0 MB | 123.5 / 438.9 MB |
| Load | 0.67 s | 0.39 s |
| Peak private memory added | 118 MiB | 229 MiB |
| FP32, real: false support, recall | 2/5, 25/63 (39.7%) | 1/5, 22/63 (34.9%) |
| FP32, constructed: false support, recall | 3/63, 6/20 | 7/63, 5/20 |
| FP32 time | 0.29 s | 0.21 s (one call: joined passages) |
| Same decision at 8 bits and FP32, held-out | 151 of 151 | 146 of 151 |
| Short curated set: false support | 0/60; 0.0% (0.0-6.0%) | 1/60; 1.7% (0.3-8.9%) |
| Short curated set: recall | 15/20; 75.0% (53.1-88.8%) | 4/20; 20.0% (8.1-41.6%) |
| Tokenizer | byte-level BPE | SentencePiece unigram |
| Microsoft.ML.Tokenizers 2.0.1 | same token IDs on 512 of 512 texts | cannot load the published file |

FP32 chose its own settings on dev, as the 8-bit file did, and had one held-out pass. For EttinX the 8-bit
file is smaller but slower than FP32 on this processor. The tokenizer test ran the .NET
package on every passage, question and answer in the two fixtures. LettuceDetect and TinyLettuce
use the same tokenizer as EttinX. For HHEM, `SentencePieceTokenizer.Create` throws an
index error on the T5 `spiece.model`. groundedness-guard uses a Gemma-style BPE, not tested.

**How the files were made.** We exported each model from its safetensors file; the export matched the
original within 0.00001 on 28 dev answers. HHEM and groundedness-guard also reproduced the
example scores on their model cards. Plain dynamic INT8 was not usable: it moved scores by 0.08
to 0.19 on average. 8-bit weights in blocks (`MatMulNBits`) moved them by 0.01 to 0.03, so those
were used. This recipe was added to the plan after the first export, before any score was compared with
a label, and chosen only by closeness to FP32. Keep this in mind for any model of this family, including the publisher's own INT8 files.

### Licences

| Model and commit | Model licence | Training data |
|---|---|---|
| [`dleemiller/EttinX-nli-s`](https://huggingface.co/dleemiller/EttinX-nli-s) `db0dfbf6` | MIT | SNLI (CC-BY-SA 4.0), MultiNLI (CC-BY 3.0, CC-BY-SA 3.0). Scores from a teacher model whose ancestor saw ANLI (CC-BY-NC 4.0) |
| [`vectara/hallucination_evaluation_model`](https://huggingface.co/vectara/hallucination_evaluation_model) `de9a5e6b` | Apache-2.0 | not published |
| [`Tamarillo/groundedness-guard-small`](https://huggingface.co/Tamarillo/groundedness-guard-small) `29d8ca94` | Apache-2.0 | RAGTruth (MIT), MiniCheck synthetic (MIT), WANLI and PsiloQA (CC-BY 4.0), MultiNLI, two synthetic sets (Apache-2.0) |
| [`KRLabsOrg/tinylettuce-ettin-68m-en`](https://huggingface.co/KRLabsOrg/tinylettuce-ettin-68m-en) `b4600806` | MIT | RAGTruth (MIT) |
| [`KRLabsOrg/lettucedect-base-modernbert-en-v1`](https://huggingface.co/KRLabsOrg/lettucedect-base-modernbert-en-v1) `bbd77832` | MIT | RAGTruth (MIT) |

RAGTruth is published as MIT but contains MS MARCO passages, and
[their terms](https://microsoft.github.io/msmarco/) say "non-commercial research purposes only".
That would need the owner's decision before shipping any of the last three. None passed, so
it is open and not urgent. Full commits and SHA-256 values are in
[`score_models.py`](../../../../chat/tools/verifier-eval/score_models.py) and
[`models.sha256.json`](../../../../chat/tools/verifier-eval/models.sha256.json).

Left out before measuring:

| Model | Reason |
|---|---|
| `tasksource` long-document, ModernBERT and UltraBERT NLI | trained on ANLI, CC-BY-NC 4.0 |
| FineCat NLI v2, ModernCE, ModernBERT zero-shot v2.0 | trained on ANLI, or start from a model that was |
| MiniCheck RoBERTa, DeBERTa and Flan-T5 large | pickle files only; over 200 MB; RoBERTa reads 512 tokens |
| LettuceDetect v2, groundedness-guard-base | 308 million parameters, over 200 MB at 8 bits |
| groundedness-guard-tiny-en | its own card scores it below the small version on every shared test |

**Not checked:** the Mac mini and phones, because no model passed; other languages; real
user questions; passages that do not contain the answer because retrieval missed; removing source
phrases before scoring; training a model on our own kind of answers.

**Labels.** One agent wrote and judged the constructed answers. A model from another vendor then
read all 159 and found no label that is clearly wrong. It questioned three real answers
labeled supported (`gen-13-q4` Llama, `gen-15-q2` Qwen, `gen-24-q3` Qwen). They stay, because
changing labels after the scores are known is not fair. With all three flipped, EttinX recognizes
25 of 60 (42%) and LettuceDetect accepts 1 of 8 unsupported answers instead of 0 of 5.

## First measurement: method and fixed bar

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

## First measurement: results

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

Not measured: phones, other languages, questions from real users, tokenizer compatibility
with this model in .NET, or the effect of different processors and runtime versions.
