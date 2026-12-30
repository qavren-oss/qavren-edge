using System.Text;

namespace Qavren.Edge;

internal static class DocumentIdEncoding
{
    // UTF-8 binding would replace an unpaired surrogate with U+FFFD, aliasing a different ID.
    internal static bool IsValid(string id)
    {
        for (var i = 0; i < id.Length;)
        {
            if (!Rune.TryGetRuneAt(id, i, out var rune))
            {
                return false;
            }

            i += rune.Utf16SequenceLength;
        }

        return true;
    }

    internal static void ThrowIfInvalid(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (!IsValid(id))
        {
            throw new ArgumentException("Source and document IDs must be well-formed Unicode.", nameof(id));
        }
    }
}
