using System.Globalization;
using System.Text;
using CocAutoplay.Adb;
using CocAutoplay.App.Services;
using CocAutoplay.App.ViewModels;
using CocAutoplay.Core;
using CocAutoplay.Engine;
using CocAutoplay.Vision;
using OpenCvSharp;
using Xunit;

namespace CocAutoplay.Tests;

public sealed class EngineHardeningTests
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

    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteTempDir(string dir)
    {
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }

    private static string FindRepoTemplatesDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "templates");
            if (Directory.Exists(Path.Combine(candidate, "buttons")) &&
                File.Exists(Path.Combine(candidate, "icons", "gem.png")))
            {
                return candidate;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate templates directory.");
    }

    private static GameSession CreateSession()
    {
        var runner = new MockAdbRunner(_ => new AdbCommandResult(
            0,
            Encoding.UTF8.GetBytes($"  mCurrentFocus=Window{{1234 u0 {CoreConstants.DefaultGamePackage}/com.example.MainActivity}}\n"),
            string.Empty));
        var device = new AdbDevice("127.0.0.1:5555", "adb.exe", runner, 15037, killDelay: TimeSpan.Zero, startDelay: TimeSpan.Zero);
        return new GameSession(
            device: device,
            frameStream: new AdbScreencapStream(device),
            watcher: new FrameWatcher(package: CoreConstants.DefaultGamePackage),
            gamePackage: CoreConstants.DefaultGamePackage,
            farmName: "harden_test",
            accountName: "Tester",
            frontCheckInterval: TimeSpan.FromSeconds(3),
            restartStopDelay: TimeSpan.Zero,
            ownsResources: false);
    }

    [Fact]
    public void LootOffer_TotalValue_DoesNotOverflowInt32Addition()
    {
        var offer = new LootOffer(Gold: 1_500_000_000, Elixir: 1_500_000_000, Dark: 10_000);
        Assert.Equal(3_001_000_000L, offer.TotalValue);
    }

    [Fact]
    public async Task AutonomousScheduler_PreventsCooldownOverflow_IsThreadSafe_AndUsesInvariantCulture()
    {
        var now = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        var scheduler = new AutonomousScheduler();

        // Huge BaseCooldownMinutes must not overflow int to a negative past cooldown.
        var hugeCfg = new SchedulerConfig(Enabled: true, MaxConsecutiveFailures: 1, BaseCooldownMinutes: int.MaxValue);
        scheduler.RecordWorkerOutcome(1, succeeded: false, "boom", now, hugeCfg);
        Assert.True(scheduler.IsInCooldown(1, now.AddMinutes(10), out var rem));
        Assert.True(rem > TimeSpan.FromDays(300));

        // Breakers snapshot must not leak mutable internal dictionary/state.
        var snap = scheduler.Breakers;
        snap[1].ConsecutiveFailures = 999;
        Assert.Equal(1, scheduler.Breakers[1].ConsecutiveFailures);

        // Concurrent mutations and evaluations must not throw.
        var normalCfg = new SchedulerConfig(Enabled: true, MaxConsecutiveFailures: 1, BaseCooldownMinutes: 5);
        var accounts = new[]
        {
            new SchedulerAccountState(1, "A", 0, VmRunning: false, WorkerRunning: false, ActiveNonHelperUpgrades: 0, HasFinishedTimer: true, SoonestEndUtc: null, ZeroStarLast10: 0, StoragesNearFull: false),
            new SchedulerAccountState(2, "B", 1, VmRunning: true, WorkerRunning: false, ActiveNonHelperUpgrades: 1, HasFinishedTimer: false, SoonestEndUtc: now.AddHours(1), ZeroStarLast10: 0, StoragesNearFull: false),
        };
        var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            for (var j = 0; j < 200; j++)
            {
                scheduler.RecordWorkerOutcome((i % 2) + 1, j % 2 == 0, "err", now.AddSeconds(j), normalCfg);
                _ = scheduler.Evaluate(accounts, new MemorySnapshot(16000, 1500, 90), normalCfg, now.AddSeconds(j));
                if (j % 10 == 0)
                    scheduler.ResetBreaker((i % 2) + 1);
            }
        }));
        await Task.WhenAll(tasks);

        // Verify InvariantCulture decimal separator even under comma-decimal culture.
        var origCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var decision = scheduler.Evaluate(accounts, new MemorySnapshot(16000, 1536, 90), normalCfg, now.AddMinutes(5));
            Assert.Equal(SchedulerActionKind.QuitIdleVm, decision.Action);
            Assert.Contains("1.5 GB free", decision.Reason, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = origCulture;
        }
    }

    [Fact]
    public void ProfileConfigEditor_IgnoresMultilineStringsAndPreservesExistingBackupOnWriteFailure()
    {
        const string content =
            "[notes]\r\n" +
            "memo = \"\"\"\r\n" +
            "[upgrade]\r\n" +
            "enabled = true\r\n" +
            "\"\"\"\r\n" +
            "lit = '''\r\n" +
            "[search]\r\n" +
            "min_dark = 99999\r\n" +
            "'''\r\n" +
            "[search]\r\n" +
            "min_dark = 1500 # keep \"#\" comment\r\n" +
            "[upgrade]\r\n" +
            "enabled = false\r\n" +
            "only = [\"Air Defense\", \"Archer Queen\"] # keep array\r\n";

        var parsed = ProfileConfigEditor.ParseToml(content);
        Assert.Equal(1500, parsed.SearchMinDark);
        Assert.False(parsed.UpgradeEnabled);

        var updated = ProfileConfigEditor.ApplyEdits(content, new ProfileEditableConfig(
            SearchMinDark: 4200,
            UpgradeEnabled: true,
            UpgradeHeroes: true,
            UpgradeBuildings: false,
            BotClaimTraderFree: false,
            BotClaimShopFree: false,
            BotWarnSnow: true));

        Assert.Contains("memo = \"\"\"\r\n[upgrade]\r\nenabled = true\r\n\"\"\"", updated, StringComparison.Ordinal);
        Assert.Contains("lit = '''\r\n[search]\r\nmin_dark = 99999\r\n'''", updated, StringComparison.Ordinal);
        Assert.Contains("min_dark = 4200 # keep \"#\" comment\r\n", updated, StringComparison.Ordinal);
        Assert.Contains("only = [\"Air Defense\", \"Archer Queen\"] # keep array\r\n", updated, StringComparison.Ordinal);
        Assert.Contains("\r\n[bot]\r\n", updated, StringComparison.Ordinal);

        // Save failure on invalid value must leave existing .bak untouched.
        var tempDir = CreateTempDir("cfg-bak");
        try
        {
            var path = Path.Combine(tempDir, "farmbot.toml");
            var bakPath = path + ".bak";
            File.WriteAllText(path, content, new UTF8Encoding(false));
            File.WriteAllText(bakPath, "PRIOR_BACKUP", new UTF8Encoding(false));

            var bad = ProfileConfigEditor.SaveToFile(path, parsed with { SearchMinDark = -5 });
            Assert.False(bad.Success);
            Assert.Equal("PRIOR_BACKUP", File.ReadAllText(bakPath, Encoding.UTF8));
        }
        finally
        {
            DeleteTempDir(tempDir);
        }
    }

    [Fact]
    public async Task LiveTelemetryService_SanitizesNanDamage_BadJsonFields_AndInvalidatesDeletedCaches()
    {
        var root = CreateTempDir("telemetry-harden");
        try
        {
            var inst2 = Path.Combine(root, "instances", "2");
            Directory.CreateDirectory(inst2);
            var csvPath = Path.Combine(inst2, "attacks.csv");
            File.WriteAllText(csvPath,
                "ts,a,b,c,gold_b,elixir_b,dark_b,g_gained,e_gained,d_gained,searches,stars,damage,account\n" +
                "2026-12-30T10:00:00Z,0,0,0,1000000,1000000,50000,100000,100000,1000,3,2,NaN,Tester\n" +
                "2026-12-30T10:10:00Z,0,0,0,1000000,1000000,50000,-1000,0,0,3,3,100,Tester\n" +
                "2026-12-30T10:20:00Z,0,0,0,1000000,1000000,50000,50000,50000,500,2,0,Infinity,Tester\n",
                new UTF8Encoding(false));

            // Null town_hall must not discard upgradable.json names.
            var upgradablePath = Path.Combine(inst2, "upgradable.json");
            File.WriteAllText(upgradablePath,
                """{"buildings":{"town_hall":null,"on":"2026-12-30","names":["Archer Queen"]}}""",
                new UTF8Encoding(false));

            // Overflowing Unix timestamp must fall back cleanly without crashing village.json parse.
            var villagePath = Path.Combine(inst2, "village.json");
            File.WriteAllText(villagePath,
                """{"export":{"tag":"#ABC12345","timestamp":999999999999999,"buildings":[{"data":1000001,"lvl":13}],"heroes":[{"data":28000001,"lvl":65,"timer":3600}]}}""",
                new UTF8Encoding(false));

            var card = new FarmCardViewModel
            {
                Name = "Tester",
                SourceBadge = "test.toml",
                EmulatorLabel = "LDPlayer (idx 1)",
                HeroOnly = false,
                MinDark = 0,
                MinElixir = 0,
                MinGold = 0,
                ActiveStrategy = "Test",
                StatusText = "READY",
                PauseWhenIdle = false
            };
            var telemetry = await LiveTelemetryService.CollectAsync(root, [card], queryLdPlayer: false);
            var acc = Assert.Single(telemetry.Accounts);

            Assert.True(double.IsFinite(acc.AvgDamageLast20));
            Assert.Equal(100.0 / 3.0, acc.AvgDamageLast20, precision: 3);
            Assert.Equal(13, acc.TownHall);
            Assert.Contains("Archer Queen", acc.UpgradableNames);
            Assert.NotNull(acc.ExportUtc);

            // Diagnostic formatting must use InvariantCulture even under comma-decimal culture.
            var origCulture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
                var negSnap = acc with
                {
                    LatestBattle = acc.RecentBattles[0] with { GoldGained = -12500, ElixirGained = 5000, DarkGained = 0, HasNegativeAnomaly = true },
                    Last20Count = 6,
                    ZeroStarLast10 = 6,
                    AvgDamageLast20 = 42.4
                };
                var issues = LiveTelemetryService.BuildIssues([negSnap]);
                Assert.Contains(issues, i => i.Detail.Contains("G=-12,500", StringComparison.Ordinal));
                Assert.Contains(issues, i => i.Detail.Contains("42%", StringComparison.Ordinal));
            }
            finally
            {
                CultureInfo.CurrentCulture = origCulture;
            }

            // Deleting cached files must clear cached entries on next poll.
            File.Delete(csvPath);
            File.Delete(upgradablePath);
            File.Delete(villagePath);
            var afterDelete = await LiveTelemetryService.CollectAsync(root, [card], queryLdPlayer: false);
            var emptyAcc = Assert.Single(afterDelete.Accounts);
            Assert.Equal(0, emptyAcc.TotalAttacks);
            Assert.Empty(emptyAcc.UpgradableNames);
            Assert.Equal(0, emptyAcc.TownHall);
        }
        finally
        {
            DeleteTempDir(root);
        }
    }

    [Fact]
    public void CharacterRosterService_ToleratesOutOfRangeTimestamp()
    {
        const string json =
            """{"export":{"tag":"#ABC12345","timestamp":999999999999999,"buildings":[{"data":1000001,"lvl":15}],"heroes":[{"data":28000000,"lvl":80}]}}""";
        var fallback = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero);
        var roster = CharacterRosterService.ParseFromJson(json, fallback);

        Assert.Equal(15, roster.TownHall);
        Assert.Equal(fallback, roster.ExportUtc);
        Assert.Single(roster.HomeHeroes);
    }

    [Fact]
    public void LootDigitReader_DoesNotCrashOnOnePixelTallWideNoiseComponent()
    {
        using var noise = new Mat(1, 5, MatType.CV_8UC1, Scalar.All(255));
        using var glyph = new Mat(10, 6, MatType.CV_8UC1, Scalar.All(255));
        var templates = new[] { new GlyphTemplate('1', glyph) };

        // Must not throw ArgumentException inside SplitJoinedPieces when n > width.
        var text = LootDigitReader.ReadDigitsFromTemplates(noise, templates, isBinaryMask: true);
        Assert.NotNull(text);
    }

    [Fact]
    public async Task FarmRunner_StopFarm_DoesNotEmitSpuriousStoppingForAlreadyStoppedFarm()
    {
        await using var runner = new FarmRunner();
        var events = new List<string>();
        runner.StatusChanged += (_, status) => events.Add(status);

        runner.StartFarm("f1", async (_, ct) => await Task.Delay(5000, ct), cycleDelay: TimeSpan.Zero);
        await runner.StopFarm("f1");
        events.Clear();

        await runner.StopFarm("f1");
        Assert.DoesNotContain("Stopping", events);
    }

    [Fact]
    public async Task BattleExecutor_SurrenderFailsClosedWithoutGemTemplate_AndHandlesCorruptPollFrame()
    {
        var tempTemplates = CreateTempDir("no-gem-tpl");
        try
        {
            var repoTemplates = FindRepoTemplatesDirectory();
            Directory.CreateDirectory(Path.Combine(tempTemplates, "buttons", "end_battle"));
            Directory.CreateDirectory(Path.Combine(tempTemplates, "buttons", "okay"));
            File.Copy(
                Path.Combine(repoTemplates, "buttons", "end_battle", "surrender.png"),
                Path.Combine(tempTemplates, "buttons", "end_battle", "surrender.png"));
            File.Copy(
                Path.Combine(repoTemplates, "buttons", "okay", "large.png"),
                Path.Combine(tempTemplates, "buttons", "okay", "large.png"));

            using var matcher = new TemplateMatcher(tempTemplates);
            using var surrender = Cv2.ImRead(Path.Combine(tempTemplates, "buttons", "end_battle", "surrender.png"), ImreadModes.Color);
            using var okay = Cv2.ImRead(Path.Combine(tempTemplates, "buttons", "okay", "large.png"), ImreadModes.Color);

            byte[] Encode(Action<Mat> draw)
            {
                using var mat = new Mat(920, 1177, MatType.CV_8UC3, new Scalar(20, 20, 20));
                draw(mat);
                Cv2.ImEncode(".png", mat, out var bytes);
                return bytes;
            }

            var surrenderFrame = Encode(s =>
            {
                using var roi = new Mat(s, new Rect(20, 620, surrender.Cols, surrender.Rows));
                surrender.CopyTo(roi);
            });
            var okFrame = Encode(s =>
            {
                using var roi = new Mat(s, new Rect(500, 500, okay.Cols, okay.Rows));
                okay.CopyTo(roi);
            });
            var corruptFrame = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x00, 0x01 };

            var frames = new[] { surrenderFrame, corruptFrame, surrenderFrame, okFrame, [] };
            var idx = 0;
            var taps = new List<(int X, int Y)>();

            using var session = CreateSession();
            var record = await BattleExecutor.ExecuteBattleAsync(
                session,
                new AttackConfig(EndWhenFull: true, HeroAbilities: false),
                new LootOffer(500_000, 500_000, 0),
                fullNoSurrender: false,
                CancellationToken.None,
                new BattleHooks(
                    CaptureFrameAsync: _ => Task.FromResult<byte[]?>(frames[Math.Min(idx++, frames.Length - 1)]),
                    TapAsync: (x, y, _) =>
                    {
                        taps.Add((x, y));
                        return Task.CompletedTask;
                    },
                    DelayAsync: (_, _) => Task.CompletedTask,
                    DiscoverCardsAsync: (_, _) => Task.FromResult<IReadOnlyList<BattleCardSlot>>([new("troop", 100, 840)]),
                    PollBattleAsync: (_, _, _) => Task.FromResult(new BattlePollState(false, new LootOffer(50, 50, 0), StoragesFull: true)),
                    Templates: matcher,
                    PollInterval: TimeSpan.Zero,
                    ActionDelay: TimeSpan.Zero,
                    WaveDelay: TimeSpan.Zero,
                    SpellDelay: TimeSpan.Zero));

            Assert.NotNull(record);
            var okayX = 500 + (okay.Cols / 2);
            var okayY = 500 + (okay.Rows / 2);
            Assert.DoesNotContain(taps, t => t.X == okayX && t.Y == okayY);
        }
        finally
        {
            DeleteTempDir(tempTemplates);
        }
    }

    [Fact]
    public async Task BattleExecutor_ReturnHome_DoesNotFallbackTapWhenLastFrameHadSafetyModal()
    {
        var repoTemplates = FindRepoTemplatesDirectory();
        using var matcher = new TemplateMatcher(repoTemplates);
        using var exitTitle = Cv2.ImRead(Path.Combine(repoTemplates, "buttons", "confirm_exit_title.png"), ImreadModes.Color);
        using var exitCancel = Cv2.ImRead(Path.Combine(repoTemplates, "buttons", "confirm_exit_cancel.png"), ImreadModes.Color);

        using var modalMat = new Mat(920, 1177, MatType.CV_8UC3, new Scalar(20, 20, 20));
        using (var titleRoi = new Mat(modalMat, new Rect(435, 288, exitTitle.Cols, exitTitle.Rows)))
            exitTitle.CopyTo(titleRoi);
        using (var cancelRoi = new Mat(modalMat, new Rect(330, 520, exitCancel.Cols, exitCancel.Rows)))
            exitCancel.CopyTo(cancelRoi);
        Cv2.ImEncode(".png", modalMat, out var modalFrame);

        var cancelCenter = (X: 330 + (exitCancel.Cols / 2), Y: 520 + (exitCancel.Rows / 2));
        var fallbackCalls = 0;
        var taps = new List<(int X, int Y)>();

        using var session = CreateSession();
        await BattleExecutor.ExecuteBattleAsync(
            session,
            new AttackConfig(HeroAbilities: false),
            new LootOffer(100_000, 100_000, 0),
            fullNoSurrender: true,
            CancellationToken.None,
            new BattleHooks(
                CaptureFrameAsync: _ => Task.FromResult<byte[]?>(modalFrame),
                TapAsync: (x, y, _) =>
                {
                    taps.Add((x, y));
                    if (x != cancelCenter.X && y != cancelCenter.Y && x != 100)
                        fallbackCalls++;
                    return Task.CompletedTask;
                },
                DelayAsync: (_, _) => Task.CompletedTask,
                DiscoverCardsAsync: (_, _) => Task.FromResult<IReadOnlyList<BattleCardSlot>>([new("troop", 100, 840)]),
                PollBattleAsync: (_, _, _) => Task.FromResult(new BattlePollState(true, new LootOffer(0, 0, 0), Stars: 1)),
                Templates: matcher,
                MaxPollIterations: 1,
                PollInterval: TimeSpan.Zero,
                ActionDelay: TimeSpan.Zero,
                WaveDelay: TimeSpan.Zero,
                SpellDelay: TimeSpan.Zero));

        // Only Cancel should have been tapped during Return Home wait — never blind fallback (588, 794).
        var expectedFallback = (
            X: (int)Math.Round(430 * (1177 / 860.0)),
            Y: (int)Math.Round(580 * (920 / 672.0)));
        Assert.Contains(cancelCenter, taps);
        Assert.DoesNotContain(expectedFallback, taps);
        Assert.True(fallbackCalls <= 16); // Deploy taps only.
    }

    [Fact]
    public async Task NativeWindowCapture_AndFrameWatcher_AreSafeUnderConcurrentDispose()
    {
        using var capture = new NativeWindowCapture();
        await Task.WhenAll(
            Task.Run(() =>
            {
                for (var i = 0; i < 50; i++)
                    _ = capture.CaptureIntoNextFrame(0, out _, out _, out _);
            }),
            Task.Run(() =>
            {
                capture.Dispose();
                capture.Dispose();
            }));

        using var watcher = new FrameWatcher(
            package: CoreConstants.DefaultGamePackage,
            getFrame: _ => Task.FromResult<byte[]?>(new byte[] { 1, 2, 3 }),
            pollInterval: TimeSpan.FromMilliseconds(10));
        watcher.Start();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var verifyTask = FrameWatcher.ClosedLoopVerifyAsync(
            beforeFrame: new byte[] { 1, 2, 3 },
            readFrame: _ => Task.FromResult<byte[]?>(new byte[] { 1, 2, 3 }),
            watcher: watcher,
            timeout: TimeSpan.FromMilliseconds(80),
            interval: TimeSpan.FromMilliseconds(5),
            cancellationToken: cts.Token);

        await Task.Run(() =>
        {
            for (var i = 0; i < 20; i++)
            {
                watcher.TrySignalInterrupt(new InterruptEvent("manual", $"sig-{i}"));
                watcher.ClearInterrupt();
            }
        });

        var verify = await verifyTask;
        Assert.NotNull(verify);
        watcher.Dispose();
        watcher.Dispose();
    }

    [Fact]
    public void BotWorkerManager_RejectsLaunchAfterDispose_AndDoubleDisposeIsSafe()
    {
        var manager = new BotWorkerManager();
        manager.Dispose();
        manager.Dispose();
        Assert.False(manager.StartFarmBot("C:\\missing", "python.exe", 1, "Tester"));
        Assert.Equal(0, manager.RunningWorkerCount);
    }

    [Fact]
    public void WorkspaceDataService_FormatsEventTimesWithInvariantCulture()
    {
        var origCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
            using var svc = new WorkspaceDataService();
            svc.AppendEvent("info", "Tester", "Invariant check");
            var events = svc.GetRecentEvents();
            Assert.Single(events);
            Assert.Matches(@"^\d{2}:\d{2}:\d{2}$", events[0].Timestamp);
        }
        finally
        {
            CultureInfo.CurrentCulture = origCulture;
        }
    }

    [Fact]
    public async Task LiveTelemetryService_HandlesFiveInstancesIncludingEmptyActiveAndNoDataFiles()
    {
        var root = CreateTempDir("telemetry-five");
        try
        {
            var inst5 = Path.Combine(root, "instances", "5");
            Directory.CreateDirectory(inst5);
            File.WriteAllText(Path.Combine(inst5, "farmbot.toml"),
                """
                [profiles]
                active = ""

                [device]
                mode = "ldplayer"
                ldplayer = "COCFARM-5"
                ldplayer_index = 4
                serial = "127.0.0.1:5563"
                """,
                new UTF8Encoding(false));

            static FarmCardViewModel Card(string name, int idx) => new()
            {
                Name = name,
                SourceBadge = "test.toml",
                EmulatorLabel = $"LDPlayer (idx {idx.ToString(CultureInfo.InvariantCulture)})",
                HeroOnly = false,
                MinDark = 0,
                MinElixir = 0,
                MinGold = 0,
                ActiveStrategy = "Test",
                StatusText = "READY",
                PauseWhenIdle = false
            };

            // 4 profiled accounts + 1 unprofiled instance 5 (active = "", no village.json/attacks.csv)
            var fourCards = new[] { Card("Alpha", 0), Card("Beta", 1), Card("Gamma", 2), Card("Delta", 3) };
            var telemetry = await LiveTelemetryService.CollectAsync(root, fourCards, queryLdPlayer: false);
            Assert.Equal(5, telemetry.Accounts.Count);

            var fifth = telemetry.Accounts[4];
            Assert.Equal(5, fifth.FarmNumber);
            Assert.Equal(4, fifth.LdPlayerIndex);
            Assert.Equal("COCFARM-5", fifth.AccountName);
            Assert.Equal("127.0.0.1:5563", fifth.Serial);
            Assert.Equal(0, fifth.TotalAttacks);
            Assert.Equal(0, fifth.TownHall);
            Assert.Empty(fifth.Heroes);
            Assert.Empty(fifth.UpgradableNames);
            Assert.True(fifth.HasConfigSnapshot);

            // Passing a 5th card with empty Name must not throw or duplicate instance 5.
            var fiveCards = fourCards.Append(Card("", 4)).ToArray();
            var deduped = await LiveTelemetryService.CollectAsync(root, fiveCards, queryLdPlayer: false);
            Assert.Equal(5, deduped.Accounts.Count);
            Assert.Equal("Farm 5", deduped.Accounts[4].AccountName);
            Assert.Equal("127.0.0.1:5563", deduped.Accounts[4].Serial);
        }
        finally
        {
            DeleteTempDir(root);
        }
    }
}
