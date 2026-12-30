using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Qavren.Edge.Benchmarks.Infrastructure;
using Qavren.Edge.Sqlite;
using Qavren.Edge.Sqlite.Vec;

namespace Qavren.Edge.Benchmarks.Sqlite;

// Destructive workload confined to EdgeHostScope's disposable scratch directory.
internal static class MaintenanceStudy
{
    private const int Rows = 8192;
    private const string CreateDocs = "CREATE VIRTUAL TABLE docs USING fts5(body);";

    internal static async Task RunAsync()
    {
        Console.WriteLine("keep_pct phase rows db_bytes wal_bytes free_pages median_knn_ms sampled_extra_bytes");
        foreach (var keep in new[] { 90, 50, 10 })
        {
            using var host = EdgeHostScope.Start("sqlite-maintenance", sqlite: true);
            using var source = await host.Database.OpenConnectionAsync().ConfigureAwait(false);
            await SqliteBench.CreateVecTableAsync(source, 256).ConfigureAwait(false);
            var blobs = SqliteBench.Blobs(Synthetic.UnitVectors(Rows, Synthetic.Seed));
            await SqliteBench.InsertVectorsAsync(host.Database, blobs).ConfigureAwait(false);
            await source.ExecuteAsync(CreateDocs + """
                INSERT INTO docs(rowid,body) SELECT rowid,printf('amber %d %0400d',rowid,rowid) FROM bench_vec;
                PRAGMA wal_autocheckpoint=0;
                PRAGMA wal_checkpoint(TRUNCATE);
                """).ConfigureAwait(false);

            var query = Synthetic.UnitVector(new Random(Synthetic.Seed + 1));
            var directory = new DirectoryInfo(host.Paths.Root);
            var extra = await PeakAsync(directory, () => ChurnAsync(source, keep)).ConfigureAwait(false);
            if (extra < new FileInfo(source.DataSource + "-wal").Length)
            {
                throw new InvalidOperationException("Storage sample missed the committed WAL.");
            }

            var vectors = await VectorsAsync(source).ConfigureAwait(false);
            var docs = await DocumentsAsync(source).ConfigureAwait(false);
            var matches = await MatchesAsync(source).ConfigureAwait(false);
            var hits = await Knn.QueryAsync(source, SqliteBench.VecTableName, query, 10).ConfigureAwait(false);
            if (vectors.Count != Enumerable.Range(0, Rows).Count(i => i % 100 < keep)
                || docs.Count != vectors.Count || matches.Count == 0 || hits.Count != 10)
            {
                throw new InvalidOperationException("Unexpected churn fixture.");
            }

            async Task ReportAsync(string phase, SqliteConnection db, long peak)
            {
                if (!vectors.SequenceEqual(await VectorsAsync(db).ConfigureAwait(false))
                    || !docs.SequenceEqual(await DocumentsAsync(db).ConfigureAwait(false))
                    || !matches.SequenceEqual(await MatchesAsync(db).ConfigureAwait(false)))
                {
                    throw new InvalidOperationException($"Content or FTS mismatch after {phase}.");
                }

                var times = new double[15];
                for (var i = -1; i < times.Length; i++)
                {
                    var start = Stopwatch.GetTimestamp();
                    var result = await Knn.QueryAsync(db, SqliteBench.VecTableName, query, 10).ConfigureAwait(false);
                    var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if (!hits.SequenceEqual(result))
                    {
                        throw new InvalidOperationException($"KNN mismatch after {phase}.");
                    }

                    if (i >= 0)
                    {
                        times[i] = ms;
                    }
                }

                Array.Sort(times);
                var free = await db.ScalarAsync<long>("PRAGMA freelist_count").ConfigureAwait(false);
                var main = new FileInfo(db.DataSource).Length;
                var wal = new FileInfo(db.DataSource + "-wal");
                Console.WriteLine(FormattableString.Invariant(
                    $"{keep} {phase} {vectors.Count} {main} {(wal.Exists ? wal.Length : 0)} {free} {times[7]:F3} {peak}"));
            }

            await ReportAsync("churn", source, extra).ConfigureAwait(false);
            extra = await PeakAsync(directory, () => source.ExecuteAsync("PRAGMA wal_checkpoint(TRUNCATE)")).ConfigureAwait(false);
            await ReportAsync("checkpoint", source, extra).ConfigureAwait(false);
            using var compact = ScratchCopy(directory, "vacuum.db");
            extra = await PeakAsync(directory, () => source.ExecuteAsync(
                "VACUUM INTO $path", [new("$path", compact.DataSource)])).ConfigureAwait(false);
            compact.Open();
            await ReportAsync("vacuum", compact, extra).ConfigureAwait(false);

            using var rebuilt = ScratchCopy(directory, "rebuilt.db");
            extra = await PeakAsync(directory, async () =>
            {
                rebuilt.Open();
                await SqliteBench.CreateVecTableAsync(rebuilt, 256).ConfigureAwait(false);
                await rebuilt.ExecuteAsync(CreateDocs + """
                    ATTACH DATABASE $source AS old;
                    BEGIN;
                    INSERT INTO main.bench_vec(rowid,embedding) SELECT rowid,embedding FROM old.bench_vec ORDER BY rowid;
                    INSERT INTO main.docs(rowid,body) SELECT rowid,body FROM old.docs ORDER BY rowid;
                    COMMIT;
                    DETACH DATABASE old;
                    """, [new("$source", source.DataSource)]).ConfigureAwait(false);
            }).ConfigureAwait(false);
            await ReportAsync("rebuild", rebuilt, extra).ConfigureAwait(false);
        }
    }

    private static SqliteConnection ScratchCopy(DirectoryInfo directory, string name) =>
        new(new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory.FullName, name), Pooling = false }.ToString());

    private static Task<IReadOnlyList<(long, string)>> VectorsAsync(SqliteConnection db) =>
        db.QueryAsync("SELECT rowid,hex(embedding) FROM bench_vec ORDER BY rowid", r => (r.GetInt64(0), r.GetString(1)));

    private static Task<IReadOnlyList<(long, string)>> DocumentsAsync(SqliteConnection db) =>
        db.QueryAsync("SELECT rowid,body FROM docs ORDER BY rowid", r => (r.GetInt64(0), r.GetString(1)));

    private static Task<IReadOnlyList<long>> MatchesAsync(SqliteConnection db) =>
        db.QueryAsync("SELECT rowid FROM docs WHERE docs MATCH 'cobalt' ORDER BY rowid", r => r.GetInt64(0));

    private static async Task ChurnAsync(SqliteConnection db, int keep)
    {
        var random = new Random(Synthetic.Seed + 2);
        await db.ExecuteAsync("BEGIN").ConfigureAwait(false);
        for (var id = 7; id <= Rows; id += 7)
        {
            await db.ExecuteAsync("UPDATE bench_vec SET embedding=$v WHERE rowid=$id",
                [new("$v", VecBlob.From(Synthetic.UnitVector(random))), new("$id", id)]).ConfigureAwait(false);
        }

        await db.ExecuteAsync("""
            UPDATE docs SET body='cobalt ' || body WHERE rowid%7=0;
            DELETE FROM bench_vec WHERE (rowid-1)%100 >= $keep;
            DELETE FROM docs WHERE (rowid-1)%100 >= $keep;
            COMMIT;
            """, [new("$keep", keep)]).ConfigureAwait(false);
    }

    // Sample only the scratch directory. Short-lived files between samples may be missed.
    private static async Task<long> PeakAsync(DirectoryInfo directory, Func<Task> action)
    {
        // Windows directory enumeration can return stale lengths for an open WAL.
        long Bytes() => directory.GetFiles().Sum(file =>
        {
            file.Refresh();
            return file.Exists ? file.Length : 0L;
        });
        var baseline = Bytes();
        var peak = baseline;
        var work = Task.Run(action);
        while (!work.IsCompleted)
        {
            peak = Math.Max(peak, Bytes());
            await Task.Delay(2).ConfigureAwait(false);
        }

        await work.ConfigureAwait(false);
        return Math.Max(peak, Bytes()) - baseline;
    }
}
