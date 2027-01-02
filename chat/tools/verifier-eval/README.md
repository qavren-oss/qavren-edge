# Answer-verifier measurement

From the repository root, create a Python virtual environment under `artifacts`,
install `chat/tools/verifier-eval/requirements.txt`, and run:

```powershell
artifacts\verifier-venv\Scripts\python.exe chat\tools\verifier-eval\evaluate.py
```

The command downloads only pinned model and tokenizer assets, verifies their hashes,
then tunes on dev and evaluates the held-out examples. It prints progress and tables;
model files and intermediate output stay under `artifacts`.

`score_generated.py` in the same folder scores the real on-device answers in
`answer-verification-generated.json` with the settings found above. It tunes nothing.

`score_models.py` compares five newer models on those answers and on the hand-written ones in
`answer-verification-constructed.json`. It has its own environment, pins each model and its
SHA-256 (`models.sha256.json`), and gives each model file one held-out pass.

```powershell
uv venv artifacts\verifier-models\venv --python 3.13
uv pip install --python artifacts\verifier-models\venv\Scripts\python.exe -r chat\tools\verifier-eval\requirements-models.txt
$python = 'artifacts\verifier-models\venv\Scripts\python.exe'
foreach ($stage in 'prepare', 'dev', 'held_out', 'bench') { & $python chat\tools\verifier-eval\score_models.py $stage tinylettuce-68m }
& $python chat\tools\verifier-eval\score_models.py report
```

To generate new answers (not labels), run the presets separately from the repository root.
The generator verifies the pinned files, appends each answer to `artifacts\verifier-eval-generated\answers.jsonl`, and resumes completed inputs.
The warning override keeps NU1903 visible but nonfatal for the current SDK's ILCompiler dependency.

```powershell
New-Item -ItemType Directory -Force artifacts\verifier-eval\tools\generate; Copy-Item chat\tools\verifier-eval\generate\generate.cs artifacts\verifier-eval\tools\generate\generate.cs
dotnet run --file artifacts\verifier-eval\tools\generate\generate.cs -p:TargetFrameworks=net10.0 -p:WarningsNotAsErrors=NU1903 -- (Get-Location).Path qwen 25
dotnet run --file artifacts\verifier-eval\tools\generate\generate.cs -p:TargetFrameworks=net10.0 -p:WarningsNotAsErrors=NU1903 -- (Get-Location).Path llama 25
```
