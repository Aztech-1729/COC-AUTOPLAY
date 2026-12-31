using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using CocAutoplay.Adb;
using CocAutoplay.Core;
using CocAutoplay.Engine;
using Xunit;

namespace CocAutoplay.Tests;

public sealed class BattleCycleTests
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

    private sealed class StubFrameStream(Func<CancellationToken, Task<byte[]?>> readFunc, string providerName = "adb_screencap")
        : IFrameStream
    {
        public string ProviderName => providerName;
        public int ReadCount { get; private set; }
        public bool Disposed { get; private set; }

        public Task<byte[]?> ReadFrameAsync(CancellationToken cancellationToken = default)
        {
            ReadCount++;
            return readFunc(cancellationToken);
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeStreamProcess : IStreamProcess
    {
        private readonly MemoryStream _output;
        private volatile bool _hasExited;
        private volatile bool _killed;
        private volatile bool _disposed;

        public bool HasExited => _hasExited;
        public bool Killed => _killed;
        public bool Disposed => _disposed;
        public Stream StandardOutput => _output;

        public FakeStreamProcess(byte[] bytes)
        {
            _output = new MemoryStream(bytes);
        }

        public void KillTree()
        {
            _killed = true;
            _hasExited = true;
        }

        public void Dispose()
        {
            _disposed = true;
            _output.Dispose();
        }
    }

    private sealed class BlockingStream : Stream
    {
        private readonly TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Unblock() => _cancelled.TrySetResult();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var reg = cancellationToken.Register(() => _cancelled.TrySetResult());
            await _cancelled.Task.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return 0;
        }
    }

    private sealed class BlockingStreamProcess : IStreamProcess
    {
        private volatile bool _hasExited;
        private int _killCount;
        private volatile bool _disposed;

        public BlockingStream BlockingOutput { get; } = new();
        public Stream StandardOutput => BlockingOutput;
        public bool HasExited => _hasExited;
        public int KillCount => Volatile.Read(ref _killCount);
        public bool Disposed => _disposed;

        public void KillTree()
        {
            Interlocked.Increment(ref _killCount);
            _hasExited = true;
            BlockingOutput.Unblock();
        }

        public void Dispose()
        {
            _disposed = true;
            BlockingOutput.Dispose();
        }
    }

    private sealed class FakeClock(double initial = 100.0)
    {
        public double Now { get; set; } = initial;
        public double Read() => Now;
    }

    private static byte[] MakeSyntheticPng(byte tag)
    {
        // Minimal valid PNG structure (signature + IHDR chunk + IDAT chunk carrying tag + IEND chunk).
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WriteChunk(ms, "IHDR", [0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0]);
        WriteChunk(ms, "IDAT", [tag, (byte)(tag ^ 0x55), 0x01, 0x02]);
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void WriteChunk(MemoryStream ms, string type, byte[] payload)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)payload.Length);
        ms.Write(len);
        ms.Write(Encoding.ASCII.GetBytes(type));
        ms.Write(payload);
        ms.Write([0x00, 0x00, 0x00, 0x00]); // placeholder CRC for framing tests
    }

    private static byte[] Concat(params byte[][] parts)
    {
        using var ms = new MemoryStream();
        foreach (var part in parts)
        {
            ms.Write(part);
        }
        return ms.ToArray();
    }

    private static AdbCommandResult Ok(string text = "") => new(0, Encoding.UTF8.GetBytes(text), string.Empty);

    private static AdbCommandResult DumpsysFront(string pkg) =>
        Ok($"  mCurrentFocus=Window{{1234 u0 {pkg}/com.example.MainActivity}}\n");

    private static AdbDevice CreateDevice(MockAdbRunner runner, string serial = "127.0.0.1:5555", int? serverPort = 15037) =>
        new(serial, "adb.exe", runner, serverPort, killDelay: TimeSpan.Zero, startDelay: TimeSpan.Zero);

    private static GameSession CreateSession(
        MockAdbRunner runner,
        HistoryStore? history = null,
        IFrameStream? stream = null,
        FrameWatcher? watcher = null,
        FakeClock? clock = null,
        Func<string, CancellationToken, Task>? launchApp = null,
        string farmName = "farm1",
        string accountName = "AbnaR")
    {
        var device = CreateDevice(runner);
        return new GameSession(
            device: device,
            frameStream: stream ?? new AdbScreencapStream(device),
            watcher: watcher ?? new FrameWatcher(package: CoreConstants.DefaultGamePackage),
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

    private static HistoryStore CreateTempHistory(out string tempDir)
    {
        tempDir = Path.Combine(Path.GetTempPath(), "coc_battle_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        return new HistoryStore(Path.Combine(tempDir, "history.db"));
    }

    private static void CleanupDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
        }
    }

    // ---------------------------------------------------------------------
    // ScrcpyFrameStream
    // ---------------------------------------------------------------------

    [Fact]
    public void ScrcpyFrameStream_ProbeAvailability_DetectsPresentAndMissingPaths()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "coc_probe_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var fakeFfmpeg = Path.Combine(tempDir, "ffmpeg.exe");
            var fakeServer = Path.Combine(tempDir, "scrcpy-server.jar");
            File.WriteAllText(fakeFfmpeg, "stub");
            File.WriteAllText(fakeServer, "stub");

            var available = ScrcpyFrameStream.ProbeAvailability(fakeFfmpeg, fakeServer);
            Assert.True(available.IsAvailable);
            Assert.Equal("scrcpy_h264", available.ProviderName);
            Assert.Equal("scrcpy+ffmpeg available", available.Summary);
            Assert.Null(available.MissingReason);

            var missing = ScrcpyFrameStream.ProbeAvailability(
                Path.Combine(tempDir, "missing_ffmpeg.exe"),
                Path.Combine(tempDir, "missing_server.jar"));
            Assert.False(missing.IsAvailable);
            Assert.Equal("adb_screencap", missing.ProviderName);
            Assert.Equal("ADB screencap fallback", missing.Summary);
            Assert.NotNull(missing.MissingReason);

            var invalid = ScrcpyFrameStream.ProbeAvailability("bad\0path", "also\0bad");
            Assert.False(invalid.IsAvailable);
            Assert.Equal("ADB screencap fallback", invalid.Summary);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public void ScrcpyFrameStream_DefaultStartInfos_UseNoWindowAndArgumentList()
    {
        var options = new ScrcpyStreamOptions(
            DeviceSerial: "127.0.0.1:5555",
            ServerPort: 15037,
            MaxSize: 860,
            MaxFps: 15,
            BitRate: 4_000_000,
            AdbPath: "adb.exe");

        var adbPsi = ScrcpyFrameStream.BuildAdbH264StartInfo(options);
        Assert.False(adbPsi.UseShellExecute);
        Assert.True(adbPsi.CreateNoWindow);
        Assert.True(string.IsNullOrEmpty(adbPsi.Arguments));
        Assert.Contains("-P", adbPsi.ArgumentList);
        Assert.Contains("15037", adbPsi.ArgumentList);
        Assert.Contains("127.0.0.1:5555", adbPsi.ArgumentList);
        Assert.Contains("exec-out", adbPsi.ArgumentList);
        Assert.DoesNotContain(adbPsi.ArgumentList, a => a.Contains('|') || a.Contains(';'));

        var ffmpegPsi = ScrcpyFrameStream.BuildFfmpegStartInfo("ffmpeg.exe", options);
        Assert.False(ffmpegPsi.UseShellExecute);
        Assert.True(ffmpegPsi.CreateNoWindow);
        Assert.True(ffmpegPsi.RedirectStandardInput);
        Assert.True(ffmpegPsi.RedirectStandardOutput);
        Assert.True(string.IsNullOrEmpty(ffmpegPsi.Arguments));
        Assert.Contains("image2pipe", ffmpegPsi.ArgumentList);
        Assert.Contains("png", ffmpegPsi.ArgumentList);
    }

    [Fact]
    public async Task ScrcpyFrameStream_BoundedDropOldestChannel_KeepsNewestTwoAndFallsBackOnEof()
    {
        var f1 = MakeSyntheticPng(1);
        var f2 = MakeSyntheticPng(2);
        var f3 = MakeSyntheticPng(3);
        var f4 = MakeSyntheticPng(4);
        var f5 = MakeSyntheticPng(5);
        var fallbackFrame = MakeSyntheticPng(99);

        var streamBytes = Concat(f1, f2, f3, f4, f5);
        FakeStreamProcess? created = null;
        var fallback = new StubFrameStream(_ => Task.FromResult<byte[]?>(fallbackFrame));
        var clock = new FakeClock(10.0);

        using var scrcpy = new ScrcpyFrameStream(
            fallback: fallback,
            options: new ScrcpyStreamOptions(
                FrameReadTimeout: TimeSpan.FromMilliseconds(300),
                RestartCooldown: TimeSpan.FromSeconds(10)),
            processFactory: (_, _) => created = new FakeStreamProcess(streamBytes),
            channelCapacity: 2,
            clock: clock.Read);

        Assert.True(scrcpy.TryStartStream());
        Assert.Equal("scrcpy_h264", scrcpy.ProviderName);

        // Allow pump to read all 5 frames rapidly into the capacity-2 DropOldest channel, hit EOF,
        // flip to fallback, and finish calling KillTree() + Dispose() on the producer process.
        var startTicks = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(startTicks) < TimeSpan.FromSeconds(5))
        {
            if (created is not null && scrcpy.IsUsingFallback && created.Killed && created.Disposed)
            {
                break;
            }
            await Task.Delay(10);
        }

        Assert.Equal(2, scrcpy.BufferedFrameCount);

        var firstOut = await scrcpy.ReadFrameAsync();
        var secondOut = await scrcpy.ReadFrameAsync();
        Assert.Equal(f4, firstOut);
        Assert.Equal(f5, secondOut);

        // Stream already hit EOF and entered cooldown; next read seamlessly falls back to AdbScreencapStream.
        var thirdOut = await scrcpy.ReadFrameAsync();
        Assert.Equal(fallbackFrame, thirdOut);
        Assert.Equal("adb_screencap", scrcpy.ProviderName);
        Assert.True(scrcpy.IsUsingFallback);
        Assert.Equal(1, fallback.ReadCount);
        Assert.NotNull(created);
        Assert.True(created!.Killed);
        Assert.True(created.Disposed);
    }

    [Fact]
    public async Task ScrcpyFrameStream_UnavailableFactory_FallsBackImmediatelyAndDisposeKillsProcessTree()
    {
        var fallbackFrame = MakeSyntheticPng(42);
        var fallback = new StubFrameStream(_ => Task.FromResult<byte[]?>(fallbackFrame));

        using (var unavailable = new ScrcpyFrameStream(
            fallback: fallback,
            options: new ScrcpyStreamOptions(RestartCooldown: TimeSpan.FromSeconds(30)),
            processFactory: (_, _) => null))
        {
            var got = await unavailable.ReadFrameAsync();
            Assert.Equal(fallbackFrame, got);
            Assert.True(unavailable.IsUsingFallback);
            Assert.Equal("adb_screencap", unavailable.ProviderName);
        }

        var blocking = new BlockingStreamProcess();
        var stream = new ScrcpyFrameStream(
            fallback: fallback,
            options: new ScrcpyStreamOptions(FrameReadTimeout: TimeSpan.FromSeconds(5)),
            processFactory: (_, _) => blocking);

        Assert.True(stream.TryStartStream());
        Assert.Equal("scrcpy_h264", stream.ProviderName);
        stream.Dispose();
        stream.Dispose(); // idempotent

        Assert.True(blocking.KillCount >= 1);
        Assert.True(blocking.Disposed);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => stream.ReadFrameAsync());
    }

    [Fact]
    public async Task ScrcpyFrameStream_FrameReadTimeout_FallsBackCleanlyAndRespectsCooldown()
    {
        var fallbackFrame = MakeSyntheticPng(77);
        var fallback = new StubFrameStream(_ => Task.FromResult<byte[]?>(fallbackFrame));
        var blocking = new BlockingStreamProcess();
        var clock = new FakeClock(50.0);
        var launches = 0;

        using var stream = new ScrcpyFrameStream(
            fallback: fallback,
            options: new ScrcpyStreamOptions(
                FrameReadTimeout: TimeSpan.FromMilliseconds(80),
                RestartCooldown: TimeSpan.FromSeconds(15)),
            processFactory: (_, _) =>
            {
                launches++;
                return blocking;
            },
            clock: clock.Read);

        var first = await stream.ReadFrameAsync();
        Assert.Equal(fallbackFrame, first);
        Assert.True(stream.IsUsingFallback);
        Assert.Equal("adb_screencap", stream.ProviderName);
        Assert.True(blocking.KillCount >= 1);
        Assert.Equal(1, launches);

        // Within cooldown window: must stay on fallback without respawning.
        var second = await stream.ReadFrameAsync();
        Assert.Equal(fallbackFrame, second);
        Assert.Equal(1, launches);
        Assert.Equal(2, fallback.ReadCount);
    }

    // ---------------------------------------------------------------------
    // BattleExecutor
    // ---------------------------------------------------------------------

    [Fact]
    public async Task BattleExecutor_FullNoSurrender_NeverSurrendersAndRecordsHistoryAndOrder()
    {
        var history = CreateTempHistory(out var tempDir);
        try
        {
            var runner = new MockAdbRunner(_ => DumpsysFront(CoreConstants.DefaultGamePackage));
            var session = CreateSession(runner, history: history);
            var clock = new FakeClock(1000.0);
            var taps = new List<(int X, int Y)>();
            int surrenderCalls = 0;
            int returnHomeCalls = 0;
            int pollCount = 0;

            var cards = new BattleCardSlot[]
            {
                new("troop", 100, 620, 1, "dragon"),
                new("siege", 200, 620, 1, "log_launcher"),
                new("hero", 300, 620, 1, "king"),
                new("cc", 400, 620, 1, "clan_castle"),
                new("spell", 500, 620, 1, "rage"),
            };

            var cfg = new AttackConfig(
                Sides: ["ne"],
                Waves: 1,
                TapsPerBatch: 2,
                UseSiege: true,
                HeroAbilities: true,
                HeroAbilityDelay: 5.0,
                EndWhenFull: true,
                EndWhenNoLoot: true,
                NoLootSeconds: 1.0,
                EndAtLootShare: 0.5,
                BattleTimeout: 60.0);

            var initial = new LootOffer(800_000, 700_000, 8_000);
            var hooks = new BattleHooks(
                CaptureFrameAsync: _ => Task.FromResult<byte[]?>([]),
                TapAsync: (x, y, _) =>
                {
                    taps.Add((x, y));
                    return Task.CompletedTask;
                },
                DelayAsync: (_, _) => Task.CompletedTask,
                DiscoverCardsAsync: (_, _) => Task.FromResult<IReadOnlyList<BattleCardSlot>>(cards),
                PollBattleAsync: (_, _, _) =>
                {
                    pollCount++;
                    clock.Now += 10.0;
                    // On poll 1 storages are full & loot is zeroed — fullNoSurrender MUST NOT surrender!
                    if (pollCount == 1)
                    {
                        return Task.FromResult(new BattlePollState(
                            Ended: false,
                            RemainingLoot: new LootOffer(0, 0, 0),
                            StoragesFull: true));
                    }

                    return Task.FromResult(new BattlePollState(
                        Ended: true,
                        RemainingLoot: new LootOffer(0, 0, 0),
                        StoragesFull: true,
                        Stars: 3,
                        Damage: 100.0,
                        Result: "win"));
                },
                ClickSurrenderAsync: _ =>
                {
                    surrenderCalls++;
                    return Task.FromResult(true);
                },
                ClickReturnHomeAsync: _ =>
                {
                    returnHomeCalls++;
                    return Task.FromResult(true);
                },
                ClockSeconds: clock.Read,
                StrategyArm: "ne_edrag",
                PollInterval: TimeSpan.Zero,
                ActionDelay: TimeSpan.Zero,
                WaveDelay: TimeSpan.Zero,
                SpellDelay: TimeSpan.Zero);

            var record = await BattleExecutor.ExecuteBattleAsync(session, cfg, initial, fullNoSurrender: true, CancellationToken.None, hooks);

            Assert.Equal(0, surrenderCalls);
            Assert.Equal(1, returnHomeCalls);
            Assert.Equal(2, pollCount);
            Assert.Equal(800_000, record.Gold);
            Assert.Equal(700_000, record.Elixir);
            Assert.Equal(8_000, record.Dark);
            Assert.Equal(3, record.Stars);
            Assert.Equal("win", record.Result);
            Assert.Contains("full_no_surrender=true", record.Notes);
            Assert.True(record.Id > 0);

            // Verify strict deployment order: troop (funnel/wave) -> siege -> hero -> cc -> spell -> hero ability.
            int siegeIdx = taps.FindIndex(t => t.X == 200 && t.Y == 620);
            int heroDeployIdx = taps.FindIndex(t => t.X == 300 && t.Y == 620);
            int ccIdx = taps.FindIndex(t => t.X == 400 && t.Y == 620);
            int spellIdx = taps.FindIndex(t => t.X == 500 && t.Y == 620);
            int heroAbilityIdx = taps.FindLastIndex(t => t.X == 300 && t.Y == 620);
            Assert.True(siegeIdx > 0);
            Assert.True(siegeIdx < heroDeployIdx);
            Assert.True(heroDeployIdx < ccIdx);
            Assert.True(ccIdx < spellIdx);
            Assert.True(spellIdx < heroAbilityIdx);

            // Verify HistoryStore & RollingContext persistence via AttackTask.RecordResult.
            var battles = history.RecallBattles(farm: "farm1", limit: 5);
            Assert.Single(battles);
            Assert.Equal(800_000, battles[0].Gold);
            Assert.Contains(history.Rolling.Snapshot(), e => e.Kind == "battle");
            Assert.Contains(history.Rolling.Snapshot(), e => e.Kind == "battle_start");
        }
        finally
        {
            history.Dispose();
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public async Task BattleExecutor_EarlyExitAllowedWhenFullNoSurrenderFalse()
    {
        var runner = new MockAdbRunner(_ => DumpsysFront(CoreConstants.DefaultGamePackage));
        var session = CreateSession(runner);
        var surrenderCalls = 0;

        var hooks = new BattleHooks(
            CaptureFrameAsync: _ => Task.FromResult<byte[]?>([]),
            TapAsync: (_, _, _) => Task.CompletedTask,
            DelayAsync: (_, _) => Task.CompletedTask,
            DiscoverCardsAsync: (_, _) => Task.FromResult<IReadOnlyList<BattleCardSlot>>([]),
            PollBattleAsync: (_, _, _) => Task.FromResult(new BattlePollState(
                Ended: false,
                RemainingLoot: new LootOffer(50_000, 50_000, 0),
                StoragesFull: true)),
            ClickSurrenderAsync: _ =>
            {
                surrenderCalls++;
                return Task.FromResult(true);
            },
            ClickReturnHomeAsync: _ => Task.FromResult(true),
            PollInterval: TimeSpan.Zero,
            ActionDelay: TimeSpan.Zero,
            WaveDelay: TimeSpan.Zero,
            SpellDelay: TimeSpan.Zero);

        var cfg = new AttackConfig(EndWhenFull: true, HeroAbilities: false);
        var record = await BattleExecutor.ExecuteBattleAsync(session, cfg, new LootOffer(500_000, 500_000, 0), fullNoSurrender: false, CancellationToken.None, hooks);

        Assert.Equal(1, surrenderCalls);
        Assert.Equal("early_exit", record.Result);
    }

    [Fact]
    public async Task BattleExecutor_AbortsMidDeploymentOnWatcherInterrupt()
    {
        var runner = new MockAdbRunner(_ => DumpsysFront(CoreConstants.DefaultGamePackage));
        var watcher = new FrameWatcher(package: CoreConstants.DefaultGamePackage);
        var session = CreateSession(runner, watcher: watcher);
        var taps = new List<(int X, int Y)>();

        var hooks = new BattleHooks(
            CaptureFrameAsync: _ => Task.FromResult<byte[]?>([]),
            TapAsync: (x, y, _) =>
            {
                taps.Add((x, y));
                if (taps.Count == 2)
                {
                    watcher.TrySignalInterrupt(new InterruptEvent(
                        FrameWatcher.InterruptForeground,
                        "Chrome stole focus",
                        "com.android.chrome"));
                }
                return Task.CompletedTask;
            },
            DelayAsync: (_, _) => Task.CompletedTask,
            DiscoverCardsAsync: (_, _) => Task.FromResult<IReadOnlyList<BattleCardSlot>>([
                new("troop", 100, 620),
                new("siege", 200, 620),
                new("hero", 300, 620),
            ]),
            ActionDelay: TimeSpan.Zero,
            WaveDelay: TimeSpan.Zero,
            SpellDelay: TimeSpan.Zero);

        var ex = await Assert.ThrowsAsync<WatchInterruptedException>(() =>
            BattleExecutor.ExecuteBattleAsync(
                session,
                new AttackConfig(UseSiege: true, HeroAbilities: true),
                new LootOffer(500_000, 500_000, 5_000),
                fullNoSurrender: true,
                CancellationToken.None,
                hooks));

        Assert.Equal(FrameWatcher.InterruptForeground, ex.Event.Kind);
        Assert.Equal(2, taps.Count);
        Assert.DoesNotContain(taps, t => t.X == 200 || t.X == 300);
    }

    // ---------------------------------------------------------------------
    // VillageCycle
    // ---------------------------------------------------------------------

    [Fact]
    public async Task VillageCycle_RecoversFromIntruderRestartAndCompletesFullRound()
    {
        var history = CreateTempHistory(out var tempDir);
        try
        {
            var frontCalls = 0;
            var launched = new List<string>();
            var runner = new MockAdbRunner(args =>
            {
                if (args.Contains("dumpsys"))
                {
                    frontCalls++;
                    // Call 1 (CheckInFront) sees Chrome; call 2 (RestartGameAsync probe) sees Chrome; subsequent calls see CoC.
                    return frontCalls <= 2
                        ? DumpsysFront("com.android.chrome")
                        : DumpsysFront(CoreConstants.DefaultGamePackage);
                }
                return Ok();
            });

            var session = CreateSession(
                runner,
                history: history,
                launchApp: (pkg, _) =>
                {
                    launched.Add(pkg);
                    return Task.CompletedTask;
                });

            var profile = new FarmProfile(
                Name: "farm1",
                Account: "AbnaR",
                Search: new SearchConfig(MinGold: 400_000, MinElixir: 400_000, MaxSearches: 5),
                Upgrade: new UpgradeConfig(Enabled: true, Heroes: true, Buildings: true),
                Attack: new AttackConfig(HeroAbilities: false, EndWhenFull: true));

            var cooldown = new SeasonPassCooldown(TimeSpan.FromHours(1));
            var badge = new byte[] { 1, 2, 3, 4 };
            var scoutCalls = 0;
            var seasonClaimCalls = 0;
            var surrenderCalls = 0;

            var outcome = await VillageCycle.RunRoundAsync(
                session,
                profile,
                CancellationToken.None,
                new VillageCycleHooks(
                    CollectResourcesAsync: _ => Task.FromResult(3),
                    ReadSeasonPassBadgeAsync: _ => Task.FromResult(badge),
                    ClaimSeasonPassAsync: (b, _) =>
                    {
                        seasonClaimCalls++;
                        return Task.FromResult(new SeasonPassVisitResult(1, b, b));
                    },
                    SeasonPassCooldown: cooldown,
                    ClickBuildAndWaitCloseAsync: _ => Task.FromResult(true),
                    RunUpgradesAsync: _ => Task.FromResult(new UpgradeRoundResult(1, false, false, [])),
                    StartSearchButtonAsync: _ => Task.FromResult(true),
                    ScoutBaseAsync: (attempt, _) =>
                    {
                        scoutCalls = attempt;
                        return attempt == 1
                            ? Task.FromResult<ScoutResult?>(new ScoutResult(new LootOffer(100_000, 100_000, 0)))
                            : Task.FromResult<ScoutResult?>(new ScoutResult(new LootOffer(550_000, 500_000, 4_000)));
                    },
                    NextBaseAsync: _ => Task.FromResult(true),
                    FullNoSurrender: true,
                    BattleHooks: new BattleHooks(
                        CaptureFrameAsync: _ => Task.FromResult<byte[]?>([]),
                        TapAsync: (_, _, _) => Task.CompletedTask,
                        DelayAsync: (_, _) => Task.CompletedTask,
                        DiscoverCardsAsync: (_, _) => Task.FromResult<IReadOnlyList<BattleCardSlot>>([new("troop", 100, 620)]),
                        PollBattleAsync: (_, _, _) => Task.FromResult(new BattlePollState(true, new LootOffer(0, 0, 0), StoragesFull: true, Stars: 2, Damage: 82)),
                        ClickSurrenderAsync: _ =>
                        {
                            surrenderCalls++;
                            return Task.FromResult(true);
                        },
                        ClickReturnHomeAsync: _ => Task.FromResult(true),
                        PollInterval: TimeSpan.Zero,
                        ActionDelay: TimeSpan.Zero,
                        WaveDelay: TimeSpan.Zero,
                        SpellDelay: TimeSpan.Zero)));

            Assert.Equal(RoundStatus.RestartedAndRecovered, outcome.Status);
            Assert.Equal(1, outcome.Restarts);
            Assert.Equal(3, outcome.ResourcesCollected);
            Assert.Equal(1, outcome.SeasonPassClaimed);
            Assert.False(outcome.SeasonPassSkippedCooldown);
            Assert.Equal(1, seasonClaimCalls);
            Assert.Equal(1, outcome.UpgradesStarted);
            Assert.Equal(2, scoutCalls);
            Assert.Equal(2, outcome.SearchesPerformed);
            Assert.Equal(new LootOffer(550_000, 500_000, 4_000), outcome.MatchedOffer);
            Assert.NotNull(outcome.Battle);
            Assert.Equal(0, surrenderCalls);
            Assert.Single(launched);
            Assert.Equal(CoreConstants.DefaultGamePackage, launched[0]);
            Assert.Contains(runner.Calls, c => c.Contains("force-stop") && c.Contains("com.android.chrome"));
        }
        finally
        {
            history.Dispose();
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public async Task VillageCycle_HeroOnlyAutoStopAndSeasonPassCooldownSkip()
    {
        var runner = new MockAdbRunner(_ => DumpsysFront(CoreConstants.DefaultGamePackage));
        var session = CreateSession(runner);
        var now = new DateTimeOffset(2026, 12, 30, 10, 0, 0, TimeSpan.Zero);
        var soonestEnd = now.AddHours(6);
        var laterEnd = now.AddHours(12);
        var cooldown = new SeasonPassCooldown(TimeSpan.FromHours(1));
        var badge = new byte[] { 9, 8, 7 };
        var seasonOpens = 0;
        var searchStarted = false;

        var profile = new FarmProfile(
            Name: "hero_farm",
            Upgrade: new UpgradeConfig(Enabled: true, Heroes: true, Buildings: false));

        var hooks = new VillageCycleHooks(
            ReadSeasonPassBadgeAsync: _ => Task.FromResult(badge),
            ClaimSeasonPassAsync: (b, _) =>
            {
                seasonOpens++;
                return Task.FromResult(new SeasonPassVisitResult(1, b, b));
            },
            SeasonPassCooldown: cooldown,
            ClickBuildAndWaitCloseAsync: _ => Task.FromResult(true),
            RunUpgradesAsync: _ => Task.FromResult(new UpgradeRoundResult(
                UpgradesStarted: 0,
                DarkFull: true,
                ElixirFull: true,
                ActiveBuilderEndsUtc: [laterEnd, soonestEnd])),
            StartSearchButtonAsync: _ =>
            {
                searchStarted = true;
                return Task.FromResult(true);
            },
            UtcNow: () => now);

        var first = await VillageCycle.RunRoundAsync(session, profile, CancellationToken.None, hooks);
        Assert.Equal(RoundStatus.Paused, first.Status);
        Assert.Equal(soonestEnd, first.PauseUntilUtc);
        Assert.Equal(1, seasonOpens);
        Assert.False(first.SeasonPassSkippedCooldown);
        Assert.False(searchStarted);

        // 30 minutes later with unchanged badge: Season Pass must be skipped via 1h cooldown!
        now = now.AddMinutes(30);
        var second = await VillageCycle.RunRoundAsync(session, profile, CancellationToken.None, hooks);
        Assert.Equal(RoundStatus.Paused, second.Status);
        Assert.Equal(1, seasonOpens);
        Assert.True(second.SeasonPassSkippedCooldown);
        Assert.False(searchStarted);
    }

    [Fact]
    public async Task VillageCycle_AllBuildersBusyAndNoMatchRespectMaxSearches()
    {
        var runner = new MockAdbRunner(_ => DumpsysFront(CoreConstants.DefaultGamePackage));
        var session = CreateSession(runner);
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var nextFree = now.AddHours(4);

        var busyProfile = new FarmProfile(
            Name: "busy_farm",
            Upgrade: new UpgradeConfig(Enabled: true, Heroes: true, Buildings: true));

        var pausedOutcome = await VillageCycle.RunRoundAsync(
            session,
            busyProfile,
            CancellationToken.None,
            new VillageCycleHooks(
                ClickBuildAndWaitCloseAsync: _ => Task.FromResult(true),
                RunUpgradesAsync: _ => Task.FromResult(new UpgradeRoundResult(0, false, false, [nextFree], AllBuildersBusy: true)),
                UtcNow: () => now));

        Assert.Equal(RoundStatus.Paused, pausedOutcome.Status);
        Assert.Equal(nextFree, pausedOutcome.PauseUntilUtc);

        var searchProfile = new FarmProfile(
            Name: "search_farm",
            Search: new SearchConfig(MinGold: 900_000, MinElixir: 900_000, MaxSearches: 3));
        var returnedHome = false;
        var attempts = 0;

        var noMatchOutcome = await VillageCycle.RunRoundAsync(
            session,
            searchProfile,
            CancellationToken.None,
            new VillageCycleHooks(
                StartSearchButtonAsync: _ => Task.FromResult(true),
                ScoutBaseAsync: (attempt, _) =>
                {
                    attempts = attempt;
                    return Task.FromResult<ScoutResult?>(new ScoutResult(new LootOffer(200_000, 200_000, 1_000)));
                },
                NextBaseAsync: _ => Task.FromResult(true),
                ReturnToVillageAsync: _ =>
                {
                    returnedHome = true;
                    return Task.CompletedTask;
                }));

        Assert.Equal(RoundStatus.NoMatchFound, noMatchOutcome.Status);
        Assert.Equal(3, attempts);
        Assert.Equal(3, noMatchOutcome.SearchesPerformed);
        Assert.True(returnedHome);
        Assert.Null(noMatchOutcome.Battle);
    }

    [Fact]
    public async Task VillageCycle_ExhaustedForegroundRestarts_ThrowsGameNotInFrontException()
    {
        var runner = new MockAdbRunner(args =>
            args.Contains("dumpsys")
                ? DumpsysFront("com.android.chrome")
                : Ok());
        var launches = 0;
        var session = CreateSession(runner, launchApp: (_, _) =>
        {
            launches++;
            return Task.CompletedTask;
        });

        var ex = await Assert.ThrowsAsync<GameNotInFrontException>(() =>
            VillageCycle.RunRoundAsync(
                session,
                new FarmProfile(Name: "stuck_farm"),
                CancellationToken.None,
                new VillageCycleHooks(MaxForegroundRestarts: 2)));

        Assert.Equal("com.android.chrome", ex.Package);
        Assert.Equal(2, launches);
    }

    // ---------------------------------------------------------------------
    // FarmRunner safe CTS replacement (#67 nit)
    // ---------------------------------------------------------------------

    [Fact]
    public async Task FarmRunner_RestartFromStoppedStatusHandler_DoesNotThrowObjectDisposedException()
    {
        await using var runner = new FarmRunner(baseBackoff: TimeSpan.FromMilliseconds(5), maxBackoff: TimeSpan.FromMilliseconds(20));
        var cycleStarted = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var restarted = false;
        var secondCycleRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? listenerError = null;
        var cycleNumber = 0;

        runner.StatusChanged += (farm, status) =>
        {
            if (farm == "safe_cts" && status == "Stopped" && !restarted)
            {
                restarted = true;
                try
                {
                    // Invoked directly on the exiting loopTask stack inside EmitStatus!
                    runner.StartFarm(
                        "safe_cts",
                        (_, _) =>
                        {
                            secondCycleRan.TrySetResult();
                            return Task.CompletedTask;
                        },
                        cycleDelay: TimeSpan.FromMilliseconds(10));
                }
                catch (Exception ex)
                {
                    listenerError = ex;
                }
            }
        };

        runner.StartFarm(
            "safe_cts",
            async (_, ct) =>
            {
                var n = Interlocked.Increment(ref cycleNumber);
                cycleStarted.TrySetResult(n);
                await Task.Delay(Timeout.Infinite, ct);
            },
            cycleDelay: TimeSpan.Zero);

        await cycleStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await runner.StopFarm("safe_cts");
        await secondCycleRan.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Null(listenerError);
        Assert.True(restarted);
        await runner.StopFarm("safe_cts");
    }
}
