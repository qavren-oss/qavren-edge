using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;

namespace Qavren.Edge.Ingestion.Internal;

/// <summary>
/// The host's metadata as it was when it was read. Each name the host was asked for keeps that
/// answer - a value, none, or the fault - whatever the host's dictionary or its comparer says later,
/// and nothing here leads a caller to a dictionary it could write to. What was never answered throws
/// instead of reading as missing.
/// </summary>
internal sealed class MetadataSnapshot : IReadOnlyDictionary<string, string>
{
    private readonly Dictionary<string, Answer> _asked;

    /// <summary>
    /// What the host lists. The copy of an ordinary dictionary keeps its comparer, so other spellings
    /// of a key still find it; only a name that was never asked for gets that far.
    /// </summary>
    private readonly Dictionary<string, string> _listed;

    /// <summary>Why the list is not complete, or null when it is.</summary>
    private readonly Exception? _unlisted;

    private MetadataSnapshot(Dictionary<string, Answer> asked, Dictionary<string, string> listed, Exception? unlisted)
    {
        _asked = asked;
        _listed = listed;
        _unlisted = unlisted;
    }

    public int Count => Listing().Count;

    // Not the dictionary's own collections: the SyncRoot of those is the dictionary.
    public IEnumerable<string> Keys => Listing().Select(pair => pair.Key);

    public IEnumerable<string> Values => Listing().Select(pair => pair.Value);

    public string this[string key] => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException();

    /// <summary>
    /// Reads <paramref name="values"/> now. A snapshot taken again keeps the answers it has and is
    /// asked only for the fields it was not asked for yet. A comparer of the host's own may have
    /// changed since, so what only that could find is missing.
    /// </summary>
    /// <param name="values">The host's metadata, or an earlier snapshot of it.</param>
    /// <param name="fields">The declared field names, where they are known.</param>
    public static MetadataSnapshot Take(IReadOnlyDictionary<string, string> values, IEnumerable<string>? fields)
    {
        var asked = new Dictionary<string, Answer>(StringComparer.Ordinal);
        var listed = new Dictionary<string, string>(StringComparer.Ordinal);
        Exception? unlisted = null;
        List<string> keys = [];
        if (values is MetadataSnapshot earlier)
        {
            asked = new Dictionary<string, Answer>(earlier._asked, StringComparer.Ordinal);
            listed = earlier._listed;
            unlisted = earlier._unlisted;
        }
        else
        {
            try
            {
                if (values is Dictionary<string, string> dictionary)
                {
                    values = listed = new Dictionary<string, string>(dictionary, dictionary.Comparer);
                    keys.AddRange(listed.Keys);
                }
                else
                {
                    foreach (var key in values.Keys)
                    {
                        keys.Add(key);
                        var answer = asked[key] = Ask(values, key);
                        if (answer.Found)
                        {
                            listed[key] = answer.Value!;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                unlisted = new InvalidOperationException(
                    "DocumentSourceItem.Metadata did not list its keys when its item was copied, so there is no answer " +
                    "for one it was not asked for. A dictionary that computes its values must list its keys, or be " +
                    "yielded by the streaming overload of IngestionSource.Items, which asks for each declared field.",
                    ex);
            }
        }

        var stale = values is MetadataSnapshot && unlisted is null
            && !StringComparer.IsWellKnownOrdinalComparer(listed.Comparer!, out _)
            && !StringComparer.IsWellKnownCultureAwareComparer(listed.Comparer!, out _, out _);

        // A field name is lower-case, so where the names are not known yet a key's lower-case form is
        // the only one that can be asked for.
        foreach (var name in fields ?? keys.Select(key => key.ToLowerInvariant()))
        {
            if (!asked.ContainsKey(name))
            {
                asked[name] = stale ? default : Ask(values, name);
            }
        }

        return new MetadataSnapshot(asked, listed, unlisted);
    }

    public bool ContainsKey(string key) => TryGetValue(key, out _);

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out string value)
    {
        if (_asked.TryGetValue(key, out var answer))
        {
            ThrowIf(answer.Fault);
            value = answer.Value;
            return answer.Found;
        }

        ThrowIf(_unlisted);
        return _listed.TryGetValue(key, out value);
    }

    public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => Listing().Select(pair => pair).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private static Answer Ask(IReadOnlyDictionary<string, string> values, string name)
    {
        try
        {
            return new Answer(values.TryGetValue(name, out var value), value, null);
        }
        catch (Exception ex)
        {
            return new Answer(false, null, ex);
        }
    }

    /// <summary>The whole list. One fault anywhere and there is none, so a part never passes for all of it.</summary>
    private Dictionary<string, string> Listing()
    {
        ThrowIf(_unlisted);
        foreach (var answer in _asked.Values)
        {
            ThrowIf(answer.Fault);
        }

        return _listed;
    }

    private static void ThrowIf(Exception? fault)
    {
        if (fault is not null)
        {
            ExceptionDispatchInfo.Throw(fault);
        }
    }

    private readonly record struct Answer(bool Found, string? Value, Exception? Fault);
}
