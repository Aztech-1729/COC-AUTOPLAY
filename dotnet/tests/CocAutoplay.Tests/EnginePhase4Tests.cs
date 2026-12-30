using System.Diagnostics;
using System.Text;
using CocAutoplay.Adb;
using CocAutoplay.Core;
using CocAutoplay.Engine;
using CocAutoplay.Vision;
using Xunit;

namespace CocAutoplay.Tests;

public sealed class EnginePhase4Tests
{
    private sealed class MockAdbRunner(Func<IReadOnlyList<string>, AdbCommandResult> handler) : IAdbRunner
    {
        public Task<AdbCommandResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(handler(arguments));
        }
    }

    private sealed class FakeClock(double initial = 100.0)
    {
        public double Now { get; set; } = initial;
        public double Read() => Now;
    }

    private static AdbCommandResult Ok(string text = "") => new(0, Encoding.UTF8.GetBytes(text), string.Empty);

    private static AdbCommandResult DumpsysFront(string pkg) =>
        Ok($"  mCurrentFocus=Window{{1234 u0 {pkg}/com.example.MainActivity}}\n");

    private static GameSession CreateSession(
        MockAdbRunner runner,
        HistoryStore? history = null,
        FakeClock? clock = null,
        Func<string, CancellationToken, Task>? launchApp = null,
        string farmName = "farm_p4",
        string accountName = "Tester")
    {
        var device = new AdbDevice("127.0.0.1:5555", "adb.exe", runner, 15037, killDelay: TimeSpan.Zero, startDelay: TimeSpan.Zero);
        return new GameSession(
            device: device,
            frameStream: new AdbScreencapStream(device),
            watcher: new FrameWatcher(package: CoreConstants.DefaultGamePackage),
            history: history,
            gamePackage: CoreConstants.DefaultGamePackage,
            farmName: farmName,
            accountName: accountName,
            frontCheckInterval: TimeSpan.FromSeconds(3),
            restartStopDelay: TimeSpan.Zero,
            clock: (clock ?? new FakeClock()).Read,
            launchApp: launchApp,
            ownsResources: false);
    }

    private static BaseScanSummary MakeSummary(
        int airSweepers = 0,
        (float X, float Y)? townHallCenter = null,
        int totalDetections = 0) =>
        new(
            TownHallCount: townHallCenter.HasValue ? 1 : 0,
            TownHallLevel: townHallCenter.HasValue ? 13 : null,
            AirDefenseCount: 0,
            AirSweeperCount: airSweepers,
            InfernoCount: 0,
            EagleCount: 0,
            ScattershotCount: 0,
            XBowCount: 0,
            CollectorCount: 0,
            MonolithCount: 0,
            FirespitterCount: 0,
            TotalDetections: totalDetections,
            CountsByLabel: new Dictionary<string, int>(),
            TownHallCenter: townHallCenter);

    // ---------------------------------------------------------------------
    // AttackTask.ComputeEntryConfidence
    // ---------------------------------------------------------------------

    [Fact]
    public void ComputeEntryConfidence_ReflectsSweeperAvoidanceAndTownHallProximity()
    {
        var scores = new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["nw"] = 12.0,
            ["ne"] = 5.0,
            ["sw"] = 5.0,
            ["se"] = 2.0,
        };
        var sweeperSummary = MakeSummary(airSweepers: 2, townHallCenter: (430f, 336f), totalDetections: 12);

        var safePlan = new AttackPlan("se", 0.85f, 0.85f, scores, "away from sweeper", sweeperSummary);
        var riskyPlan = new AttackPlan("nw", 0.15f, 0.15f, scores, "into sweeper", sweeperSummary);

        double safeConf = AttackTask.ComputeEntryConfidence(safePlan);
        double riskyConf = AttackTask.ComputeEntryConfidence(riskyPlan);

        Assert.InRange(safeConf, 0.0, 1.0);
        Assert.InRange(riskyConf, 0.0, 1.0);
        Assert.True(safeConf > riskyConf + 0.35, $"Expected safe ({safeConf}) >> risky ({riskyConf})");
        Assert.Equal(safeConf, AttackTask.ComputeEntryConfidence(safePlan)); // deterministic

        // Sweeper presence makes avoiding the worst corner create a wider confidence gap than non-sweeper bases.
        var noSweeperSummary = MakeSummary(airSweepers: 0, townHallCenter: (430f, 336f), totalDetections: 12);
        double safeNoSweeper = AttackTask.ComputeEntryConfidence(safePlan with { Summary = noSweeperSummary });
        double riskyNoSweeper = AttackTask.ComputeEntryConfidence(riskyPlan with { Summary = noSweeperSummary });
        Assert.True((safeConf - riskyConf) > (safeNoSweeper - riskyNoSweeper));

        // Equal threat across corners: corner closer to TH scores higher (both pixel and normalized TH coords).
        var equalScores = new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["nw"] = 4.0,
            ["ne"] = 4.0,
            ["sw"] = 4.0,
            ["se"] = 4.0,
        };
        var thNearNwPixels = MakeSummary(townHallCenter: (130f, 100f), totalDetections: 4);
        var thNearNwNorm = MakeSummary(townHallCenter: (0.15f, 0.15f), totalDetections: 4);
        Assert.True(
            AttackTask.ComputeEntryConfidence(new AttackPlan("nw", 0.15f, 0.15f, equalScores, "near", thNearNwPixels)) >
            AttackTask.ComputeEntryConfidence(new AttackPlan("se", 0.85f, 0.85f, equalScores, "far", thNearNwPixels)));
        Assert.True(
            AttackTask.ComputeEntryConfidence(new AttackPlan("nw", 0.15f, 0.15f, equalScores, "near", thNearNwNorm)) >
            AttackTask.ComputeEntryConfidence(new AttackPlan("se", 0.85f, 0.85f, equalScores, "far", thNearNwNorm)));
    }

    [Fact]
    public void ComputeEntryConfidence_HandlesEmptyHighAndNonFiniteInputsSafely()
    {
        var emptyPlan = new AttackPlan("nw", 0.15f, 0.15f, new Dictionary<string, double>(), "empty", MakeSummary());
        Assert.Equal(0.5, AttackTask.ComputeEntryConfidence(emptyPlan));

        var highEqual = new AttackPlan(
            "NW",
            float.NaN,
            float.PositiveInfinity,
            new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["nw"] = 20.0,
                ["ne"] = 20.0,
                ["sw"] = double.NaN,
                ["se"] = double.PositiveInfinity,
            },
            "high",
            MakeSummary(townHallCenter: (float.NaN, 100f)));
        var lowEqual = highEqual with
        {
            CornerThreatScores = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["nw"] = 1.0,
                ["ne"] = 1.0,
            }
        };

        double highConf = AttackTask.ComputeEntryConfidence(highEqual);
        double lowConf = AttackTask.ComputeEntryConfidence(lowEqual);
        Assert.True(double.IsFinite(highConf));
        Assert.InRange(highConf, 0.0, 1.0);
        Assert.InRange(lowConf, 0.0, 1.0);
        Assert.True(lowConf > highConf);
    }

    // ---------------------------------------------------------------------
    // AttackTask.BuildPlan edge/compact clamping & spread
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("nw", 0.0f, 0.0f)]
    [InlineData("nw", 0.08f, 0.08f)]
    [InlineData("ne", 1.0f, 0.0f)]
    [InlineData("ne", 0.92f, 0.08f)]
    [InlineData("sw", 0.0f, 1.0f)]
    [InlineData("sw", 0.08f, 0.80f)]
    [InlineData("se", 1.0f, 1.0f)]
    [InlineData("se", 0.92f, 0.80f)]
    [InlineData("nw", 0.50f, 0.44f)]
    [InlineData("sw", 0.50f, 0.80f)]
    public void BuildPlan_EdgeAndCompactBases_KeepSafeMarginsAndDistinctSpread(string corner, float nx, float ny)
    {
        var plan = new AttackPlan(corner, nx, ny, new Dictionary<string, double>(), "edge", MakeSummary());
        var battlePlan = AttackTask.BuildPlan(plan, fullNoSurrender: true);

        Assert.Equal(2, battlePlan.Funnel.Count);
        Assert.Equal(5, battlePlan.Waves.Count);
        Assert.Equal(3, battlePlan.Spells.Count);

        const int minX = 24;
        const int maxX = AttackTask.ScreenWidth - 1 - 24;
        const int minY = 24;
        const int maxY = AttackTask.ScreenHeight - 1 - 96;

        foreach (var pt in battlePlan.Funnel.Concat(battlePlan.Waves).Concat(battlePlan.Spells))
        {
            Assert.InRange(pt.X, minX, maxX);
            Assert.InRange(pt.Y, minY, maxY);
            Assert.Equal(battlePlan.EntryCorner, pt.Side);
        }

        // Funnel endpoints must remain well separated even at extreme corners.
        double funnelDist = Math.Sqrt(
            Math.Pow(battlePlan.Funnel[1].X - battlePlan.Funnel[0].X, 2) +
            Math.Pow(battlePlan.Funnel[1].Y - battlePlan.Funnel[0].Y, 2));
        Assert.True(funnelDist >= 100.0, $"Expected funnel spread >= 100px, got {funnelDist:F1} for ({nx}, {ny})");

        // All 5 wave points must stay distinct (zero collapsed border duplicates).
        var distinctWaves = new HashSet<(int X, int Y)>();
        foreach (var w in battlePlan.Waves)
        {
            Assert.True(distinctWaves.Add((w.X, w.Y)), $"Duplicate wave point ({w.X},{w.Y}) for ({nx}, {ny})");
        }
    }

    // ---------------------------------------------------------------------
    // BattleExecutor adaptive poll delay & strict fullNoSurrender
    // ---------------------------------------------------------------------

    [Fact]
    public void ComputeAdaptivePollDelay_ScalesEarlyMidAndEndCorrectly()
    {
        var baseInterval = TimeSpan.FromSeconds(1);

        Assert.Equal(TimeSpan.Zero, BattleExecutor.ComputeAdaptivePollDelay(TimeSpan.Zero, 10, 180));
        Assert.Equal(TimeSpan.Zero, BattleExecutor.ComputeAdaptivePollDelay(TimeSpan.FromMilliseconds(-5), 10, 180));

        var early = BattleExecutor.ComputeAdaptivePollDelay(baseInterval, elapsedSeconds: 5, battleTimeoutSeconds: 180, lootedShare: 0.1);
        var mid = BattleExecutor.ComputeAdaptivePollDelay(baseInterval, elapsedSeconds: 60, battleTimeoutSeconds: 180, lootedShare: 0.4);
        var nearTimeout = BattleExecutor.ComputeAdaptivePollDelay(baseInterval, elapsedSeconds: 150, battleTimeoutSeconds: 180, lootedShare: 0.4);
        var highLoot = BattleExecutor.ComputeAdaptivePollDelay(baseInterval, elapsedSeconds: 60, battleTimeoutSeconds: 180, lootedShare: 0.90);

        Assert.True(early < baseInterval, $"early={early}");
        Assert.True(mid > baseInterval, $"mid={mid}");
        Assert.True(nearTimeout < early, $"nearTimeout={nearTimeout}, early={early}");
        Assert.Equal(nearTimeout, highLoot);

        // Non-finite inputs never throw or produce invalid TimeSpans.
        var nonFinite = BattleExecutor.ComputeAdaptivePollDelay(baseInterval, double.NaN, double.PositiveInfinity, double.NaN);
        Assert.Equal(early, nonFinite);
    }

    [Fact]
    public async Task ExecuteBattleAsync_UsesAdaptivePollDelaysAcrossBattlePhases()
    {
        var runner = new MockAdbRunner(_ => DumpsysFront(CoreConstants.DefaultGamePackage));
        using var session = CreateSession(runner);
        var clock = new FakeClock(500.0);
        var delays = new List<TimeSpan>();
        int poll = 0;

        var initial = new LootOffer(1_000_000, 0, 0);
        var cfg = new AttackConfig(BattleTimeout: 100.0, HeroAbilities: false, EndWhenFull: false, EndWhenNoLoot: false, EndAtLootShare: 0.0);

        var hooks = new BattleHooks(
            CaptureFrameAsync: _ => Task.FromResult<byte[]?>([]),
            TapAsync: (_, _, _) => Task.CompletedTask,
            DelayAsync: (span, _) =>
            {
                delays.Add(span);
                return Task.CompletedTask;
            },
            DiscoverCardsAsync: (_, _) => Task.FromResult<IReadOnlyList<BattleCardSlot>>([new("troop", 100, 620)]),
            PollBattleAsync: (_, _, _) =>
            {
                poll++;
                return poll switch
                {
                    1 => PollAt(clock, 505.0, new LootOffer(900_000, 0, 0)), // early (5s / 100s)
                    2 => PollAt(clock, 540.0, new LootOffer(600_000, 0, 0)), // mid (40s / 100s)
                    3 => PollAt(clock, 550.0, new LootOffer(100_000, 0, 0)), // high loot (90% looted)
                    _ => Task.FromResult(new BattlePollState(Ended: true, RemainingLoot: new LootOffer(0, 0, 0), Stars: 3))
                };
            },
            ClickReturnHomeAsync: _ => Task.FromResult(true),
            ClockSeconds: clock.Read,
            PollInterval: TimeSpan.FromSeconds(1),
            ActionDelay: TimeSpan.Zero,
            WaveDelay: TimeSpan.Zero,
            SpellDelay: TimeSpan.Zero);

        var record = await BattleExecutor.ExecuteBattleAsync(session, cfg, initial, fullNoSurrender: true, CancellationToken.None, hooks);

        Assert.Equal("win", record.Result);
        Assert.Equal(3, delays.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(650), delays[0]);
        Assert.Equal(TimeSpan.FromMilliseconds(1600), delays[1]);
        Assert.Equal(TimeSpan.FromMilliseconds(550), delays[2]);
    }

    [Fact]
    public async Task ExecuteBattleAsync_FullNoSurrender_NeverInvokesSurrenderEvenOnStoragesFullAndZeroLoot()
    {
        var runner = new MockAdbRunner(_ => DumpsysFront(CoreConstants.DefaultGamePackage));
        using var session = CreateSession(runner);
        var clock = new FakeClock(200.0);
        int polls = 0;

        var aggressiveCfg = new AttackConfig(
            EndWhenFull: true,
            EndWhenNoLoot: true,
            NoLootSeconds: 0.01,
            EndAtLootShare: 0.01,
            BattleTimeout: 120.0,
            HeroAbilities: false);

        var hooks = new BattleHooks(
            CaptureFrameAsync: _ => Task.FromResult<byte[]?>([]),
            TapAsync: (_, _, _) => Task.CompletedTask,
            DelayAsync: (_, _) => Task.CompletedTask,
            DiscoverCardsAsync: (_, _) => Task.FromResult<IReadOnlyList<BattleCardSlot>>([new("troop", 100, 620)]),
            PollBattleAsync: (_, _, _) =>
            {
                polls++;
                clock.Now += 40.0;
                return Task.FromResult(new BattlePollState(
                    Ended: false,
                    RemainingLoot: new LootOffer(0, 0, 0),
                    StoragesFull: true));
            },
            ClickSurrenderAsync: _ => throw new InvalidOperationException("Surrender MUST NEVER be invoked when fullNoSurrender is true."),
            ClickReturnHomeAsync: _ => Task.FromResult(true),
            ClockSeconds: clock.Read,
            PollInterval: TimeSpan.Zero,
            ActionDelay: TimeSpan.Zero,
            WaveDelay: TimeSpan.Zero,
            SpellDelay: TimeSpan.Zero);

        var record = await BattleExecutor.ExecuteBattleAsync(
            session,
            aggressiveCfg,
            new LootOffer(500_000, 500_000, 5_000),
            fullNoSurrender: true,
            CancellationToken.None,
            hooks);

        Assert.Equal(3, polls); // 40s, 80s, 120s -> timeout, never surrender
        Assert.Equal("timeout", record.Result);
        Assert.Contains("full_no_surrender=true", record.Notes);
    }

    [Fact]
    public async Task ExecuteBattleAsync_DefaultPollWithoutTemplatesOrGlyphs_DoesNotFailOnInvalidFrameBytes()
    {
        var runner = new MockAdbRunner(_ => DumpsysFront(CoreConstants.DefaultGamePackage));
        using var session = CreateSession(runner);
        byte[] garbageFrame = [1, 2, 3, 4, 5];

        var hooks = new BattleHooks(
            CaptureFrameAsync: _ => Task.FromResult<byte[]?>(garbageFrame),
            TapAsync: (_, _, _) => Task.CompletedTask,
            DelayAsync: (_, _) => Task.CompletedTask,
            DiscoverCardsAsync: (_, _) => Task.FromResult<IReadOnlyList<BattleCardSlot>>([new("troop", 100, 620)]),
            ClickReturnHomeAsync: _ => Task.FromResult(true),
            PollInterval: TimeSpan.Zero,
            ActionDelay: TimeSpan.Zero,
            WaveDelay: TimeSpan.Zero,
            SpellDelay: TimeSpan.Zero,
            MaxPollIterations: 2);

        var record = await BattleExecutor.ExecuteBattleAsync(
            session,
            new AttackConfig(HeroAbilities: false),
            new LootOffer(200_000, 200_000, 1_000),
            fullNoSurrender: true,
            CancellationToken.None,
            hooks);

        Assert.Equal("complete", record.Result);
    }

    // ---------------------------------------------------------------------
    // VillageCycle phase tracking & multi-round recovery
    // ---------------------------------------------------------------------

    [Fact]
    public void RoundOutcome_PositionalConstructorRemainsCompatible()
    {
        var outcome = new RoundOutcome(RoundStatus.Completed, "ok");
        Assert.Equal(0.0, outcome.ElapsedMs);
        Assert.Null(outcome.PhaseDurationsMs);
    }

    [Fact]
    public async Task VillageCycle_MultiRoundRecovery_TracksPhasesAndLeaksNoStateOrHandles()
    {
        using var history = new HistoryStore(":memory:");
        var frontPkg = CoreConstants.DefaultGamePackage;
        var runner = new MockAdbRunner(args => args.Contains("dumpsys") ? DumpsysFront(frontPkg) : Ok());
        using var session = CreateSession(
            runner,
            history: history,
            launchApp: (_, _) =>
            {
                frontPkg = CoreConstants.DefaultGamePackage;
                return Task.CompletedTask;
            });

        var profile = new FarmProfile(
            Name: "farm_p4",
            Search: new SearchConfig(MinGold: 300_000, MinElixir: 300_000, MaxSearches: 2),
            Upgrade: new UpgradeConfig(Enabled: true, Heroes: true, Buildings: true),
            Attack: new AttackConfig(HeroAbilities: false));

        var battleHooks = new BattleHooks(
            CaptureFrameAsync: _ => Task.FromResult<byte[]?>([]),
            TapAsync: (_, _, _) => Task.CompletedTask,
            DelayAsync: (_, _) => Task.CompletedTask,
            DiscoverCardsAsync: (_, _) => Task.FromResult<IReadOnlyList<BattleCardSlot>>([new("troop", 100, 620)]),
            PollBattleAsync: (_, _, _) => Task.FromResult(new BattlePollState(true, new LootOffer(0, 0, 0), Stars: 2, Damage: 75)),
            ClickReturnHomeAsync: _ => Task.FromResult(true),
            PollInterval: TimeSpan.Zero,
            ActionDelay: TimeSpan.Zero,
            WaveDelay: TimeSpan.Zero,
            SpellDelay: TimeSpan.Zero);

        // Warmup round so JIT/first-use handles are initialized before checking delta.
        var warmup = await VillageCycle.RunRoundAsync(
            session,
            profile,
            CancellationToken.None,
            new VillageCycleHooks(
                CollectResourcesAsync: _ => Task.FromResult(2),
                ClaimSeasonPassAsync: (b, _) => Task.FromResult(new SeasonPassVisitResult(1, b, b)),
                ClickBuildAndWaitCloseAsync: _ => Task.FromResult(true),
                RunUpgradesAsync: _ => Task.FromResult(new UpgradeRoundResult(1, false, false, [])),
                StartSearchButtonAsync: _ => Task.FromResult(true),
                ScoutBaseAsync: (_, _) => Task.FromResult<ScoutResult?>(new ScoutResult(new LootOffer(400_000, 400_000, 2_000))),
                BattleHooks: battleHooks));

        Assert.Equal(RoundStatus.Completed, warmup.Status);
        Assert.NotNull(warmup.PhaseDurationsMs);
        Assert.True(warmup.ElapsedMs >= 0.0);
        Assert.Contains("foreground", warmup.PhaseDurationsMs!);
        Assert.Contains("collect", warmup.PhaseDurationsMs!);
        Assert.Contains("season_pass", warmup.PhaseDurationsMs!);
        Assert.Contains("upgrade", warmup.PhaseDurationsMs!);
        Assert.Contains("search", warmup.PhaseDurationsMs!);
        Assert.Contains("battle", warmup.PhaseDurationsMs!);
        double phaseSum = warmup.PhaseDurationsMs!.Values.Sum();
        Assert.True(warmup.ElapsedMs + 0.05 >= phaseSum, $"ElapsedMs={warmup.ElapsedMs}, phaseSum={phaseSum}");

        int handlesBefore = Process.GetCurrentProcess().HandleCount;
        int completedRounds = 1; // warmup

        for (int i = 0; i < 9; i++)
        {
            switch (i % 3)
            {
                case 0:
                    // Inject exception mid-scout; next round must recover cleanly with zero leaked state.
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        VillageCycle.RunRoundAsync(
                            session,
                            profile,
                            CancellationToken.None,
                            new VillageCycleHooks(
                                CollectResourcesAsync: _ => Task.FromResult(5),
                                ScoutBaseAsync: (_, _) => throw new InvalidOperationException("scout boom"))));
                    Assert.False(session.Watcher.ShouldAbort);
                    break;

                case 1:
                    // Intruder triggers restart recovery and completes cleanly (SeasonPassCooldown null allocates nothing).
                    frontPkg = "com.android.chrome";
                    var recovered = await VillageCycle.RunRoundAsync(
                        session,
                        profile,
                        CancellationToken.None,
                        new VillageCycleHooks(
                            CollectResourcesAsync: _ => Task.FromResult(1),
                            ClaimSeasonPassAsync: (b, _) => Task.FromResult(new SeasonPassVisitResult(0, b, b)),
                            ScoutBaseAsync: (_, _) => Task.FromResult<ScoutResult?>(new ScoutResult(new LootOffer(500_000, 500_000, 3_000))),
                            FullNoSurrender: true,
                            BattleHooks: battleHooks));
                    Assert.Equal(RoundStatus.RestartedAndRecovered, recovered.Status);
                    Assert.Equal(1, recovered.Restarts);
                    Assert.Equal(1, recovered.ResourcesCollected);
                    Assert.False(recovered.SeasonPassSkippedCooldown);
                    Assert.NotNull(recovered.PhaseDurationsMs);
                    Assert.True(recovered.ElapsedMs >= 0.0);
                    completedRounds++;
                    break;

                default:
                    // No-match round reports search phase only (no battle phase).
                    var noMatch = await VillageCycle.RunRoundAsync(
                        session,
                        profile,
                        CancellationToken.None,
                        new VillageCycleHooks(
                            ScoutBaseAsync: (_, _) => Task.FromResult<ScoutResult?>(new ScoutResult(new LootOffer(10_000, 10_000, 0))),
                            NextBaseAsync: _ => Task.FromResult(true),
                            MaxSearchesOverride: 2));
                    Assert.Equal(RoundStatus.NoMatchFound, noMatch.Status);
                    Assert.Equal(0, noMatch.Restarts);
                    Assert.Equal(0, noMatch.ResourcesCollected);
                    Assert.Equal(2, noMatch.SearchesPerformed);
                    Assert.NotNull(noMatch.PhaseDurationsMs);
                    Assert.Contains("search", noMatch.PhaseDurationsMs!);
                    Assert.DoesNotContain("battle", noMatch.PhaseDurationsMs!);
                    break;
            }
        }

        int handlesAfter = Process.GetCurrentProcess().HandleCount;
        Assert.True(handlesAfter - handlesBefore < 50, $"HandleCount grew unexpectedly: {handlesBefore} -> {handlesAfter}");
        Assert.Equal(completedRounds, history.RecallBattles(farm: "farm_p4", limit: 50).Count);
    }

    private static Task<BattlePollState> PollAt(FakeClock clock, double timestamp, LootOffer remaining)
    {
        clock.Now = timestamp;
        return Task.FromResult(new BattlePollState(Ended: false, RemainingLoot: remaining));
    }
}
