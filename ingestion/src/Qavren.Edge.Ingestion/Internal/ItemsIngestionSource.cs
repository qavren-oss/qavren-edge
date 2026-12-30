using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Qavren.Edge.Ingestion.Internal;

/// <summary>
/// The mobile shape behind <c>IngestionSource.Items</c> and
/// <c>IngestionSource.Single</c>. The handle is opaque: a SAF <c>content://</c> URI, a
/// security-scoped bookmark, a MAUI <c>FileResult</c>, a blob in app storage. SP3 never interprets
/// it; the consumer's <see cref="DocumentSourceItem.OpenAsync"/> does (spec 11.3).
/// </summary>
internal sealed class ItemsIngestionSource : IngestionSource
{
    private readonly IReadOnlyList<DocumentSourceItem>? _items;
    private readonly Func<CancellationToken, IAsyncEnumerable<DocumentSourceItem>>? _enumerate;

    private ItemsIngestionSource(
        string id,
        IReadOnlyList<DocumentSourceItem>? items,
        Func<CancellationToken, IAsyncEnumerable<DocumentSourceItem>>? enumerate)
    {
        Id = id;
        _items = items;
        _enumerate = enumerate;
    }

    public override string Id { get; }

    public static ItemsIngestionSource Over(IEnumerable<DocumentSourceItem> items, string sourceId)
    {
        var id = ValidateId(sourceId);
        return new ItemsIngestionSource(id, items.Select(i => Detach(i)).ToArray(), enumerate: null);
    }

    public static ItemsIngestionSource Over(
        Func<CancellationToken, IAsyncEnumerable<DocumentSourceItem>> enumerate, string sourceId)
    {
        var id = ValidateId(sourceId);
        return new ItemsIngestionSource(id, items: null, enumerate);
    }

    /// <summary>
    /// The item with its own copy of the host's values, so that everything that looks at it sees the
    /// ones it was yielded with. A source that fills one dictionary per document would otherwise
    /// leave a held item with a later document's values, access values included.
    /// </summary>
    /// <param name="item">The item as it was yielded.</param>
    /// <param name="fields">The declared field names, where they are known.</param>
    internal static DocumentSourceItem Detach(DocumentSourceItem item, IEnumerable<string>? fields = null) =>
        item?.Metadata is { } values ? item with { Metadata = Copy(values, fields) } : item!;

    private static IReadOnlyDictionary<string, string> Copy(
        IReadOnlyDictionary<string, string> values, IEnumerable<string>? fields)
    {
        if (values is UnreadableMetadata)
        {
            return values;
        }

        var copy = new Dictionary<string, string>(StringComparer.Ordinal);
        Exception? unlisted = null;
        try
        {
            if (values is Dictionary<string, string> dictionary)
            {
                return new Dictionary<string, string>(dictionary, dictionary.Comparer);
            }

            try
            {
                foreach (var (key, value) in values)
                {
                    copy[key] = value;
                }
            }
            catch (Exception ex) when (fields is not null)
            {
                // Metadata that answers for a key and cannot list any still has the declared fields.
                copy.Clear();
                unlisted = ex;
            }

            // The host's own answers, because its key comparison cannot be copied. A field name is
            // lower-case, so where the names are not known a key's lower-case form is the only one
            // that can be asked for.
            foreach (var name in fields ?? [.. copy.Keys.Select(key => key.ToLowerInvariant())])
            {
                if (values.TryGetValue(name, out var value))
                {
                    copy[name] = value;
                }
                else
                {
                    copy.Remove(name);
                }
            }

            return unlisted is null ? copy : new UnreadableMetadata(
                new InvalidOperationException(
                    "DocumentSourceItem.Metadata did not list its keys, so only the declared fields were copied when " +
                    "its item arrived.",
                    unlisted),
                fields!.ToDictionary(name => name, copy.GetValueOrDefault, StringComparer.Ordinal));
        }
        catch (Exception ex)
        {
            // Declared fields mean a run is reading the item, and the host's own fault says it all.
            return new UnreadableMetadata(fields is not null ? ex : new InvalidOperationException(
                "DocumentSourceItem.Metadata could not be copied when its item was buffered. A dictionary that computes " +
                "its values must list its keys, or be yielded by the streaming overload of IngestionSource.Items.",
                ex));
        }
    }

    public override async IAsyncEnumerable<DocumentSourceItem> EnumerateAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (_items is not null)
        {
            foreach (var item in _items)
            {
                ct.ThrowIfCancellationRequested();
                yield return item;
            }

            // Materialised items need no I/O; keeps the iterator honestly async. See FolderIngestionSource.
            await Task.CompletedTask.ConfigureAwait(false);
            yield break;
        }

        await foreach (var item in _enumerate!(ct).WithCancellation(ct).ConfigureAwait(false))
        {
            yield return item;
        }
    }

    /// <summary>
    /// Metadata that could not be copied. It throws when it is read, so an item nobody reads it for
    /// costs nothing, and a missing value is never mistaken for one the host did not supply.
    /// </summary>
    /// <param name="cause">What a read throws.</param>
    /// <param name="answered">The names the host did answer for, with null for a value it does not have.</param>
    private sealed class UnreadableMetadata(Exception cause, Dictionary<string, string?>? answered = null)
        : IReadOnlyDictionary<string, string>
    {
        public int Count => throw Fault();

        public IEnumerable<string> Keys => throw Fault();

        public IEnumerable<string> Values => throw Fault();

        public string this[string key] => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException();

        public bool ContainsKey(string key) => TryGetValue(key, out _);

        public bool TryGetValue(string key, [MaybeNullWhen(false)] out string value) =>
            answered is not null && answered.TryGetValue(key, out value) ? value is not null : throw Fault();

        public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => throw Fault();

        IEnumerator IEnumerable.GetEnumerator() => throw Fault();

        private Exception Fault()
        {
            ExceptionDispatchInfo.Throw(cause);
            return cause;
        }
    }
}
