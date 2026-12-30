using System.Diagnostics;
using CocAutoplay.Adb;
using CocAutoplay.App.ViewModels;
using CocAutoplay.Core;
using CocAutoplay.Engine;
using CocAutoplay.Vision;
using OpenCvSharp;

namespace CocAutoplay.App.Services;

public sealed record FarmLoadResult(IReadOnlyList<FarmCardViewModel> Cards, string SourceLabel);

public sealed record HistorySnapshot(
    bool DbFound,
    string SourceLabel,
    string EmptyHint,
    int TotalBattles,
    int TotalStars,
    long TotalGold,
    long TotalElixir,
    long TotalDark,
    IReadOnlyList<BattleRowViewModel> Battles);

public sealed record RuntimeStatusInfo(
    bool DirectMlAvailable,
    string VisionModelSummary,
    bool VlmConfigured,
    string VlmEndpointDisplay,
    string VlmModelDisplay,
    string VlmKeyPresenceDisplay);

public sealed record StreamProbeInfo(
    bool ScrcpyAvailable,
    string BadgeText,
    string SummaryText,
    string DetailText);

public sealed record EmulatorDiscoveryResult(
    bool ConsoleFound,
    string? ConsolePath,
    IReadOnlyList<EmulatorInstance> Instances,
    string StatusMessage,
    bool Failed = false);

public sealed record OnnxBenchmarkResult(
    bool Success,
    string Provider,
    double P50Ms,
    double P95Ms,
    int ClassCount,
    int WarmupRuns,
    int MeasuredRuns,
    int InputWidth,
    int InputHeight,
    string SummaryMessage,
    IReadOnlyList<double> SamplesMs);

/// <summary>
/// Bridges the Aurora Glass Avalonia UI to <see cref="ProfileLoader"/>,
/// <see cref="HistoryStore"/>, <see cref="RollingContext"/>, <see cref="System2Config"/>,
/// <see cref="FrameWatcher"/>, <see cref="FarmRunner"/>, read-only <see cref="LdPlayerManager"/>,
/// and <see cref="OnnxDetector"/>.
/// Never auto-creates stray DB files, never mutates emulators, and never runs <c>adb kill-server</c>.
/// </summary>
public sealed class WorkspaceDataService : IDisposable, IAsyncDisposable
{
    public const int BenchmarkWarmupRuns = 1;
    public const int BenchmarkMeasuredRuns = 5;
    public static readonly TimeSpan WatcherPollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan TelemetryCycleDelay = TimeSpan.FromSeconds(1);

    private readonly string? _workspaceRoot;
    private readonly RollingContext _rolling = new(CoreConstants.DefaultRollingLength);
    private readonly FarmRunner _farmRunner = new();
    private readonly Lock _watcherLock = new();
    private FrameWatcher? _frameWatcher;
    private IDisposable? _watcherSubscription;
    private int _testSignalSeq;
    private int _disposeState;

    public event Action<InterruptEvent>? FrameWatcherInterrupt;
    public event Action<string, string>? FarmStatusChanged;

    public WorkspaceDataService()
    {
        _workspaceRoot = FindWorkspaceRoot();
        _farmRunner.StatusChanged += OnFarmRunnerStatusChanged;
    }

    public IReadOnlyDictionary<string, FarmStateSnapshot> ActiveFarmStates => _farmRunner.ActiveStates;

    public FarmStateSnapshot? GetFarmState(string farmName) => _farmRunner.GetState(farmName);

    /// <summary>
    /// Starts a farm loop inside <see cref="FarmRunner"/> using a safe idle telemetry cycle
    /// (zero ADB/emulator commands unless a live <see cref="GameSession"/> is explicitly attached).
    /// Resumes immediately if the farm is currently paused.
    /// </summary>
    public void StartFarmController(string farmName, string presetTitle)
    {
        if (Volatile.Read(ref _disposeState) != 0 || string.IsNullOrWhiteSpace(farmName))
            return;

        var existing = _farmRunner.GetState(farmName);
        if (existing?.State == FarmRunState.Paused)
        {
            _farmRunner.ResumeFarm(farmName);
            return;
        }
        if (existing?.State is FarmRunState.Starting or FarmRunState.Running or FarmRunState.Stopping)
            return;

        var label = string.IsNullOrWhiteSpace(presetTitle) ? "Default" : presetTitle;
        var reported = false;
        try
        {
            _farmRunner.StartFarm(
                farmName,
                async (ctx, ct) =>
                {
                    await ctx.WaitIfPausedAsync(ct).ConfigureAwait(false);
                    if (!reported)
                    {
                        reported = true;
                        ctx.ReportStatus($"Telemetry active ({label}) — no ADB attached");
                    }
                    await Task.Delay(TelemetryCycleDelay, ct).ConfigureAwait(false);
                },
                cycleDelay: TimeSpan.FromMilliseconds(100));
        }
        catch (InvalidOperationException)
        {
            // Farm transitioned into an active state concurrently; ignore duplicate start.
        }
    }

    /// <summary>
    /// Attaches an explicit live <see cref="GameSession"/> cycle to <see cref="FarmRunner"/>.
    /// Never called automatically by the desktop console.
    /// </summary>
    public void StartAttachedFarm(
        string farmName,
        GameSession session,
        Func<GameSession, FarmContext, CancellationToken, Task> runCycleAsync,
        TimeSpan? cycleDelay = null,
        bool disposeSessionOnStop = false)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeState) != 0, this);
        _farmRunner.StartFarm(farmName, session, runCycleAsync, cycleDelay, disposeSessionOnStop);
    }

    public bool PauseFarmController(string farmName) => _farmRunner.PauseFarm(farmName);

    public bool ResumeFarmController(string farmName) => _farmRunner.ResumeFarm(farmName);

    public Task StopFarmControllerAsync(string farmName, TimeSpan? timeout = null) =>
        _farmRunner.StopFarm(farmName, timeout);

    public async Task StopAllFarmsAsync(TimeSpan? timeout = null)
    {
        var names = _farmRunner.ActiveStates.Keys.ToList();
        if (names.Count == 0)
            return;

        await Task.WhenAll(names.Select(n => _farmRunner.StopFarm(n, timeout))).ConfigureAwait(false);
    }

    private void OnFarmRunnerStatusChanged(string farmName, string status)
    {
        FarmStatusChanged?.Invoke(farmName, status);
    }

    public StreamProbeInfo ProbeFrameStream()
    {
        try
        {
            var probe = ScrcpyFrameStream.ProbeAvailability();
            var detail = probe.IsAvailable
                ? $"Provider: {probe.ProviderName} • ffmpeg: {SafeToolLabel(probe.FfmpegPath)} • scrcpy: {SafeToolLabel(probe.ScrcpyServerPath)}"
                : string.IsNullOrWhiteSpace(probe.MissingReason)
                    ? $"Provider: {probe.ProviderName} • using safe ADB screencap fallback."
                    : $"Provider: {probe.ProviderName} • {TruncateMessage(probe.MissingReason, 140)}";

            return new StreamProbeInfo(
                ScrcpyAvailable: probe.IsAvailable,
                BadgeText: probe.IsAvailable ? "SCRCPY READY" : "ADB FALLBACK",
                SummaryText: probe.Summary,
                DetailText: detail);
        }
        catch (Exception ex)
        {
            return new StreamProbeInfo(
                ScrcpyAvailable: false,
                BadgeText: "ADB FALLBACK",
                SummaryText: ScrcpyFrameStream.FallbackSummary,
                DetailText: $"Probe failed safely ({ex.GetType().Name}); using ADB screencap fallback.");
        }
    }

    private static string SafeToolLabel(string? path) =>
        string.IsNullOrWhiteSpace(path) ? "not found" : Path.GetFileName(path);

    public bool IsFrameWatcherRunning
    {
        get
        {
            lock (_watcherLock)
            {
                return _frameWatcher?.IsRunning ?? false;
            }
        }
    }

    public InterruptEvent? LatestWatcherInterrupt
    {
        get
        {
            lock (_watcherLock)
            {
                return _frameWatcher?.LatestInterrupt;
            }
        }
    }

    public void StartFrameWatcher()
    {
        FrameWatcher? watcherToStart = null;
        lock (_watcherLock)
        {
            if (Volatile.Read(ref _disposeState) != 0)
                return;

            if (_frameWatcher is { IsRunning: true })
                return;

            if (_frameWatcher is null)
            {
                // Opt-in local watcher with no ADB/capture probes attached while desktop console is idle.
                _frameWatcher = new FrameWatcher(
                    package: string.Empty,
                    getFrame: null,
                    getForeground: null,
                    pollInterval: WatcherPollInterval);
                _watcherSubscription = _frameWatcher.Subscribe(OnWatcherInterrupt);
            }

            watcherToStart = _frameWatcher;
        }

        watcherToStart.Start();
    }

    public async Task StopFrameWatcherAsync()
    {
        FrameWatcher? watcher;
        IDisposable? subscription;
        lock (_watcherLock)
        {
            watcher = _frameWatcher;
            subscription = _watcherSubscription;
            _frameWatcher = null;
            _watcherSubscription = null;
        }

        subscription?.Dispose();
        if (watcher is not null)
        {
            try
            {
                await watcher.StopAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            finally
            {
                watcher.Dispose();
            }
        }
    }

    public bool TriggerTestWatcherSignal()
    {
        FrameWatcher? watcher;
        int seq;
        lock (_watcherLock)
        {
            watcher = _frameWatcher;
            if (watcher is null || !watcher.IsRunning)
                return false;
            seq = ++_testSignalSeq;
        }

        // Clear any prior interrupt so each manual test signal delivers cleanly to subscribers.
        watcher.ClearInterrupt();
        return watcher.TrySignalInterrupt(new InterruptEvent(
            Kind: FrameWatcher.InterruptPopupOverlay,
            Reason: $"Manual FrameWatcher test signal #{seq} (no ADB)",
            Package: "console",
            Timestamp: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0));
    }

    public InterruptEvent? ClearWatcherInterrupt()
    {
        FrameWatcher? watcher;
        lock (_watcherLock)
        {
            watcher = _frameWatcher;
        }

        return watcher?.ClearInterrupt();
    }

    private void OnWatcherInterrupt(InterruptEvent ev)
    {
        AppendEvent("warn", string.IsNullOrWhiteSpace(ev.Package) ? "watcher" : ev.Package,
            $"FrameWatcher [{ev.Kind}]: {ev.Reason}");
        FrameWatcherInterrupt?.Invoke(ev);
    }

    public FarmLoadResult LoadFarmProfiles()
    {
        if (_workspaceRoot is not null)
        {
            var profilesDir = Path.Combine(_workspaceRoot, "profiles");
            if (Directory.Exists(profilesDir))
            {
                var loaded = ProfileLoader.LoadDirectory(profilesDir);
                if (loaded.Count > 0)
                {
                    var cards = loaded.Select(MapProfileToCard).ToList();
                    return new FarmLoadResult(cards, $"profiles/*.toml ({cards.Count})");
                }
            }
        }

        return new FarmLoadResult(CreateDemoCards(), "Demo fallback");
    }

    /// <summary>
    /// Runs a strictly read-only <c>ldconsole.exe list2</c> scan via <see cref="LdPlayerManager"/>.
    /// Never launches, stops, restarts, or modifies emulator instances.
    /// </summary>
    public async Task<EmulatorDiscoveryResult> DiscoverLdPlayerInstancesAsync(CancellationToken cancellationToken = default)
    {
        string? consolePath;
        try
        {
            consolePath = await Task.Run(LdPlayerManager.FindDefaultConsolePath, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new EmulatorDiscoveryResult(
                ConsoleFound: false,
                ConsolePath: null,
                Instances: [],
                StatusMessage: $"LDPlayer path probe failed ({ex.GetType().Name}).",
                Failed: true);
        }

        if (string.IsNullOrWhiteSpace(consolePath))
        {
            return new EmulatorDiscoveryResult(
                ConsoleFound: false,
                ConsolePath: null,
                Instances: [],
                StatusMessage: "No LDPlayer instances detected (ldconsole.exe not found).");
        }

        try
        {
            var manager = new LdPlayerManager(consolePath);
            var instances = await manager.ListInstancesAsync(cancellationToken).ConfigureAwait(false);
            if (instances.Count == 0)
            {
                return new EmulatorDiscoveryResult(
                    ConsoleFound: true,
                    ConsolePath: consolePath,
                    Instances: [],
                    StatusMessage: "No LDPlayer instances detected.");
            }

            var runningCount = instances.Count(i => i.IsRunning);
            return new EmulatorDiscoveryResult(
                ConsoleFound: true,
                ConsolePath: consolePath,
                Instances: instances,
                StatusMessage: $"Detected {instances.Count} LDPlayer instance(s) ({runningCount} running) via read-only list2.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new EmulatorDiscoveryResult(
                ConsoleFound: true,
                ConsolePath: consolePath,
                Instances: [],
                StatusMessage: $"LDPlayer discovery failed ({ex.GetType().Name}: {TruncateMessage(ex.Message, 120)}).",
                Failed: true);
        }
    }

    /// <summary>
    /// Runs a real <c>v5_640.onnx</c> warm-up + 5-frame inference benchmark on a background thread.
    /// Never called automatically at startup or during <c>--smoke-test</c>.
    /// </summary>
    public Task<OnnxBenchmarkResult> RunVisionBenchmarkAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() => RunVisionBenchmarkCore(cancellationToken), cancellationToken);
    }

    private OnnxBenchmarkResult RunVisionBenchmarkCore(CancellationToken cancellationToken)
    {
        if (_workspaceRoot is null)
        {
            return FailedBenchmark("Unavailable", 0, "Workspace root not found; cannot locate farmbot/assets/v5_640.onnx.");
        }

        var assetsDir = Path.Combine(_workspaceRoot, "farmbot", "assets");
        var modelPath = Path.Combine(assetsDir, "v5_640.onnx");
        var configPath = Path.Combine(assetsDir, "vision52.json");

        var knownClasses = 0;
        if (File.Exists(configPath))
        {
            try
            {
                knownClasses = OnnxDetector.LoadClassNames(configPath).Count;
            }
            catch
            {
                knownClasses = 0;
            }
        }

        if (!File.Exists(modelPath))
        {
            return FailedBenchmark("Unavailable", knownClasses, "Model missing: farmbot/assets/v5_640.onnx not found.");
        }

        if (!File.Exists(configPath))
        {
            return FailedBenchmark("Unavailable", 0, "Schema missing: farmbot/assets/vision52.json not found.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            using var detector = OnnxDetector.FromVision52(assetsDir, preferDirectMl: true, verifySha256: true);
            using var syntheticFrame = new Mat(detector.InputHeight, detector.InputWidth, MatType.CV_8UC3, new Scalar(32, 48, 64));

            for (var w = 0; w < BenchmarkWarmupRuns; w++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _ = detector.Detect(syntheticFrame);
            }

            var samples = new List<double>(BenchmarkMeasuredRuns);
            for (var i = 0; i < BenchmarkMeasuredRuns; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var startTicks = Stopwatch.GetTimestamp();
                _ = detector.Detect(syntheticFrame);
                var elapsedMs = Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;
                samples.Add(elapsedMs);
            }

            var sorted = samples.OrderBy(static x => x).ToList();
            var p50 = ComputePercentile(sorted, 0.50);
            var p95 = ComputePercentile(sorted, 0.95);
            // Read provider after warm-up + measured runs so any runtime CPU fallback is reflected accurately.
            var provider = detector.ExecutionProvider;
            var classCount = detector.ClassNames.Count;

            return new OnnxBenchmarkResult(
                Success: true,
                Provider: provider,
                P50Ms: p50,
                P95Ms: p95,
                ClassCount: classCount,
                WarmupRuns: BenchmarkWarmupRuns,
                MeasuredRuns: BenchmarkMeasuredRuns,
                InputWidth: detector.InputWidth,
                InputHeight: detector.InputHeight,
                SummaryMessage: $"{BenchmarkWarmupRuns} warm-up + {BenchmarkMeasuredRuns} end-to-end frames ({detector.InputWidth}×{detector.InputHeight}) • preprocess + ONNX + NMS.",
                SamplesMs: samples);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return FailedBenchmark(
                "Error",
                knownClasses,
                $"Benchmark failed ({ex.GetType().Name}: {TruncateMessage(ex.Message, 140)}).");
        }
    }

    private static OnnxBenchmarkResult FailedBenchmark(string provider, int classCount, string message) => new(
        Success: false,
        Provider: provider,
        P50Ms: 0,
        P95Ms: 0,
        ClassCount: classCount,
        WarmupRuns: BenchmarkWarmupRuns,
        MeasuredRuns: BenchmarkMeasuredRuns,
        InputWidth: 0,
        InputHeight: 0,
        SummaryMessage: message,
        SamplesMs: []);

    private static double ComputePercentile(IReadOnlyList<double> sorted, double percentile)
    {
        if (sorted.Count == 0)
            return 0;
        if (sorted.Count == 1)
            return sorted[0];

        var clamped = Math.Clamp(percentile, 0.0, 1.0);
        var pos = clamped * (sorted.Count - 1);
        var lower = (int)Math.Floor(pos);
        var upper = (int)Math.Ceiling(pos);
        if (lower == upper)
            return sorted[lower];

        var weight = pos - lower;
        return sorted[lower] + ((sorted[upper] - sorted[lower]) * weight);
    }

    public HistorySnapshot LoadHistorySnapshot()
    {
        if (_workspaceRoot is null)
        {
            return EmptySnapshot("Workspace root not detected", "Run from the repository root to load history.db.");
        }

        var dbPath = Path.Combine(_workspaceRoot, "history.db");
        if (!File.Exists(dbPath))
        {
            return EmptySnapshot("No history.db present", $"Expected at {dbPath} — DB is never auto-created by this preview.");
        }

        try
        {
            // Only opens an existing history.db file; never creates a stray DB in the repo root.
            using var store = new HistoryStore(dbPath, rollingLen: 0);
            var summary = store.Summary();
            var records = store.RecallBattles(limit: 200);

            var rows = records.Select(r =>
            {
                var dt = SafeFromUnix(r.Ts);
                var starsText = r.Stars.HasValue ? $"{r.Stars.Value}★" : "—";
                var dmgText = r.Damage.HasValue ? $"{r.Damage.Value:0}%" : "—";
                var durText = r.DurationS.HasValue ? $"{r.DurationS.Value:0}s" : "—";
                var resultText = string.IsNullOrWhiteSpace(r.Result)
                    ? (string.IsNullOrWhiteSpace(r.Notes) ? "Recorded" : r.Notes)
                    : (string.IsNullOrWhiteSpace(r.Notes) ? r.Result : $"{r.Result} — {r.Notes}");

                return new BattleRowViewModel
                {
                    TimeDisplay = dt,
                    Farm = string.IsNullOrWhiteSpace(r.Farm) ? "default" : r.Farm,
                    Account = string.IsNullOrWhiteSpace(r.Account) ? "—" : r.Account,
                    Gold = r.Gold,
                    Elixir = r.Elixir,
                    Dark = r.Dark,
                    StarsDisplay = starsText,
                    DamageDisplay = dmgText,
                    DurationDisplay = durText,
                    Result = resultText,
                    Notes = r.Notes
                };
            }).ToList();

            var totalStars = records.Sum(r => r.Stars ?? 0);

            return new HistorySnapshot(
                DbFound: true,
                SourceLabel: "Live history.db (WAL)",
                EmptyHint: "history.db exists but has no battles matching the filter.",
                TotalBattles: summary.Battles,
                TotalStars: totalStars,
                TotalGold: summary.Gold,
                TotalElixir: summary.Elixir,
                TotalDark: summary.Dark,
                Battles: rows);
        }
        catch (Exception ex)
        {
            return EmptySnapshot("history.db read error", $"Could not read history.db safely ({ex.GetType().Name}).");
        }
    }

    public void AppendEvent(string kind, string farm, string message)
    {
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        _rolling.Push(new HistoryEvent(
            Ts: ts,
            Farm: farm,
            Kind: kind,
            Message: message));
    }

    public IReadOnlyList<EventLogItemViewModel> GetRecentEvents()
    {
        return _rolling.Snapshot()
            .Select(e => new EventLogItemViewModel
            {
                Timestamp = SafeLocalTime(e.Ts),
                Kind = e.Kind.ToUpperInvariant(),
                Farm = string.IsNullOrWhiteSpace(e.Farm) ? "system" : e.Farm,
                Message = e.Message
            })
            .ToList();
    }

    public void ClearRollingContext() => _rolling.Clear();

    public RuntimeStatusInfo InspectRuntimeStatus()
    {
        var directMlPossible = OperatingSystem.IsWindows();
        var modelSummary = "Assets folder not found";

        if (_workspaceRoot is not null)
        {
            var assetsDir = Path.Combine(_workspaceRoot, "farmbot", "assets");
            var schemaPath = Path.Combine(assetsDir, "vision52.json");
            var modelPath = Path.Combine(assetsDir, "v5_640.onnx");

            var classCount = 0;
            if (File.Exists(schemaPath))
            {
                try
                {
                    classCount = OnnxDetector.LoadClassNames(schemaPath).Count;
                }
                catch
                {
                    classCount = 0;
                }
            }

            var hasModel = File.Exists(modelPath);
            modelSummary = (classCount > 0, hasModel) switch
            {
                (true, true) => $"v5_640.onnx present • {classCount} classes loaded",
                (true, false) => $"vision52.json ({classCount} classes) • model missing",
                (false, true) => "v5_640.onnx present • schema unavailable",
                _ => "Vision assets missing under farmbot/assets"
            };
        }

        var vlmCfg = System2Config.FromEnvironment();
        var endpointText = vlmCfg.HasInvalidApiKey
            ? "Disabled — invalid CR/LF characters in API key env var"
            : vlmCfg.Enabled
                ? System2Advisor.SafeUrlLabel(vlmCfg.Url)
                : "Not configured (disabled — safe default)";

        var modelText = string.IsNullOrWhiteSpace(vlmCfg.Model)
            ? "Model: unset"
            : $"Model: {vlmCfg.Model}";

        var keyText = vlmCfg.HasInvalidApiKey
            ? "API key env var: rejected (contains control chars)"
            : string.IsNullOrEmpty(vlmCfg.ApiKey)
                ? "API key env var: not set"
                : "API key env var: set (redacted)";

        return new RuntimeStatusInfo(
            DirectMlAvailable: directMlPossible,
            VisionModelSummary: modelSummary,
            VlmConfigured: vlmCfg.Enabled,
            VlmEndpointDisplay: endpointText,
            VlmModelDisplay: modelText,
            VlmKeyPresenceDisplay: keyText);
    }

    private static FarmCardViewModel MapProfileToCard(FarmProfile profile)
    {
        var search = profile.EffectiveSearch;
        var upgrade = profile.EffectiveUpgrade;
        var emuLabel = !string.IsNullOrWhiteSpace(profile.LdPlayer)
            ? $"{profile.LdPlayer} (idx {profile.LdPlayerIndex})"
            : $"{profile.DeviceMode} • {profile.Serial}";

        var strategy = upgrade.IsHeroOnly
            ? "Heroes only • reserve search gold"
            : upgrade.Enabled
                ? $"Order: {string.Join(" → ", upgrade.EffectiveOrder.Take(3))}"
                : "Farming only (auto-upgrade off)";

        return new FarmCardViewModel
        {
            Name = profile.DisplayName,
            SourceBadge = Path.GetFileName(profile.SourcePath),
            EmulatorLabel = emuLabel,
            HeroOnly = upgrade.IsHeroOnly,
            MinDark = search.MinDark,
            MinElixir = search.MinElixir,
            MinGold = search.MinGold,
            ActiveStrategy = strategy,
            StatusText = "READY",
            PauseWhenIdle = upgrade.PauseWhenIdle,
            IsEnabled = true
        };
    }

    private static List<FarmCardViewModel> CreateDemoCards() =>
    [
        new FarmCardViewModel
        {
            Name = "Demo Village A",
            SourceBadge = "demo fallback",
            EmulatorLabel = "LDPlayer (idx 0) • preview",
            HeroOnly = true,
            MinDark = 10_000,
            MinElixir = 0,
            MinGold = 0,
            ActiveStrategy = "Heroes only • reserve search gold",
            StatusText = "READY",
            PauseWhenIdle = true,
            IsEnabled = true
        },
        new FarmCardViewModel
        {
            Name = "Demo Village B",
            SourceBadge = "demo fallback",
            EmulatorLabel = "LDPlayer (idx 1) • preview",
            HeroOnly = false,
            MinDark = 6_000,
            MinElixir = 450_000,
            MinGold = 450_000,
            ActiveStrategy = "Order: hero → lab → walls",
            StatusText = "READY",
            PauseWhenIdle = false,
            IsEnabled = true
        }
    ];

    private static HistorySnapshot EmptySnapshot(string sourceLabel, string hint) => new(
        DbFound: false,
        SourceLabel: sourceLabel,
        EmptyHint: hint,
        TotalBattles: 0,
        TotalStars: 0,
        TotalGold: 0,
        TotalElixir: 0,
        TotalDark: 0,
        Battles: []);

    private static string? FindWorkspaceRoot()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "farmbot")) ||
                    Directory.Exists(Path.Combine(dir.FullName, "profiles")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
        }
        return null;
    }

    private static string TruncateMessage(string? message, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(message))
            return "no details";
        var singleLine = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return singleLine.Length <= maxLength
            ? singleLine
            : singleLine[..maxLength] + "...";
    }

    private static string SafeFromUnix(double ts)
    {
        try
        {
            if (!double.IsFinite(ts) || ts <= 0)
                return "--";
            return DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(ts * 1000.0))
                .ToLocalTime()
                .ToString("MM-dd HH:mm:ss");
        }
        catch
        {
            return "--";
        }
    }

    private static string SafeLocalTime(double ts)
    {
        try
        {
            if (!double.IsFinite(ts) || ts <= 0)
                return "--:--:--";
            return DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(ts * 1000.0))
                .ToLocalTime()
                .ToString("HH:mm:ss");
        }
        catch
        {
            return "--:--:--";
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            return;

        _farmRunner.StatusChanged -= OnFarmRunnerStatusChanged;

        FrameWatcher? watcher;
        IDisposable? subscription;
        lock (_watcherLock)
        {
            watcher = _frameWatcher;
            subscription = _watcherSubscription;
            _frameWatcher = null;
            _watcherSubscription = null;
        }

        subscription?.Dispose();
        watcher?.Dispose();

        try
        {
            // Run off the calling thread so sync UI shutdown cannot deadlock on a SynchronizationContext.
            Task.Run(() => _farmRunner.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(3));
        }
        catch
        {
            // Best-effort bounded shutdown.
        }

        _rolling.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            return;

        _farmRunner.StatusChanged -= OnFarmRunnerStatusChanged;

        FrameWatcher? watcher;
        IDisposable? subscription;
        lock (_watcherLock)
        {
            watcher = _frameWatcher;
            subscription = _watcherSubscription;
            _frameWatcher = null;
            _watcherSubscription = null;
        }

        subscription?.Dispose();
        if (watcher is not null)
        {
            try
            {
                await watcher.StopAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            finally
            {
                watcher.Dispose();
            }
        }

        await _farmRunner.DisposeAsync().ConfigureAwait(false);
        _rolling.Clear();
    }
}
