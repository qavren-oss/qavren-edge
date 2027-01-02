using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Testing;
using Qavren.Edge.Ingestion.Pdf;
using Qavren.Edge.Sqlite;
using Xunit;

namespace Qavren.Edge.Ingestion.Extractors.Tests;

public class OcrExtractorTests
{
    private static readonly byte[] MinimalPng =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
    ];

    [Fact]
    public async Task ImageTextExtractorExtractsNormalizedBlocksAndStampsPageOne()
    {
        var ct = TestContext.Current.CancellationToken;
        var recognizer = new FakeOcrRecognizer("fake-ocr", 2, "Ferritin: 11 ng/mL\r\n\r\nANA: 1:320 speckled", "lang=en");
        var extractor = new ImageTextExtractor(recognizer);

        Assert.Equal("image-ocr", extractor.Id);
        Assert.Equal(1, extractor.Version);
        Assert.Equal("ocr=fake-ocr:2:lang=en", extractor.RecipeSettings);

        var item = new DocumentSourceItem(
            "lab-photo.png",
            IngestionMediaTypes.FromExtension("lab-photo.png"),
            _ => ValueTask.FromResult<Stream>(new MemoryStream(MinimalPng, writable: false)),
            Path: "lab-photo.png");

        var context = new ExtractionContext("camera", "chunks", 10 * 1024 * 1024, new ExtractionOptions(), new FakeLogger());
        var doc = await extractor.ExtractAsync(item, context, ct);

        Assert.True(doc.HasTextLayer);
        Assert.Equal(1, doc.PageCount);
        Assert.Equal(IngestionMediaTypes.Png, doc.MediaType);
        Assert.Equal("Ferritin: 11 ng/mL\n\nANA: 1:320 speckled", doc.Text);
        Assert.Equal(2, doc.Blocks.Count);
        Assert.All(doc.Blocks, b => Assert.Equal(1, b.PageNumber));
        Assert.Equal("Ferritin: 11 ng/mL", TestHarness.Slice(doc, doc.Blocks[0]));
        Assert.Equal("ANA: 1:320 speckled", TestHarness.Slice(doc, doc.Blocks[1]));
    }

    [Fact]
    public async Task ImageTextExtractorEnforcesMaxDocumentBytes()
    {
        var ct = TestContext.Current.CancellationToken;
        var extractor = new ImageTextExtractor(new FakeOcrRecognizer("fake-ocr", 1, "ignored"));
        var item = new DocumentSourceItem(
            "huge.jpg",
            IngestionMediaTypes.Jpeg,
            _ => ValueTask.FromResult<Stream>(new MemoryStream(new byte[256], writable: false)));

        var context = new ExtractionContext("camera", "chunks", MaxDocumentBytes: 64, new ExtractionOptions(), new FakeLogger());
        var ex = await Assert.ThrowsAsync<EdgeExtractionException>(
            () => extractor.ExtractAsync(item, context, ct).AsTask());

        Assert.Equal(EdgeErrorCode.IngestionDocumentTooLarge, ex.Code);
    }

    [Fact]
    public void AddImageOcrExtractorWithoutRecognizerFailsWithSixZeroZeroFive()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddQavrenEdge(edge => edge
            .AddSqlite(o => o.DatabaseName = "ocr-missing.db")
            .AddIngestion(1)
            .AddImageOcrExtractor());

        using var provider = services.BuildServiceProvider();
        var ex = Assert.Throws<EdgeConfigurationException>(() => provider.GetRequiredService<IDocumentExtractorRegistry>());
        Assert.Equal(EdgeErrorCode.IngestionOptionsInvalid, ex.Code);
    }

    [Fact]
    public void AddImageOcrExtractorIsIdempotentAndResolvesImageFormats()
    {
        var recognizer = new FakeOcrRecognizer("vision", 1, "text");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddQavrenEdge(edge => edge
            .AddSqlite(o => o.DatabaseName = "ocr-reg.db")
            .AddImageOcrExtractor()
            .AddImageOcrExtractor()
            .UseOcrRecognizer(recognizer)
            .AddIngestion(1));

        using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<IDocumentExtractorRegistry>();
        Assert.Equal("image-ocr:1, text:1, markdown:1", registry.Describe());

        var heic = new DocumentSourceItem(
            "scan.heic",
            IngestionMediaTypes.FromExtension("scan.heic"),
            _ => ValueTask.FromResult(Stream.Null),
            Path: "scan.heic");
        Assert.True(registry.TryResolve(heic, out var resolved));
        Assert.IsType<ImageTextExtractor>(resolved);
    }

    [Fact]
    public void DefaultPdfExtractorKeepsNullRecipeSettings()
    {
        var pdf = new PdfTextExtractor();
        Assert.Null(pdf.RecipeSettings);
    }

    [Fact]
    public void PdfOcrModeScannedPagesWithoutRecognizerThrowsSixZeroZeroFive()
    {
        var ex = Assert.Throws<EdgeConfigurationException>(
            () => new PdfTextExtractor(new PdfExtractorOptions { OcrMode = PdfOcrMode.ScannedPages }, ocrRecognizer: null));
        Assert.Equal(EdgeErrorCode.IngestionOptionsInvalid, ex.Code);
    }

    [Fact]
    public async Task ScannedPdfRecoversTextThroughEmbeddedImageOrRasterizerAndPreservesStreamPosition()
    {
        var ct = TestContext.Current.CancellationToken;
        var recognizer = new FakeOcrRecognizer("fake-ocr", 1, "Quest Diagnostics TSH 2.4 mIU/L");
        var rasterizer = new PositionShiftingRasterizer();
        var extractor = new PdfTextExtractor(
            new PdfExtractorOptions { OcrMode = PdfOcrMode.ScannedPages, MaxOcrPixelDimension = 1600 },
            recognizer,
            rasterizer);

        Assert.Equal("ocr=fake-ocr:1;raster=fake-raster:1@1600", extractor.RecipeSettings);

        var context = new ExtractionContext("records", "chunks", 10 * 1024 * 1024, new ExtractionOptions(), new FakeLogger());
        var doc = await extractor.ExtractAsync(FixtureCorpus.Item("pdf/no-text-layer.pdf"), context, ct);

        Assert.True(doc.HasTextLayer);
        Assert.Equal(1, doc.PageCount);
        Assert.Contains("Quest Diagnostics TSH 2.4 mIU/L", doc.Text, StringComparison.Ordinal);
        var block = Assert.Single(doc.Blocks);
        Assert.Equal(1, block.PageNumber);
    }

    private sealed class FakeOcrRecognizer(string id, int version, string text, string? settings = null) : IOcrTextRecognizer
    {
        public string Id => id;
        public int Version => version;
        public string? RecipeSettings => settings;

        public ValueTask<string> RecognizeAsync(Stream imageStream, string mediaType, CancellationToken cancellationToken)
        {
            Assert.True(imageStream.CanRead);
            return ValueTask.FromResult(text);
        }
    }

    private sealed class PositionShiftingRasterizer : IPdfPageRasterizer
    {
        public string Id => "fake-raster";
        public int Version => 1;

        public async ValueTask<bool> TryRenderPagePngAsync(
            Stream pdfStream, int pageNumber, int maxPixelDimension, Stream destinationPng, CancellationToken cancellationToken)
        {
            pdfStream.Seek(0, SeekOrigin.End);
            await destinationPng.WriteAsync(MinimalPng, cancellationToken).ConfigureAwait(false);
            return true;
        }
    }
}
