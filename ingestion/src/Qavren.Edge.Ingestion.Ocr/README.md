# Qavren.Edge.Ingestion.Ocr

OS-native optical character recognition (`IOcrTextRecognizer`) and scanned-PDF page rasterization
(`IPdfPageRasterizer`) for `Qavren.Edge.Ingestion` and `Qavren.Edge.Ingestion.Pdf`, with zero third-party
NuGet dependencies.

```sh
dotnet add package Qavren.Edge.Ingestion.Ocr
```

```csharp
using Qavren.Edge.Ingestion;
using Qavren.Edge.Ingestion.Ocr;
using Qavren.Edge.Ingestion.Pdf;

builder.UseQavrenEdge(edge => edge
    .UseSqliteNative()
    .AddSqlite(o => o.DatabaseName = "vault.db")
    .AddOnnxEmbeddings()
    .AddVectorStore()
    .AddIngestion(migrationVersion: 10)
    .AddOnnxIngestion()
    .AddPlatformOcr()
    .AddImageOcrExtractor()
    .AddPdfExtractor(o => o.OcrMode = PdfOcrMode.ScannedPages));
```

## Platform support

| Target | Built-in `IOcrTextRecognizer` | Built-in `IPdfPageRasterizer` |
|---|---|---|
| `net10.0-ios` / `net10.0-maccatalyst` (15.1+) | Apple Vision (`VNRecognizeTextRequest`) | CoreGraphics (`CGPDFDocument`) |
| `net10.0-windows10.0.19041.0` | `Windows.Media.Ocr.OcrEngine` | `Windows.Data.Pdf.PdfDocument` |
| `net10.0-android` (API 24+) | App-supplied via `UseOcrRecognizer(...)` (for example bundled ML Kit) | `Android.Graphics.Pdf.PdfRenderer` |

`PdfRenderer` reads only from a file, so on Android each rendered page copies the PDF, unencrypted, into
the app's private cache directory. The copy is deleted as soon as the renderer has opened it.
