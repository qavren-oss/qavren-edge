using System.Text.Json;
using Microsoft.Extensions.AI;
using Qavren.Edge.Chat.Tests.Fakes;
using Xunit;

namespace Qavren.Edge.Chat.Tests;

public sealed class ReasoningContentTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SplitTagsStreamReasoningAndAggregateOneReasoningContent()
    {
        const string open = "<think>";
        const string close = "</think>";
        for (var start = 1; start < open.Length; start++)
        {
            for (var end = 1; end < close.Length; end++)
            {
                string[] script = [open[..start], open[start..] + "first ", "second" + close[..end], close[end..] + "\n ", "answer"];
                using var harness = ClientHarness.Build(script: script);
                var updates = await harness.Client.GetStreamingResponseAsync("question", cancellationToken: Token).ToListAsync(Token);
                Assert.Equal("answer", string.Concat(updates.Select(u => u.Text)));
                Assert.Equal("first second", string.Concat(updates.SelectMany(u => u.Contents).OfType<TextReasoningContent>().Select(c => c.Text)));
                Assert.True(updates.Count(u => u.Contents.OfType<TextReasoningContent>().Any()) >= 2);
                Assert.Equal(script.Length, updates[^1].GetTurnStatus()!.GeneratedTokens);

                using var direct = ClientHarness.Build(script: script);
                var response = await direct.Client.GetResponseAsync("question", cancellationToken: Token);
                Assert.Equal("answer", response.Text);
                var contents = Assert.Single(response.Messages).Contents;
                var reasoning = Assert.Single(contents.OfType<TextReasoningContent>());
                Assert.Equal("first second", reasoning.Text);
                Assert.True(contents.IndexOf(reasoning) < contents.IndexOf(Assert.Single(contents.OfType<TextContent>())));
            }
        }
    }

    [Theory]
    [InlineData("<think>reasoning", "", "reasoning")]
    [InlineData("<think>reasoning</thi", "", "reasoning</thi")]
    [InlineData("<thi", "<thi", "")]
    [InlineData("<think>\n\n</think>\n answer", "answer", "")]
    [InlineData("ordinary <think>not reasoning</think>", "ordinary <think>not reasoning</think>", "")]
    [InlineData("<thix not a tag", "<thix not a tag", "")]
    [InlineData(" plain", " plain", "")]
    [InlineData(" \n<think>why</think>\nanswer", " \nanswer", "why")]
    public async Task HandlesPartialEmptyAndNonOpeningBlocks(string raw, string answer, string reasoning)
    {
        using var harness = ClientHarness.Build(script: [.. raw.Select(c => c.ToString())]);
        var response = await harness.Client.GetResponseAsync("question", cancellationToken: Token);
        Assert.Equal(answer, response.Text);
        Assert.Equal(reasoning, string.Concat(response.Messages.SelectMany(m => m.Contents).OfType<TextReasoningContent>().Select(c => c.Text)));
    }

    [Fact]
    public async Task StopMatcherStillSeesRawOutput()
    {
        using var harness = ClientHarness.Build(script: ["<think>why</think> ", "answer E", "ND tail"]);
        var response = await harness.Client.GetResponseAsync("question", new ChatOptions { StopSequences = ["END"] }, Token);
        Assert.Equal("answer ", response.Text);
        Assert.Equal("why", Assert.Single(Assert.Single(response.Messages).Contents.OfType<TextReasoningContent>()).Text);
        Assert.Equal(EdgeChatStopReason.StopSequence, response.GetTurnStatus()!.StopReason);
        Assert.Equal(3, response.GetTurnStatus()!.GeneratedTokens);
    }

    [Fact]
    public async Task StopSequenceInsideThinkingDoesNotLeakThePartialBlock()
    {
        using var harness = ClientHarness.Build(script: ["<think>private ", "END", "answer"]);
        var response = await harness.Client.GetResponseAsync("question", new ChatOptions { StopSequences = ["END"] }, Token);
        Assert.Empty(response.Text);
        Assert.Equal("private ", Assert.Single(Assert.Single(response.Messages).Contents.OfType<TextReasoningContent>()).Text);
        Assert.Equal(EdgeChatStopReason.StopSequence, response.GetTurnStatus()!.StopReason);
        Assert.Equal(2, response.GetTurnStatus()!.GeneratedTokens);
    }

    [Fact]
    public async Task OutputCapInsideThinkingKeepsThePartialReasoning()
    {
        using var harness = ClientHarness.Build(script: ["<think>private", " partial</thi", "nk>answer"]);
        var response = await harness.Client.GetResponseAsync("question", new ChatOptions { MaxOutputTokens = 2 }, Token);
        Assert.Empty(response.Text);
        Assert.Equal("private partial</thi", Assert.Single(Assert.Single(response.Messages).Contents.OfType<TextReasoningContent>()).Text);
        Assert.Equal(EdgeChatStopReason.MaxOutputTokens, response.GetTurnStatus()!.StopReason);
        Assert.Equal(2, response.GetTurnStatus()!.GeneratedTokens);
    }

    [Theory]
    [InlineData("ordinary", false)]
    [InlineData("\n", false)]
    [InlineData("<think>working", true)]
    public async Task UnambiguousContentIsStreamedBeforeTheNextToken(string first, bool reasoning)
    {
        using var harness = ClientHarness.Build(script: [first, reasoning ? "</think> answer" : " more"]);
        using var release = new ManualResetEventSlim();
        harness.Session.OnGeneratorCreated = generator => generator.BeforeGenerate = (_, index) =>
        {
            if (index == 1 && !release.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("The first update was not delivered.");
            }
        };

        await using var updates = harness.Client.GetStreamingResponseAsync("question", cancellationToken: Token).GetAsyncEnumerator(Token);
        try
        {
            Assert.True(await updates.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), Token));
            if (reasoning)
            {
                Assert.Equal("working", Assert.Single(updates.Current.Contents.OfType<TextReasoningContent>()).Text);
                Assert.Empty(updates.Current.Text);
            }
            else
            {
                Assert.Equal(first, updates.Current.Text);
            }
        }
        finally
        {
            release.Set();
        }
    }

    [Theory]
    [InlineData(" ", "\n", "<th", "ink>", "\n", "why", "</think>", "\n\n", "answer")]
    [InlineData(" ", "\n", "<th", "e answer")]
    public async Task EveryUpdateBeforeTheLastCarriesText(params string[] script)
    {
        using var harness = ClientHarness.Build(script: script);
        var updates = await harness.Client.GetStreamingResponseAsync("question", cancellationToken: Token).ToListAsync(Token);

        Assert.All(updates.SkipLast(1), u => Assert.NotEmpty(
            Assert.Single(u.Contents) is TextReasoningContent reasoning ? reasoning.Text : u.Text));
    }

    [Fact]
    public async Task ReasoningInAUserMessageIsStillRejected()
    {
        using var harness = ClientHarness.Build();
        ChatMessage[] messages = [new(ChatRole.User, [new TextReasoningContent("not assistant history")])];
        var exception = await Assert.ThrowsAsync<EdgeChatException>(
            () => harness.Client.GetResponseAsync(messages, cancellationToken: Token));
        Assert.Equal(EdgeErrorCode.ChatOptionUnsupported, exception.Code);
    }

    [Theory]
    [InlineData(true, "<think>secret</think>\nanswer", "answer")]
    [InlineData(false, "<think>secret</think>\nanswer", "answer")]
    [InlineData(true, "<think>secret", "")]
    public async Task AFollowUpReusesTheConversationCacheWithoutSendingTheReasoning(bool template, string raw, string answer)
    {
        using var harness = ClientHarness.Build(script: [raw], chatTemplateSupported: template,
            configure: o => o.RequireChatTemplate = false);
        ChatMessage[] firstMessages = [new(ChatRole.User, "question")];
        var first = await harness.Client.GetResponseAsync(firstMessages, cancellationToken: Token);
        var next = await harness.Client.GetResponseAsync(
            [.. firstMessages, .. first.Messages, new(ChatRole.User, "follow-up")],
            new ChatOptions { ConversationId = first.ConversationId }, Token);

        Assert.Single(harness.Session.Generators);
        Assert.True(next.GetTurnStatus()!.PromptTokensAppended < next.GetTurnStatus()!.PromptTokens);
        var appended = new string(harness.Session.LastGenerator.Appended[^1].Select(i => (char)i).ToArray());
        Assert.Contains("follow-up", appended, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", appended, StringComparison.Ordinal);
        if (template)
        {
            using var json = JsonDocument.Parse(harness.Session.TemplateCalls[^1]);
            Assert.Equal(answer, json.RootElement[1].GetProperty("content").GetString());
        }
    }
}
