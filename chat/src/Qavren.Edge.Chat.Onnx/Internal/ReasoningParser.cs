using Microsoft.Extensions.AI;

namespace Qavren.Edge.Chat.Internal;

/// <summary>Splits a reply that opens with a <c>&lt;think&gt;</c> block into reasoning and answer.</summary>
/// <remarks>
/// Only text that could still be the start of a tag is held back. The opening tag counts only as the
/// very first text of the reply, so a model that does not think streams fragment for fragment.
/// </remarks>
internal sealed class ReasoningParser
{
    private const string Open = "<think>";
    private const string Close = "</think>";

    private State _state;
    private string _held = string.Empty;

    private enum State
    {
        Start,
        ReasoningStart,
        Reasoning,
        AnswerStart,
        Answer,
    }

    /// <summary>Feeds one fragment.</summary>
    /// <param name="fragment">The text the stop matcher released.</param>
    /// <returns>What can be streamed now. Empty while a tag is undecided.</returns>
    public List<AIContent> Push(string fragment)
    {
        var result = new List<AIContent>(1);
        var text = _held + fragment;
        _held = string.Empty;

        if (_state == State.Start)
        {
            if (text.StartsWith(Open, StringComparison.Ordinal))
            {
                text = text[Open.Length..];
                _state = State.ReasoningStart;
            }
            else if (Open.StartsWith(text, StringComparison.Ordinal))
            {
                _held = text;
                return result;
            }
            else
            {
                _state = State.Answer;
            }
        }

        if (_state == State.ReasoningStart)
        {
            text = text.TrimStart('\r', '\n');
            if (text.Length == 0)
            {
                return result;
            }

            _state = State.Reasoning;
        }

        if (_state == State.Reasoning)
        {
            var end = text.IndexOf(Close, StringComparison.Ordinal);
            var tag = end >= 0 ? end : text.LastIndexOf('<');
            if (tag < 0 || (end < 0 && !Close.StartsWith(text[tag..], StringComparison.Ordinal)))
            {
                tag = text.Length;
            }

            if (tag > 0)
            {
                result.Add(new TextReasoningContent(text[..tag]));
            }

            if (end < 0)
            {
                _held = text[tag..];
                return result;
            }

            text = text[(end + Close.Length)..];
            _state = State.AnswerStart;
        }

        if (_state == State.AnswerStart)
        {
            // Line breaks only: leading spaces can be the indent of a Markdown code block.
            text = text.TrimStart('\r', '\n');
            if (text.Length == 0)
            {
                return result;
            }

            _state = State.Answer;
        }

        result.Add(new TextContent(text));
        return result;
    }

    /// <summary>The answer in a whole reply: the text a caller sends back as history.</summary>
    /// <param name="reply">Everything the model generated in the turn.</param>
    /// <returns>The reply without its thinking.</returns>
    public static string AnswerOf(string reply)
    {
        var parser = new ReasoningParser();
        var contents = parser.Push(reply);
        if (parser.Finish() is { } held)
        {
            contents.Add(held);
        }

        return string.Concat(contents.OfType<TextContent>().Select(c => c.Text));
    }

    /// <summary>Releases what is still held when the reply ends.</summary>
    /// <returns>The held text, or null.</returns>
    public AIContent? Finish() =>
        _held.Length == 0 ? null
        : _state == State.Start ? new TextContent(_held)
        : new TextReasoningContent(_held);
}
