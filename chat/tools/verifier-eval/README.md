# Answer-verifier measurement

From the repository root, create a Python virtual environment under `artifacts`,
install `chat/tools/verifier-eval/requirements.txt`, and run:

```powershell
artifacts\verifier-venv\Scripts\python.exe chat\tools\verifier-eval\evaluate.py
```

The command downloads only pinned model and tokenizer assets, verifies their hashes,
then tunes on dev and evaluates the held-out examples. It prints progress and tables;
model files and intermediate output stay under `artifacts`.
