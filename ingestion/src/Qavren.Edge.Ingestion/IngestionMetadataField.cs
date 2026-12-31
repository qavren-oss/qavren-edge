using System.Globalization;
using Qavren.Edge.Ingestion.Internal;

namespace Qavren.Edge.Ingestion;

/// <summary>Who may supply a selected metadata value.</summary>
public enum IngestionMetadataKind
{
    /// <summary>Optional display data: the source item's value, otherwise the extractor's.</summary>
    Display,

    /// <summary>
    /// Required, host-controlled access data. Read from <see cref="DocumentSourceItem.Metadata"/>
    /// only, never from extracted content, so a document cannot grant itself access. A document
    /// without a valid value is not indexed.
    /// </summary>
    Access,
}

/// <summary>
/// One opt-in metadata column, stored on every chunk of a document and usable in an equality
/// filter. Declared through <see cref="IngestionOptions.MetadataFields"/>.
/// </summary>
public sealed record IngestionMetadataField
{
    /// <summary>The most fields one collection may declare.</summary>
    public const int MaxFields = 16;

    /// <summary>The largest <see cref="MaxLength"/> a field may declare.</summary>
    public const int MaxLengthLimit = 4096;

    /// <summary>Declares a field.</summary>
    /// <param name="name">
    /// The column name, which is also the metadata key it is read from. Lower-case letters, digits
    /// and underscores, starting with a letter, at most 63 characters.
    /// </param>
    /// <param name="kind">Who may supply the value.</param>
    public IngestionMetadataField(string name, IngestionMetadataKind kind = IngestionMetadataKind.Display)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
        Kind = kind;
    }

    /// <summary>The column name and the metadata key.</summary>
    public string Name { get; }

    /// <summary>Who may supply the value.</summary>
    public IngestionMetadataKind Kind { get; }

    /// <summary><see cref="string"/> (the default) or <see cref="long"/>.</summary>
    public Type Type { get; init; } = typeof(string);

    /// <summary>The longest string value stored, in UTF-16 code units. A longer value is rejected, never truncated.</summary>
    public int MaxLength { get; init; } = 256;

    /// <summary>Index the column. Set it on a field that filters select on.</summary>
    public bool IsIndexed { get; init; }

    /// <summary>Why a declared set cannot be used, or null when it can.</summary>
    internal static string? Validate(IReadOnlyList<IngestionMetadataField> fields)
    {
        if (fields.Count > MaxFields)
        {
            return string.Format(
                CultureInfo.InvariantCulture, "{0} metadata fields are declared; the limit is {1}.", fields.Count, MaxFields);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (field is null)
            {
                return "A metadata field is null.";
            }

            var name = field.Name;
            if (name.Length > 63 || !char.IsAsciiLetterLower(name[0])
                || name.Any(c => !(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_')))
            {
                return $"Metadata field '{name}' is not a lower-case identifier (^[a-z][a-z0-9_]{{0,62}}$).";
            }

            if (IngestionColumns.IsReserved(name))
            {
                return $"Metadata field '{name}' collides with a column the ingestion schema already owns.";
            }

            // One declaration per name, so two types for one column cannot both be registered.
            if (!seen.Add(name))
            {
                return $"Metadata field '{name}' is declared more than once.";
            }

            // A cast integer would otherwise be read as Display, which is the weaker of the two.
            if (!Enum.IsDefined(field.Kind))
            {
                return $"Metadata field '{name}' declares a kind that is not Display or Access.";
            }

            if (field.Type != typeof(string) && field.Type != typeof(long))
            {
                return $"Metadata field '{name}' is declared {field.Type.Name}; string and long are supported.";
            }

            if (field.MaxLength is < 1 or > MaxLengthLimit)
            {
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "Metadata field '{0}' declares MaxLength {1}; it must be between 1 and {2}.",
                    name,
                    field.MaxLength,
                    MaxLengthLimit);
            }
        }

        return null;
    }

    /// <summary>
    /// What the skip gates compare: the policy version, the declared fields and the values stored
    /// for what the host supplied. Extractor-derived values are not in it because they are a function of the bytes and
    /// the recipe, which the gates already compare.
    /// </summary>
    internal static ContentHash Fingerprint(
        IReadOnlyList<IngestionMetadataField> fields, int policyVersion, IReadOnlyDictionary<string, string>? host)
    {
        var parts = new ContentHash[1 + (fields.Count * 2)];
        parts[0] = ContentHash.OfText(policyVersion.ToString(CultureInfo.InvariantCulture));
        for (var i = 0; i < fields.Count; i++)
        {
            var field = fields[i];
            parts[1 + (i * 2)] = ContentHash.OfText(string.Format(
                CultureInfo.InvariantCulture, "{0}|{1}|{2}|{3}", field.Name, field.Kind, field.Type.Name, field.MaxLength));

            // Zero is "not supplied". The empty string, which is never valid, is "supplied and
            // rejected": hashed as text, an unpaired surrogate would equal the U+FFFD it encodes to.
            parts[2 + (i * 2)] = host is not null && host.TryGetValue(field.Name, out var value) && value is not null
                ? ContentHash.OfText(Convert.ToString(SelectedMetadata.Parse(field, value), CultureInfo.InvariantCulture) ?? string.Empty)
                : ContentHash.Zero;
        }

        return ContentHash.Combine(parts);
    }
}
