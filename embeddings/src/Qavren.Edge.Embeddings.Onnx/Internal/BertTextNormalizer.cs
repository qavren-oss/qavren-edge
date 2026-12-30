using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.ML.Tokenizers;

namespace Qavren.Edge.Embeddings.Onnx.Internal;

/// <summary>
/// The text cleaning and word splitting of the reference BERT tokenizer (Hugging Face
/// <c>tokenizers</c>), for the package's own WordPiece encoder. The defaults of
/// <c>Microsoft.ML.Tokenizers</c> 2.0.1 join words across a line break, drop ASCII symbols and keep
/// accents, so their ids are not the ones the models were trained on.
/// </summary>
/// <remarks>
/// One source file, compiled into <c>Qavren.Edge.Embeddings.Onnx</c> and
/// <c>Qavren.Edge.Ingestion</c>, so an embedding and the token count that sized its chunk cannot
/// disagree. Any change to its output changes stored vectors: bump the embedding revision in
/// <c>OnnxIngestionBuilderExtensions.Project</c> and the WordPiece chunk tokenizer id with it.
/// </remarks>
internal sealed partial class BertTextNormalizer : Normalizer
{
    private static readonly Dictionary<Rune, string> Decompositions = LoadDecompositions();

    private readonly bool _lowerCase;
    private readonly bool _stripAccents;
    private readonly string[] _specialTokens;

    private BertTextNormalizer(bool lowerCase, bool stripAccents, string[] specialTokens)
    {
        _lowerCase = lowerCase;
        _stripAccents = stripAccents;
        _specialTokens = specialTokens;
    }

    /// <summary>Gives <paramref name="options"/> the reference normalizer and pre-tokenizer.</summary>
    /// <param name="options">The options, with the special-token spellings already set.</param>
    /// <param name="lowerCase">The reference's <c>do_lower_case</c>.</param>
    /// <param name="stripAccents">The reference's <c>strip_accents</c>, which follows <c>do_lower_case</c> unless set.</param>
    /// <returns><paramref name="options"/>.</returns>
    public static BertOptions Configure(BertOptions options, bool lowerCase, bool stripAccents)
    {
        string[] specialTokens =
        [
            options.UnknownToken, options.SeparatorToken, options.PaddingToken,
            options.ClassificationToken, options.MaskingToken,
        ];

        options.LowerCaseBeforeTokenization = lowerCase;
        options.RemoveNonSpacingMarks = stripAccents;
        options.Normalizer = new BertTextNormalizer(lowerCase, stripAccents, specialTokens);

        // Only the keys are read. The package would match lower-cased spellings too; the reference
        // matches "[SEP]" and splits "[sep]", so its own special-token handling stays off.
        options.PreTokenizer = new RegexPreTokenizer(Words(), specialTokens.Distinct().ToDictionary(t => t, _ => 0));
        options.SplitOnSpecialTokens = false;
        return options;
    }

    /// <inheritdoc />
    public override string Normalize(string original) => Normalize(original.AsSpan());

    /// <inheritdoc />
    public override string Normalize(ReadOnlySpan<char> original)
    {
        var output = new StringBuilder(original.Length + 16);
        for (var i = 0; i < original.Length;)
        {
            i += AppendNext(original[i..], output);
        }

        return output.ToString();
    }

    /// <summary>Maps an index into the normalized text back to an index into <paramref name="original"/>.</summary>
    /// <param name="original">The text as passed to <see cref="Normalize(string)"/>.</param>
    /// <param name="normalizedIndex">An index into the normalized text.</param>
    /// <returns>The end of the longest prefix whose normalized form fits in <paramref name="normalizedIndex"/>.</returns>
    public int OriginalIndex(ReadOnlySpan<char> original, int normalizedIndex)
    {
        var output = new StringBuilder(original.Length + 16);
        for (var i = 0; i < original.Length;)
        {
            var start = output.Length;
            var consumed = AppendNext(original[i..], output);

            // The space added behind a character that stands alone is not part of it.
            var end = output.Length - start > 1 && output[^1] == ' ' ? output.Length - 1 : output.Length;
            if (end > normalizedIndex)
            {
                return i;
            }

            i += consumed;
        }

        return original.Length;
    }

    // \p{P} plus every ASCII symbol, each a word of its own; anything else runs to the next space.
    [GeneratedRegex(@"[\p{P}!-/:-@\[-`{-~]|[^\s\p{P}!-/:-@\[-`{-~]+")]
    private static partial Regex Words();

    /// <summary>Normalizes the next character, or special token, and returns how many chars it took.</summary>
    private int AppendNext(ReadOnlySpan<char> text, StringBuilder output)
    {
        foreach (var token in _specialTokens)
        {
            if (text[0] == token[0] && text.StartsWith(token, StringComparison.Ordinal))
            {
                output.Append(token);
                return token.Length;
            }
        }

        var c = text[0];
        if (char.IsAscii(c))
        {
            if (c is '\t' or '\n' or '\r')
            {
                output.Append(' ');
            }
            else if (!char.IsControl(c))
            {
                output.Append(_lowerCase ? char.ToLowerInvariant(c) : c);
            }

            return 1;
        }

        // An unpaired surrogate decodes to U+FFFD, which the reference drops.
        Rune.DecodeFromUtf16(text, out var rune, out var consumed);
        var category = Rune.GetUnicodeCategory(rune);
        if (rune == Rune.ReplacementChar
            || category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.PrivateUse)
        {
            return consumed;
        }

        if (Rune.IsWhiteSpace(rune))
        {
            output.Append(' ');
            return consumed;
        }

        // The regex reads UTF-16 units and cannot see that a surrogate pair is punctuation.
        var alone = IsCjk(rune.Value) || (!rune.IsBmp && Rune.IsPunctuation(rune));
        if (alone)
        {
            output.Append(' ');
        }

        if (!_stripAccents)
        {
            AppendCased(rune, output);
        }
        else if (rune.Value is >= 0xAC00 and <= 0xD7A3)
        {
            // Hangul syllables decompose by arithmetic (Unicode 3.12).
            var syllable = rune.Value - 0xAC00;
            output.Append((char)(0x1100 + (syllable / 588))).Append((char)(0x1161 + (syllable % 588 / 28)));
            if (syllable % 28 != 0)
            {
                output.Append((char)(0x11A7 + (syllable % 28)));
            }
        }
        // shortcut: no canonical reordering of the 27 combining marks that are kept (such as U+1D165),
        // upgrade when a vocabulary contains one. No shipped one does, so the word is [UNK] either way.
        else if (Decompositions.TryGetValue(rune, out var decomposed))
        {
            foreach (var part in decomposed.EnumerateRunes())
            {
                AppendCased(part, output);
            }
        }
        else if (category != UnicodeCategory.NonSpacingMark)
        {
            AppendCased(rune, output);
        }

        if (alone)
        {
            output.Append(' ');
        }

        return consumed;
    }

    private void AppendCased(Rune rune, StringBuilder output) =>
        output.Append(_lowerCase ? Rune.ToLowerInvariant(rune) : rune);

    // The reference's ranges, including its gap at U+2B820..U+2B91F.
    private static bool IsCjk(int c) => c
        is (>= 0x3400 and <= 0x4DBF) or (>= 0x4E00 and <= 0x9FFF) or (>= 0xF900 and <= 0xFAFF)
        or (>= 0x20000 and <= 0x2A6DF) or (>= 0x2A700 and <= 0x2B81F) or (>= 0x2B920 and <= 0x2CEAF)
        or (>= 0x2F800 and <= 0x2FA1F);

    private static Dictionary<Rune, string> LoadDecompositions()
    {
        var table = new Dictionary<Rune, string>();
        foreach (var range in BertDecompositions.Table.AsSpan().Split(' '))
        {
            var entry = BertDecompositions.Table.AsSpan()[range];
            Rune.DecodeFromUtf16(entry, out var rune, out var length);
            table.Add(rune, entry[length..].ToString());
        }

        return table;
    }
}
