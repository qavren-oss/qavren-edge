# RAG prompt wording: the default stays

January 1, 2027 · Measured on Windows x64 with the two chat presets

**Decision: `RagPrompts.DefaultCitationsPrompt` is unchanged.** The best of the
tried wordings failed the rule that was written down before the test.

## Question

With the default prompts Llama 3.2 1B often answers with only a citation, such as
`[1]`. Can another wording stop that without making other answers worse?

## Setup

- The 100 questions of `chat/tests/fixtures/answer-verification-generated.json`:
  50 answerable, 25 partly answerable, 25 with no answer in the sources. Scenarios
  1 to 12 were for choosing a wording, 13 to 25 were held back.
- Preset settings, so sampling is on and there is no seed. The default wording was
  therefore run twice. 78 of 100 Llama answers and 81 of 100 Qwen answers differed
  between the two runs. The tables below use the second run as the default.
- Rule for the held-back questions: Llama's citation-only answers fall to a quarter
  or less, and for each model the key facts, admissions of missing information and
  cited answers fall by no more than two.
- Key facts and admissions are counted with text patterns, not by a person.

Tried citation prompts:

- **A** `Write a concise answer in words first, then cite each claim with its source number in brackets, such as [1]. Do not invent source numbers.`
- **B** `Answer in a complete sentence and cite each claim with its source number in brackets. Example: The kite is green. [1] Use only source numbers shown.`

A third wording never ran, because the PC was short of memory. A ran on Llama only.

## Results

| | Llama default | Llama A | Llama B | Qwen default | Qwen B |
|---|---:|---:|---:|---:|---:|
| **Choosing, 48 questions** | | | | | |
| Citation only | 14 | 4 | 1 | 1 | 0 |
| No text | 0 | 0 | 0 | 10 | 6 |
| Key fact, of 24 | 14 | 22 | 22 | 22 | 24 |
| Words and a citation | 17 | 21 | 23 | 18 | 31 |
| Missing answer admitted, of 12 | 4 | 5 | 9 | 11 | 9 |
| **Held back, 52 questions** | | | | | |
| Citation only | 7 | | **4** | 0 | 0 |
| No text | 0 | | 0 | 12 | 12 |
| Key fact, of 26 | 14 | | 17 | 22 | 25 |
| Words and a citation | 20 | | 35 | 15 | 30 |
| Missing answer admitted, of 13 | 7 | | 8 | 11 | **7** |

B fails twice: four citation-only answers where one was allowed, and four fewer
admissions on Qwen. One of those four is a miss of the text pattern; three fewer
still fails. In two of them Qwen made an answer up. Llama also copied the example
about the kite into two answers.

B does help Llama: over all 100 questions citation-only answers fell from 21 to 5,
and no other count got worse. An app that uses Llama can set B through
`RagOptions.CitationsPrompt`. It is not the default because the default serves both
models, and Qwen admitted a missing answer 16 times instead of 22.

The plan changed twice, each time before any held-back answer of B was read:

- After Llama's choosing runs: a citation-only answer no longer counts as a cited
  answer, and the third wording was dropped. The plan had two wordings going to Qwen.
  Only B did, with A kept as a fallback that was not needed.
- After Qwen's choosing run: the pattern for admissions accepts "cannot be determined".

## What else the runs show

The default wording over all 100 questions, first run / second run:

| | Llama | Qwen |
|---|---:|---:|
| Citation only | 23 / 21 | 1 / 1 |
| No text | 0 / 0 | 11 / 22 |
| Key fact, of 50 | 31 / 28 | 46 / 44 |
| Words and a citation | 28 / 37 | 45 / 33 |
| Missing answer admitted, of 25 | 12 / 11 | 24 / 22 |

- Asking Llama again is a weak fix: 12 questions got a citation-only answer in both
  runs.
- Qwen is the better preset for answers from sources. Its weakness is the output
  limit: in the second run all 22 answers without text stopped at 512 tokens.
- Two runs of the same wording differ by up to 12 cited answers in 100, so a limit of
  two was strict. A later test should run each wording several times.
- An example inside the prompt is risky for a 1B model.
