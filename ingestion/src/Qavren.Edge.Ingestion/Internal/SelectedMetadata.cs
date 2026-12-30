using System.Globalization;

namespace Qavren.Edge.Ingestion.Internal;

/// <summary>
/// Turns a document's metadata into the values stored for its declared fields. One source file,
/// compiled into the core and into the DataIngestion satellite, so the two writers cannot disagree
/// about precedence or about what is rejected.
/// </summary>
internal static class SelectedMetadata
{
    /// <summary>
    /// The stored value of each declared field. An access field reads <paramref name="host"/> only
    /// and must be valid. A display field takes the host's value when the host supplied one,
    /// otherwise the extractor's; a value that is malformed or over its bound is stored as null.
    /// </summary>
    /// <param name="fields">The declared fields.</param>
    /// <param name="host">Looks up a host-supplied value, or null.</param>
    /// <param name="extracted">
    /// Looks up an extractor-supplied value. Null when the extractor has not run: display fields the
    /// host did not supply are then left out of the result, to be written once it has.
    /// </param>
    /// <param name="sourceId">Named in the exception.</param>
    /// <param name="documentId">Named in the exception.</param>
    /// <returns>The values, keyed by field name.</returns>
    /// <exception cref="EdgeIngestionException">An access value is missing, malformed or over its bound.</exception>
    public static Dictionary<string, object?> Select(
        IReadOnlyList<IngestionMetadataField> fields,
        Func<string, string?> host,
        Func<string, string?>? extracted,
        string sourceId,
        string documentId)
    {
        var values = new Dictionary<string, object?>(fields.Count, StringComparer.Ordinal);
        foreach (var field in fields)
        {
            var raw = host(field.Name);
            if (field.Kind == IngestionMetadataKind.Access)
            {
                // The message names the field and the document, never the value.
                values[field.Name] = Parse(field, raw) ?? throw new EdgeIngestionException(
                    EdgeErrorCode.IngestionMetadataInvalid,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Document '{0}' has no valid value for the required access field '{1}'.",
                        documentId,
                        field.Name))
                {
                    SourceId = sourceId,
                    DocumentId = documentId,
                    Remediation =
                        "Supply the field in DocumentSourceItem.Metadata, well-formed and within its declared type " +
                        "and MaxLength. The document stays out of the index until it has one.",
                };
            }
            else if (raw is not null || extracted is not null)
            {
                values[field.Name] = Parse(field, raw ?? extracted!(field.Name));
            }
        }

        return values;
    }

    /// <summary>The value stored for <paramref name="raw"/>, or null when it is missing or not valid.</summary>
    internal static object? Parse(IngestionMetadataField field, string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        if (field.Type == typeof(long))
        {
            return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;
        }

        // SQLite stores an unpaired surrogate as U+FFFD, which would make two different values equal.
        return raw.Length <= field.MaxLength && DocumentIdEncoding.IsValid(raw) ? raw : null;
    }
}
