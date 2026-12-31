using System.Net;
using System.Text;
using CocAutoplay.Adb;
using CocAutoplay.Core;
using CocAutoplay.Engine;
using CocAutoplay.Vision;
using Xunit;

namespace CocAutoplay.Tests;

public sealed class EngineTests
{
    private sealed class MockAdbRunner : IAdbRunner
    {
        private readonly Func<IReadOnlyList<string>, AdbCommandResult> _handler;

        public List<IReadOnlyList<string>> Calls { get; } = [];

        public MockAdbRunner(Func<IReadOnlyList<string>, AdbCommandResult> handler)
        {
            _handler = handler;
        }

        public Task<AdbCommandResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var copy = arguments.ToArray();
            Calls.Add(copy);
            return Task.FromResult(_handler(copy));
        }
    }

    private sealed class StubFrameStream(Func<CancellationToken, Task<byte[]?>> readFunc, string providerName = "stub_stream")
        : IFrameStream
    {
        public string ProviderName => providerName;
        public bool Disposed { get; private set; }

        public Task<byte[]?> ReadFrameAsync(CancellationToken cancellationToken = default) =>
            readFunc(cancellationToken);

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeClock(double initial = 100.0)
    {
        public double Now { get; set; } = initial;
        public double Read() => Now;
    }

    private static AdbCommandResult Ok(string text = "") => new(0, Encoding.UTF8.GetBytes(text), string.Empty);

    private static AdbCommandResult DumpsysFront(string pkg) =>
        Ok($"  mCurrentFocus=Window{{1234 u0 {pkg}/com.example.MainActivity}}\n");

    private static AdbDevice CreateDevice(MockAdbRunner runner, string serial = "127.0.0.1:5555", int? serverPort = 15037) =>
        new(serial, "adb.exe", runner, serverPort, killDelay: TimeSpan.Zero, startDelay: TimeSpan.Zero);

    private static GameSession CreateSession(
        MockAdbRunner runner,
        FakeClock? clock = null,
        HistoryStore? history = null,
        System2Advisor? advisor = null,
        IFrameStream? stream = null,
        FrameWatcher? watcher = null,
        Func<string, CancellationToken, Task>? launchApp = null,
        IAdbRunner? launchRunner = null,
        string farmName = "farm1",
        string accountName = "AbnaR",
        bool ownsResources = false)
    {
        var device = CreateDevice(runner);
        var frameStream = stream ?? new AdbScreencapStream(device);
        var frameWatcher = watcher ?? new FrameWatcher(package: CoreConstants.DefaultGamePackage);
        return new GameSession(
            device: device,
            frameStream: frameStream,
            watcher: frameWatcher,
            history: history,
            advisor: advisor,
            gamePackage: CoreConstants.DefaultGamePackage,
            farmName: farmName,
            accountName: accountName,
            frontCheckInterval: TimeSpan.FromSeconds(3),
            restartStopDelay: TimeSpan.Zero,
            clock: (clock ?? new FakeClock()).Read,
            launchApp: launchApp,
            launchRunner: launchRunner,
            ownsResources: ownsResources);
    }

    // ---------------------------------------------------------------------
    // IFrameStream / AdbScreencapStream
    // ---------------------------------------------------------------------

    [Fact]
    public async Task AdbScreencapStream_ReturnsFramesAndHandlesTransientFailures()
    {
        var png = new byte[] { 137, 80, 78, 71, 1, 2, 3 };
        var fail = false;
        var runner = new MockAdbRunner(_ =>
            fail ? new AdbCommandResult(1, [], "device offline") : new AdbCommandResult(0, png, string.Empty));
        var stream = new AdbScreencapStream(CreateDevice(runner));

        Assert.Equal("adb_screencap", stream.ProviderName);
        Assert.Equal(png, await stream.ReadFrameAsync());

        fail = true;
        Assert.Null(await stream.ReadFrameAsync());

        stream.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => stream.ReadFrameAsync());
    }

    [Fact]
    public async Task AdbScreencapStream_PropagatesCallerCancellation()
    {
        var runner = new MockAdbRunner(_ => Ok("unused"));
        using var stream = new AdbScreencapStream(CreateDevice(runner));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stream.ReadFrameAsync(cts.Token));
    }

    // ---------------------------------------------------------------------
    // GameSession
    // ---------------------------------------------------------------------

    [Fact]
    public async Task GameSession_CheckInFront_ThrottlesAtThreeSecondsAndForceBypasses()
    {
        var clock = new FakeClock(10.0);
        var front = CoreConstants.DefaultGamePackage;
        var dumpsysCount = 0;
        var runner = new MockAdbRunner(args =>
        {
            if (args.Contains("dumpsys"))
            {
                dumpsysCount++;
                return DumpsysFront(front);
            }
            return Ok();
        });

        using var session = CreateSession(runner, clock);

        await session.CheckInFrontAsync(); // first call always checks
        Assert.Equal(1, dumpsysCount);

        clock.Now = 12.9;
        await session.CheckInFrontAsync(); // within 3s throttle
        Assert.Equal(1, dumpsysCount);

        front = "com.android.chrome";
        var ex = await Assert.ThrowsAsync<GameNotInFrontException>(() => session.CheckInFrontAsync(force: true));
        Assert.Equal("com.android.chrome", ex.Package);
        Assert.Equal(2, dumpsysCount);

        // After an intruder error, throttle resets so next non-forced check probes immediately.
        front = FrameWatcher.PlayStorePackage;
        var playEx = await Assert.ThrowsAsync<GameNotInFrontException>(() => session.CheckInFrontAsync());
        Assert.Equal(FrameWatcher.PlayStorePackage, playEx.Package);
        Assert.Contains("Google Play", playEx.Message);
        Assert.Equal(3, dumpsysCount);

        front = CoreConstants.DefaultGamePackage;
        clock.Now = 13.0;
        await session.CheckInFrontAsync();
        Assert.Equal(4, dumpsysCount);

        clock.Now = 16.0;
        await session.CheckInFrontAsync();
        Assert.Equal(5, dumpsysCount);
    }

    [Fact]
    public async Task GameSession_TapAndSwipe_CheckWatcherAbortBeforeAdbInput()
    {
        var runner = new MockAdbRunner(args =>
            args.Contains("dumpsys") ? DumpsysFront(CoreConstants.DefaultGamePackage) : Ok());
        using var watcher = new FrameWatcher(package: CoreConstants.DefaultGamePackage);
        using var session = CreateSession(runner, watcher: watcher);

        watcher.TrySignalInterrupt(new InterruptEvent(FrameWatcher.InterruptForeground, "Chrome took focus", "com.android.chrome"));

        await Assert.ThrowsAsync<WatchInterruptedException>(() => session.TapAsync(100, 200));
        await Assert.ThrowsAsync<WatchInterruptedException>(() => session.SwipeAsync(100, 200, 300, 400));
        await Assert.ThrowsAsync<WatchInterruptedException>(() => session.ReadFrameAsync());
        Assert.Empty(runner.Calls);

        watcher.ClearInterrupt();
        await session.TapAsync(100, 200);
        await session.SwipeAsync(100, 200, 300, 400, 250);

        Assert.Contains(runner.Calls, c => c.Contains("tap") && c.Contains("100") && c.Contains("200"));
        Assert.Contains(runner.Calls, c => c.Contains("swipe") && c.Contains("250"));
    }

    [Theory]
    [InlineData("com.android.chrome", true)]
    [InlineData("com.android.vending", true)]
    [InlineData("com.android.systemui", false)]
    [InlineData("com.android.settings", false)]
    [InlineData("com.ldmnq.launcher3", false)]
    [InlineData("com.android.launcher", false)]
    [InlineData(CoreConstants.DefaultGamePackage, false)]
    public async Task GameSession_RestartGame_StopsOnlyIntrudersLogsEventAndRelaunches(string frontPkg, bool expectIntruderStop)
    {
        var runner = new MockAdbRunner(args =>
            args.Contains("dumpsys") ? DumpsysFront(frontPkg) : Ok());
        var launchRunner = new MockAdbRunner(_ => Ok());
        using var history = new HistoryStore(":memory:");
        using var watcher = new FrameWatcher(package: CoreConstants.DefaultGamePackage);
        watcher.TrySignalInterrupt(new InterruptEvent(FrameWatcher.InterruptForeground, "lost", frontPkg));

        using var session = CreateSession(runner, history: history, watcher: watcher, launchRunner: launchRunner);

        var stoppedIntruder = await session.RestartGameAsync();

        if (expectIntruderStop)
        {
            Assert.Equal(frontPkg, stoppedIntruder);
            Assert.Contains(runner.Calls, c => c.Contains("force-stop") && c[^1] == frontPkg);
        }
        else
        {
            Assert.Null(stoppedIntruder);
            if (!string.Equals(frontPkg, CoreConstants.DefaultGamePackage, StringComparison.OrdinalIgnoreCase))
            {
                Assert.DoesNotContain(runner.Calls, c => c.Contains("force-stop") && c[^1] == frontPkg);
            }
        }

        // Always stops the game package and relaunches via monkey using -P port and -s serial.
        Assert.Contains(runner.Calls, c => c.Contains("force-stop") && c[^1] == CoreConstants.DefaultGamePackage);
        var launchCall = Assert.Single(launchRunner.Calls);
        Assert.Equal(
            ["-P", "15037", "-s", "127.0.0.1:5555", "shell", "monkey", "-p", CoreConstants.DefaultGamePackage, "-c", "android.intent.category.LAUNCHER", "1"],
            launchCall);

        // Interrupt is cleared and game_restart logged once to both HistoryStore and RollingContext.
        Assert.False(watcher.ShouldAbort);
        var events = history.RecallHistory(kind: "game_restart");
        var ev = Assert.Single(events);
        Assert.Equal("game_restart", ev.Kind);
        Assert.Equal(expectIntruderStop ? frontPkg : "", ev.EffectiveMeta["intruder"]);
        Assert.Equal(1, session.Rolling.Count);
    }

    [Fact]
    public async Task GameSession_ConsultSystem2_SafeWhenDisabledAndCallsAdvisorWhenEnabled()
    {
        var runner = new MockAdbRunner(_ => Ok());
        using var disabledSession = CreateSession(runner);
        var disabledDecision = await disabledSession.ConsultSystem2Async("stuck_screen", [1, 2, 3]);
        Assert.Equal("disabled", disabledDecision.Source);
        Assert.Equal("noop", disabledDecision.Action);

        var transportCalls = 0;
        var config = new System2Config(url: "http://127.0.0.1:11434", model: "test-vlm", apiKey: "secret-key");
        using var advisor = new System2Advisor(config, transport: (_, _) =>
        {
            transportCalls++;
            const string json = """
                {"choices":[{"message":{"content":"{\"action\":\"dismiss\",\"reason\":\"close popup\",\"x\":700,\"y\":120,\"text\":\"\",\"confidence\":0.9}"}}]}
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        });
        using var history = new HistoryStore(":memory:");
        history.RecordEvent(kind: "popup", message: "unknown_popup seen before", farm: "farm1");
        using var enabledSession = CreateSession(runner, history: history, advisor: advisor);

        var decision = await enabledSession.ConsultSystem2Async("unknown_popup", [1, 2, 3, 4]);
        Assert.Equal(1, transportCalls);
        Assert.Equal("dismiss", decision.Action);
        Assert.Equal("system2", decision.Source);
    }

    [Fact]
    public void GameSession_HasFrameChanged_ReusesVisionFrameDiff()
    {
        byte[] a = [10, 10, 10, 10, 10, 10];
        byte[] b = [10, 10, 10, 10, 10, 10];
        byte[] c = [10, 10, 10, 100, 10, 10];

        Assert.False(GameSession.HasFrameChanged(a, b, channels: 3, threshold: 25, minChangeRatio: 0.01));
        Assert.True(GameSession.HasFrameChanged(a, c, channels: 3, threshold: 25, minChangeRatio: 0.4));
    }

    // ---------------------------------------------------------------------
    // SearchTask
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("any", 0, 0, 8_500, true)]
    [InlineData("any", 0, 0, 7_999, false)]
    [InlineData("all", 0, 0, 8_500, false)]
    [InlineData("all", 0, 0, 10_000, true)]
    [InlineData("balanced", 0, 0, 8_500, true)]
    [InlineData("balanced", 0, 0, 7_999, false)]
    public void SearchTask_MeetsMinimums_ProfileDarkRangeParity(string mode, int g, int e, int d, bool expected)
    {
        var cfg = new SearchConfig(
            MinGold: 0,
            MinElixir: 0,
            MinDark: 10_000,
            RangeEnabled: true,
            RangeMode: mode,
            RangeDark: 8_000);

        Assert.Equal(expected, SearchTask.MeetsMinimums(new LootOffer(g, e, d), cfg));
    }

    [Fact]
    public void SearchTask_MeetsMinimums_BalancedVsAnyVsAllWithGoldElixir()
    {
        var baseCfg = new SearchConfig(
            MinGold: 500_000,
            MinElixir: 500_000,
            MinDark: 0,
            RangeEnabled: true,
            RangeGold: 300_000,
            RangeElixir: 300_000);

        var lowBoth = new LootOffer(350_000, 350_000, 0);
        var compensated = new LootOffer(500_000, 350_000, 0);
        var fullBoth = new LootOffer(500_000, 500_000, 0);

        Assert.True(SearchTask.MeetsMinimums(lowBoth, baseCfg with { RangeMode = "any" }));
        Assert.False(SearchTask.MeetsMinimums(lowBoth, baseCfg with { RangeMode = "balanced" }));
        Assert.True(SearchTask.MeetsMinimums(compensated, baseCfg with { RangeMode = "balanced" }));
        Assert.False(SearchTask.MeetsMinimums(compensated, baseCfg with { RangeMode = "all" }));
        Assert.True(SearchTask.MeetsMinimums(fullBoth, baseCfg with { RangeMode = "all" }));

        var anyCfg = new SearchConfig(MinGold: 800_000, MinElixir: 800_000, MatchAny: true);
        Assert.True(SearchTask.MeetsMinimums(new LootOffer(900_000, 0, 0), anyCfg));
        Assert.False(SearchTask.MeetsMinimums(new LootOffer(700_000, 700_000, 0), anyCfg));

        var deadCfg = new SearchConfig(MinGold: 0, MinElixir: 0, MinDark: 0, DeadBaseOnly: true, DeadMinTotal: 500_000);
        Assert.False(SearchTask.MeetsMinimums(new LootOffer(600_000, 600_000, 0), deadCfg, isDead: false));
        Assert.True(SearchTask.MeetsMinimums(new LootOffer(300_000, 300_000, 0), deadCfg, isDead: true));
    }

    [Fact]
    public async Task SearchTask_StartSearchAsync_ForceChecksForegroundBeforeThrowingSearchException()
    {
        var clock = new FakeClock(100.0);
        var front = CoreConstants.DefaultGamePackage;
        var runner = new MockAdbRunner(_ => DumpsysFront(front));
        using var session = CreateSession(runner, clock);

        // Prime throttle window.
        await session.CheckInFrontAsync();
        Assert.Single(runner.Calls);

        // Succeeds normally.
        await SearchTask.StartSearchAsync(session, _ => Task.FromResult(true));

        // Chrome steals focus inside the 3s throttle window: must force-check and raise GameNotInFrontException.
        front = "com.android.chrome";
        clock.Now = 100.5;
        var fgEx = await Assert.ThrowsAsync<GameNotInFrontException>(
            () => SearchTask.StartSearchAsync(session, _ => Task.FromResult(false)));
        Assert.Equal("com.android.chrome", fgEx.Package);
        Assert.Equal(2, runner.Calls.Count);

        // Game still in front: throws SearchException after force-checking.
        front = CoreConstants.DefaultGamePackage;
        await Assert.ThrowsAsync<SearchException>(
            () => SearchTask.StartSearchAsync(session, _ => Task.FromResult(false)));
        Assert.Equal(3, runner.Calls.Count);
    }

    // ---------------------------------------------------------------------
    // AttackTask
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("nw", -5.0f, -5.0f)]
    [InlineData("ne", 5.0f, -1.0f)]
    [InlineData("sw", -1.0f, 5.0f)]
    [InlineData("se", 99.0f, 99.0f)]
    [InlineData("unknown", float.NaN, float.PositiveInfinity)]
    public void AttackTask_BuildPlan_ClampsAllPointsInside860x672AndIsDeterministic(string corner, float nx, float ny)
    {
        var summary = new BaseScanSummary(1, 13, 4, 2, 3, 1, 2, 4, 10, 0, 0, 27, new Dictionary<string, int>());
        var plan = new AttackPlan(corner, nx, ny, new Dictionary<string, double> { ["nw"] = 1.0 }, "test", summary);

        var first = AttackTask.BuildPlan(plan, fullNoSurrender: true);
        var second = AttackTask.BuildPlan(plan, fullNoSurrender: true);

        Assert.True(first.FullNoSurrender);
        Assert.Equal(first.EntryCorner, second.EntryCorner);
        Assert.Equal(first.Funnel, second.Funnel);
        Assert.Equal(first.Waves, second.Waves);
        Assert.Equal(first.Spells, second.Spells);
        Assert.Equal(2, first.Funnel.Count);
        Assert.Equal(5, first.Waves.Count);
        Assert.Equal(3, first.Spells.Count);

        foreach (var pt in first.Funnel.Concat(first.Waves).Concat(first.Spells))
        {
            Assert.InRange(pt.X, 0, AttackTask.ScreenWidth - 1);
            Assert.InRange(pt.Y, 0, AttackTask.ScreenHeight - 1);
            Assert.Equal(first.EntryCorner, pt.Side);
        }
    }

    [Fact]
    public void AttackTask_PlanFromDetections_SelectsSafestCorner()
    {
        var detections = new[]
        {
            new Detection(0, "Eagle Artillery", "eagle", 0.95f, new BoundingBox(80, 80, 140, 140)),
            new Detection(33, "Monolith", "monolith", 0.92f, new BoundingBox(120, 100, 180, 160)),
        };

        var plan = AttackTask.PlanFromDetections(detections, 860, 672, fullNoSurrender: false);
        Assert.Equal("se", plan.EntryCorner);
        Assert.NotEmpty(plan.Waves);
    }

    [Fact]
    public void AttackTask_ShouldEndEarly_RespectsFullNoSurrenderAndFlags()
    {
        var initial = new LootOffer(500_000, 500_000, 10_000);
        var empty = new LootOffer(0, 0, 0);
        var activeCfg = new AttackConfig(EndWhenFull: true, EndWhenNoLoot: true, NoLootSeconds: 15.0, EndAtLootShare: 0.9);
        var offCfg = new AttackConfig(EndWhenFull: false, EndWhenNoLoot: false, EndAtLootShare: 0.0);

        // Guaranteed false when fullNoSurrender is true.
        Assert.False(AttackTask.ShouldEndEarly(activeCfg, empty, initial, 120.0, storagesFull: true, fullNoSurrender: true));

        // Guaranteed false when all early-exit flags are off.
        Assert.False(AttackTask.ShouldEndEarly(offCfg, empty, initial, 120.0, storagesFull: true, fullNoSurrender: false));

        // Individual triggers.
        Assert.True(AttackTask.ShouldEndEarly(new AttackConfig(EndWhenFull: true, EndWhenNoLoot: false, EndAtLootShare: 0.0), initial, initial, 5.0, storagesFull: true, fullNoSurrender: false));
        Assert.True(AttackTask.ShouldEndEarly(new AttackConfig(EndWhenFull: false, EndWhenNoLoot: false, EndAtLootShare: 0.9), new LootOffer(20_000, 20_000, 400), initial, 20.0, storagesFull: false, fullNoSurrender: false));
        Assert.False(AttackTask.ShouldEndEarly(new AttackConfig(EndWhenFull: false, EndWhenNoLoot: false, EndAtLootShare: 0.9), new LootOffer(300_000, 300_000, 5_000), initial, 20.0, storagesFull: false, fullNoSurrender: false));

        var noLootOnly = new AttackConfig(EndWhenFull: false, EndWhenNoLoot: true, NoLootSeconds: 15.0, EndAtLootShare: 0.0);
        Assert.False(AttackTask.ShouldEndEarly(noLootOnly, empty, initial, 10.0, storagesFull: false, fullNoSurrender: false));
        Assert.False(AttackTask.ShouldEndEarly(noLootOnly, new LootOffer(100_000, 0, 0), initial, 20.0, storagesFull: false, fullNoSurrender: false));
        Assert.True(AttackTask.ShouldEndEarly(noLootOnly, empty, initial, 15.0, storagesFull: false, fullNoSurrender: false));
    }

    [Fact]
    public void AttackTask_RecordResult_WritesToHistoryAndRolling()
    {
        var runner = new MockAdbRunner(_ => Ok());
        using var history = new HistoryStore(":memory:");
        using var session = CreateSession(runner, history: history);

        var id = AttackTask.RecordResult(
            session,
            "farm1",
            "AbnaR",
            new BattleRecord(Gold: 450_000, Elixir: 520_000, Dark: 11_500, Stars: 2, Damage: 68.5, DurationS: 75.0, Result: "win"));

        Assert.True(id > 0);
        var battles = history.RecallBattles("farm1");
        var b = Assert.Single(battles);
        Assert.Equal(11_500, b.Dark);
        Assert.Equal("win", b.Result);
        Assert.Single(history.RecallHistory(kind: "battle"));
        Assert.Equal(1, session.Rolling.Count);
    }

    // ---------------------------------------------------------------------
    // UpgradeTask
    // ---------------------------------------------------------------------

    [Fact]
    public void UpgradeTask_EvaluateHeroOnlyStop_MatchesCommit515aeb6()
    {
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var soonest = now.AddHours(2);
        var later = now.AddHours(9);
        var heroOnly = new UpgradeConfig(Enabled: true, Heroes: true, Buildings: false);

        // Pauses until soonest builder finishing.
        var pause = UpgradeTask.EvaluateHeroOnlyStop(heroOnly, 0, darkFull: true, elixirFull: true, [later, soonest], now);
        Assert.True(pause.ShouldPause);
        Assert.Equal(soonest, pause.PauseUntilUtc);

        // Does NOT pause if buildings enabled, disabled, heroes off, upgrade started, resources not full, or no future builder.
        Assert.False(UpgradeTask.EvaluateHeroOnlyStop(heroOnly with { Buildings = true }, 0, true, true, [soonest], now).ShouldPause);
        Assert.False(UpgradeTask.EvaluateHeroOnlyStop(heroOnly with { Enabled = false }, 0, true, true, [soonest], now).ShouldPause);
        Assert.False(UpgradeTask.EvaluateHeroOnlyStop(heroOnly with { Heroes = false }, 0, true, true, [soonest], now).ShouldPause);
        Assert.False(UpgradeTask.EvaluateHeroOnlyStop(heroOnly, 1, true, true, [soonest], now).ShouldPause);
        Assert.False(UpgradeTask.EvaluateHeroOnlyStop(heroOnly, 0, true, false, [soonest], now).ShouldPause);
        Assert.False(UpgradeTask.EvaluateHeroOnlyStop(heroOnly, 0, false, true, [soonest], now).ShouldPause);
        Assert.False(UpgradeTask.EvaluateHeroOnlyStop(heroOnly, 0, true, true, [], now).ShouldPause);
        Assert.False(UpgradeTask.EvaluateHeroOnlyStop(heroOnly, 0, true, true, [now.AddMinutes(-1)], now).ShouldPause);
    }

    [Fact]
    public async Task UpgradeTask_OpenBuildListAsync_ForceChecksForegroundWhenClickOrCloseFails()
    {
        var clock = new FakeClock(50.0);
        var front = CoreConstants.DefaultGamePackage;
        var runner = new MockAdbRunner(_ => DumpsysFront(front));
        using var session = CreateSession(runner, clock);

        await session.CheckInFrontAsync();
        Assert.Single(runner.Calls);

        Assert.True(await UpgradeTask.OpenBuildListAsync(session, _ => Task.FromResult(true)));
        Assert.Single(runner.Calls);

        // Focus steal on failed click/wait inside throttle window must throw GameNotInFrontException.
        front = "com.android.chrome";
        clock.Now = 50.2;
        await Assert.ThrowsAsync<GameNotInFrontException>(
            () => UpgradeTask.OpenBuildListAsync(session, _ => Task.FromResult(false)));
        Assert.Equal(2, runner.Calls.Count);

        // Game still in front: logs event and returns false.
        front = CoreConstants.DefaultGamePackage;
        Assert.False(await UpgradeTask.OpenBuildListAsync(session, _ => Task.FromResult(false)));
        Assert.Equal(3, runner.Calls.Count);
        Assert.Equal(1, session.Rolling.Count);
    }

    // ---------------------------------------------------------------------
    // SeasonPassTask
    // ---------------------------------------------------------------------

    [Fact]
    public void SeasonPassCooldown_WaitsOneHourWhenBadgeUnchangedAfterClaim()
    {
        var cooldown = new SeasonPassCooldown();
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        byte[] badgeA = [1, 2, 3, 4];
        byte[] badgeB = [9, 8, 7, 6];

        Assert.Equal(TimeSpan.FromHours(1), cooldown.LookEvery);
        Assert.Null(SeasonPassCooldown.ComputeBadgeHash([]));
        Assert.True(cooldown.ShouldCheck(badgeA, now));

        // Claimed > 0, badge unchanged => cooldown for 1h (515aeb6 parity).
        cooldown.RecordCheck(claimedCount: 2, badgeA, badgeA, now);
        Assert.False(cooldown.ShouldCheck(badgeA, now.AddMinutes(30)));
        Assert.True(cooldown.ShouldCheck(badgeB, now.AddMinutes(30)));
        Assert.True(cooldown.ShouldCheck(badgeA, now.AddHours(1)));

        // Claimed == 0 => cooldown for 1h.
        cooldown.RecordCheck(claimedCount: 0, badgeB, badgeB, now.AddHours(1));
        Assert.False(cooldown.ShouldCheck(badgeB, now.AddHours(1).AddMinutes(59)));

        // Claimed > 0, badge changed/cleared => cooldown cleared immediately.
        cooldown.RecordCheck(claimedCount: 1, badgeB, [], now.AddHours(2));
        Assert.Null(cooldown.WaitUntilUtc);
        Assert.True(cooldown.ShouldCheck(badgeB, now.AddHours(2)));

        cooldown.RecordCheck(claimedCount: 0, badgeA, badgeA, now.AddHours(2));
        cooldown.Reset();
        Assert.Null(cooldown.LastBadgeHash);
        Assert.True(cooldown.ShouldCheck(badgeA, now.AddHours(2)));
    }

    // ---------------------------------------------------------------------
    // FarmRunner
    // ---------------------------------------------------------------------

    [Fact]
    public async Task FarmRunner_StartPauseResumeStopAndCleanupLifecycle()
    {
        var statuses = new List<(string Farm, string Status)>();
        var cycleRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumedCycle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanedUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cycles = 0;

        await using var runner = new FarmRunner(baseBackoff: TimeSpan.FromMilliseconds(10), maxBackoff: TimeSpan.FromMilliseconds(50));
        runner.StatusChanged += (_, _) => throw new InvalidOperationException("bad listener should not crash runner");
        runner.StatusChanged += (farm, status) =>
        {
            lock (statuses)
            {
                statuses.Add((farm, status));
            }
        };

        runner.StartFarm(
            "farm1",
            (ctx, ct) =>
            {
                var n = Interlocked.Increment(ref cycles);
                ctx.ReportStatus($"Cycle {n}");
                if (n == 1) cycleRan.TrySetResult();
                if (n >= 2) resumedCycle.TrySetResult();
                return Task.CompletedTask;
            },
            cleanupAsync: () =>
            {
                cleanedUp.TrySetResult();
                return ValueTask.CompletedTask;
            },
            cycleDelay: TimeSpan.FromMilliseconds(15));

        await cycleRan.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Throws<InvalidOperationException>(() => runner.StartFarm("farm1", (_, _) => Task.CompletedTask));

        Assert.True(runner.PauseFarm("farm1"));
        Assert.Equal(FarmRunState.Paused, runner.GetState("farm1")?.State);
        Assert.True(runner.ActiveStates.ContainsKey("farm1"));

        var pausedSnapshot = Volatile.Read(ref cycles);
        await Task.Delay(80);
        Assert.InRange(Volatile.Read(ref cycles), pausedSnapshot, pausedSnapshot + 1);

        Assert.True(runner.ResumeFarm("farm1"));
        await resumedCycle.Task.WaitAsync(TimeSpan.FromSeconds(3));

        await runner.StopFarm("farm1");
        await cleanedUp.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(FarmRunState.Stopped, runner.GetState("farm1")?.State);

        lock (statuses)
        {
            Assert.Contains(statuses, s => s.Farm == "farm1" && s.Status == "Paused");
            Assert.Contains(statuses, s => s.Farm == "farm1" && s.Status == "Stopped");
        }
    }

    [Fact]
    public async Task FarmRunner_BackoffRecoveryAndFaultOnMaxConsecutiveFailures()
    {
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = 0;

        await using var runner = new FarmRunner(
            baseBackoff: TimeSpan.FromMilliseconds(10),
            maxBackoff: TimeSpan.FromMilliseconds(30),
            maxConsecutiveFailures: 2);

        runner.StartFarm(
            "flaky",
            (_, _) =>
            {
                var n = Interlocked.Increment(ref attempt);
                if (n == 1)
                {
                    throw new InvalidOperationException("transient boom");
                }
                recovered.TrySetResult();
                return Task.CompletedTask;
            },
            cycleDelay: TimeSpan.FromMilliseconds(10));

        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await runner.StopFarm("flaky");

        var faultCleaned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.StartFarm(
            "broken",
            (_, _) => throw new InvalidOperationException("fatal boom"),
            cleanupAsync: () =>
            {
                faultCleaned.TrySetResult();
                return ValueTask.CompletedTask;
            },
            cycleDelay: TimeSpan.FromMilliseconds(5));

        await faultCleaned.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // Allow finally state update to finish.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (runner.GetState("broken")?.State != FarmRunState.Faulted && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
        Assert.Equal(FarmRunState.Faulted, runner.GetState("broken")?.State);
        Assert.Equal("fatal boom", runner.GetState("broken")?.LastError);
    }

    [Fact]
    public async Task FarmRunner_GameSessionOverload_StopsWatcherInFinally()
    {
        var adb = new MockAdbRunner(_ => DumpsysFront(CoreConstants.DefaultGamePackage));
        var watcher = new FrameWatcher(package: CoreConstants.DefaultGamePackage, pollInterval: TimeSpan.FromMilliseconds(20));
        watcher.Start();
        Assert.True(watcher.IsRunning);

        var session = CreateSession(adb, watcher: watcher, ownsResources: true);
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var runner = new FarmRunner();
        runner.StartFarm(
            "farm_session",
            session,
            (_, _, _) =>
            {
                ran.TrySetResult();
                return Task.CompletedTask;
            },
            cycleDelay: TimeSpan.FromMilliseconds(20),
            disposeSessionOnStop: true);

        await ran.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await runner.StopFarm("farm_session");

        Assert.False(watcher.IsRunning);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.ReadFrameAsync());
    }
}
