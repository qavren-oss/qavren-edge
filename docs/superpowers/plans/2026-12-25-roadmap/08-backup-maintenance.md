# 08 · Progressive SQLite backup and separate maintenance work

**P1 · Later release.** Create a consistent, independently readable database backup with progress and cancellation. Publish only after verification. Treat reclamation of unused SQLite pages and sparsely occupied vector storage as separate engineering decisions.

## A1. Prove the provider path

- [x] Start in `foundation/tests/Qavren.Edge.Sqlite.Tests/DatabaseIntegrationTests.cs`. Create a real WAL database with committed rows still in the WAL, an FTS index and a vector collection. Save known row counts and expected searches. Run a second test in `Qavren.Edge.Sqlite.Cipher.Tests` so each native provider loads in its own process.
- [x] Exercise the SQLitePCLRaw backup init, step, remaining, page count and finish calls already present in [the generated provider](../../../../foundation/src/Qavren.Edge.Sqlite.Provider/Generated/SQLite3Provider_qedge.g.cs). Prove handle lifetime and error propagation on shipped native builds. Keep the generated file unchanged. Verify cipher compatibility with an independently keyed destination before enabling that provider.
- [x] Decide snapshot semantics using a fixture with a writer committing paired rows in a single transaction. Prefer a dedicated source read transaction pinned by its first read. Record whether writers continue, how much the WAL grows and when readers release. Include rollback-journal and in-memory sources or explicitly refuse unsupported modes before creating any file.

## A2. Expose a bounded operation

- [x] Add a companion backup service or an extension over [IEdgeDatabase](../../../../foundation/src/Qavren.Edge.Sqlite/IEdgeDatabase.cs) that leaves third-party implementations source compatible. Use the configured source connection and native provider. Accept an explicit destination, progress and cancellation. Return final size and verification outcome only after publication.
- [x] Validate that the destination is a new file in an existing writable directory. Reject the source itself, aliases, sidecar collisions and existing targets. Create an exclusive private temporary destination beside the final path. Do not use a shared pooled destination connection. Estimate free space and handle disk-full errors throughout.
- [x] Use the existing key handling in `EdgeDatabase.cs` and `SqliteKey.cs`. Require encrypted output for encrypted input. Never fall back to a plaintext file. If the provider cannot guarantee keyed backup and independent reopen, fail before writing sensitive data. Coordinate backup with rekey, database disposal and lifecycle transitions. Avoid logging paths, connection strings or keys.
- [x] Step a bounded number of pages at a time off the UI thread. Report completed and total pages when known. Check cancellation between steps and during bounded busy/locked backoff. Surface a typed failure on retry exhaustion. Release the native backup exactly once on every path. Check finish errors before considering the copy complete.

## A3. Verify, publish and rehearse recovery

The migrator stores `user_version` without a history table. Verify that version
and the actual schema. The bundled SQLite builds omit `CHECK` expressions when
opening read-only. Reopen the private copy read-write, require that access and
enable `query_only` before checking it. An invalid-row regression covers this.

- [x] Close the backup handle and destination connection. Ensure all committed destination bytes are in the main file. Reopen independently with the intended key and no automatic migrations. Check `PRAGMA integrity_check`, schema and migration history. Exercise representative FTS and vector queries in integration tests. Verify wrong-key and keyless opens fail for encrypted backups.
- [x] Close verification handles. Check cancellation one last time, then use a same-directory atomic move with no overwrite. If another writer won the name, leave its file intact. After publication report success even if a cancellation arrives concurrently. On earlier failures clean up only temporary files and sidecars owned by this operation.
- [x] Fault-inject cancellation before init, mid-copy, during retries and just before publication. Also test full disk, invalid key, finish failure, interruption by process death and a competing destination. An interrupted file may remain only under an unmistakable private temporary name. Define conservative recovery for abandoned files without deleting a live operation's files.
- [x] Document a restore rehearsal in `foundation/README.md`. Work on a separate path, open it with the expected key, validate the schema and known queries, then coordinate the application restart and path selection. Keep the original until the rehearsal passes. Automatic replacement of a running database is outside this release.

## B. Evaluate maintenance independently

- [x] Create a repeatable insert, update and delete workload at several occupancies. Record database and WAL size, free pages, vector row count, KNN latency and peak temporary storage before and after checkpointing, SQLite compaction and a fresh vector rebuild.
- [x] Use [the existing compaction limitation](../../../../embeddings/README.md) when interpreting results. For sparse vector chunks, compare a staged rebuild using [02B](02-index-migrations.md). Verify logical equality, FTS matches and KNN rankings before discarding the old collection.
- [ ] Propose a separate explicit maintenance operation only if the measurements justify it. Define exclusive access, disk headroom, cancellation boundaries, encryption and recovery first. No automatic compaction at startup or as part of backup.

[Host measurements](../../../../docs/site/benchmarks.md#sqlite-maintenance-study)
cover two runs with exact content, FTS and KNN comparisons. The fresh rebuild
uses separate scratch files. The 02B same-profile staging test retained all
52 surviving records and vectors from 512 inserts, all 26 FTS hits and the
top ten KNN keys. Two sparse vec0 chunks became one. The old reader stayed
open. These host measurements do not establish device headroom, encrypted
storage cost or sufficient benefit for a separate compaction API.

## Verification

```powershell
dotnet run --project foundation/tests/Qavren.Edge.Provider.Tests -c Release -p:TargetFrameworks=net10.0
dotnet run --project foundation/tests/Qavren.Edge.Sqlite.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
dotnet run --project foundation/tests/Qavren.Edge.Sqlite.Cipher.Tests -c Release -p:TargetFrameworks=net10.0
```

- [x] Run the plain and Cipher suites separately on Windows x64. Both native DLLs matched the packaged assets. Verify the snapshot read boundary and cancellation before publication.
- [x] Exercise plain SQLite on a physical Pixel 10 Pro XL (Android 17,
  2026-12-29). The test activity forwarded pause and resume to the
  lifecycle hub. Sleeping cancelled an 8,219-page copy before publication
  and removed its temporary files before the process was frozen.
  After thaw, a new backup pinned four rows while another connection
  committed the next pair. The 33,665,024-byte copy passed integrity,
  version 42, FTS and vector checks. Force-stopping a third copy left
  only a private partial and journal (both mode 0600) for that attempt.
  After relaunch the source had eight rows and the prior backup still
  had four. No incomplete destination appeared.
- [x] On the Mac mini, exercise both providers in separate iOS 27.3
  simulator apps. Switching apps raised the sleep event and cancelled
  each in-progress backup without a published file or temporary residue.
  A new copy retained four rows while a concurrent commit grew the
  source to six. Terminating a third copy left two private mode 0600
  temporary files. On relaunch the source held eight rows. Both prior
  copies passed integrity, version, FTS and vector checks. Cipher also
  rejected missing, incorrect and source keys on both opens.
- [ ] Repeat on the remaining physical platforms and providers, including
  Cipher with independent destination credentials. Check committed
  pairs, cancellation and private temporary files after restart.

[Roadmap and shared checks](README.md)
