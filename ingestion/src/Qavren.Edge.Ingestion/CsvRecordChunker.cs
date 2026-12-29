using Microsoft.Extensions.Logging.Abstractions;
using Qavren.Edge.Ingestion.Internal;

namespace Qavren.Edge.Ingestion;

/// <summary>
/// Packs whole CSV records. A repeated header counts against the body budget. Offsets cover only
/// the original data rows. A record that cannot fit intact always fails with error 6152.
/// </summary>
public sealed class CsvRecordChunker : IChunker
{
    /// <inheritdoc/>
    public string Id => ChunkerIds.CsvRecord;

    /// <inheritdoc/>
    public int Version => 1;

    /// <inheritdoc/>
    public IEnumerable<ChunkDraft> Chunk(
        ExtractedDocument document, ResolvedChunkOptions options, IChunkTokenizer tokenizer)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(tokenizer);
        var rows = document.Blocks;
        var text = document.Text;
        var index = 0;
        var ordinal = 0;
        var prefix = string.Empty;
        if (rows.Count != 0 && document.Metadata.TryGetValue(CsvExtractor.HeaderKey, out var flag) && flag == "1")
        {
            var header = text[rows[0].Start..rows[0].End];
            CheckBudget(tokenizer.CountTokens(header), options.MaxTokens);
            if (rows.Count == 1)
            {
                yield break;
            }

            if (options.RepeatTableHeaderRow)
            {
                prefix = header + "\n";
                index++;
            }
        }

        while (index < rows.Count)
        {
            var start = rows[index].Start;
            var end = start;
            var tokens = 0;
            do
            {
                var next = rows[index].End;
                var slice = text.AsSpan(start, next - start);
                var cost = prefix.Length == 0
                    ? tokenizer.CountTokens(slice)
                    : tokenizer.CountTokens(string.Concat(prefix, slice));
                if (cost > options.MaxTokens)
                {
                    if (end == start)
                    {
                        CheckBudget(cost, options.MaxTokens);
                    }

                    break;
                }

                tokens = cost;
                end = next;
                index++;
            }
            while (index < rows.Count);

            yield return ChunkAssembly.Create(Id, string.Concat(prefix, text.AsSpan(start, end - start)),
                start, end, tokens, [], options, tokenizer, NullLogger.Instance, ordinal++, DocumentBlockKind.TableRow, -1);
        }
    }

    private void CheckBudget(int tokens, int budget)
    {
        if (tokens > budget)
        {
            throw new EdgeChunkingException(EdgeErrorCode.ChunkContextTooLong,
                "A CSV header or logical record cannot fit intact within the chunk budget.")
            {
                ChunkerId = Id,
                RequiredTokens = tokens,
                BudgetTokens = budget,
                Remediation = "Shorten the record or raise the token budget within the model ceiling.",
            };
        }
    }
}
