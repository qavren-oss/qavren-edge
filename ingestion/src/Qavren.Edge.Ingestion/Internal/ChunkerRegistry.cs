using Microsoft.Extensions.Logging;

namespace Qavren.Edge.Ingestion.Internal;

internal sealed record ChunkerRegistration(
    IChunker Chunker, string Id, int Version, string[] MediaTypes, int Priority);

internal sealed class ChunkerRegistry
{
    private readonly Dictionary<string, ChunkerRegistration> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ChunkerRegistration> _auto = new(StringComparer.OrdinalIgnoreCase);

    public ChunkerRegistry(IEnumerable<ChunkerRegistration> registrations)
    {
        var priorities = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in registrations)
        {
            if (string.IsNullOrWhiteSpace(entry.Id) || entry.Id.Any(char.IsControl)
                || entry.Id is ChunkerIds.Auto or ChunkerIds.Plain or ChunkerIds.TokenWindow or ChunkerIds.MarkdownHeading
                    or ChunkerIds.DocxHeading or ChunkerIds.CsvRecord
                || entry.Version <= 0 || !_byId.TryAdd(entry.Id, entry))
            {
                throw Invalid("Chunkers require a unique non-reserved ID and a positive version.");
            }

            foreach (var media in entry.MediaTypes)
            {
                if (string.IsNullOrWhiteSpace(media) || media.Trim() != media || !media.Contains('/'))
                {
                    throw Invalid("Specify a media type for each automatic chunker route.");
                }

                if (!priorities.TryGetValue(media, out var seen))
                {
                    priorities.Add(media, seen = []);
                }

                if (!seen.Add(entry.Priority))
                {
                    throw Invalid("Two automatic chunker routes have the same media type and priority.");
                }

                if (!_auto.TryGetValue(media, out var current) || current.Priority < entry.Priority)
                {
                    _auto[media] = entry;
                }
            }
        }
    }

    // This number is part of persisted hashes for both original Auto routes.
    public int BaselineVersion(string id) => id == ChunkerIds.Auto
        ? (new PlainChunker().Version * 1000) + new MarkdownHeadingChunker().Version
        : Resolve(id, null).Version;

    public IChunker Resolve(string id, string? mediaType, ILogger? logger = null)
    {
        var automatic = id == ChunkerIds.Auto;
        var routes = automatic ? _auto : _byId;
        if (!routes.TryGetValue(automatic ? mediaType ?? string.Empty : id, out var entry))
        {
            return ChunkerFactory.Resolve(id, mediaType, logger);
        }

        if (entry.Id != entry.Chunker.Id || entry.Version != entry.Chunker.Version)
        {
            throw Invalid("A registered chunker changed identity after registration.");
        }

        return entry.Chunker;
    }

    public string Describe() => string.Join(", ", _byId.Values.Select(e => $"{e.Id}:{e.Version}"));

    public bool IsCustom(IChunker chunker) => _byId.ContainsKey(chunker.Id);

    private static EdgeConfigurationException Invalid(string message) =>
        new(EdgeErrorCode.IngestionOptionsInvalid, message);
}
