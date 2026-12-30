# Qavren.Edge — foundation (sub-project 1)

Hosting core, MAUI lifecycle bridge, and a SQLite provider with sqlite-vec
compiled into the native library.

## Packages

| Package | TFMs | Purpose |
|---|---|---|
| `Qavren.Edge.Core` | net10.0 | `AddQavrenEdge()`, host, lifecycle hub, paths, diagnostics, exceptions |
| `Qavren.Edge.Maui` | android, ios, maccatalyst, windows | `UseQavrenEdge()`, platform lifecycle bridge, `FileSystem`-backed paths |
| `Qavren.Edge.Sqlite` | net10.0 | `AddSqlite()`, `IEdgeDatabase`, migrations, vec/FTS helpers |
| `Qavren.Edge.Sqlite.Provider` | net10.0, ios | Generated `SQLite3Provider_qedge : ISQLite3Provider` |
| `Qavren.Edge.Sqlite.Native` | net10.0, ios | Native libraries per RID, `UseSqliteNative()` |
| `Qavren.Edge.Sqlite.Native.Cipher` | net10.0, ios | SQLCipher + libtomcrypt libraries, `UseSqliteNativeCipher()` |
| `Qavren.Edge` | meta | One-line install for the common case |

Dependency direction is strictly downward: Native to Sqlite to Core, and Native
to Provider. Core never references MAUI or SQLite. Referencing both Native
packages in one app is a configuration error caught at startup.

## MAUI hosted services

`UseQavrenEdge()` removes the suite's own `EdgeHostedService` registration — the
generic-host service would block MAUI's launch path, so the platform lifecycle bridge
calls `IEdgeHost.Start()` instead. Only that one registration goes: a MAUI app's own
`IHostedService` implementations, and other libraries', are kept.

## Building the native library locally

```powershell
pwsh foundation/native/scripts/fetch-sources.ps1
pwsh foundation/native/scripts/build-windows.ps1
```

Output lands in `foundation/native/artifacts/win-x64/qedge_sqlite3.dll`. Linux,
Apple and Android have `build-linux.sh`, `build-apple.sh` and `build-android.sh`
in the same folder (what `.github/workflows/native.yml` runs; `BUILD_SHA`
defaults to `local`). See `foundation/native/README.md`.

## Online backup and restore rehearsal

With `Qavren.Edge.Sqlite` imported, use the running version of the app **before**
installing new migrations. Opening an Edge database can run startup migrations.

```csharp
// db is an IEdgeDatabase. privateDirectory already exists and is writable.
var path = Path.Combine(privateDirectory, $"{Guid.NewGuid():N}.db");
var progress = new Progress<SqliteBackupProgress>(p => ShowPages(p.PagesCopied, p.TotalPages));
var result = await db.BackupAsync(path, destinationKey, progress, ct);
```

Pass `null` for a plain source. For SQLCipher, supply a `SqliteKey` for the
destination and store it separately in secure storage. The key can differ from
the source key. Use an app-private directory on a local filesystem. Reserve
the name and its `-wal`, `-shm` and `-journal` siblings. Existing files are refused.

Only the main database of a file-backed Edge WAL connection is copied. The first
read pins the snapshot. Writers continue and the source WAL can grow until the
copy releases its reader. Allow space for the database and that growth. Free
space is checked up front and can change during the copy. Each database permits
one backup at a time and excludes key rotation during that time.

Copying runs in 64-page steps off the UI thread. Keep callbacks short and never
wait on a lifecycle transition from a callback. Sleep, stop and disposal request
cancellation. Await the task to confirm publication. Even the last progress
report precedes the final cancellation check and same-directory move. Once the
move succeeds, the result reports verified file size even if cancellation races
with publication. `EdgeBackupException` carries a SQLite result code when available.

### Rehearse before switching

1. Keep the original database and its key. Work on a separate path. Load the
   matching native provider and open a writable rehearsal copy independently
   without app startup or migrations. Use the expected backup key for SQLCipher.
   The bundled engines omit `CHECK` expressions on a read-only file. Open the
   copy with write access and set `query_only` before inspecting its schema.

   ```csharp
   var settings = new SqliteConnectionStringBuilder
   {
       DataSource = path,
       Mode = SqliteOpenMode.ReadWrite,
       Pooling = false,
       Password = destinationKey?.ToConnectionStringPassword() ?? string.Empty,
   };
   using var copy = new SqliteConnection(settings.ToString());
   copy.Open();
   if (SQLitePCL.raw.sqlite3_db_readonly(copy.Handle, "main") != 0)
       throw new InvalidOperationException("Full verification requires a writable copy.");
   await copy.ExecuteAsync("PRAGMA query_only=ON", cancellationToken: ct);
   var integrity = await copy.ScalarAsync<string>("PRAGMA integrity_check", cancellationToken: ct);
   var version = await copy.ScalarAsync<long>("PRAGMA user_version", cancellationToken: ct);
   ```

2. Require `ok`, the expected migration version and matching `sqlite_schema`.
   Backup checks these before publication. Also compare known rows, FTS matches
   and nearest neighbours with expectations for the snapshot. Check the app
   version, embedding model and any external files separately.
3. Close the rehearsal connection. Stop the app and all writers before selecting
   the restored path and key for a coordinated restart. Retain the original until
   the restarted app passes the same checks. Never replace an open database.

Process death may leave `.qedge-backup-<32 hex digits>.partial` and its SQLite
sidecars. Treat them as sensitive and incomplete. Remove only a confirmed
abandoned set in your private directory after all possible owners have stopped.
Age alone cannot establish that a copy is idle. Backups never sweep or compact.

## Running tests

```powershell
dotnet run --project foundation/tests/Qavren.Edge.Core.Tests/Qavren.Edge.Core.Tests.csproj -c Release -f net10.0 -p:TargetFrameworks=net10.0
```

The Sqlite tests additionally need the native library from the step above; the
`Qavren.Edge.Sqlite.Native` project copies it into every referencing project's
output directory.
