using Qavren.Edge.VectorData;
using MEVD = Microsoft.Extensions.VectorData;

namespace Qavren.Edge.Ingestion;

/// <summary>
/// Everything <c>AddIngestion</c> is configured with. Every default here is stated in the plan's
/// "Defaults that change behaviour" heading and asserted by <c>OptionsDefaultsTests</c>.
/// </summary>
/// <remarks>
/// The four <c>FtsMerge*</c> members spec 11 declares are ABSENT (plan adjustment 2): SP3's
/// collection goes through SP2's own <c>AddVectorCollectionMigration</c>, which enters it in
/// <c>EdgeVectorCollectionRegistry</c>, so SP2's bounded FTS5 merge already covers this sidecar
/// and a second merge would be a duplicate. Event id 926 is a matching gap.
/// </remarks>
public sealed class IngestionOptions
{
    internal IngestionOptions ForGeneration(string physical, ChunkModelProfile model)
    {
        var options = (IngestionOptions)MemberwiseClone();
        options.CollectionName = physical;
        options.Model = model;
        options.Dimensions = model.Dimensions;
        return options;
    }

    /// <summary>
    /// Supplies BOTH the collection's dimensions and the chunk budget. Never an ONNX type.
    /// </summary>
    public ChunkModelProfile Model { get; set; } = ChunkModelProfile.MiniLmL6V2Int8;

    /// <summary>Null takes <see cref="ChunkModelProfile.Dimensions"/>.</summary>
    public int? Dimensions { get; set; }

    /// <summary>The collection, which is also the data table's name, verbatim.</summary>
    public string CollectionName { get; set; } = "chunks";

    /// <summary>The sub-project 1 database name. Null is the unnamed database.</summary>
    public string? DatabaseName { get; set; }

    /// <summary>The keyed vector store and embedding generator. Null is the unkeyed pair.</summary>
    public string? StoreName { get; set; }

    /// <summary>The vector distance function. Cosine by default.</summary>
    public string DistanceFunction { get; set; } = MEVD.DistanceFunction.CosineDistance;

    /// <summary>Emit the FTS5 sidecar over <c>text</c> and <c>heading_path</c>.</summary>
    public bool FullTextIndexed { get; set; } = true;

    /// <summary>
    /// Shapes the collection exactly as SP2's <c>AddVectorCollectionMigration</c> does. MUST carry
    /// the same values passed to <c>AddVectorStore</c>, because SP2's store-level options are NOT
    /// reachable from DI. A mismatch is <c>IngestionCollectionSchemaMismatch</c> (6011) at startup.
    /// </summary>
    public Action<EdgeVectorStoreCollectionOptions>? ConfigureCollection { get; set; }

    /// <summary>
    /// The half of the FTS5 tokenizer decision <see cref="EdgeVectorStoreCollectionOptions"/>
    /// cannot carry: SP2 declares its <c>RemoveDiacritics</c> override <c>internal</c>, so nothing
    /// outside that assembly can set it (plan adjustment 4). 0 | 1 | 2; 2 matches SP2's default
    /// and 6011's remediation names this member.
    /// </summary>
    public int FullTextRemoveDiacritics { get; set; } = 2;

    /// <summary>
    /// Prefixes the three state tables. Quoted into an identifier position, so it is validated
    /// against <c>^[A-Za-z_][A-Za-z0-9_]*$</c> at registration and is 6005 otherwise.
    /// </summary>
    public string StateTablePrefix { get; set; } = "qedge_ingest";

    /// <summary>The unresolved chunk budget. Frozen by the order-400 startup task.</summary>
    public ChunkOptions Chunking { get; } = new();

    /// <summary>Extractor-agnostic extraction knobs.</summary>
    public ExtractionOptions Extraction { get; } = new();

    /// <summary>A registered ID or one of <see cref="ChunkerIds"/>. <see cref="ChunkerIds.Auto"/> by default.</summary>
    public string ChunkerId { get; set; } = ChunkerIds.Auto;

    /// <summary>The source-byte ceiling. 32 MiB; over it is 6052, and the extractor is never reached.</summary>
    /// <remarks>
    /// The verdict is recorded once. While the source declares the same size and modified time, later
    /// runs skip the document without opening it, and it never counts towards
    /// <see cref="AbortAfterConsecutiveErrors"/>.
    /// </remarks>
    public long MaxDocumentBytes { get; set; } = 32L * 1024 * 1024;

    /// <summary>Chunks per embed + upsert pair (spec 9.5 step a).</summary>
    public int WriteBatchSize { get; set; } = 32;

    /// <summary>Keys per <c>DeleteAsync</c> (spec 9.5 step b).</summary>
    public int DeleteBatchSize { get; set; } = 500;

    /// <summary>
    /// OFF: correctness beats speed. Matching size and mtime is not evidence a file is unchanged —
    /// mtime-preserving copy tools, two-second filesystem granularity, restore-from-backup — and
    /// the hash gate is already one sequential 64 KiB-buffered read.
    /// </summary>
    public bool SkipUnchangedByTimestamp { get; set; }

    /// <summary>Sweep state rows the run did not stamp. Only ever on a <c>Completed</c> run.</summary>
    public bool DeleteMissingDocuments { get; set; } = true;

    /// <summary>
    /// Repair moved ordinals and offsets in place rather than re-embedding. On. Turning it off
    /// skips position-only writes. Changed breadcrumbs, pages and block kinds are always repaired.
    /// </summary>
    public bool RepairOrdinals { get; set; } = true;

    /// <summary>Record a document failure and keep going.</summary>
    public bool ContinueOnDocumentError { get; set; } = true;

    /// <summary>
    /// Consecutive document failures that abort the run with 6010. A document over
    /// <see cref="MaxDocumentBytes"/> is not one of them: it says something about that document,
    /// not about the run.
    /// </summary>
    public int AbortAfterConsecutiveErrors { get; set; } = 20;

    /// <summary>
    /// Check source item metadata before writing and throw <c>IngestionRecipeChanged</c> (6009)
    /// on recipe drift. This buffers the selected item handles for a single enumeration.
    /// Off by default. Incompatible embedding spaces are always refused. Refused at registration
    /// together with an <see cref="IngestionMetadataKind.Access"/> field, whose value has to reach
    /// the stored chunks before any extractor is asked.
    /// </summary>
    public bool StrictRecipe { get; set; }

    /// <summary>What a throttle pause means.</summary>
    public ThrottlePauseBehavior PauseBehavior { get; set; } = ThrottlePauseBehavior.Suspend;

    /// <summary>
    /// How long <c>Sleeping</c> waits for the runner's next committed checkpoint. Validated at or
    /// under 2 s, because SP1's platform bridges raise this on the callback thread against iOS's
    /// documented ~5 s window and Android's <c>OnPause</c> ANR path.
    /// </summary>
    public TimeSpan SleepGraceBudget { get; set; } = TimeSpan.FromMilliseconds(750);

    /// <summary>How long <c>Stopping</c> waits for the same checkpoint.</summary>
    public TimeSpan StopGraceBudget { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Run history limit. Generated indexes also retain rows referenced by document checkpoints.</summary>
    public int RunHistoryLimit { get; set; } = 20;

    /// <summary>
    /// The five counting queries in <c>Describe()</c>. Off: <c>Describe()</c> is synchronous and
    /// runs on every diagnostics report. When off the keys are present with the value
    /// <c>"(disabled)"</c>, never omitted, so nobody reads a missing key as zero.
    /// </summary>
    public bool IncludeCountsInDiagnostics { get; set; }

    /// <summary>Consumer extractors, ahead of the built-ins in registration order.</summary>
    public IList<IDocumentExtractor> Extractors { get; } = [];

    /// <summary>
    /// Opt-in metadata columns stored on every chunk, for equality filters and citation display.
    /// Empty by default, which keeps the schema of earlier releases. Declaring any requires
    /// <see cref="MetadataMigrationVersion"/>, and is refused together with <c>AddIndexMigrations</c>.
    /// </summary>
    public IList<IngestionMetadataField> MetadataFields { get; } = [];

    /// <summary>
    /// The migration that adds the <see cref="MetadataFields"/> columns. Above both versions
    /// <c>AddIngestion</c> claims, and unique across the database. It adds only what is missing, so
    /// assign a new, higher version each time a field is added. It also records each field's
    /// <see cref="IngestionMetadataField.Kind"/>, which does not change afterwards: a run that
    /// declares another kind, or leaves out a recorded access field, is refused with 6011.
    /// </summary>
    public int? MetadataMigrationVersion { get; set; }

    /// <summary>
    /// Raise it when the meaning of a selected value changes. The next run then extracts every
    /// document again and rewrites its fields in place, without new vectors.
    /// </summary>
    public int MetadataPolicyVersion { get; set; } = 1;
}
