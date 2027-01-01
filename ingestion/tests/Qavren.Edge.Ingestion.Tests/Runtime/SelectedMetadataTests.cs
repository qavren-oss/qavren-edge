using System.Collections;
using System.Collections.ObjectModel;
using System.Text;
using Qavren.Edge.Ingestion.Internal;
using Qavren.Edge.Sqlite;
using Xunit;

namespace Qavren.Edge.Ingestion.Tests.Runtime;

/// <summary>
/// Selected metadata: declared fields are stored on every chunk of a document, refreshed when only
/// the host's values change, and never cost an embedding. An access field is the host's alone and
/// a document without one stays out of the index.
/// </summary>
public sealed class SelectedMetadataTests
{
    private static readonly DateTimeOffset s_stamp = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stopped_replacement_leaves_no_chunk_under_an_unsupported_verdict(bool initiallyUnsupported)
    {
        using var host = await IngestionTestHost.StartAsync(Declare);
        var original = Item("note", "alpha", "red");
        var unsupported = original with { MediaType = "application/x-unknown" };
        await RunAsync(host, initiallyUnsupported ? unsupported : original);
        var replacement = Item("note", string.Concat(Enumerable.Repeat("blue content ", 1000)), "blue");
        var partial = await host.Pipeline.RunAsync(
            IngestionSource.Items([replacement], "memory"),
            options: new IngestionRunOptions { WriteBatchSize = 1, Budget = new IngestionBudget { MaxChunks = 1 } },
            cancellationToken: Token);
        Assert.Equal(IngestionRunOutcome.Suspended, partial.Outcome);
        Assert.Equal(1, partial.ChunksAdded);

        await RunAsync(host, unsupported);

        // The first bytes and the first value again, and nothing to extract them with. The blue
        // document's chunk must not stay behind, relabelled red.
        Assert.Equal(0, (await host.Pipeline.GetStatusAsync(ct: Token)).ChunkCount);
    }

    [Theory]
    [InlineData("UPDATE", "green")]
    [InlineData("DELETE", null)]
    public async Task An_access_value_that_cannot_be_enforced_fails_the_run(string refused, string? tenant)
    {
        using var host = await IngestionTestHost.StartAsync(Declare);
        await RunAsync(host, Item("a.txt", "alpha", "red"));
        await ExecuteAsync(
            host,
            $"""
             CREATE TRIGGER "refuse_state" BEFORE {refused} ON "qedge_ingest_document"
             BEGIN SELECT RAISE(ABORT, 'refused'); END
             """);

        var run = await RunAsync(host, Item("a.txt", "alpha", tenant));

        // Enforced, or a run that says it was not. Never a completed run over the old value.
        if ((await RowsAsync(host)).ContainsValue(("red", null)))
        {
            Assert.Equal(IngestionRunOutcome.Failed, run.Outcome);
            Assert.Equal(EdgeErrorCode.IngestionCheckpointWriteFailed, run.Failure!.Code);
        }

        await ExecuteAsync(host, """DROP TRIGGER "refuse_state" """);
        await RunAsync(host, Item("a.txt", "alpha", tenant));
        Assert.DoesNotContain(("red", null), (await RowsAsync(host)).Values);
    }

    [Theory]
    [InlineData("BEFORE UPDATE", "SELECT RAISE(IGNORE)", "green")]
    [InlineData("BEFORE DELETE", "SELECT RAISE(IGNORE)", null)]
    [InlineData("AFTER UPDATE", """UPDATE "chunks" SET "tenant" = 'red' WHERE "document_id" = NEW."document_id" """, "green")]
    public async Task An_access_change_the_chunk_table_did_not_take_fails_the_run(string when, string body, string? tenant)
    {
        using var host = await IngestionTestHost.StartAsync(Declare);
        await RunAsync(host, Item("a.txt", "alpha", "red"));
        await ExecuteAsync(host, $"""CREATE TRIGGER "suppress" {when} ON "chunks" BEGIN {body}; END""");

        var run = await RunAsync(host, Item("a.txt", "alpha", tenant));

        Assert.Equal(IngestionRunOutcome.Failed, run.Outcome);
        Assert.Equal(EdgeErrorCode.IngestionCheckpointWriteFailed, run.Failure!.Code);

        await ExecuteAsync(host, """DROP TRIGGER "suppress" """);
        await RunAsync(host, Item("a.txt", "alpha", tenant));
        Assert.DoesNotContain(("red", null), (await RowsAsync(host)).Values);
    }

    [Fact]
    public async Task A_new_access_value_reaches_the_stored_rows_even_when_CanExtract_throws()
    {
        var extractor = new RefusingExtractor();
        using var host = await IngestionTestHost.StartAsync(o =>
        {
            Declare(o);
            o.Extractors.Add(extractor);
        });
        await RunAsync(host, Item("a.txt", "alpha", "red"));

        extractor.Fault = new InvalidOperationException("the extractor is broken");
        var run = await RunAsync(host, Item("a.txt", "alpha", "green"));

        Assert.Single(run.Failures);
        Assert.Equal(("green", null), (await RowsAsync(host))["a.txt"]);
    }

    [Theory]
    [InlineData(false, "dictionary")]
    [InlineData(true, "dictionary")]
    [InlineData(false, "wrapper")]
    [InlineData(true, "wrapper")]
    [InlineData(true, "computed")]
    public async Task A_dictionary_the_source_reuses_does_not_move_values_between_documents(bool strict, string kind)
    {
        using var host = await IngestionTestHost.StartAsync(o =>
        {
            if (!strict)
            {
                Declare(o);
                return;
            }

            // Strict mode buffers the items, and takes display fields only.
            o.StrictRecipe = true;
            o.MetadataFields.Add(new("tenant"));
            o.MetadataFields.Add(new("title"));
            o.MetadataMigrationVersion = 3;
        });
        await RunAsync(host, Item("seed", "seed", "seed"));

        await host.Pipeline.RunAsync(
            strict ? IngestionSource.Items(_ => ReusedAsync(kind), "memory") : IngestionSource.Items(Reused(kind), "memory"),
            cancellationToken: Token);

        var rows = await RowsAsync(host);
        Assert.Equal("red", rows["a.txt"].Tenant);
        Assert.Equal("blue", rows["b.txt"].Tenant);

        // The host's own key comparison still applies to the copy.
        static IEnumerable<DocumentSourceItem> Reused(string kind)
        {
            var shared = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Tenant"] = "red" };
            IReadOnlyDictionary<string, string> metadata = kind switch
            {
                "wrapper" => new ReadOnlyDictionary<string, string>(shared),
                "computed" => new ComputedMetadata(shared.GetValueOrDefault),
                _ => shared,
            };
            yield return Item("a.txt", "alpha", null) with { Metadata = metadata };
            shared["Tenant"] = "blue";
            yield return Item("b.txt", "beta", null) with { Metadata = metadata };
        }

        static async IAsyncEnumerable<DocumentSourceItem> ReusedAsync(string kind)
        {
            foreach (var item in Reused(kind))
            {
                await Task.Yield();
                yield return item;
            }
        }
    }

    [Theory]
    [InlineData(false, "filter")]
    [InlineData(false, "progress")]
    [InlineData(true, "filter")]
    public async Task Values_changed_after_the_yield_do_not_reach_the_document(bool strict, string changedBy)
    {
        using var host = await IngestionTestHost.StartAsync(o =>
        {
            o.StrictRecipe = strict;
            o.MetadataFields.Add(new("tenant", strict ? IngestionMetadataKind.Display : IngestionMetadataKind.Access));
            o.MetadataFields.Add(new("title"));
            o.MetadataMigrationVersion = 3;
        });
        await RunAsync(host, Item("seed", "seed", "seed"));
        var shared = new Dictionary<string, string>(StringComparer.Ordinal) { ["tenant"] = "blue" };

        // The first progress report of an item is the one before its gate, once the clock moves.
        host.Time.AutoAdvanceAmount = TimeSpan.FromSeconds(1);
        var run = await host.Pipeline.RunAsync(
            IngestionSource.Items(_ => StreamAsync(), "memory"),
            options: new IngestionRunOptions
            {
                Filter = _ => changedBy != "filter" || Change(),
                Progress = changedBy == "progress" ? new Callback(() => Change()) : null,
            },
            cancellationToken: Token);

        Assert.Equal(1, run.DocumentsIndexed);
        Assert.Equal("red", shared["tenant"]);
        Assert.Equal("blue", (await RowsAsync(host))["a.txt"].Tenant);

        bool Change()
        {
            shared["tenant"] = "red";
            return true;
        }

        async IAsyncEnumerable<DocumentSourceItem> StreamAsync()
        {
            await Task.Yield();
            yield return Item("a.txt", "alpha", null) with { Metadata = shared };
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_extractor_sees_the_values_that_are_stored(bool strict)
    {
        var extractor = new TenantExtractor();
        using var host = await IngestionTestHost.StartAsync(o =>
        {
            o.StrictRecipe = strict;
            o.Extractors.Add(extractor);
            o.MetadataFields.Add(new("tenant", strict ? IngestionMetadataKind.Display : IngestionMetadataKind.Access));
            o.MetadataFields.Add(new("title"));
            o.MetadataMigrationVersion = 3;
        });
        await RunAsync(host, Item("seed", "seed", "seed"));
        var item = Item("a.txt", "alpha", "blue");

        await host.Pipeline.RunAsync(
            Streamed(item), options: new IngestionRunOptions { Filter = _ => Retag(item, "red") }, cancellationToken: Token);

        Assert.Equal("blue", (await RowsAsync(host))["a.txt"].Tenant);
        Assert.Equal(["seed", "blue"], extractor.Extracted);
    }

    [Theory]
    [InlineData("blue", true)]
    [InlineData("red", false)]
    public async Task Strict_preflight_resolves_the_extractor_that_ingestion_uses(string stored, bool sameRecipe)
    {
        var red = new TenantExtractor("red");
        using var host = await IngestionTestHost.StartAsync(o =>
        {
            o.StrictRecipe = true;
            o.Extractors.Add(red);
            o.MetadataFields.Add(new("tenant"));
            o.MetadataFields.Add(new("title"));
            o.MetadataMigrationVersion = 3;
        });
        await RunAsync(host, Item("a.txt", "alpha", stored));
        red.Extracted.Clear();
        var item = Item("a.txt", "beta", "blue");

        // It arrives blue, for the built-in extractor. The filter makes it one for the red extractor.
        var error = await Record.ExceptionAsync(() => host.Pipeline.RunAsync(
            Streamed(item), options: new IngestionRunOptions { Filter = _ => Retag(item, "red") }, cancellationToken: Token));

        if (sameRecipe)
        {
            Assert.Null(error);
        }
        else
        {
            Assert.Equal(EdgeErrorCode.IngestionRecipeChanged, Assert.IsType<EdgeIngestionException>(error).Code);
        }

        Assert.Equal(stored, (await RowsAsync(host))["a.txt"].Tenant);
        Assert.Empty(red.Extracted);
    }

    [Fact]
    public async Task A_comparer_that_changes_its_answer_after_arrival_does_not_move_the_document()
    {
        using var host = await IngestionTestHost.StartAsync(Declare);
        await RunAsync(host, Item("a.txt", "alpha", "red"));
        var comparer = new SwitchingComparer { Tenant = "blue" };
        var item = Switching(comparer);

        // The first progress report of an item is the one before its gate, once the clock moves.
        host.Time.AutoAdvanceAmount = TimeSpan.FromSeconds(1);
        var run = await host.Pipeline.RunAsync(
            Streamed(item),
            options: new IngestionRunOptions { Progress = new Callback(() => comparer.Tenant = "red") },
            cancellationToken: Token);

        Assert.Equal(IngestionRunOutcome.Completed, run.Outcome);
        Assert.Equal("red", comparer.Tenant);
        Assert.Equal("blue", (await RowsAsync(host))["a.txt"].Tenant);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_comparer_that_changes_after_the_items_are_copied_leaves_the_field_missing(bool whileYielding)
    {
        using var host = await IngestionTestHost.StartAsync(Declare);
        await RunAsync(host, Item("a.txt", "alpha", "red"));
        var comparer = new SwitchingComparer { Tenant = "blue" };
        var source = IngestionSource.Items(Items(), "memory");
        comparer.Tenant = "red";

        var run = await host.Pipeline.RunAsync(source, cancellationToken: Token);

        Assert.Equal(IngestionRunOutcome.Completed, run.Outcome);
        Assert.Equal(EdgeErrorCode.IngestionMetadataInvalid, Assert.Single(run.Failures).Failure!.Code);
        Assert.Empty(await RowsAsync(host));

        IEnumerable<DocumentSourceItem> Items()
        {
            yield return Switching(comparer);
            comparer.Tenant = whileYielding ? "red" : comparer.Tenant;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_copied_dictionary_with_a_framework_comparer_answers_for_its_declared_field(bool culture)
    {
        using var host = await IngestionTestHost.StartAsync(Declare);
        var comparer = culture ? StringComparer.InvariantCultureIgnoreCase : StringComparer.OrdinalIgnoreCase;

        await RunAsync(
            host, Item("a.txt", "alpha", null) with { Metadata = new Dictionary<string, string>(comparer) { ["Tenant"] = "red" } });

        Assert.Equal("red", (await RowsAsync(host))["a.txt"].Tenant);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Listing_the_metadata_gives_the_keys_as_the_host_spelled_them(bool materialised)
    {
        string[] listed = [];
        var extractor = new TenantExtractor
        {
            OnExtract = i => listed = [.. new Dictionary<string, string>(i.Metadata!, StringComparer.OrdinalIgnoreCase).Keys],
        };
        using var host = await IngestionTestHost.StartAsync(o =>
        {
            Declare(o);
            o.Extractors.Add(extractor);
        });
        var item = Item("a.txt", "alpha", null) with
        {
            Metadata = new ReadOnlyDictionary<string, string>(
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Tenant"] = "red" }),
        };

        await host.Pipeline.RunAsync(
            materialised ? IngestionSource.Items([item], "memory") : Streamed(item), cancellationToken: Token);

        Assert.Equal(["red"], extractor.Extracted);
        Assert.Equal(["Tenant"], listed);
        Assert.Equal("red", (await RowsAsync(host))["a.txt"].Tenant);
    }

    [Theory]
    [InlineData("filter")]
    [InlineData("CanExtract")]
    [InlineData("ExtractAsync")]
    public async Task No_cast_lets_host_code_change_the_values_of_an_item(string where)
    {
        var extractor = new TenantExtractor
        {
            OnCanExtract = i => Rewrite(where == "CanExtract", i),
            OnExtract = i => Rewrite(where == "ExtractAsync", i),
        };
        using var host = await IngestionTestHost.StartAsync(o =>
        {
            Declare(o);
            o.Extractors.Add(extractor);
        });

        await host.Pipeline.RunAsync(
            Streamed(Item("a.txt", "alpha", "blue")),
            options: new IngestionRunOptions
            {
                Filter = i =>
                {
                    Rewrite(where == "filter", i);
                    return true;
                },
            },
            cancellationToken: Token);

        Assert.Equal(["blue"], extractor.Extracted);
        Assert.Equal("blue", (await RowsAsync(host))["a.txt"].Tenant);

        // An ICollection's SyncRoot can be the dictionary behind it.
        static void Rewrite(bool now, DocumentSourceItem item)
        {
            var metadata = item.Metadata!;
            object[] parts = [metadata, metadata.Keys, metadata.Values, metadata.GetEnumerator()];
            foreach (var part in now ? parts.Concat(parts.OfType<ICollection>().Select(c => c.SyncRoot)) : [])
            {
                if (part is IDictionary<string, string> { IsReadOnly: false } writable)
                {
                    writable["tenant"] = "red";
                }
            }
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_filter_reads_the_other_keys_of_metadata_whose_access_value_faults(bool materialised, bool skip)
    {
        using var host = await IngestionTestHost.StartAsync(Declare);
        await RunAsync(host, Item("a.txt", "alpha", "red"));
        var item = Item("a.txt", "alpha", null) with
        {
            Metadata = new ComputedMetadata(
                key => key switch
                {
                    "tenant" => throw new InvalidOperationException(UnreadableMessage),
                    "skip" => skip ? "yes" : "no",
                    _ => null,
                },
                "tenant",
                "skip"),
        };

        var run = await host.Pipeline.RunAsync(
            materialised ? IngestionSource.Items([item], "memory") : Streamed(item),
            options: new IngestionRunOptions { Filter = i => i.Metadata!["skip"] == "no" },
            cancellationToken: Token);

        Assert.Equal(IngestionRunOutcome.Completed, run.Outcome);
        if (skip)
        {
            Assert.Equal(0, run.DocumentsSeen);
            Assert.Equal("red", (await RowsAsync(host))["a.txt"].Tenant);
            return;
        }

        Assert.Equal(EdgeErrorCode.IngestionMetadataInvalid, Assert.Single(run.Failures).Failure!.Code);
        Assert.Empty(await RowsAsync(host));
    }

    [Fact]
    public void A_snapshot_taken_again_keeps_its_answers_and_asks_only_for_the_rest()
    {
        var answers = new Dictionary<string, string> { ["title"] = "one", ["tenant"] = "blue" };
        var down = true;
        var first = MetadataSnapshot.Take(
            new ComputedMetadata(
                key => key == "secret" && down ? throw new InvalidOperationException(UnreadableMessage) : answers.GetValueOrDefault(key),
                "title",
                "secret"),
            fields: null);
        answers["title"] = "two";
        down = false;

        var again = MetadataSnapshot.Take(first, ["title", "secret", "tenant"]);

        Assert.Equal("one", again["title"]);
        Assert.Equal(UnreadableMessage, Assert.Throws<InvalidOperationException>(() => again["secret"]).Message);
        Assert.False(again.ContainsKey("tenant"));

        // A list with a hole in it is no list.
        Assert.Throws<InvalidOperationException>(() => again.Count);
        Assert.Throws<InvalidOperationException>(() => again.Keys);
        Assert.Throws<InvalidOperationException>(() => again.Values);
        Assert.Throws<InvalidOperationException>(() => again.GetEnumerator());

        var whole = MetadataSnapshot.Take(MetadataSnapshot.Take(answers, fields: null), ["tenant"]);
        Assert.Equal(answers, whole);
        Assert.Equal(answers.Keys, whole.Keys);
        Assert.Equal(answers.Values, whole.Values);
        Assert.Equal(2, whole.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_filter_finds_an_undeclared_key_by_the_comparison_of_an_ordinary_dictionary(bool materialised)
    {
        using var host = await IngestionTestHost.StartAsync(Declare);
        var item = Item("a.txt", "alpha", null) with
        {
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Tenant"] = "red", ["private"] = "yes" },
        };

        var run = await host.Pipeline.RunAsync(
            materialised ? IngestionSource.Items([item], "memory") : Streamed(item),
            options: new IngestionRunOptions { Filter = i => !i.Metadata!.ContainsKey("Private") },
            cancellationToken: Token);

        Assert.Equal(IngestionRunOutcome.Completed, run.Outcome);
        Assert.Equal(0, run.DocumentsSeen);
    }

    [Fact]
    public async Task A_filter_cannot_mistake_a_value_that_was_not_copied_for_one_that_is_not_there()
    {
        using var host = await IngestionTestHost.StartAsync(Declare);
        var item = Item("a.txt", "alpha", null) with { Metadata = new ComputedMetadata(key => key == "title" ? null : key) };
        var seen = new List<bool>();

        var run = await RunAsync(i =>
        {
            seen.Add(i.Metadata!.ContainsKey("tenant"));
            seen.Add(i.Metadata.TryGetValue("title", out _));
            return true;
        });

        Assert.Equal([true, false], seen);
        Assert.Equal(1, run.DocumentsIndexed);

        // Undeclared, and the metadata lists no keys: "private" was never asked for.
        var unanswered = await RunAsync(i => !i.Metadata!.ContainsKey("private"));
        Assert.Equal(IngestionRunOutcome.Failed, unanswered.Outcome);
        Assert.Contains("did not list its keys", unanswered.Failure!.Message, StringComparison.Ordinal);

        Task<IngestionRunResult> RunAsync(Func<DocumentSourceItem, bool> filter) => host.Pipeline.RunAsync(
            Streamed(item), options: new IngestionRunOptions { Filter = filter }, cancellationToken: Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Metadata_that_cannot_be_read_costs_a_filtered_document_nothing_and_any_other_its_chunks(bool materialised)
    {
        using var host = await IngestionTestHost.StartAsync(Declare);
        await RunAsync(host, Item("a.txt", "alpha", "red"));
        DocumentSourceItem[] items = [Unreadable("a.txt"), Item("b.txt", "beta", "blue")];
        var source = materialised ? IngestionSource.Items(items, "memory") : IngestionSource.Items(_ => StreamAsync(items), "memory");

        var filtered = await host.Pipeline.RunAsync(
            source, options: new IngestionRunOptions { Filter = _ => false }, cancellationToken: Token);
        Assert.Equal(IngestionRunOutcome.Completed, filtered.Outcome);
        Assert.Equal(0, filtered.DocumentsSeen);
        Assert.Equal(("red", null), (await RowsAsync(host))["a.txt"]);

        var run = await host.Pipeline.RunAsync(source, cancellationToken: Token);

        Assert.Equal(IngestionRunOutcome.Completed, run.Outcome);
        var failed = Assert.Single(run.Failures);
        Assert.Equal("a.txt", failed.DocumentId);
        Assert.Equal(EdgeErrorCode.IngestionMetadataInvalid, failed.Failure!.Code);
        Assert.Equal(1, run.ChunksRemoved);
        Assert.Equal(1, failed.ChunksRemoved);
        Assert.Equal("b.txt", Assert.Single(await RowsAsync(host)).Key);

        // The host's own fault is the cause: from the copy where the items are materialised, else from the lookup.
        var thrown = await Assert.ThrowsAsync<EdgeIngestionException>(() => host.Pipeline.RunAsync(
            source, options: new IngestionRunOptions { FailFast = true }, cancellationToken: Token));
        Assert.Equal(EdgeErrorCode.IngestionMetadataInvalid, thrown.Code);
        Assert.IsType(materialised ? typeof(NotSupportedException) : typeof(InvalidOperationException), thrown.GetBaseException());

        static async IAsyncEnumerable<DocumentSourceItem> StreamAsync(DocumentSourceItem[] items)
        {
            foreach (var item in items)
            {
                await Task.Yield();
                yield return item;
            }
        }
    }

    [Theory]
    [InlineData("ABORT, 'refused'")]
    [InlineData("IGNORE")]
    public async Task Chunks_of_a_document_with_unreadable_metadata_that_cannot_be_removed_fail_the_run(string raise)
    {
        using var host = await IngestionTestHost.StartAsync(Declare);
        await RunAsync(host, Item("a.txt", "alpha", "red"));
        await ExecuteAsync(host, $"""CREATE TRIGGER "keep" BEFORE DELETE ON "chunks" BEGIN SELECT RAISE({raise}); END""");

        var run = await RunStreamedAsync(host, Unreadable("a.txt"));

        Assert.Equal(IngestionRunOutcome.Failed, run.Outcome);
        Assert.Equal(EdgeErrorCode.IngestionCheckpointWriteFailed, run.Failure!.Code);

        await ExecuteAsync(host, """DROP TRIGGER "keep" """);
        await RunStreamedAsync(host, Unreadable("a.txt"));
        Assert.Empty(await RowsAsync(host));
    }

    [Fact]
    public async Task Unreadable_metadata_without_an_access_field_fails_the_document_and_keeps_its_chunks()
    {
        using var host = await IngestionTestHost.StartAsync(o =>
        {
            o.MetadataFields.Add(new("tenant"));
            o.MetadataFields.Add(new("title"));
            o.MetadataMigrationVersion = 3;
        });
        await RunAsync(host, Item("a.txt", "alpha", "red"));

        var run = await RunStreamedAsync(host, Unreadable("a.txt"));

        Assert.Equal(IngestionRunOutcome.Completed, run.Outcome);
        Assert.Equal(UnreadableMessage, Assert.Single(run.Failures).Failure!.Message);
        Assert.Equal(("red", null), (await RowsAsync(host))["a.txt"]);
    }

    [Fact]
    public async Task Cancelling_while_metadata_is_read_cancels_the_run_and_keeps_the_chunks()
    {
        using var host = await IngestionTestHost.StartAsync(Declare);
        await RunAsync(host, Item("a.txt", "alpha", "red"));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var item = Item("a.txt", "alpha", null) with
        {
            Metadata = new ComputedMetadata(_ =>
            {
                stop.Cancel();
                throw new OperationCanceledException(stop.Token);
            }),
        };

        var run = await RunStreamedAsync(host, item, stop.Token);

        Assert.Equal(IngestionRunOutcome.Cancelled, run.Outcome);
        Assert.Equal(("red", null), (await RowsAsync(host))["a.txt"]);
    }

    [Fact]
    public async Task A_document_replaced_while_no_field_was_declared_is_visited_once_they_are_again()
    {
        await OverOneDatabaseAsync(async root =>
        {
            using (var declared = await IngestionTestHost.StartAsync(Display, root: root).ConfigureAwait(true))
            {
                await RunAsync(declared, Item("a.txt", "alpha", "red")).ConfigureAwait(true);
            }

            using (var undeclared = await IngestionTestHost.StartAsync(root: root).ConfigureAwait(true))
            {
                Assert.Equal(1, (await RunAsync(undeclared, Item("a.txt", "beta", "red")).ConfigureAwait(true)).DocumentsIndexed);
            }

            using var restored = await IngestionTestHost.StartAsync(Display, root: root).ConfigureAwait(true);
            var run = await RunAsync(restored, Item("a.txt", "beta", "red")).ConfigureAwait(true);

            Assert.Equal(0, run.EmbedCalls);
            Assert.Equal(("red", null), (await RowsAsync(restored).ConfigureAwait(true))["a.txt"]);
        });

        // An access field cannot be left out while its column is there.
        static void Display(IngestionOptions o)
        {
            o.SkipUnchangedByTimestamp = true;
            o.MetadataFields.Add(new("tenant"));
            o.MetadataFields.Add(new("title"));
            o.MetadataMigrationVersion = 3;
        }
    }

    [Fact]
    public async Task A_display_value_that_becomes_malformed_is_cleared_even_when_it_encodes_the_same()
    {
        using var host = await IngestionTestHost.StartAsync(Declare);
        await RunAsync(host, Item("a.txt", "alpha", "red", "\uFFFD"));

        await RunAsync(host, Item("a.txt", "alpha", "red", "\uD800"));

        Assert.Equal(("red", null), (await RowsAsync(host))["a.txt"]);
    }

    [Theory]
    [InlineData("NUMERIC", false, false)]
    [InlineData("REAL", false, false)]
    [InlineData("BLOB", false, false)]
    [InlineData("CHARINT", false, false)]
    [InlineData("VARCHAR(16)", false, true)]
    [InlineData("clob", false, true)]
    [InlineData("BIGINT", true, true)]
    [InlineData("INT8", true, true)]
    [InlineData("NUMERIC", true, false)]
    public async Task A_column_that_was_already_there_needs_the_affinity_of_its_field(string stored, bool number, bool accepted)
    {
        await OverOneDatabaseAsync(async root =>
        {
            using (var before = await IngestionTestHost.StartAsync(root: root).ConfigureAwait(true))
            {
                await ExecuteAsync(before, $"""ALTER TABLE "chunks" ADD COLUMN "score" {stored}""").ConfigureAwait(true);
            }

            using var after = await IngestionTestHost.StartAsync(
                o =>
                {
                    o.MetadataFields.Add(new("score") { Type = number ? typeof(long) : typeof(string) });
                    o.MetadataMigrationVersion = 3;
                },
                root: root).ConfigureAwait(true);
            if (accepted)
            {
                var run = await RunAsync(after, Item("a.txt", "alpha", null)).ConfigureAwait(true);
                Assert.Equal(IngestionRunOutcome.Completed, run.Outcome);
                Assert.Equal(1, run.DocumentsIndexed);
                return;
            }

            var error = await Assert.ThrowsAsync<EdgeConfigurationException>(
                () => RunAsync(after, Item("a.txt", "alpha", null))).ConfigureAwait(true);
            Assert.Equal(EdgeErrorCode.IngestionCollectionSchemaMismatch, error.Code);
        });
    }

    [Theory]
    [InlineData("TEXT COLLATE NOCASE", IngestionMetadataKind.Access, false)]
    [InlineData("TEXT COLLATE RTRIM", IngestionMetadataKind.Access, false)]
    [InlineData("TEXT COLLATE binary", IngestionMetadataKind.Access, true)]
    [InlineData("TEXT CHECK (\"tenant\" <> 'x' COLLATE NOCASE) /* COLLATE NOCASE */", IngestionMetadataKind.Access, true)]
    [InlineData("TEXT COLLATE NOCASE", IngestionMetadataKind.Display, true)]
    public async Task An_access_column_that_was_already_there_compares_its_text_exactly(
        string stored, IngestionMetadataKind kind, bool accepted)
    {
        await OverOneDatabaseAsync(async root =>
        {
            using (var before = await IngestionTestHost.StartAsync(root: root).ConfigureAwait(true))
            {
                await ExecuteAsync(before, $"""ALTER TABLE "chunks" ADD COLUMN "tenant" {stored}""").ConfigureAwait(true);
            }

            using var after = await IngestionTestHost.StartAsync(
                o =>
                {
                    o.MetadataFields.Add(new("tenant", kind));
                    o.MetadataMigrationVersion = 3;
                },
                root: root).ConfigureAwait(true);
            if (accepted)
            {
                var run = await RunAsync(after, Item("a.txt", "alpha", "acme")).ConfigureAwait(true);
                Assert.Equal(IngestionRunOutcome.Completed, run.Outcome);
                Assert.Equal(1, run.DocumentsIndexed);
                return;
            }

            var error = await Assert.ThrowsAsync<EdgeConfigurationException>(
                () => RunAsync(after, Item("a.txt", "alpha", "acme"))).ConfigureAwait(true);
            Assert.Equal(EdgeErrorCode.IngestionCollectionSchemaMismatch, error.Code);
        });
    }

    [Fact]
    public async Task Changing_only_the_metadata_rewrites_that_documents_rows_and_embeds_nothing()
    {
        using var host = await IngestionTestHost.StartAsync(Declare);
        var first = await RunAsync(host, Item("a.txt", "alpha", "red", "one"), Item("b.txt", "beta", "blue"));
        Assert.Equal(2, first.DocumentsIndexed);
        Assert.Equal(("red", "one"), (await RowsAsync(host))["a.txt"]);

        // Same bytes, same size, same timestamp: only the host's values moved.
        var second = await RunAsync(host, Item("a.txt", "alpha", "green", "two"), Item("b.txt", "beta", "blue"));

        Assert.Equal(IngestionRunOutcome.Completed, second.Outcome);
        Assert.Equal(0, second.EmbedCalls);
        Assert.Equal(0, second.ChunksAdded);
        Assert.Equal(1, second.DocumentsSkipped);
        var rows = await RowsAsync(host);
        Assert.Equal(("green", "two"), rows["a.txt"]);
        Assert.Equal(("blue", null), rows["b.txt"]);

        var third = await RunAsync(host, Item("a.txt", "alpha", "green", "two"), Item("b.txt", "beta", "blue"));
        Assert.Equal(2, third.DocumentsSkipped);
    }

    [Fact]
    public async Task A_database_from_before_the_fields_gains_them_without_embedding()
    {
        var root = Path.Combine(Path.GetTempPath(), "qedge-ingestion-tests", Guid.NewGuid().ToString("N"));
        try
        {
            using (var before = await IngestionTestHost.StartAsync(o => o.SkipUnchangedByTimestamp = true, root: root))
            {
                Assert.Equal(2, (await RunAsync(before, Documents())).DocumentsIndexed);
            }

            using (var after = await IngestionTestHost.StartAsync(Declare, root: root))
            {
                var run = await RunAsync(after, Documents());
                Assert.Equal(0, run.EmbedCalls);
                Assert.Equal(0, run.DocumentsSkipped);
                Assert.Equal(("red", "one"), (await RowsAsync(after))["a.txt"]);
                Assert.Equal(2, (await RunAsync(after, Documents())).DocumentsSkipped);
            }

            // A policy bump is a host saying "my values mean something else now".
            using var bumped = await IngestionTestHost.StartAsync(
                o =>
                {
                    Declare(o);
                    o.MetadataPolicyVersion = 2;
                },
                root: root);
            var refreshed = await RunAsync(bumped, Documents());
            Assert.Equal(0, refreshed.DocumentsSkipped);
            Assert.Equal(0, refreshed.EmbedCalls);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        static DocumentSourceItem[] Documents() => [Item("a.txt", "alpha", "red", "one"), Item("b.txt", "beta", "blue")];
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a-tenant-name-longer-than-the-sixteen-declared")]
    public async Task A_document_without_a_valid_access_value_leaves_the_index(string? tenant)
    {
        using var host = await IngestionTestHost.StartAsync(Declare);
        await RunAsync(host, Item("a.txt", "alpha", "red"), Item("b.txt", "beta", "blue"));

        var run = await RunAsync(host, Item("a.txt", "alpha", tenant), Item("b.txt", "beta", "blue"));

        var failed = Assert.Single(run.Failures);
        Assert.Equal("a.txt", failed.DocumentId);
        Assert.Equal(EdgeErrorCode.IngestionMetadataInvalid, failed.Failure!.Code);
        Assert.DoesNotContain("a-tenant-name", failed.Failure.Message, StringComparison.Ordinal);
        Assert.Equal("b.txt", Assert.Single(await RowsAsync(host)).Key);
    }

    [Fact]
    public async Task An_oversized_display_value_is_stored_as_null_and_the_document_is_still_indexed()
    {
        using var host = await IngestionTestHost.StartAsync(Declare);

        var run = await RunAsync(host, Item("a.txt", "alpha", "red", "a title past eight"));

        Assert.Equal(1, run.DocumentsIndexed);
        Assert.Equal(("red", null), (await RowsAsync(host))["a.txt"]);
    }

    [Fact]
    public async Task A_new_access_value_reaches_the_stored_rows_even_when_the_embed_fails()
    {
        using var host = await IngestionTestHost.StartAsync(Declare);
        await RunAsync(host, Item("a.txt", "alpha", "red"));

        // New bytes AND a new restriction; the embedder is down, so the old chunk is what is left.
        host.Generator.FailAlways = new InvalidOperationException("the model is gone");
        var run = await RunAsync(host, Item("a.txt", "alpha, rewritten", "green"));

        Assert.NotEqual(IngestionRunOutcome.Completed, run.Outcome);
        Assert.Equal(("green", null), (await RowsAsync(host))["a.txt"]);

        // The host takes the change back before any pass finished under it. The row the first run
        // left describes these very bytes and values, and must not vouch for chunks a stopped pass rewrote.
        host.Generator.FailAlways = null;
        var reverted = await RunAsync(host, Item("a.txt", "alpha", "red"));
        Assert.Equal(0, reverted.DocumentsSkipped);
        Assert.Equal(("red", null), (await RowsAsync(host))["a.txt"]);
        Assert.Equal(1, (await RunAsync(host, Item("a.txt", "alpha", "red"))).DocumentsSkipped);
    }

    [Fact]
    public async Task Chunks_a_stopped_pass_left_without_a_row_take_the_hosts_values_before_the_file_is_opened()
    {
        using var host = await IngestionTestHost.StartAsync(Declare);
        await RunAsync(host, Item("a.txt", "alpha", "red"));

        // What a run suspended inside a new document leaves behind: chunks, and no row yet.
        await ExecuteAsync(host, """DELETE FROM "qedge_ingest_document" """);

        var unreadable = new DocumentSourceItem(
            "a.txt", IngestionMediaTypes.PlainText, _ => throw new IOException("the file is gone"))
        {
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["tenant"] = "green" },
        };
        var run = await RunAsync(host, unreadable);

        Assert.Single(run.Failures);
        Assert.Equal(("green", null), (await RowsAsync(host))["a.txt"]);
    }

    [Fact]
    public async Task A_document_that_failed_for_good_is_skipped_while_its_bytes_and_metadata_stand()
    {
        var malformed = new EdgeExtractionException(EdgeErrorCode.DocumentMalformed, "bad") { ExtractorName = "throwing" };
        using var host = await IngestionTestHost.StartAsync(o =>
        {
            Declare(o);
            o.Extractors.Add(new ThrowingExtractor(malformed));
        });
        Assert.Single((await RunAsync(host, Item("a.txt", "alpha", "red"))).Failures);

        var again = await RunAsync(host, Item("a.txt", "alpha", "red"));

        Assert.Equal(1, again.DocumentsSkipped);
        Assert.Empty(again.Failures);
    }

    [Fact]
    public async Task A_field_redeclared_under_another_type_is_refused_before_anything_is_written()
    {
        var root = Path.Combine(Path.GetTempPath(), "qedge-ingestion-tests", Guid.NewGuid().ToString("N"));
        try
        {
            using (var before = await IngestionTestHost.StartAsync(o => Score(o, typeof(string), 3), root: root))
            {
                await RunAsync(before, Item("a.txt", "alpha", null));
            }

            // "001" and "1" are two strings and one integer. The column keeps the affinity it was
            // created with, so the declaration is refused whether or not the version moved.
            using var after = await IngestionTestHost.StartAsync(o => Score(o, typeof(long), 4), root: root);
            var error = await Assert.ThrowsAsync<EdgeConfigurationException>(
                () => RunAsync(after, Item("a.txt", "alpha", null)));
            Assert.Equal(EdgeErrorCode.IngestionCollectionSchemaMismatch, error.Code);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        static void Score(IngestionOptions o, Type type, int version)
        {
            o.MetadataFields.Add(new("score") { Type = type });
            o.MetadataMigrationVersion = version;
        }
    }

    [Theory]
    [InlineData(IngestionMetadataKind.Access, IngestionMetadataKind.Display, 3)]
    [InlineData(IngestionMetadataKind.Access, IngestionMetadataKind.Display, 4)]
    [InlineData(IngestionMetadataKind.Display, IngestionMetadataKind.Access, 3)]
    [InlineData(IngestionMetadataKind.Display, IngestionMetadataKind.Access, 4)]
    public async Task A_kind_other_than_the_recorded_one_is_refused_before_anything_is_written(
        IngestionMetadataKind recorded, IngestionMetadataKind declared, int version)
    {
        await OverOneDatabaseAsync(async root =>
        {
            using (var before = await IngestionTestHost.StartAsync(o => Tenant(o, recorded), root: root).ConfigureAwait(true))
            {
                await RunAsync(before, Item("a.txt", "alpha", "red")).ConfigureAwait(true);
            }

            // Raising the version does not change a recorded kind either.
            using var after = await IngestionTestHost.StartAsync(
                o => Tenant(o, declared, version), root: root).ConfigureAwait(true);
            var error = await RefusedAsync(after).ConfigureAwait(true);

            Assert.Contains("'tenant'", error, StringComparison.Ordinal);
            Assert.Contains(recorded.ToString(), error, StringComparison.Ordinal);
            Assert.Contains(declared.ToString(), error, StringComparison.Ordinal);
            Assert.Contains($"For {declared}, declare a field under a new name", error, StringComparison.Ordinal);
            Assert.Equal(
                declared == IngestionMetadataKind.Access,
                error.Contains("do not filter for access on it", StringComparison.Ordinal));
            Assert.Equal(["red"], await ColumnAsync(after, """SELECT "tenant" FROM "chunks" """).ConfigureAwait(true));
        });
    }

    [Fact]
    public async Task A_display_field_becomes_an_access_field_under_a_new_name_without_the_documents_own_values()
    {
        await OverOneDatabaseAsync(async root =>
        {
            using (var display = await StartAsync("tenant", IngestionMetadataKind.Display, 3).ConfigureAwait(true))
            {
                await RunAsync(display, Item("a.txt", "alpha", null), Item("b.txt", "beta", null)).ConfigureAwait(true);
                Assert.Equal(["own", "own"], await ColumnAsync(display, """SELECT "tenant" FROM "chunks" """).ConfigureAwait(true));
            }

            using (var sameName = await StartAsync("tenant", IngestionMetadataKind.Access, 4).ConfigureAwait(true))
            {
                await RefusedAsync(sameName).ConfigureAwait(true);
            }

            using var newName = await StartAsync("tenant_access", IngestionMetadataKind.Access, 5).ConfigureAwait(true);
            const string Stored = """SELECT "document_id" || '|' || coalesce("tenant_access", '-') FROM "chunks" ORDER BY 1""";
            Assert.Equal(["a.txt|-", "b.txt|-"], await ColumnAsync(newName, Stored).ConfigureAwait(true));

            var hosted = Item("b.txt", "beta", null) with
            {
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["tenant_access"] = "blue" },
            };
            var run = await RunAsync(newName, Item("a.txt", "alpha", null), hosted).ConfigureAwait(true);

            Assert.Equal(EdgeErrorCode.IngestionMetadataInvalid, Assert.Single(run.Failures).Failure!.Code);
            Assert.Equal(["b.txt|blue"], await ColumnAsync(newName, Stored).ConfigureAwait(true));

            Task<IngestionTestHost> StartAsync(string field, IngestionMetadataKind kind, int version) =>
                IngestionTestHost.StartAsync(
                    o =>
                    {
                        o.Extractors.Add(new SelfTaggingExtractor(field));
                        o.MetadataFields.Add(new(field, kind));
                        o.MetadataMigrationVersion = version;
                    },
                    root: root);
        });
    }

    [Fact]
    public async Task Columns_without_a_recorded_kind_are_refused_until_the_migration_runs_again()
    {
        await OverOneDatabaseAsync(async root =>
        {
            using (var preview = await IngestionTestHost.StartAsync(Declare, root: root).ConfigureAwait(true))
            {
                await RunAsync(preview, Item("a.txt", "alpha", "red")).ConfigureAwait(true);
                await ExecuteAsync(preview, $"""DROP TABLE IF EXISTS "{KindTable}" """).ConfigureAwait(true);
            }

            using (var unrecorded = await IngestionTestHost.StartAsync(Declare, root: root).ConfigureAwait(true))
            {
                var error = await RefusedAsync(unrecorded).ConfigureAwait(true);
                Assert.Contains("'tenant'", error, StringComparison.Ordinal);
                Assert.Contains("no record", error, StringComparison.Ordinal);
                Assert.Contains("MetadataMigrationVersion", error, StringComparison.Ordinal);
            }

            using (var recorded = await StartAsync(IngestionMetadataKind.Access, 4).ConfigureAwait(true))
            {
                var run = await RunAsync(recorded, Item("a.txt", "alpha", "red")).ConfigureAwait(true);
                Assert.Equal(1, run.DocumentsSkipped);
                Assert.Equal(("red", null), (await RowsAsync(recorded).ConfigureAwait(true))["a.txt"]);
            }

            using var changed = await StartAsync(IngestionMetadataKind.Display, 5).ConfigureAwait(true);
            await RefusedAsync(changed).ConfigureAwait(true);

            Task<IngestionTestHost> StartAsync(IngestionMetadataKind kind, int version) => IngestionTestHost.StartAsync(
                o =>
                {
                    Declare(o);
                    o.MetadataFields[0] = new("tenant", kind) { MaxLength = 16, IsIndexed = true };
                    o.MetadataMigrationVersion = version;
                },
                root: root);
        });
    }

    [Theory]
    [InlineData("DROP TABLE \"" + KindTable + "\"", false)]
    [InlineData("DROP TABLE \"" + KindTable + "\"", true)]
    [InlineData("DELETE FROM \"" + KindTable + "\"", false)]
    public async Task Unrecorded_columns_nobody_declares_are_refused_until_they_are_declared_or_dropped(string lose, bool drop)
    {
        await OverOneDatabaseAsync(async root =>
        {
            // Both collections keep their state under one prefix, and "notes" has a column of the host's own.
            using (var before = await StartAsync(Declare).ConfigureAwait(true))
            {
                await RunAsync(before, "chunks", "red").ConfigureAwait(true);
                await RunAsync(before, "notes", null).ConfigureAwait(true);
                await ExecuteAsync(before, """ALTER TABLE "notes" ADD COLUMN "remark" TEXT""").ConfigureAwait(true);
                await ExecuteAsync(before, lose).ConfigureAwait(true);
            }

            using (var undeclared = await StartAsync(null).ConfigureAwait(true))
            {
                var error = await RefusedAsync(undeclared, "chunks").ConfigureAwait(true);
                Assert.Contains("'tenant', 'title'", error, StringComparison.Ordinal);
                Assert.Contains("MetadataMigrationVersion", error, StringComparison.Ordinal);
                Assert.Equal(1, (await RunAsync(undeclared, "notes", null).ConfigureAwait(true)).DocumentsSkipped);

                if (drop)
                {
                    await ExecuteAsync(
                        undeclared,
                        """
                        DROP INDEX "chunks_tenant_index";
                        ALTER TABLE "chunks" DROP COLUMN "tenant";
                        ALTER TABLE "chunks" DROP COLUMN "title";
                        """).ConfigureAwait(true);
                    Assert.Equal(1, (await RunAsync(undeclared, "chunks", null).ConfigureAwait(true)).DocumentsSkipped);
                    return;
                }
            }

            using var declared = await StartAsync(o =>
            {
                Declare(o);
                o.MetadataMigrationVersion = 6;
            }).ConfigureAwait(true);
            Assert.Equal(1, (await RunAsync(declared, "chunks", "red").ConfigureAwait(true)).DocumentsSkipped);

            Task<IngestionTestHost> StartAsync(Action<IngestionOptions>? configure) => IngestionTestHost.StartAsync(
                configure,
                configure: edge => edge.AddIngestion(4, o =>
                {
                    o.CollectionName = "notes";
                    o.Model = o.Model with { EmbeddingRevision = "recording-v1" };
                }),
                root: root);

            static Task<IngestionRunResult> RunAsync(IngestionTestHost host, string collection, string? tenant) =>
                host.Pipeline.RunAsync(
                    IngestionSource.Items([Item("a.txt", "alpha", tenant)], "memory"), collection, cancellationToken: Token);
        });
    }

    [Fact]
    public async Task A_host_whose_own_column_outlives_the_dropped_fields_can_clear_the_fingerprints()
    {
        await OverOneDatabaseAsync(async root =>
        {
            using (var before = await IngestionTestHost.StartAsync(Declare, root: root).ConfigureAwait(true))
            {
                await RunAsync(before, Item("a.txt", "alpha", "red")).ConfigureAwait(true);
                await ExecuteAsync(
                    before,
                    $"""
                     DROP TABLE "{KindTable}";
                     DROP INDEX "chunks_tenant_index";
                     ALTER TABLE "chunks" DROP COLUMN "tenant";
                     ALTER TABLE "chunks" DROP COLUMN "title";
                     ALTER TABLE "chunks" ADD COLUMN "remark" TEXT;
                     ALTER TABLE "chunks" ADD COLUMN " " TEXT;
                     """).ConfigureAwait(true);
            }

            using var after = await IngestionTestHost.StartAsync(root: root).ConfigureAwait(true);
            var error = await RefusedAsync(after).ConfigureAwait(true);
            Assert.Contains("'remark'", error, StringComparison.Ordinal);
            Assert.Contains("set metadata_hash to NULL in the collection's rows of 'qedge_ingest_document'", error, StringComparison.Ordinal);

            await ExecuteAsync(
                after, """UPDATE "qedge_ingest_document" SET "metadata_hash" = NULL WHERE "collection" = 'chunks'""").ConfigureAwait(true);
            Assert.Equal(1, (await RunAsync(after, Item("a.txt", "alpha", null)).ConfigureAwait(true)).DocumentsSkipped);
        });
    }

    [Fact]
    public async Task A_hosts_own_table_under_the_records_name_does_not_stop_a_run_without_fields()
    {
        using var host = await IngestionTestHost.StartAsync();
        await ExecuteAsync(
            host,
            $"""
             CREATE TABLE "{KindTable}" ("collection" TEXT, "field" TEXT, "kind" TEXT);
             INSERT INTO "{KindTable}" VALUES('chunks', 'remark', 'Access');
             ALTER TABLE "chunks" ADD COLUMN "remark" TEXT;
             """);

        Assert.Equal(1, (await RunAsync(host, Item("a.txt", "alpha", null))).DocumentsIndexed);
    }

    [Fact]
    public async Task The_record_is_found_whatever_the_case_of_its_table_name()
    {
        using var host = await IngestionTestHost.StartAsync(Declare);
        await ExecuteAsync(
            host,
            $"""ALTER TABLE "{KindTable}" RENAME TO "x"; ALTER TABLE "x" RENAME TO "{KindTable.ToUpperInvariant()}" """);

        Assert.Equal(1, (await RunAsync(host, Item("a.txt", "alpha", "red"))).DocumentsIndexed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_recorded_access_field_nobody_declares_is_refused_while_its_column_is_there(bool declareAnother)
    {
        await OverOneDatabaseAsync(async root =>
        {
            using (var before = await IngestionTestHost.StartAsync(Declare, root: root).ConfigureAwait(true))
            {
                await RunAsync(before, Item("a.txt", "alpha", "red")).ConfigureAwait(true);
            }

            using var after = await IngestionTestHost.StartAsync(
                o =>
                {
                    if (declareAnother)
                    {
                        o.MetadataFields.Add(new("title") { MaxLength = 8 });
                        o.MetadataMigrationVersion = 3;
                    }
                },
                root: root).ConfigureAwait(true);
            Assert.Contains("'tenant'", await RefusedAsync(after).ConfigureAwait(true), StringComparison.Ordinal);

            await ExecuteAsync(after, """DROP INDEX "chunks_tenant_index" """).ConfigureAwait(true);
            await ExecuteAsync(after, """ALTER TABLE "chunks" DROP COLUMN "tenant" """).ConfigureAwait(true);
            Assert.Equal(
                IngestionRunOutcome.Completed,
                (await RunAsync(after, Item("a.txt", "alpha", null)).ConfigureAwait(true)).Outcome);
        });
    }

    [Fact]
    public async Task Two_collections_in_one_database_each_keep_their_own_kind()
    {
        await OverOneDatabaseAsync(async root =>
        {
            using (var host = await StartAsync(IngestionMetadataKind.Access, IngestionMetadataKind.Display).ConfigureAwait(true))
            {
                Assert.Single((await IngestAsync(host, "chunks").ConfigureAwait(true)).Failures);
                Assert.Empty((await IngestAsync(host, "notes").ConfigureAwait(true)).Failures);
            }

            using var swapped = await StartAsync(IngestionMetadataKind.Display, IngestionMetadataKind.Access).ConfigureAwait(true);
            await RefusedAsync(swapped, "chunks").ConfigureAwait(true);
            await RefusedAsync(swapped, "notes").ConfigureAwait(true);

            Task<IngestionTestHost> StartAsync(IngestionMetadataKind chunks, IngestionMetadataKind notes) =>
                IngestionTestHost.StartAsync(
                    o => Tenant(o, chunks),
                    configure: edge => edge.AddIngestion(4, o =>
                    {
                        o.CollectionName = "notes";
                        o.StateTablePrefix = "notes_state";
                        o.Model = o.Model with { EmbeddingRevision = "recording-v1" };
                        Tenant(o, notes, 6);
                    }),
                    root: root);

            static Task<IngestionRunResult> IngestAsync(IngestionTestHost host, string collection) => host.Pipeline.RunAsync(
                IngestionSource.Items([Item("a.txt", "alpha", null)], "memory"), collection, cancellationToken: Token);
        });
    }

    [Theory]
    [InlineData("chunks", "other_state")]
    [InlineData("CHUNKS", "qedge_ingest")]
    [InlineData("CHUNKS", "other_state")]
    public async Task Another_prefix_or_spelling_of_the_collection_finds_the_same_record(string collection, string prefix)
    {
        await OverOneDatabaseAsync(async root =>
        {
            // Nothing is written, so no embedding claim is there to refuse the second registration.
            using (await IngestionTestHost.StartAsync(o => Tenant(o, IngestionMetadataKind.Access), root: root).ConfigureAwait(true))
            {
            }

            using var after = await IngestionTestHost.StartAsync(
                o =>
                {
                    o.CollectionName = collection;
                    o.StateTablePrefix = prefix;
                    Tenant(o, IngestionMetadataKind.Display, 6);
                },
                migrationVersion: 4,
                root: root).ConfigureAwait(true);
            Assert.Contains("Access", await RefusedAsync(after).ConfigureAwait(true), StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData("\"unrelated\" TEXT")]
    [InlineData("\"collection\" TEXT, \"field\" TEXT, \"kind\" TEXT")]
    public async Task A_kind_that_cannot_be_recorded_takes_its_column_back(string hostColumns)
    {
        await OverOneDatabaseAsync(async root =>
        {
            using (var before = await IngestionTestHost.StartAsync(root: root).ConfigureAwait(true))
            {
                await ExecuteAsync(before, $"""CREATE TABLE "{KindTable}" ({hostColumns})""").ConfigureAwait(true);
            }

            await Assert.ThrowsAnyAsync<EdgeException>(
                () => IngestionTestHost.StartAsync(Declare, root: root)).ConfigureAwait(true);

            using var after = await IngestionTestHost.StartAsync(root: root).ConfigureAwait(true);
            Assert.DoesNotContain(
                "tenant", await ColumnAsync(after, "SELECT name FROM pragma_table_info('chunks')").ConfigureAwait(true));
            Assert.Equal(["0"], await ColumnAsync(after, $"SELECT CAST(COUNT(*) AS TEXT) FROM \"{KindTable}\"").ConfigureAwait(true));
        });
    }

    [Fact]
    public async Task An_index_name_another_table_owns_is_refused()
    {
        using var host = await IngestionTestHost.StartAsync(Declare);

        // What CREATE INDEX IF NOT EXISTS leaves when collection "a" with field "b_c" and collection
        // "a_b" with field "c" share a database: one index, on whichever table came first.
        await ExecuteAsync(host, """DROP INDEX "chunks_tenant_index" """);
        await ExecuteAsync(host, """CREATE TABLE "other" ("x" TEXT)""");
        await ExecuteAsync(host, """CREATE INDEX "chunks_tenant_index" ON "other"("x")""");

        var error = await Assert.ThrowsAsync<EdgeConfigurationException>(
            () => RunAsync(host, Item("a.txt", "alpha", "red")));
        Assert.Equal(EdgeErrorCode.IngestionCollectionSchemaMismatch, error.Code);
    }

    [Fact]
    public async Task A_display_value_the_host_stops_supplying_is_cleared_on_the_unchanged_chunks()
    {
        using var host = await IngestionTestHost.StartAsync(Declare);
        await RunAsync(host, Item("a.txt", "alpha", "red", "one"));

        var run = await RunAsync(host, Item("a.txt", "alpha", "red"));

        Assert.Equal(0, run.EmbedCalls);
        Assert.Equal(("red", null), (await RowsAsync(host))["a.txt"]);
    }

    [Fact]
    public async Task A_reused_vector_is_stored_under_the_receiving_documents_metadata()
    {
        using var host = await IngestionTestHost.StartAsync(Declare);
        await RunAsync(host, Item("a.txt", "alpha", "red", "one"));

        var run = await RunAsync(host, Item("a.txt", "alpha", "red", "one"), Item("copy.txt", "alpha", "blue"));

        Assert.Equal(0, run.EmbedCalls);
        var rows = await RowsAsync(host);
        Assert.Equal(("red", "one"), rows["a.txt"]);
        Assert.Equal(("blue", null), rows["copy.txt"]);
    }

    [Fact]
    public void A_bad_declaration_is_refused_at_registration()
    {
        Assert.Equal(EdgeErrorCode.IngestionOptionsInvalid, Refused(o => Add(o, new(IngestionColumns.Text))));
        Assert.Equal(EdgeErrorCode.IngestionOptionsInvalid, Refused(o => Add(o, new("Tenant"))));
        Assert.Equal(EdgeErrorCode.IngestionOptionsInvalid, Refused(o => Add(o, new("tenant"), new("tenant"))));
        Assert.Equal(EdgeErrorCode.IngestionOptionsInvalid, Refused(o => Add(o, new("score") { Type = typeof(int) })));
        Assert.Equal(EdgeErrorCode.IngestionOptionsInvalid, Refused(o => Add(o, new("title") { MaxLength = 0 })));
        Assert.Equal(EdgeErrorCode.IngestionOptionsInvalid, Refused(o => Add(o, new("tenant", (IngestionMetadataKind)7))));

        // Strict mode asks the extractors before it writes; an access value is written before it asks them.
        Assert.Equal(EdgeErrorCode.IngestionOptionsInvalid, Refused(o =>
        {
            Add(o, new("tenant", IngestionMetadataKind.Access));
            o.StrictRecipe = true;
        }));

        // The columns arrive through a migration the host numbers, above ingestion's own two.
        Assert.Equal(EdgeErrorCode.IngestionMigrationVersionConflict, Refused(o => o.MetadataFields.Add(new("tenant"))));
        Assert.Equal(EdgeErrorCode.IngestionMigrationVersionConflict, Refused(o =>
        {
            o.MetadataFields.Add(new("tenant"));
            o.MetadataMigrationVersion = 2;
        }));

        Assert.Equal(
            EdgeErrorCode.IngestionOptionsInvalid,
            Assert.Throws<EdgeConfigurationException>(() =>
                IngestionTestHost.Build(edge => edge.AddIngestion(1, Declare).AddIndexMigrations(4)).Dispose()).Code);

        static void Add(IngestionOptions o, IngestionMetadataField field, IngestionMetadataField? second = null)
        {
            o.MetadataFields.Add(field);
            if (second is not null)
            {
                o.MetadataFields.Add(second);
            }

            o.MetadataMigrationVersion = 3;
        }

        static EdgeErrorCode Refused(Action<IngestionOptions> configure) =>
            Assert.Throws<EdgeConfigurationException>(() =>
                IngestionTestHost.Build(edge => edge.AddIngestion(1, configure)).Dispose()).Code;
    }

    /// <summary>Two or more hosts over one database: what a restart under another configuration sees.</summary>
    private static async Task OverOneDatabaseAsync(Func<string, Task> test)
    {
        var root = Path.Combine(Path.GetTempPath(), "qedge-ingestion-tests", Guid.NewGuid().ToString("N"));
        try
        {
            await test(root).ConfigureAwait(true);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static void Declare(IngestionOptions o)
    {
        o.SkipUnchangedByTimestamp = true;
        o.MetadataFields.Add(new("tenant", IngestionMetadataKind.Access) { MaxLength = 16, IsIndexed = true });
        o.MetadataFields.Add(new("title") { MaxLength = 8 });
        o.MetadataMigrationVersion = 3;
    }

    private const string KindTable = "qedge_ingest_metadata_kind";

    private static void Tenant(IngestionOptions o, IngestionMetadataKind kind, int version = 3)
    {
        o.MetadataFields.Add(new("tenant", kind));
        o.MetadataMigrationVersion = version;
    }

    /// <summary>The message of a run refused before it embedded or wrote anything.</summary>
    private static async Task<string> RefusedAsync(IngestionTestHost host, string? collection = null)
    {
        var read = false;
        var error = await Assert.ThrowsAsync<EdgeConfigurationException>(() => host.Pipeline.RunAsync(
            IngestionSource.Items(_ => StreamAsync(), "memory"), collection, cancellationToken: Token)).ConfigureAwait(false);
        Assert.Equal(EdgeErrorCode.IngestionCollectionSchemaMismatch, error.Code);
        Assert.False(read);
        Assert.Equal(0, host.Generator.CallCount);
        return error.Message;

        async IAsyncEnumerable<DocumentSourceItem> StreamAsync()
        {
            read = true;
            await Task.Yield();
            yield return Item("a.txt", "alpha", null);
        }
    }

    private static async Task<IReadOnlyList<string>> ColumnAsync(IngestionTestHost host, string sql)
    {
        var connection = await host.Database.OpenConnectionAsync(Token).ConfigureAwait(false);
        await using var lease = connection.ConfigureAwait(false);
        return await connection.QueryAsync(sql, reader => reader.GetString(0), cancellationToken: Token).ConfigureAwait(false);
    }

    private static DocumentSourceItem Item(string id, string text, string? tenant, string? title = null)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        if (tenant is not null)
        {
            metadata["tenant"] = tenant;
        }

        if (title is not null)
        {
            metadata["title"] = title;
        }

        return new(id, IngestionMediaTypes.PlainText, _ => new ValueTask<Stream>(new MemoryStream(bytes, writable: false)))
        {
            // A declared size and a constant time: the timestamp gate skips a document nothing else changed.
            SizeBytes = bytes.Length,
            LastModifiedUtc = s_stamp,
            Metadata = metadata,
        };
    }

    private static Task<IngestionRunResult> RunAsync(IngestionTestHost host, params DocumentSourceItem[] items) =>
        host.Pipeline.RunAsync(IngestionSource.Items(items, "memory"), cancellationToken: Token);

    private const string UnreadableMessage = "the directory is down";

    private static DocumentSourceItem Unreadable(string id) => Item(id, "alpha", null) with
    {
        Metadata = new ComputedMetadata(_ => throw new InvalidOperationException(UnreadableMessage)),
    };

    /// <summary>The streaming overload, which hands the runner the host's own dictionary.</summary>
    private static Task<IngestionRunResult> RunStreamedAsync(
        IngestionTestHost host, DocumentSourceItem item, CancellationToken? cancellationToken = null) =>
        host.Pipeline.RunAsync(Streamed(item), cancellationToken: cancellationToken ?? Token);

    private static IngestionSource Streamed(DocumentSourceItem item)
    {
        return IngestionSource.Items(_ => StreamAsync(), "memory");

        async IAsyncEnumerable<DocumentSourceItem> StreamAsync()
        {
            await Task.Yield();
            yield return item;
        }
    }

    /// <summary>What a host that reuses its dictionary does to an item it already yielded.</summary>
    private static bool Retag(DocumentSourceItem item, string tenant)
    {
        ((Dictionary<string, string>)item.Metadata!)["tenant"] = tenant;
        return true;
    }

    private static async Task ExecuteAsync(IngestionTestHost host, string sql)
    {
        var connection = await host.Database.OpenConnectionAsync(Token).ConfigureAwait(false);
        await using var lease = connection.ConfigureAwait(false);
        await connection.ExecuteAsync(sql, parameters: null, Token).ConfigureAwait(false);
    }

    /// <summary>The stored (tenant, title) of each document. Every document here is one chunk.</summary>
    private static async Task<Dictionary<string, (string? Tenant, string? Title)>> RowsAsync(IngestionTestHost host)
    {
        var connection = await host.Database.OpenConnectionAsync(Token).ConfigureAwait(false);
        await using var lease = connection.ConfigureAwait(false);
        var rows = await connection.QueryAsync(
            $"SELECT \"{IngestionColumns.DocumentId}\", \"tenant\", \"title\" FROM \"chunks\"",
            reader => (
                Id: reader.GetString(0),
                Tenant: reader.IsDBNull(1) ? null : reader.GetString(1),
                Title: reader.IsDBNull(2) ? null : reader.GetString(2)),
            cancellationToken: Token).ConfigureAwait(false);
        return rows.ToDictionary(r => r.Id, r => (r.Tenant, r.Title), StringComparer.Ordinal);
    }

    private sealed class Callback(Action action) : IProgress<IngestionProgress>
    {
        public void Report(IngestionProgress value) => action();
    }

    /// <summary>An item with a value for each tenant, and a comparer that says which of them "tenant" is.</summary>
    private static DocumentSourceItem Switching(SwitchingComparer comparer) => Item("a.txt", "alpha", null) with
    {
        Metadata = new Dictionary<string, string>(comparer) { ["tenant-blue"] = "blue", ["tenant-red"] = "red" },
    };

    /// <summary>Finds the key "tenant" under whichever tenant is the current one.</summary>
    private sealed class SwitchingComparer : IEqualityComparer<string>
    {
        public string Tenant { get; set; } = "";

        public bool Equals(string? x, string? y) => Resolve(x) == Resolve(y);

        public int GetHashCode(string obj) => StringComparer.Ordinal.GetHashCode(Resolve(obj)!);

        private string? Resolve(string? key) => key == "tenant" ? $"tenant-{Tenant}" : key;
    }

    /// <summary>Metadata a host looks up on demand: it answers for a key, and lists the ones it is given, if any.</summary>
    private sealed class ComputedMetadata(Func<string, string?> value, params string[] keys) : IReadOnlyDictionary<string, string>
    {
        public int Count => throw new NotSupportedException();

        public IEnumerable<string> Keys => keys.Length != 0 ? keys : throw new NotSupportedException();

        public IEnumerable<string> Values => throw new NotSupportedException();

        public string this[string key] => value(key) ?? throw new KeyNotFoundException();

        public bool ContainsKey(string key) => value(key) is not null;

        public bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out string found) =>
            (found = value(key)) is not null;

        public IEnumerator<KeyValuePair<string, string>> GetEnumerator() =>
            Keys.Select(key => KeyValuePair.Create(key, this[key])).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>Picks the document's content by the item's tenant, and with a tenant given takes that one's only.</summary>
    private sealed class TenantExtractor(string? only = null) : IDocumentExtractor
    {
        public List<string> Extracted { get; } = [];

        public Action<DocumentSourceItem>? OnCanExtract { get; init; }

        public Action<DocumentSourceItem>? OnExtract { get; init; }

        public string Id => "tenant";

        public int Version => 1;

        public IReadOnlyList<string> Extensions => [".txt"];

        public IReadOnlyList<string> MediaTypes => [IngestionMediaTypes.PlainText];

        public bool CanExtract(DocumentSourceItem item)
        {
            OnCanExtract?.Invoke(item);
            return only is null || item.Metadata!["tenant"] == only;
        }

        public ValueTask<ExtractedDocument> ExtractAsync(
            DocumentSourceItem item, ExtractionContext context, CancellationToken cancellationToken)
        {
            OnExtract?.Invoke(item);
            var tenant = item.Metadata!["tenant"];
            Extracted.Add(tenant);
            var content = item with { OpenAsync = _ => new ValueTask<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(tenant))) };
            return new PlainTextExtractor().ExtractAsync(content, context, cancellationToken);
        }
    }

    /// <summary>Accepts nothing, and throws instead once it is given a fault.</summary>
    private sealed class RefusingExtractor : IDocumentExtractor
    {
        public Exception? Fault { get; set; }

        public string Id => "refusing";

        public int Version => 1;

        public IReadOnlyList<string> Extensions => [".txt"];

        public IReadOnlyList<string> MediaTypes => [IngestionMediaTypes.PlainText];

        public bool CanExtract(DocumentSourceItem item) => Fault is null ? false : throw Fault;

        public ValueTask<ExtractedDocument> ExtractAsync(
            DocumentSourceItem item, ExtractionContext context, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    /// <summary>Finds a value for <paramref name="field"/> in every document it opens, as one that tags itself would supply.</summary>
    private sealed class SelfTaggingExtractor(string field) : IDocumentExtractor
    {
        public string Id => "self-tagging";

        public int Version => 1;

        public IReadOnlyList<string> Extensions => [".txt"];

        public IReadOnlyList<string> MediaTypes => [IngestionMediaTypes.PlainText];

        public bool CanExtract(DocumentSourceItem item) => true;

        public async ValueTask<ExtractedDocument> ExtractAsync(
            DocumentSourceItem item, ExtractionContext context, CancellationToken cancellationToken)
        {
            var document = await new PlainTextExtractor().ExtractAsync(item, context, cancellationToken).ConfigureAwait(false);
            return document with { Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { [field] = "own" } };
        }
    }
}
