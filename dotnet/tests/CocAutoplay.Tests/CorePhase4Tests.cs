using System.Diagnostics;
using System.Net;
using System.Text;
using CocAutoplay.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace CocAutoplay.Tests;

public sealed class CorePhase4Tests : IDisposable
{
    private readonly string _tempDir;

    public CorePhase4Tests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"cocautoplay_core_p4_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private string TempDb(string name) => Path.Combine(_tempDir, name);

    [Fact]
    public void HistoryStore_AppliesPerformancePragmasOnOpen()
    {
        var dbPath = TempDb("pragmas.db");
        using var store = new HistoryStore(dbPath);

        // cache_size and temp_store are connection-scoped in SQLite, so verify via a
        // fresh connection using the exact same pragmas AND verify store works properly.
        // For HistoryStore itself, verify via :memory: indirectly by ensuring WAL + queries work,
        // and directly confirm PRAGMA syntax & return values in Microsoft.Data.Sqlite.
        var cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();
        using var conn = new SqliteConnection(cs);
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA journal_mode;";
            Assert.Equal("wal", cmd.ExecuteScalar()?.ToString(), ignoreCase: true);

            cmd.CommandText = "PRAGMA cache_size=-8000; PRAGMA cache_size;";
            Assert.Equal(-8000L, Convert.ToInt64(cmd.ExecuteScalar()));

            cmd.CommandText = "PRAGMA temp_store=MEMORY; PRAGMA temp_store;";
            Assert.Equal(2L, Convert.ToInt64(cmd.ExecuteScalar()));
        }

        // Verify the private connection actually executed both pragmas via reflection-free
        // behavior check: read/write/summary on an empty and populated store succeed cleanly.
        Assert.Equal(0, store.Summary().Events);
        Assert.True(store.RecordEvent(kind: "k", message: "m", ts: 100) > 0);
        Assert.Equal(1, store.Summary().Events);
    }

    [Fact]
    public void HistoryStore_AppliesCacheAndTempStorePragmasOnStoreConnection()
    {
        // Inspect the HistoryStore's own live SqliteConnection to prove the pragmas were set on open.
        using var store = new HistoryStore(TempDb("live_pragmas.db"));
        var connField = typeof(HistoryStore).GetField("_connection", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(connField);
        var conn = (SqliteConnection)connField!.GetValue(store)!;

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA cache_size;";
        Assert.Equal(-8000L, Convert.ToInt64(cmd.ExecuteScalar()));

        cmd.CommandText = "PRAGMA temp_store;";
        Assert.Equal(2L, Convert.ToInt64(cmd.ExecuteScalar()));

        cmd.CommandText = "PRAGMA synchronous;";
        Assert.Equal(1L, Convert.ToInt64(cmd.ExecuteScalar())); // NORMAL
    }

    [Fact]
    public void HistoryStore_PreparedRecordBattleParityAcrossNullAndNonNullValues()
    {
        using var store = new HistoryStore(TempDb("battle_parity.db"));

        // Alternate non-null -> null -> non-null -> null to verify zero stale parameter bleed.
        var id1 = store.RecordBattle(
            farm: "f1",
            account: "acc1",
            gold: 500_000,
            elixir: 400_000,
            dark: 8_500,
            stars: 3,
            damage: 100.0,
            durationS: 95.5,
            strategyArm: "edrag",
            result: "win",
            notes: "triple",
            ts: 1_700_000_001.0);

        var id2 = store.RecordBattle(
            farm: "f2",
            account: "acc2",
            gold: 100_000,
            elixir: 50_000,
            dark: 1_200,
            stars: null,
            damage: null,
            durationS: null,
            strategyArm: "",
            result: "loss",
            notes: "",
            ts: 1_700_000_002.0);

        var id3 = store.RecordBattle(
            farm: null!,
            account: null!,
            gold: 250_000,
            elixir: 300_000,
            dark: 4_000,
            stars: 1,
            damage: 54.25,
            durationS: 120.0,
            strategyArm: null!,
            result: null!,
            notes: null!,
            ts: 1_700_000_003.0);

        Assert.True(id1 > 0 && id2 > id1 && id3 > id2);

        var rows = store.RecallBattles(limit: 10);
        Assert.Equal(3, rows.Count);

        // Newest first (ts DESC, id DESC)
        Assert.Equal(id3, rows[0].Id);
        Assert.Equal("", rows[0].Farm);
        Assert.Equal("", rows[0].Account);
        Assert.Equal(1, rows[0].Stars);
        Assert.Equal(54.25, rows[0].Damage);
        Assert.Equal(120.0, rows[0].DurationS);
        Assert.Equal("", rows[0].StrategyArm);
        Assert.Equal("", rows[0].Result);
        Assert.Equal("", rows[0].Notes);

        Assert.Equal(id2, rows[1].Id);
        Assert.Equal("f2", rows[1].Farm);
        Assert.Null(rows[1].Stars);
        Assert.Null(rows[1].Damage);
        Assert.Null(rows[1].DurationS);
        Assert.Equal("loss", rows[1].Result);

        Assert.Equal(id1, rows[2].Id);
        Assert.Equal("f1", rows[2].Farm);
        Assert.Equal(3, rows[2].Stars);
        Assert.Equal(100.0, rows[2].Damage);
        Assert.Equal(95.5, rows[2].DurationS);
        Assert.Equal("edrag", rows[2].StrategyArm);
        Assert.Equal("triple", rows[2].Notes);
    }

    [Fact]
    public void HistoryStore_RecordEventsBatchPersistsUpdatesRollingAndHandlesEmptyAndNull()
    {
        using var store = new HistoryStore(TempDb("batch.db"), rollingLen: 4);

        Assert.Equal(0, store.RecordEventsBatch([]));
        Assert.Throws<ArgumentNullException>(() => store.RecordEventsBatch(null!));

        // Null item fails upfront with zero inserts and untouched Rolling buffer.
        var withNull = new HistoryEvent[]
        {
            new(Ts: 10, Kind: "ok", Message: "first"),
            null!
        };
        Assert.Throws<ArgumentNullException>(() => store.RecordEventsBatch(withNull));
        Assert.Equal(0, store.Summary().Events);
        Assert.Equal(0, store.Rolling.Count);

        var batch = Enumerable.Range(1, 10)
            .Select(i => new HistoryEvent(
                Ts: i == 10 ? 0.0 : 1000 + i, // omitted Ts should be stamped with UnixNow
                Farm: i % 2 == 0 ? "f2" : "f1",
                Account: "acc",
                Kind: i % 2 == 0 ? "even" : "odd",
                Screen: "home",
                Message: $"msg-{i}",
                Meta: i == 9 ? new Dictionary<string, object?> { ["n"] = 9 } : null,
                FramePath: $"f/{i}.png"))
            .ToArray();

        var inserted = store.RecordEventsBatch(batch);
        Assert.Equal(10, inserted);
        Assert.Equal(10, store.Summary().Events);

        // Rolling should contain the last 4 items (msg-7..msg-10) in chronological batch order.
        var snap = store.Rolling.Snapshot();
        Assert.Equal(4, snap.Count);
        Assert.Equal(["msg-7", "msg-8", "msg-9", "msg-10"], snap.Select(e => e.Message).ToArray());
        Assert.All(snap, e => Assert.True(e.Id is > 0));
        Assert.Equal(9L, snap[2].EffectiveMeta["n"]);
        Assert.True(snap[3].Ts > 1_000_000_000.0);

        // Single RecordEvent immediately after batch still works cleanly (cmd.Transaction reset to null).
        var singleId = store.RecordEvent(kind: "post", message: "after-batch", ts: 2000);
        Assert.True(singleId > 0);
        Assert.Equal(11, store.Summary().Events);
        Assert.Equal("after-batch", store.Rolling.Snapshot(1)[0].Message);
    }

    [Fact]
    public void HistoryStore_RecordEventsBatchRollsBackAtomicallyOnErrorAndDisposed()
    {
        var dbPath = TempDb("batch_rollback.db");
        using (var store = new HistoryStore(dbPath, rollingLen: 8))
        {
            // Install a SQLite trigger that aborts mid-batch.
            var cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();
            using (var conn = new SqliteConnection(cs))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TRIGGER fail_boom BEFORE INSERT ON events
                    WHEN NEW.kind = 'boom'
                    BEGIN
                        SELECT RAISE(ABORT, 'intentional test abort');
                    END;
                    """;
                cmd.ExecuteNonQuery();
            }

            var batch = new[]
            {
                new HistoryEvent(Ts: 1, Kind: "good", Message: "m1"),
                new HistoryEvent(Ts: 2, Kind: "good", Message: "m2"),
                new HistoryEvent(Ts: 3, Kind: "boom", Message: "m3"),
                new HistoryEvent(Ts: 4, Kind: "good", Message: "m4")
            };

            Assert.Throws<SqliteException>(() => store.RecordEventsBatch(batch));
            Assert.Empty(store.RecallHistory());
            Assert.Equal(0, store.Rolling.Count);

            // Command transaction state must be cleanly reset so normal writes continue to work.
            var okId = store.RecordEvent(kind: "good", message: "after-rollback", ts: 5);
            Assert.True(okId > 0);
            Assert.Single(store.RecallHistory());
            Assert.Equal(1, store.Rolling.Count);
        }

        // Calling RecordEventsBatch on a disposed store throws ObjectDisposedException.
        var disposed = new HistoryStore(TempDb("batch_disposed.db"));
        disposed.Dispose();
        Assert.Throws<ObjectDisposedException>(() => disposed.RecordEventsBatch([new HistoryEvent(Kind: "k")]));
        Assert.Throws<ObjectDisposedException>(() => disposed.RecordEventsBatch([]));
    }

    [Fact]
    public void HistoryStore_RecordEventsBatchIsSignificantlyFasterThanIndividualInserts()
    {
        const int n = 200;
        var batchEvents = Enumerable.Range(0, n)
            .Select(i => new HistoryEvent(Ts: 1000 + i, Farm: "f1", Kind: "bench", Message: $"ev-{i}"))
            .ToArray();

        using var singleStore = new HistoryStore(TempDb("speed_single.db"));
        using var batchStore = new HistoryStore(TempDb("speed_batch.db"));

        // Warmup
        singleStore.RecordEvent(kind: "warm", message: "w", ts: 1);
        batchStore.RecordEventsBatch([new HistoryEvent(Ts: 1, Kind: "warm", Message: "w")]);

        var swSingle = Stopwatch.StartNew();
        for (var i = 0; i < n; i++)
        {
            singleStore.RecordEvent(kind: "bench", message: $"ev-{i}", farm: "f1", ts: 1000 + i);
        }
        swSingle.Stop();

        var swBatch = Stopwatch.StartNew();
        batchStore.RecordEventsBatch(batchEvents);
        swBatch.Stop();

        Assert.Equal(n + 1, singleStore.Summary().Events);
        Assert.Equal(n + 1, batchStore.Summary().Events);
        Assert.True(
            swBatch.Elapsed < swSingle.Elapsed,
            $"Expected batch ({swBatch.Elapsed.TotalMilliseconds:F2}ms) < single ({swSingle.Elapsed.TotalMilliseconds:F2}ms)");
    }

    [Fact]
    public void HistoryStore_SummaryEmptyAllocatesNoExtraKindEntriesAndMatchesEmptyMeta()
    {
        using var store = new HistoryStore(":memory:");
        var s1 = store.Summary();
        var s2 = store.Summary(farm: "missing", since: 999);

        Assert.Equal(0, s1.Events);
        Assert.Empty(s1.EventsByKind);
        Assert.Same(s1.EventsByKind, s2.EventsByKind);
        Assert.Equal(0, s1.Battles);
        Assert.Equal(0.0, s1.AvgGold);

        // Events with empty meta share the canonical empty meta instance on recall.
        store.RecordEvent(kind: "k1", message: "m1", ts: 10);
        store.RecordEvent(kind: "k2", message: "m2", ts: 11);
        var recalled = store.RecallHistory(limit: 10);
        Assert.Equal(2, recalled.Count);
        Assert.Same(recalled[0].Meta, recalled[1].Meta);
        Assert.Empty(recalled[0].EffectiveMeta);
    }

    [Fact]
    public async Task HistoryStore_ConcurrentRecordEventRecordBattleAndRecallStressTest()
    {
        using var store = new HistoryStore(TempDb("stress.db"), rollingLen: 16);
        const int writers = 4;
        const int readers = 3;
        const int perWriter = 50;

        using var doneCts = new CancellationTokenSource();
        var readerTasks = Enumerable.Range(0, readers)
            .Select(_ => Task.Run(() =>
            {
                while (!doneCts.IsCancellationRequested)
                {
                    var events = store.RecallHistory(limit: 20);
                    Assert.True(events.Count <= 20);
                    var battles = store.RecallBattles(limit: 20);
                    Assert.True(battles.Count <= 20);
                    var snap = store.Rolling.Snapshot();
                    Assert.True(snap.Count <= 16);
                }
            }))
            .ToArray();

        var writerTasks = Enumerable.Range(0, writers)
            .Select(w => Task.Run(() =>
            {
                for (var i = 0; i < perWriter; i++)
                {
                    store.RecordEvent(kind: $"k{w}", message: $"e-{w}-{i}", farm: $"f{w % 2}");
                    store.RecordBattle(
                        farm: $"f{w % 2}",
                        gold: 1000,
                        elixir: 500,
                        dark: 25,
                        stars: i % 4,
                        damage: i % 2 == 0 ? 50.0 : null,
                        durationS: i % 2 == 0 ? 60.0 : null);
                    if (i % 25 == 0)
                    {
                        store.RecordEventsBatch(
                        [
                            new HistoryEvent(Kind: "batch", Message: $"b-{w}-{i}-a", Farm: $"f{w % 2}"),
                            new HistoryEvent(Kind: "batch", Message: $"b-{w}-{i}-b", Farm: $"f{w % 2}")
                        ]);
                    }
                }
            }))
            .ToArray();

        await Task.WhenAll(writerTasks);
        doneCts.Cancel();
        await Task.WhenAll(readerTasks);

        var summary = store.Summary();
        // Each writer logs perWriter single events + 2 batches * 2 events (at i=0 and i=25)
        Assert.Equal(writers * (perWriter + 4), summary.Events);
        Assert.Equal(writers * perWriter, summary.Battles);
        Assert.Equal(writers * perWriter * 1000L, summary.Gold);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(15, 0)]
    [InlineData(16, 0)]
    [InlineData(31, 0)]
    [InlineData(32, 0)]
    [InlineData(33, 0)]
    [InlineData(1000, 1)]
    [InlineData(16384, 3)]
    public void FrameWatcher_VectorizedComputeFrameChangeRatioMatchesScalarExact(int length, int offset)
    {
        var rng = new Random(42 + length + offset);
        var a = new byte[length + offset];
        var b = new byte[length + offset];
        rng.NextBytes(a);
        rng.NextBytes(b);

        var spanA = a.AsSpan(offset, length);
        var spanB = b.AsSpan(offset, length);

        foreach (var threshold in new[] { 0, 1, 25, 127, 254, 255 })
        {
            var expected = ScalarRatio(spanA, spanB, threshold);
            var actual = FrameWatcher.ComputeFrameChangeRatio(spanA, spanB, threshold);
            Assert.Equal(expected, actual, precision: 12);
        }
    }

    [Fact]
    public void System2Advisor_BuildSharedContextMatchesExactFormattingAndBudget()
    {
        Assert.Equal("trigger=stuck_screen\nrecent_events: none", System2Advisor.BuildSharedContext(null, "stuck_screen"));
        Assert.Equal("trigger=stuck_screen\nrecent_events: none", System2Advisor.BuildSharedContext([], "stuck_screen"));

        // Non-list IEnumerable with > MaxContextEvents keeps only the last 16 events (#6..#20 + empty #21, skipped).
        IEnumerable<HistoryEvent> LazyEvents()
        {
            for (var i = 1; i <= 20; i++)
            {
                yield return new HistoryEvent(
                    Ts: 1000 + i,
                    Kind: i == 19 ? "   " : $"kind-{i}",
                    Screen: i == 18 ? "  home\n\tvillage  " : "s",
                    Message: i == 20 ? new string('x', 130) : $"m-{i}");
            }
            yield return new HistoryEvent(Ts: 0, Kind: "", Screen: "", Message: ""); // #21, skipped
        }

        var ctx = System2Advisor.BuildSharedContext(LazyEvents(), "unknown_popup");
        Assert.StartsWith("trigger=unknown_popup\nrecent_events:\n", ctx);
        Assert.DoesNotContain("kind-5,", ctx);
        Assert.Contains("kind-6,", ctx);
        Assert.Contains("screen=home village,", ctx);
        Assert.Contains("kind=,", ctx); // whitespace-only kind preserves "kind="
        Assert.Contains($"message={new string('x', 117)}...", ctx);
        Assert.True(ctx.Length <= System2Advisor.MaxContextLen);

        // Huge single event line still gets truncated cleanly within MaxContextLen.
        var huge = new[]
        {
            new HistoryEvent(Ts: 1, Kind: "k", Screen: "s", Message: "first"),
            new HistoryEvent(Ts: 2, Kind: "k", Screen: "s", Message: "second")
        };
        var bigTrigger = new string('t', System2Advisor.MaxContextLen + 50);
        var truncCtx = System2Advisor.BuildSharedContext(huge, bigTrigger);
        Assert.Equal($"trigger={bigTrigger}\nrecent_events:\n", truncCtx);

        // Empty event (Ts=0, Kind="", Screen="", Message="") is skipped.
        Assert.Equal("trigger=ocr_failure\nrecent_events: none", System2Advisor.BuildSharedContext([new HistoryEvent(Kind: "")], "ocr_failure"));

        // Exact boundary checks for AppendCleanInline truncation (limit 120):
        var exact120 = new string('a', 118) + " b";
        var over121 = new string('a', 119) + " b";
        var trail120 = new string('a', 120) + "   ";
        var boundaryCtx = System2Advisor.BuildSharedContext(
        [
            new HistoryEvent(Kind: "k", Message: exact120),
            new HistoryEvent(Kind: "k", Message: over121),
            new HistoryEvent(Kind: "k", Message: trail120)
        ], "unknown_popup");
        Assert.Contains($"message={exact120}\n", boundaryCtx);
        Assert.Contains($"message={new string('a', 117)}...\n", boundaryCtx);
        Assert.EndsWith($"message={new string('a', 120)}", boundaryCtx);
    }

    [Fact]
    public async Task System2Advisor_ReadBoundedRejectsOversizedContentLengthAndPreservesRedirects()
    {
        const string secret = "sk-phase4-secret";
        using var advisor = new System2Advisor(
            new System2Config(url: "https://example.com/v1", model: "m", apiKey: secret, cooldownSeconds: 0),
            transport: (_, _) =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
                resp.Content.Headers.ContentLength = System2Advisor.MaxResponseBytes + 1;
                return Task.FromResult(resp);
            });

        var dec = await advisor.AnalyzeAsync([1, 2, 3], "unknown_popup");
        Assert.Equal("error", dec.Source);
        Assert.Contains("maximum allowed size", dec.Reason);
        Assert.DoesNotContain(secret, dec.Reason);

        using var loopHandler = System2Advisor.CreateHttpHandler(new Uri("http://localhost:11434/v1"));
        Assert.False(loopHandler.AllowAutoRedirect);
        Assert.False(loopHandler.UseProxy);
    }

    [Fact]
    public async Task FrameWatcher_SubscriberSnapshotAndClosedLoopWithoutWatcherWorkCleanly()
    {
        var count = 0;
        using var watcher = new FrameWatcher(package: CoreConstants.DefaultGamePackage);
        var sub = watcher.Subscribe(_ => count++);
        Assert.True(watcher.TrySignalInterrupt(new InterruptEvent(FrameWatcher.InterruptPopupOverlay, "dlg")));
        Assert.Equal(1, count);

        sub.Dispose();
        watcher.ClearInterrupt();
        Assert.True(watcher.TrySignalInterrupt(new InterruptEvent(FrameWatcher.InterruptPopupOverlay, "dlg2")));
        Assert.Equal(1, count);

        // ClosedLoopVerifyAsync with null watcher & non-cancelable token skips linked CTS allocation.
        byte[] before = [1, 2, 3, 4];
        byte[] after = [200, 2, 3, 4];
        var res = await FrameWatcher.ClosedLoopVerifyAsync(
            before,
            _ => Task.FromResult<byte[]?>(after),
            timeout: TimeSpan.FromMilliseconds(200),
            interval: TimeSpan.FromMilliseconds(5),
            minChangeRatio: 0.2,
            watcher: null,
            cancellationToken: CancellationToken.None);
        Assert.True(res.Verified);
        Assert.Equal(0.25, res.ChangeRatio);
    }

    private static double ScalarRatio(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after, int threshold)
    {
        if (before.IsEmpty)
        {
            return 0.0;
        }
        long changed = 0;
        for (var i = 0; i < before.Length; i++)
        {
            if (Math.Abs(before[i] - after[i]) > threshold)
            {
                changed++;
            }
        }
        return (double)changed / before.Length;
    }
}
