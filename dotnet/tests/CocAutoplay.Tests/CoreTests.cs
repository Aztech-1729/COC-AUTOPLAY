using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CocAutoplay.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace CocAutoplay.Tests;

public sealed class CoreTests : IDisposable
{
    private readonly string _tempDir;

    public CoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"cocautoplay_core_tests_{Guid.NewGuid():N}");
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

    private string TempDb(string name = "history.db") => Path.Combine(_tempDir, name);

    private static string? FindRepoProfilesDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "profiles");
            if (Directory.Exists(candidate) && Directory.EnumerateFiles(candidate, "*.toml").Any())
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        return null;
    }

    // ------------------------------------------------------------------
    // RollingContext
    // ------------------------------------------------------------------

    [Fact]
    public void RollingContext_EvictsOldestAndClonesMeta()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RollingContext(-1));

        var zero = new RollingContext(0);
        zero.Push(new HistoryEvent(Message: "ignored"));
        Assert.Equal(0, zero.Count);
        Assert.Empty(zero.Snapshot());

        var ring = new RollingContext(3);
        var meta = new Dictionary<string, object?> { ["step"] = 1 };
        ring.Push(new HistoryEvent(Ts: 100, Farm: "f1", Account: "acc", Kind: "attack", Screen: "battle", Message: "first", Meta: meta));
        meta["step"] = 999;

        ring.Push(new HistoryEvent(Ts: 101, Kind: "upgrade", Message: "second"));
        ring.Push(new HistoryEvent(Ts: 102, Kind: "event", Message: new string('x', 250)));
        ring.Push(new HistoryEvent(Ts: 103, Kind: "done", Message: "fourth"));

        Assert.Equal(3, ring.Count);
        var snap = ring.Snapshot();
        Assert.Equal(["second", new string('x', 250), "fourth"], snap.Select(s => s.Message).ToArray());
        Assert.Single(ring.Snapshot(1));
        Assert.Equal("fourth", ring.Snapshot(1)[0].Message);
        Assert.Empty(ring.Snapshot(0));

        // Verify caller meta mutation never mutates stored event.
        var ring2 = new RollingContext(4);
        ring2.Push(new HistoryEvent(Ts: 1, Farm: "f1", Account: "a1", Kind: "k", Screen: "s", Message: "m", Meta: new Dictionary<string, object?> { ["k"] = "v" }));
        Assert.Equal("v", ring2.Snapshot()[0].EffectiveMeta["k"]);

        var compact = ring.FormatCompact();
        Assert.Contains("...", compact);
        Assert.Contains("fourth", compact);

        ring.Clear();
        Assert.Equal(0, ring.Count);
        Assert.Equal(string.Empty, ring.FormatCompact());
    }

    [Fact]
    public async Task RollingContext_ConcurrentPushesStayBounded()
    {
        var ring = new RollingContext(16);
        var tasks = Enumerable.Range(0, 8)
            .Select(t => Task.Run(() =>
            {
                for (var i = 0; i < 100; i++)
                {
                    ring.Push(new HistoryEvent(Ts: t * 1000 + i, Kind: "tick", Message: $"t{t}-{i}"));
                }
            }))
            .ToArray();

        await Task.WhenAll(tasks);
        Assert.Equal(16, ring.Count);
        Assert.Equal(16, ring.Snapshot().Count);
    }

    // ------------------------------------------------------------------
    // HistoryStore
    // ------------------------------------------------------------------

    [Fact]
    public void HistoryStore_MatchesPythonSchemaAndPersistsInWalMode()
    {
        var dbPath = TempDb();
        using (var store = new HistoryStore(dbPath, rollingLen: 4))
        {
            var e1 = store.RecordEvent(
                kind: "upgrade_done",
                message: "Started Archer Queen",
                farm: "farm1",
                account: "TRY AGAIN",
                screen: "home",
                meta: new Dictionary<string, object?> { ["cost"] = 80000, ["resource"] = "dark" },
                framePath: "frames/u1.png",
                ts: 1_700_000_010.5);
            Assert.True(e1 > 0);
            Assert.Single(store.Rolling.Snapshot());

            var b1 = store.RecordBattle(
                farm: "farm1",
                account: "TRY AGAIN",
                gold: 500_000,
                elixir: 400_000,
                dark: 9_500,
                stars: 2,
                damage: 78.5,
                durationS: 82.0,
                strategyArm: "edrag",
                result: "win",
                notes: "good raid",
                ts: 1_700_000_020.0);
            Assert.True(b1 > 0);
        }

        // Verify exact Python schema columns and WAL mode using raw SqliteConnection.
        var cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();
        using (var conn = new SqliteConnection(cs))
        {
            conn.Open();
            using var modeCmd = conn.CreateCommand();
            modeCmd.CommandText = "PRAGMA journal_mode;";
            Assert.Equal("wal", modeCmd.ExecuteScalar()?.ToString(), ignoreCase: true);

            var eventCols = GetTableColumns(conn, "events");
            Assert.Equal(
                ["id", "ts", "farm", "account", "kind", "screen", "message", "meta", "frame_path"],
                eventCols);

            var battleCols = GetTableColumns(conn, "battles");
            Assert.Equal(
                ["id", "ts", "farm", "account", "gold", "elixir", "dark", "stars", "damage", "duration_s", "strategy_arm", "result", "notes"],
                battleCols);
        }

        // Reopen and verify persistence + Summary.
        using (var reopened = new HistoryStore(dbPath))
        {
            var events = reopened.RecallHistory(farm: "farm1");
            Assert.Single(events);
            Assert.Equal("Started Archer Queen", events[0].Message);
            Assert.Equal(80000L, events[0].EffectiveMeta["cost"]);
            Assert.Equal("frames/u1.png", events[0].FramePath);

            var battles = reopened.RecallBattles(farm: "farm1");
            Assert.Single(battles);
            Assert.Equal(9_500, battles[0].Dark);
            Assert.Equal(2, battles[0].Stars);

            var summary = reopened.Summary(farm: "farm1");
            Assert.Equal(1, summary.Events);
            Assert.Equal(1, summary.Battles);
            Assert.Equal(1, summary.Wins);
            Assert.Equal(0, summary.Losses);
            Assert.Equal(500_000, summary.Gold);
            Assert.Equal(2.0, summary.AvgStars);
        }
    }

    [Fact]
    public void HistoryStore_PreventsSqlInjectionAndEscapesLikeWildcards()
    {
        using var store = new HistoryStore(":memory:");
        store.RecordEvent(kind: "log", message: "100% loot_bonus\\ok", farm: "f1", ts: 10);
        store.RecordEvent(kind: "log", message: "1000 lootXbonus ok", farm: "f1", ts: 11);
        store.RecordEvent(kind: "log", message: "ordinary event", farm: "f2", ts: 12);

        // SQL injection attempt matches nothing.
        Assert.Empty(store.RecallHistory(query: "' OR 1=1 --"));
        Assert.Empty(store.RecallHistory(farm: "f1' OR '1'='1"));

        // LIKE wildcards %, _, \ are escaped literally.
        var pct = store.RecallHistory(query: "100%");
        Assert.Single(pct);
        Assert.Contains("100%", pct[0].Message);

        var under = store.RecallHistory(query: "loot_bonus");
        Assert.Single(under);
        Assert.Contains("loot_bonus", under[0].Message);

        var slash = store.RecallHistory(query: "\\ok");
        Assert.Single(slash);
        Assert.Contains("\\ok", slash[0].Message);

        // Time bounds and limit clamping.
        Assert.Single(store.RecallHistory(since: 11, until: 11));
        Assert.Empty(store.RecallHistory(limit: 0));
    }

    [Fact]
    public void HistoryStore_PruneAndSummaryWinLossAndDisposeSemantics()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        var store = new HistoryStore(TempDb("prune.db"));

        store.RecordEvent(kind: "old", message: "ancient", farm: "f1", ts: now - 40 * 86400);
        store.RecordEvent(kind: "new", message: "fresh", farm: "f1", ts: now - 60);
        store.RecordBattle(farm: "f1", gold: 100, stars: null, result: "win", ts: now - 40 * 86400);
        store.RecordBattle(farm: "f1", gold: 200, stars: 0, result: "", ts: now - 60);
        store.RecordBattle(farm: "f1", gold: 400, stars: null, result: "win", ts: now - 30);

        Assert.Throws<ArgumentOutOfRangeException>(() => store.Prune(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.Prune(double.NaN));

        var deleted = store.Prune(keepDays: 30);
        Assert.Equal(2, deleted);

        var summary = store.Summary(farm: "f1");
        Assert.Equal(1, summary.Events);
        Assert.Equal(2, summary.Battles);
        Assert.Equal(1, summary.Wins);
        Assert.Equal(1, summary.Losses);
        Assert.Equal(600, summary.Gold);
        Assert.Equal(300.0, summary.AvgGold);

        store.Dispose();
        store.Dispose(); // idempotent
        Assert.Throws<ObjectDisposedException>(() => store.RecallHistory());
    }

    [Fact]
    public async Task HistoryStore_ConcurrentWritesAreThreadSafe()
    {
        using var store = new HistoryStore(TempDb("concurrent.db"));
        var tasks = Enumerable.Range(0, 6)
            .Select(worker => Task.Run(() =>
            {
                for (var i = 0; i < 25; i++)
                {
                    store.RecordEvent(kind: "worker", message: $"w{worker}-{i}", farm: $"farm{worker % 2}");
                    store.RecordBattle(farm: $"farm{worker % 2}", gold: 1000, elixir: 500, dark: 10, stars: 1);
                }
            }))
            .ToArray();

        await Task.WhenAll(tasks);

        var summary = store.Summary();
        Assert.Equal(150, summary.Events);
        Assert.Equal(150, summary.Battles);
        Assert.Equal(150_000, summary.Gold);
    }

    // ------------------------------------------------------------------
    // ProfileLoader
    // ------------------------------------------------------------------

    [Fact]
    public void ProfileLoader_HandlesMissingKeysUnknownKeysAndIgnoresSecrets()
    {
        var minimal = """
            [search]
            min_dark = 9500
            unknown_future_flag = true

            [upgrade]
            enabled = true
            heroes = true
            buildings = false
            order = ["hero", "walls"]

            [notify]
            telegram_token = "SECRET_TELEGRAM_TOKEN"

            [web]
            token = "SECRET_WEB_TOKEN"

            [totally_unknown_section]
            nested = { a = 1, b = "two" }
            """;

        var profile = ProfileLoader.Parse(minimal, name: "Mini");
        Assert.Equal("Mini", profile.Name);
        Assert.Equal("bluestacks", profile.DeviceMode);
        Assert.Equal(300_000, profile.EffectiveSearch.MinGold); // default
        Assert.Equal(9500, profile.EffectiveSearch.MinDark);
        Assert.True(profile.EffectiveUpgrade.IsHeroOnly);
        Assert.Equal(["hero", "walls"], profile.EffectiveUpgrade.EffectiveOrder);
        Assert.DoesNotContain("SECRET_TELEGRAM_TOKEN", profile.ToString());
        Assert.DoesNotContain("SECRET_WEB_TOKEN", profile.ToString());

        var empty = ProfileLoader.Parse("");
        Assert.Equal("default", empty.Name);
        Assert.False(empty.EffectiveUpgrade.Enabled);
        Assert.Equal(AttackConfig.DefaultSides, empty.EffectiveAttack.EffectiveSides);
    }

    [Fact]
    public void ProfileLoader_LoadsRealRepoProfilesCleanly()
    {
        var profilesDir = FindRepoProfilesDir();
        if (profilesDir is null)
        {
            // Gitignored profiles/ is absent in CI and clean checkouts; exercise LoadDirectory on temp TOMLs.
            var tmpDir = Path.Combine(Path.GetTempPath(), "cocautoplay-profiles-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try
            {
                File.WriteAllText(Path.Combine(tmpDir, "Sample.toml"), """
                    [device]
                    mode = "ldplayer"
                    [search]
                    min_dark = 10000
                    [upgrade]
                    enabled = true
                    heroes = true
                    buildings = false
                    """);
                var loaded = ProfileLoader.LoadDirectory(tmpDir);
                var sample = Assert.Single(loaded);
                Assert.Equal("Sample", sample.Name);
                Assert.Equal("ldplayer", sample.DeviceMode);
                Assert.Equal(10_000, sample.EffectiveSearch.MinDark);
                Assert.True(sample.EffectiveUpgrade.IsHeroOnly);
            }
            finally
            {
                Directory.Delete(tmpDir, recursive: true);
            }
            return;
        }

        var profiles = ProfileLoader.LoadDirectory(profilesDir);
        Assert.True(profiles.Count >= 4);

        var tryAgain = profiles.FirstOrDefault(p => p.Name.Equals("TRY AGAIN", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(tryAgain);
        Assert.Equal("ldplayer", tryAgain.DeviceMode);
        Assert.Equal(10_000, tryAgain.EffectiveSearch.MinDark);
        Assert.True(tryAgain.EffectiveUpgrade.Enabled);
        Assert.True(tryAgain.EffectiveUpgrade.Heroes);
        Assert.Equal(
            tryAgain.EffectiveUpgrade.Enabled
            && tryAgain.EffectiveUpgrade.Heroes
            && !tryAgain.EffectiveUpgrade.Buildings
            && !tryAgain.EffectiveUpgrade.Lab
            && !tryAgain.EffectiveUpgrade.Pets
            && !tryAgain.EffectiveUpgrade.Equipment,
            tryAgain.EffectiveUpgrade.IsHeroOnly);

        var abrar = profiles.FirstOrDefault(p => p.Name.Equals("Abrar", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(abrar);
        Assert.Equal(18_000_000, abrar.EffectiveStorage.Gold);
        Assert.Equal(300_000, abrar.EffectiveStorage.Dark);
    }

    // ------------------------------------------------------------------
    // FrameWatcher & ClosedLoopVerifyAsync
    // ------------------------------------------------------------------

    [Fact]
    public async Task FrameWatcher_DetectsAllInterruptKindsAndGuardsSubscribers()
    {
        var received = new List<InterruptEvent>();
        var currentFg = CoreConstants.DefaultGamePackage;
        byte[]? nextFrame = [1, 2, 3];
        InterruptEvent? classified = null;
        var throwOnFrame = false;

        using var watcher = new FrameWatcher(
            package: CoreConstants.DefaultGamePackage,
            getForeground: _ => Task.FromResult<string?>(currentFg),
            getFrame: _ => throwOnFrame
                ? Task.FromException<byte[]?>(new IOException("disconnected"))
                : Task.FromResult<byte[]?>(nextFrame),
            classifier: _ => classified,
            pollInterval: TimeSpan.FromMilliseconds(20),
            maxFrameErrors: 2);

        using var throwingSub = watcher.Subscribe(_ => throw new InvalidOperationException("boom"));
        using var goodSub = watcher.Subscribe(ev => received.Add(ev));

        // 1. Healthy poll emits nothing.
        Assert.Null(await watcher.PollOnceAsync());
        Assert.False(watcher.ShouldAbort);

        // 2. foreground_lost (Play Store).
        currentFg = FrameWatcher.PlayStorePackage;
        var fg = await watcher.PollOnceAsync();
        Assert.NotNull(fg);
        Assert.Equal(FrameWatcher.InterruptForeground, fg.Kind);
        Assert.Contains(FrameWatcher.PlayStorePackage, fg.Reason);
        Assert.True(watcher.ShouldAbort);
        Assert.Throws<WatchInterruptedException>(() => watcher.ThrowIfInterrupted());

        watcher.ClearInterrupt();
        Assert.False(watcher.ShouldAbort);
        currentFg = CoreConstants.DefaultGamePackage;

        // 3. popup_overlay.
        classified = new InterruptEvent(FrameWatcher.InterruptPopupOverlay, "unknown dialog");
        var popup = await watcher.PollOnceAsync();
        Assert.Equal(FrameWatcher.InterruptPopupOverlay, popup?.Kind);
        watcher.ClearInterrupt();

        // 4. battle_ended.
        classified = new InterruptEvent(FrameWatcher.InterruptBattleEnded, "return home visible");
        var ended = await watcher.PollOnceAsync();
        Assert.Equal(FrameWatcher.InterruptBattleEnded, ended?.Kind);
        watcher.ClearInterrupt();
        classified = null;

        // 5. stream_lost after consecutive failures (resets on success).
        throwOnFrame = true;
        Assert.Null(await watcher.PollOnceAsync()); // 1st error
        throwOnFrame = false;
        Assert.Null(await watcher.PollOnceAsync()); // resets counter
        nextFrame = null;
        Assert.Null(await watcher.PollOnceAsync()); // 1st null
        var lost = await watcher.PollOnceAsync();   // 2nd null -> stream_lost
        Assert.Equal(FrameWatcher.InterruptStreamLost, lost?.Kind);

        Assert.Equal(4, received.Count);
    }

    [Fact]
    public async Task ClosedLoopVerifyAsync_DetectsChangePredicateAndInstantAbort()
    {
        Assert.Equal(0.0, FrameWatcher.ComputeFrameChangeRatio([], []));
        Assert.Equal(1.0, FrameWatcher.ComputeFrameChangeRatio([1, 2], [1, 2, 3]));
        Assert.Equal(0.0, FrameWatcher.ComputeFrameChangeRatio([10, 20], [35, 45], threshold: 25)); // diff == 25 not > 25
        Assert.Equal(0.5, FrameWatcher.ComputeFrameChangeRatio([10, 20], [36, 45], threshold: 25));

        byte[] before = [0, 0, 0, 0];
        byte[] changed = [200, 0, 0, 0];
        var calls = 0;

        var byDiff = await FrameWatcher.ClosedLoopVerifyAsync(
            before,
            _ => Task.FromResult<byte[]?>(++calls < 2 ? before : changed),
            timeout: TimeSpan.FromSeconds(1),
            interval: TimeSpan.FromMilliseconds(5),
            minChangeRatio: 0.2);
        Assert.True(byDiff.Verified);
        Assert.Equal(0.25, byDiff.ChangeRatio);

        var byPred = await FrameWatcher.ClosedLoopVerifyAsync(
            before,
            _ => Task.FromResult<byte[]?>(changed),
            predicate: f => f[0] == 200,
            timeout: TimeSpan.FromSeconds(1),
            interval: TimeSpan.FromMilliseconds(5));
        Assert.True(byPred.Verified);

        // Instant abort wakeup during long poll delay.
        using var watcher = new FrameWatcher(package: CoreConstants.DefaultGamePackage);
        // The synchronous frame read enters the poll delay before the call returns.
        var pending = FrameWatcher.ClosedLoopVerifyAsync(
            before,
            _ => Task.FromResult<byte[]?>(before),
            timeout: TimeSpan.FromSeconds(5),
            interval: TimeSpan.FromSeconds(4),
            watcher: watcher);
        Assert.False(pending.IsCompleted);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        watcher.TrySignalInterrupt(new InterruptEvent(FrameWatcher.InterruptForeground, "chrome took focus", "com.android.chrome"));
        var aborted = await pending;
        sw.Stop();

        Assert.False(aborted.Verified);
        Assert.Equal(FrameWatcher.InterruptForeground, aborted.InterruptKind);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1.5), $"Expected instant abort, took {sw.Elapsed}");
    }

    // ------------------------------------------------------------------
    // System2Advisor
    // ------------------------------------------------------------------

    [Fact]
    public async Task System2Advisor_DisabledSafeDefaultAndCrlfAndHandlerSafety()
    {
        var disabledCfg = System2Config.FromEnvironment(new Dictionary<string, string?>());
        Assert.False(disabledCfg.Enabled);
        using var disabled = new System2Advisor(disabledCfg);
        var dec = await disabled.AnalyzeAsync([1, 2, 3], "unknown_popup");
        Assert.Equal("noop", dec.Action);
        Assert.Equal("disabled", dec.Source);

        // CR/LF key must disable without exposing secret.
        const string badSecret = "sk-topsecret\r\nX-Evil: 1";
        var badCfg = System2Config.FromEnvironment(new Dictionary<string, string?>
        {
            ["COCFARM_VLM_URL"] = "https://example.com/v1",
            ["COCFARM_VLM_MODEL"] = "gpt-test",
            ["COCFARM_VLM_API_KEY"] = badSecret
        });
        Assert.False(badCfg.Enabled);
        Assert.True(badCfg.HasInvalidApiKey);
        Assert.DoesNotContain("topsecret", badCfg.ToString());
        using var badAdvisor = new System2Advisor(badCfg);
        var badDec = await badAdvisor.AnalyzeAsync([1, 2, 3], "unknown_popup");
        Assert.Equal("disabled", badDec.Source);
        Assert.DoesNotContain("topsecret", badDec.Reason);

        // Handler disables redirects and bypasses proxy for loopback only.
        using var loopHandler = System2Advisor.CreateHttpHandler(new Uri("http://127.0.0.1:11434/v1/chat/completions"));
        Assert.False(loopHandler.AllowAutoRedirect);
        Assert.False(loopHandler.UseProxy);

        using var remoteHandler = System2Advisor.CreateHttpHandler(new Uri("https://api.example.com/v1/chat/completions"));
        Assert.False(remoteHandler.AllowAutoRedirect);
        Assert.True(remoteHandler.UseProxy);

        // Endpoint normalization preserves query string.
        Assert.Equal("http://127.0.0.1:11434/v1/chat/completions", System2Advisor.BuildEndpointUri("http://127.0.0.1:11434").ToString());
        Assert.Equal("http://127.0.0.1:11434/v1/chat/completions?foo=1", System2Advisor.BuildEndpointUri("http://127.0.0.1:11434/v1?foo=1").ToString());
        Assert.Equal("https://api.example.com/v1/chat/completions", System2Advisor.BuildEndpointUri("https://api.example.com/v1/chat/completions/").ToString());
    }

    [Fact]
    public async Task System2Advisor_ValidatesActionsBoundsRedirectsCachingAndRedaction()
    {
        const string secret = "sk-very-secret-token";
        var now = 100.0;
        var calls = 0;
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> transport = (_, _) =>
        {
            calls++;
            return Task.FromResult(JsonResponse("""
                {"choices":[{"message":{"content":"<think>hmm</think>```json\n{\"action\":\"tap\",\"reason\":\"close X\",\"x\":100,\"y\":50,\"text\":\"\",\"confidence\":0.92}\n```"}}]}
                """));
        };

        var cfg = new System2Config(
            url: "http://127.0.0.1:11434",
            model: "llava",
            apiKey: secret,
            cooldownSeconds: 30,
            maxCallsPerHour: 2);

        using var advisor = new System2Advisor(cfg, clock: () => now, transport: transport);
        var frameA = Encoding.UTF8.GetBytes("frame-A");

        var first = await advisor.AnalyzeAsync(frameA, "unknown_popup", screenWidth: 860, screenHeight: 672);
        Assert.Equal("tap", first.Action);
        Assert.Equal("system2", first.Source);
        Assert.Equal(100, first.X);
        Assert.Equal(50, first.Y);
        Assert.Equal(1, calls);

        // Cached within cooldown.
        now += 5;
        var cached = await advisor.AnalyzeAsync(frameA, "unknown_popup", screenWidth: 860, screenHeight: 672);
        Assert.Equal("cached", cached.Source);
        Assert.Equal("tap", cached.Action);
        Assert.Equal(1, calls);

        // Different frame consumes 2nd hourly call.
        var second = await advisor.AnalyzeAsync(Encoding.UTF8.GetBytes("frame-B"), "stuck_screen");
        Assert.Equal("system2", second.Source);
        Assert.Equal(2, calls);

        // Third distinct frame hits hourly cap.
        var limited = await advisor.AnalyzeAsync(Encoding.UTF8.GetBytes("frame-C"), "ocr_failure");
        Assert.Equal("rate_limited", limited.Source);
        Assert.Equal(2, calls);

        // Redirect response refused.
        using var redirectAdvisor = new System2Advisor(
            new System2Config(url: "https://example.com/v1", model: "m", apiKey: secret, cooldownSeconds: 0),
            transport: (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found)
            {
                Headers = { Location = new Uri("https://evil.example/steal") }
            }));
        var redir = await redirectAdvisor.AnalyzeAsync(frameA, "unknown_popup");
        Assert.Equal("error", redir.Source);
        Assert.Contains("redirect", redir.Reason, StringComparison.OrdinalIgnoreCase);

        // Secret scrubbing on transport error.
        using var errAdvisor = new System2Advisor(
            new System2Config(url: "https://example.com/v1", model: "m", apiKey: secret, cooldownSeconds: 0),
            transport: (_, _) => throw new HttpRequestException($"boom with {secret}"));
        var err = await errAdvisor.AnalyzeAsync(frameA, "unknown_popup");
        Assert.Equal("error", err.Source);
        Assert.DoesNotContain(secret, err.Reason);
        Assert.Contains("<hidden>", err.Reason);

        // Validation: unknown action, out-of-bounds tap, bool coords, invalid dismiss coords.
        Assert.Equal("error", System2Advisor.ParseDecision("""{"choices":[{"message":{"content":"{\"action\":\"shell\"}"}}]}""", 860, 672).Source);
        Assert.Equal("error", System2Advisor.ParseDecision("""{"choices":[{"message":{"content":"{\"action\":\"tap\",\"x\":900,\"y\":10}"}}]}""", 860, 672).Source);
        Assert.Equal("error", System2Advisor.ParseDecision("""{"choices":[{"message":{"content":"{\"action\":\"tap\",\"x\":true,\"y\":10}"}}]}""", 860, 672).Source);
        Assert.Equal("error", System2Advisor.ParseDecision("""{"choices":[{"message":{"content":"{\"action\":\"dismiss\",\"x\":-1,\"y\":10}"}}]}""", 860, 672).Source);

        // Disallowed trigger.
        var badTrigger = await advisor.AnalyzeAsync(frameA, "arbitrary_trigger");
        Assert.Equal("error", badTrigger.Source);

        // Expired entries swept before live entries at MaxCacheEntries.
        var t = 1000.0;
        using var cacheAdvisor = new System2Advisor(
            new System2Config(url: "http://127.0.0.1:11434", model: "m", cooldownSeconds: 10, maxCallsPerHour: 500),
            clock: () => t,
            transport: (_, _) => Task.FromResult(JsonResponse("""{"choices":[{"message":{"content":"{\"action\":\"noop\"}"}}]}""")));
        await cacheAdvisor.AnalyzeAsync(Encoding.UTF8.GetBytes("old-0"), "unknown_popup");
        t += 15; // old-0 is now expired
        for (var i = 0; i < System2Advisor.MaxCacheEntries; i++)
        {
            await cacheAdvisor.AnalyzeAsync(Encoding.UTF8.GetBytes($"live-{i}"), "unknown_popup");
        }
        Assert.Equal(System2Advisor.MaxCacheEntries, cacheAdvisor.CacheCount);
    }

    // ------------------------------------------------------------------
    // McpServer & McpRestClient
    // ------------------------------------------------------------------

    [Fact]
    public async Task McpRestClient_EnforcesLoopbackNoRedirectsAndRedaction()
    {
        Assert.True(McpRestClient.IsLoopbackHost("127.0.0.1"));
        Assert.True(McpRestClient.IsLoopbackHost("localhost"));
        Assert.True(McpRestClient.IsLoopbackHost("::1"));
        Assert.False(McpRestClient.IsLoopbackHost("example.com"));

        Assert.Throws<ArgumentException>(() => new McpRestClient("http://example.com:8080", allowRemote: false));
        Assert.Throws<ArgumentException>(() => new McpRestClient("http://user:pass@127.0.0.1:8080"));
        Assert.Throws<ArgumentException>(() => new McpRestClient("http://127.0.0.1:8080?x=1"));
        Assert.Throws<ArgumentException>(() => new McpRestClient("ftp://127.0.0.1:8080"));
        Assert.Throws<ArgumentException>(() => new McpRestClient("http://127.0.0.1:8080", token: "bad\ntoken"));

        using var remoteAllowed = new McpRestClient("https://example.com:8443", allowRemote: true, transport: (_, _) => Task.FromResult(JsonResponse("{}")));
        Assert.False(remoteAllowed.IsLoopback);

        using var handler = McpRestClient.CreateHttpHandler(isLoopback: true);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);

        const string secret = "tok+slash/secret==";
        using var redirClient = new McpRestClient(
            "http://127.0.0.1:8765",
            token: secret,
            transport: (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.MovedPermanently)));
        var redirEx = await Assert.ThrowsAsync<RestClientException>(() => redirClient.RequestAsync(HttpMethod.Get, "/api/v1/status"));
        Assert.Contains("redirect", redirEx.Message, StringComparison.OrdinalIgnoreCase);

        var encoded = Uri.EscapeDataString(secret);
        using var errClient = new McpRestClient(
            "http://127.0.0.1:8765",
            token: secret,
            transport: (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent($$"""{"error":"bad key {{secret}} / {{encoded}}"}""", Encoding.UTF8, "application/json")
            }));
        var errEx = await Assert.ThrowsAsync<RestClientException>(() => errClient.RequestAsync(HttpMethod.Get, "/api/v1/status"));
        Assert.DoesNotContain(secret, errEx.Message);
        Assert.DoesNotContain(encoded, errEx.Message);
        Assert.Contains("[REDACTED]", errEx.Message);
    }

    [Fact]
    public async Task McpServer_HandlesProtocolToolsRecallHistoryAndStdio()
    {
        var dbPath = TempDb("mcp_history.db");
        using (var store = new HistoryStore(dbPath))
        {
            store.RecordEvent(kind: "upgrade_done", message: "Queen upgrading", farm: "1", ts: 1_700_000_000);
            store.RecordEvent(kind: "attack_done", message: "Loot 9000 dark", farm: "2", ts: 1_700_000_100);
        }

        const string token = "my-secret-api-key";
        var captured = new List<(string Method, string PathAndQuery, string? Key)>();
        using var client = new McpRestClient(
            "http://127.0.0.1:8765",
            token: token,
            transport: (req, _) =>
            {
                captured.Add((req.Method.Method, req.RequestUri!.PathAndQuery, req.Headers.TryGetValues("X-API-Key", out var v) ? v.First() : null));
                var body = req.RequestUri.AbsolutePath switch
                {
                    "/api/v1/status" => $$$"""{"ok":true,"version":"1.14.0","farms":[{"farm":1,"state":"farming"},{"farm":2,"state":"idle"}],"farm_details":{"1":{"token":"{{{token}}}"}},"builders":[]}""",
                    "/api/v1/profiles" => """{"ok":true,"active":"TRY AGAIN","profiles":["TRY AGAIN"]}""",
                    "/api/v1/logs" => """{"ok":true,"lines":["started"]}""",
                    "/api/v1/control/1/pause" => """{"ok":true,"paused":true}""",
                    "/api/v1/control/1/resume" => """{"ok":true,"paused":false}""",
                    _ => """{"ok":false,"error":"not found"}"""
                };
                return Task.FromResult(JsonResponse(body));
            });

        var server = new McpServer(client, historyDbPath: dbPath);

        // Parse error and notification handling.
        var parseErr = JsonNode.Parse((await server.HandleRawMessageAsync("{not-json"))!)!.AsObject();
        Assert.Equal(McpServer.ErrParse, parseErr["error"]!["code"]!.GetValue<int>());
        Assert.Null(await server.HandleRawMessageAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""));

        // Initialize & tools/list.
        var init = JsonNode.Parse((await server.HandleRawMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize"}"""))!)!.AsObject();
        Assert.Equal(McpServer.ProtocolVersion, init["result"]!["protocolVersion"]!.GetValue<string>());

        var list = JsonNode.Parse((await server.HandleRawMessageAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}"""))!)!.AsObject();
        var toolNames = list["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToArray();
        Assert.Equal(
            ["cocfarm_status", "cocfarm_list_profiles", "cocfarm_recent_logs", "cocfarm_pause_farm", "cocfarm_resume_farm", "cocfarm_recall_history"],
            toolNames);

        // Unknown method.
        var missing = JsonNode.Parse((await server.HandleRawMessageAsync("""{"jsonrpc":"2.0","id":3,"method":"bogus/method"}"""))!)!.AsObject();
        Assert.Equal(McpServer.ErrMethodNotFound, missing["error"]!["code"]!.GetValue<int>());

        // Status filtered for farm 1 redacts leaked token.
        var status = JsonNode.Parse((await server.HandleRawMessageAsync("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"cocfarm_status","arguments":{"farm":1}}}"""))!)!.AsObject();
        var statusText = status["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.False(status["result"]!["isError"]!.GetValue<bool>());
        Assert.DoesNotContain(token, statusText);
        Assert.Contains("[REDACTED]", statusText);

        // Remaining REST tools.
        Assert.False(await CallToolIsError(server, "cocfarm_list_profiles", """{"farm":1}"""));
        Assert.False(await CallToolIsError(server, "cocfarm_recent_logs", """{"farm":1,"lines":20}"""));
        Assert.False(await CallToolIsError(server, "cocfarm_pause_farm", """{"farm":1}"""));
        Assert.False(await CallToolIsError(server, "cocfarm_resume_farm", """{"farm":1}"""));
        Assert.All(captured, c => Assert.Equal(token, c.Key));

        // Recall history from real temp SQLite DB.
        var recall = JsonNode.Parse((await server.HandleRawMessageAsync("""{"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"cocfarm_recall_history","arguments":{"farm":1,"query":"Queen","limit":5}}}"""))!)!.AsObject();
        Assert.False(recall["result"]!["isError"]!.GetValue<bool>());
        var recallText = recall["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("Queen upgrading", recallText);
        Assert.DoesNotContain("Loot 9000 dark", recallText);

        // ServeStdioAsync roundtrip + oversized line guard.
        var inputText = string.Join('\n',
            """{"jsonrpc":"2.0","id":10,"method":"ping"}""",
            new string('a', McpServer.MaxStdioLineBytes + 10));
        using var input = new StringReader(inputText);
        using var output = new StringWriter();
        await server.ServeStdioAsync(input, output);
        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(2, lines.Length);
        Assert.Equal(10, JsonNode.Parse(lines[0])!["id"]!.GetValue<int>());
        Assert.Equal(McpServer.ErrInvalidRequest, JsonNode.Parse(lines[1])!["error"]!["code"]!.GetValue<int>());
    }

    private static async Task<bool> CallToolIsError(McpServer server, string name, string argsJson)
    {
        var resp = await server.HandleRawMessageAsync(
            $$$"""{"jsonrpc":"2.0","id":99,"method":"tools/call","params":{"name":"{{{name}}}","arguments":{{{argsJson}}}}}""");
        var node = JsonNode.Parse(resp!)!.AsObject();
        return node["result"]!["isError"]!.GetValue<bool>();
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static string[] GetTableColumns(SqliteConnection conn, string table)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table});";
        using var reader = cmd.ExecuteReader();
        var cols = new List<string>();
        while (reader.Read())
        {
            cols.Add(reader.GetString(1));
        }
        return cols.ToArray();
    }
}
