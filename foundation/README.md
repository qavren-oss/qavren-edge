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

## Running tests

```powershell
dotnet run --project foundation/tests/Qavren.Edge.Core.Tests/Qavren.Edge.Core.Tests.csproj -c Release -f net10.0 -p:TargetFrameworks=net10.0
```

The Sqlite tests additionally need the native library from the step above; the
`Qavren.Edge.Sqlite.Native` project copies it into every referencing project's
output directory.
