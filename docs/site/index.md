---
_layout: landing
title: On-device data and AI for .NET
---

# On-device data and AI for .NET MAUI and .NET 10

On-device data and AI for .NET MAUI and .NET 10: SQLite with `sqlite-vec`,
ONNX Runtime embeddings, a `Microsoft.Extensions.VectorData` store, document
ingestion, and local chat with retrieval-augmented generation. Everything runs
in-process on the device. The embedding and chat APIs work with local models.
Each has its own [explicit download approval](getting-started.md#upgrading-from-first-use-downloads).
Low-level ONNX registrations have a separate `LocalOnly` setting.

## Install

```
dotnet add package Qavren.Edge          # hosting core + SQLite + the native library
dotnet add package Qavren.Edge.Maui     # MAUI lifecycle bridge and app paths
```

Then add what you use: `Qavren.Edge.Embeddings.Onnx`, `Qavren.Edge.VectorData`,
`Qavren.Edge.Ingestion` (with `.Onnx`, `.Pdf`, `.OpenXml`, `.Rag`, `.DataIngestion`), `Qavren.Edge.Chat.Onnx`,
`Qavren.Edge.Rag`. Every package is MIT except that `Qavren.Edge.Ingestion.Pdf`
depends on PdfPig (Apache-2.0), which is why PDF support is a separate package.
`Qavren.Edge.Ingestion.DataIngestion` is prerelease only regardless of the
suite's own version — for suite version `X.Y.Z`, add it with `--version X.Y.Z-preview`.

## Where to go

- [Getting started](getting-started.md): the whole stack composed once, then
  index, search and ask.
- [Upgrading](upgrading.md): package combinations, explicit model provisioning,
  rebuilding pre-identity indexes and rollback boundaries.
- Guides: [hosting core and SQLite](../../foundation/README.md),
  [embeddings and the vector store](../../embeddings/README.md),
  [ingestion](../../ingestion/README.md), [chat and RAG](../../chat/README.md).
- [Error codes](../../foundation/docs/errors.md): every `EdgeException` carries
  a numbered code and a remediation.
- [API reference](api/index.md) for every package, and the
  [MAUI package](api-maui/index.md).
- Decisions: the architecture decision records for each area, in the sidebar.

## Supported platforms

Managed-only packages (`Qavren.Edge.Core`, `Qavren.Edge.Sqlite`, `Qavren.Edge.VectorData`,
`Qavren.Edge.Ingestion` with external generators, `Qavren.Edge.Ingestion.Rag` and `Qavren.Edge.Rag`) target `net10.0`.
Platform minimums come from the native libraries your app adopts:

| Adopting | Android | iOS / Mac Catalyst | Desktop .NET 10 RIDs |
|---|---|---|---|
| SQLite and hosting (`Qavren.Edge`, `Qavren.Edge.Maui`) | API 21 (`arm64-v8a`, `x86_64`, `armeabi-v7a`) | 15.0 | `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64` |
| + ONNX embeddings (`Qavren.Edge.Onnx`, `Embeddings.Onnx`, `Ingestion.Onnx`) | API 24 (`arm64-v8a`, `x86_64`, `armeabi-v7a`) | 15.1 | `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-arm64` (`osx-x64` fails at startup with 5006) |
| + ONNX chat (`Qavren.Edge.Chat.Onnx`) | API 24 (`arm64-v8a`, `x86_64` only; `armeabi-v7a` fails at startup with 7004) | 15.4 | `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-arm64` |

`Qavren.Edge.Maui` targets `net10.0-android`, `net10.0-ios`, `net10.0-maccatalyst` and
`net10.0-windows10.0.19041.0`. Intel macOS (`osx-x64`) has native SQLite (`sqlite-vec` and
SQLCipher) but no ONNX Runtime native library; Android `armeabi-v7a` has native SQLite and ONNX
embeddings, while ONNX Runtime GenAI ships `arm64-v8a` and `x86_64` only. Source, issues and
releases: [github.com/qavren-oss/qavren-edge](https://github.com/qavren-oss/qavren-edge).
