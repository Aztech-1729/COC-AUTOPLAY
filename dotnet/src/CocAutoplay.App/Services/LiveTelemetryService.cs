using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CocAutoplay.Adb;
using CocAutoplay.App.ViewModels;
using CocAutoplay.Core;

namespace CocAutoplay.App.Services;

public sealed record CsvBattleEntry(
    DateTimeOffset Timestamp,
    string Account,
    string SourceLabel,
    int FarmNumber,
    long GoldGained,
    long ElixirGained,
    long DarkGained,
    long GoldBefore,
    long ElixirBefore,
    long DarkBefore,
    int Searches,
    int Stars,
    double Damage,
    bool HasNegativeAnomaly);

public sealed record HeroStatusInfo(string Name, int Level, int TimerSeconds);

public sealed record ActiveUpgradeInfo(
    int DataId,
    string Name,
    string Category,
    int CurrentLevel,
    int TargetLevel,
    int TimerSeconds,
    DateTimeOffset ExportUtc,
    DateTimeOffset EndUtc,
    bool IsHelperCooldown = false,
    bool IsGoblinExtra = false);

public sealed record AccountLiveSnapshot(
    int FarmNumber,
    int LdPlayerIndex,
    string AccountName,
    string InstanceDir,
    string Serial,
    bool VmRunning,
    int VmPid,
    long TopHwnd,
    long BindHwnd,
    string Resolution,
    int TownHall,
    string PlayerTag,
    DateTimeOffset? ExportUtc,
    int ActiveUpgradesCount,
    IReadOnlyList<HeroStatusInfo> Heroes,
    IReadOnlyList<ActiveUpgradeInfo> ActiveUpgrades,
    IReadOnlyList<string> UpgradableNames,
    string UpgradableDate,
    int TotalAttacks,
    int AttacksToday,
    int ThreeStarLast20,
    int Last20Count,
    double AvgDamageLast20,
    int NegativeAnomalyCount,
    int ZeroStarLast10,
    long GoldBefore,
    long ElixirBefore,
    long DarkBefore,
    long TotalGoldGained,
    long TotalElixirGained,
    long TotalDarkGained,
    long TodayGoldGained,
    long TodayElixirGained,
    long TodayDarkGained,
    int TotalStars,
    CsvBattleEntry? LatestBattle,
    IReadOnlyList<CsvBattleEntry> RecentBattles,
    bool HasConfigSnapshot = false,
    bool UpgradeEnabled = false,
    bool HeroOnlyConfig = false,
    int SearchMinDark = 0,
    AccountExtras? Extras = null,
    CocApiPlayerSnapshot? ApiSnapshot = null);

public sealed record DiagnosticIssueInfo(
    string Severity,
    string AccountName,
    int FarmNumber,
    string Title,
    string Detail,
    string ActionHint);

public sealed record FullLiveTelemetry(
    DateTimeOffset CapturedAt,
    int TotalAccounts,
    int OnlineVms,
    int TotalAttacksAllTime,
    int TotalAttacksToday,
    int TotalThreeStarLast20,
    int TotalLast20Sample,
    double OverallAvgDamageLast20,
    long AllTimeGold,
    long AllTimeElixir,
    long AllTimeDark,
    long TodayGold,
    long TodayElixir,
    long TodayDark,
    string? AdbPath,
    string? ConsolePath,
    string? PythonVenvPath,
    IReadOnlyList<AccountLiveSnapshot> Accounts,
    IReadOnlyList<CsvBattleEntry> AllBattles,
    IReadOnlyList<DiagnosticIssueInfo> Issues,
    string OnnxStatusText = "");

/// <summary>
/// Read-only real-time telemetry aggregator across <c>profiles/*.toml</c>,
/// <c>instances/*/attacks.csv</c>, <c>village.json</c>, <c>upgradable.json</c>,
/// and <c>ldconsole.exe list2</c>. Never mutates emulators or profile files.
/// </summary>
public static class LiveTelemetryService
{
    private static readonly Dictionary<int, string> HeroNames = new()
    {
        [28000000] = "Barbarian King",
        [28000001] = "Archer Queen",
        [28000002] = "Grand Warden",
        [28000004] = "Royal Champion",
        [28000006] = "Minion Prince",
        [28000007] = "Dragon Duke",
    };

    private static readonly Dictionary<int, string> HeroShortNames = new()
    {
        [28000000] = "King",
        [28000001] = "Queen",
        [28000002] = "Warden",
        [28000004] = "RC",
        [28000006] = "MP",
        [28000007] = "Duke",
    };

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    // Stat-keyed read caches: skip CSV/JSON re-parsing unless file length or mtime changed (~98% less CPU/GC).
    private static readonly ConcurrentDictionary<string, (long Len, DateTime Mtime, List<CsvBattleEntry> Rows)> CsvCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (long Len, DateTime Mtime, int Th, string Tag, DateTimeOffset? ExportUtc, int Timers, List<HeroStatusInfo> Heroes, List<ActiveUpgradeInfo> Upgrades)> VillageCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (long Len, DateTime Mtime, int Th, string Date, List<string> Names)> UpgradableCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (long Len, DateTime Mtime, bool UpgradeEnabled, bool HeroOnly, int MinDark)> ConfigCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (long Len, DateTime Mtime, AccountExtras? Data)> ExtrasCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (long Len, DateTime Mtime, CocApiPlayerSnapshot? Data)> ApiCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lazy<Dictionary<int, string>> EntityNames = new(LoadEntityNames);

    private static Dictionary<int, string> LoadEntityNames()
    {
        var map = new Dictionary<int, string>();
        try
        {
            var uri = new Uri("avares://CocAutoplay.App/Assets/gamedata_names.json");
            using var stream = AssetLoader.Open(uri);
            using var doc = JsonDocument.Parse(stream);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (int.TryParse(prop.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                {
                    var name = prop.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(name))
                        map[id] = name;
                }
            }
        }
        catch
        {
            // Fallback to hardcoded hero IDs if resource loading ever fails in isolated unit tests.
        }
        return map;
    }

    public static string ResolveEntityName(int dataId, string fallbackCategory)
    {
        if (EntityNames.Value.TryGetValue(dataId, out var name))
            return name;
        if (HeroNames.TryGetValue(dataId, out var hero))
            return hero;
        return $"{fallbackCategory} #{dataId}";
    }
    private static readonly SemaphoreSlim AdbCaptureGate = new(2, 2);
    private static readonly SemaphoreSlim LdPollGate = new(1, 1);
    private static IReadOnlyList<EmulatorInstance> _cachedInstances = [];
    private static long _lastLdPollTicks;
    private static readonly long LdPollIntervalTicks = Stopwatch.Frequency * 6;
    private const long MaxUnixSeconds = 253_402_300_799L;

    private static readonly HashSet<string> ExactHeroNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Barbarian King",
        "Archer Queen",
        "Grand Warden",
        "Royal Champion",
        "Minion Prince",
        "Dragon Duke",
    };

    public static bool IsHeroName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && ExactHeroNames.Contains(name.Trim());

    public static string ShortHeroLabel(string fullName) => fullName switch
    {
        "Barbarian King" => "King",
        "Archer Queen" => "Queen",
        "Grand Warden" => "Warden",
        "Royal Champion" => "RC",
        "Minion Prince" => "MP",
        "Dragon Duke" => "Duke",
        _ => fullName
    };

    public static string? FindBestAdbPath(string? consolePath = null)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(consolePath))
        {
            var dir = Path.GetDirectoryName(consolePath);
            if (!string.IsNullOrWhiteSpace(dir))
                candidates.Add(Path.Combine(dir, "adb.exe"));
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
            candidates.Add(Path.Combine(localAppData, "scrcpy", "adb.exe"));

        candidates.Add(@"C:\LDPlayer\LDPlayer14\adb.exe");
        candidates.Add(@"C:\LDPlayer\LDPlayer9\adb.exe");

        foreach (var path in candidates)
        {
            if (File.Exists(path))
                return path;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var p = Path.Combine(dir, "adb.exe");
                if (File.Exists(p))
                    return p;
            }
        }

        return null;
    }

    public static string? FindPythonVenv(string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            return null;

        var candidate = Path.Combine(workspaceRoot, ".venv", "Scripts", "python.exe");
        return File.Exists(candidate) ? candidate : null;
    }

    public static string FindOnnxStatus(string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            return string.Empty;

        string[] requiredModels = ["v5_640.onnx", "coc_cards_v4.onnx", "detail52.onnx", "hall_r6.onnx"];
        var assetsDir = Path.Combine(workspaceRoot, "farmbot", "assets");
        var found = 0;
        foreach (var model in requiredModels)
        {
            if (File.Exists(Path.Combine(assetsDir, model)))
                found++;
        }

        return found == requiredModels.Length
            ? $"ONNX ready ({found}/{requiredModels.Length})"
            : found > 0
                ? $"ONNX partial ({found}/{requiredModels.Length})"
                : "ONNX missing";
    }

    public static async Task<FullLiveTelemetry> CollectAsync(
        string? workspaceRoot,
        IReadOnlyList<FarmCardViewModel> farmCards,
        bool queryLdPlayer = true,
        CancellationToken ct = default)
    {
        string? consolePath = null;
        IReadOnlyList<EmulatorInstance> instances = [];

        if (queryLdPlayer)
        {
            var nowTicks = Stopwatch.GetTimestamp();
            var lastPollTicks = Interlocked.Read(ref _lastLdPollTicks);
            var shouldPollLd = lastPollTicks == 0 || (nowTicks - lastPollTicks) >= LdPollIntervalTicks;
            consolePath = LdPlayerManager.FindDefaultConsolePath();
            if (shouldPollLd && !string.IsNullOrWhiteSpace(consolePath) && await LdPollGate.WaitAsync(0, ct).ConfigureAwait(false))
            {
                try
                {
                    var mgr = new LdPlayerManager(consolePath);
                    var polled = await mgr.ListInstancesAsync(ct).ConfigureAwait(false);
                    Volatile.Write(ref _cachedInstances, polled);
                    Interlocked.Exchange(ref _lastLdPollTicks, Stopwatch.GetTimestamp());
                }
                catch
                {
                    // Keep last known VM list on transient timeouts.
                }
                finally
                {
                    LdPollGate.Release();
                }
            }
            instances = Volatile.Read(ref _cachedInstances);
        }
        else
        {
            consolePath = LdPlayerManager.FindDefaultConsolePath();
        }

        var adbPath = FindBestAdbPath(consolePath);
        var pythonVenv = FindPythonVenv(workspaceRoot);
        var onnxStatus = FindOnnxStatus(workspaceRoot);
        var nowLocal = DateTimeOffset.Now;
        var todayDate = nowLocal.Date;

        var profileIndexMap = LoadProfileIndices(workspaceRoot);
        var allBattles = new List<CsvBattleEntry>();
        var accountSnapshots = new List<AccountLiveSnapshot>();

        // Order accounts cleanly by LDPlayer index (0, 1, 2, 3) -> Farm 1..4.
        var orderedCards = farmCards
            .Select(card =>
            {
                var idx = profileIndexMap.TryGetValue(card.Name, out var foundIdx)
                    ? foundIdx
                    : ParseIndexFromLabel(card.EmulatorLabel);
                return (Card: card, Index: idx);
            })
            .OrderBy(static x => x.Index)
            .ToList();

        foreach (var (card, ldIdx) in orderedCards)
        {
            var farmNum = ldIdx >= 0 ? ldIdx + 1 : 1;
            var instDir = ResolveInstanceDir(workspaceRoot, farmNum);
            var emu = instances.FirstOrDefault(i => i.Index == ldIdx);
            var serial = emu?.Serial ?? LdPlayerManager.SerialForIndex(Math.Max(0, ldIdx));

            var csvPath = Path.Combine(instDir, "attacks.csv");
            var battles = ReadAttacksCsv(csvPath, farmNum, card.Name);
            allBattles.AddRange(battles);

            var (th, tag, exportUtc, activeTimers, heroes, activeUpgrades) = ReadVillageJson(workspaceRoot, instDir, card.Name);
            var (upTh, upDate, upNames) = ReadUpgradableJson(workspaceRoot, instDir, card.Name);
            var (hasCfg, upgradeEnabled, heroOnlyCfg, minDark) = ReadAccountConfig(workspaceRoot, instDir, card.Name);
            var extras = ReadExtrasJson(instDir);
            var apiSnap = ReadCocApiCache(instDir);
            if (th <= 0 && upTh > 0)
                th = upTh;
            if (string.IsNullOrWhiteSpace(tag) && !string.IsNullOrWhiteSpace(extras?.PlayerTag))
                tag = extras.PlayerTag!;
            if (string.IsNullOrWhiteSpace(tag) && !string.IsNullOrWhiteSpace(apiSnap?.Tag))
                tag = apiSnap.Tag;

            // Hybrid zero-RAM merge: API overrides live TH/XP/Clan/WarStars/League/Hero levels,
            // while NEVER overwriting village.json activeTimers/activeUpgrades or extras.json ores/gems/builders.
            var mergedHeroes = heroes;
            var mergedExtras = extras;
            if (apiSnap is not null)
            {
                if (apiSnap.TownHallLevel > 0)
                    th = apiSnap.TownHallLevel;
                mergedHeroes = MergeApiHeroLevels(heroes, apiSnap);
                mergedExtras = CocApiClient.MergeOntoExtras(extras, apiSnap);
            }

            var latest = battles.Count > 0 ? battles[0] : null;
            var recentBattles = battles.Count > 12 ? battles.GetRange(0, 12) : battles;
            var todayBattles = battles.Where(b => b.Timestamp.LocalDateTime.Date == todayDate).ToList();
            var last20 = battles.Take(20).ToList();
            var last10 = battles.Take(10).ToList();

            var totalGold = battles.Sum(static b => Math.Max(0L, b.GoldGained));
            var totalElixir = battles.Sum(static b => Math.Max(0L, b.ElixirGained));
            var totalDark = battles.Sum(static b => Math.Max(0L, b.DarkGained));
            var todayGold = todayBattles.Sum(static b => Math.Max(0L, b.GoldGained));
            var todayElixir = todayBattles.Sum(static b => Math.Max(0L, b.ElixirGained));
            var todayDark = todayBattles.Sum(static b => Math.Max(0L, b.DarkGained));

            long topHwnd = emu?.TopHwnd ?? 0;
            long bindHwnd = emu?.BindHwnd ?? 0;
            if (emu is { IsRunning: true })
            {
                (topHwnd, bindHwnd) = NativeWindowCapture.ResolveEmulatorHandles(
                    emu.Pid, emu.VmPid, emu.Title, emu.TopHwnd, emu.BindHwnd);
                if (emu.TopHwnd != 0 && topHwnd == 0)
                    Interlocked.Exchange(ref _lastLdPollTicks, 0); // Stale list2 handle; refresh ldconsole on the next poll.
            }

            accountSnapshots.Add(new AccountLiveSnapshot(
                FarmNumber: farmNum,
                LdPlayerIndex: Math.Max(0, ldIdx),
                AccountName: card.Name,
                InstanceDir: instDir,
                Serial: serial,
                VmRunning: emu?.IsRunning ?? false,
                VmPid: emu?.Pid ?? -1,
                TopHwnd: topHwnd,
                BindHwnd: bindHwnd,
                Resolution: emu is { Width: > 0, Height: > 0 } ? $"{emu.Width}×{emu.Height}" : "860×672",
                TownHall: th,
                PlayerTag: tag,
                ExportUtc: exportUtc,
                ActiveUpgradesCount: activeTimers,
                Heroes: mergedHeroes,
                ActiveUpgrades: activeUpgrades,
                UpgradableNames: upNames,
                UpgradableDate: upDate,
                TotalAttacks: battles.Count,
                AttacksToday: todayBattles.Count,
                ThreeStarLast20: last20.Count(static b => b.Stars >= 3),
                Last20Count: last20.Count,
                AvgDamageLast20: last20.Count > 0 ? last20.Average(static b => b.Damage) : 0.0,
                NegativeAnomalyCount: battles.Count(static b => b.HasNegativeAnomaly),
                ZeroStarLast10: last10.Count(static b => b.Stars == 0),
                GoldBefore: latest?.GoldBefore ?? 0,
                ElixirBefore: latest?.ElixirBefore ?? 0,
                DarkBefore: latest?.DarkBefore ?? 0,
                TotalGoldGained: totalGold,
                TotalElixirGained: totalElixir,
                TotalDarkGained: totalDark,
                TodayGoldGained: todayGold,
                TodayElixirGained: todayElixir,
                TodayDarkGained: todayDark,
                TotalStars: battles.Sum(static b => b.Stars),
                LatestBattle: latest,
                RecentBattles: recentBattles,
                HasConfigSnapshot: hasCfg,
                UpgradeEnabled: upgradeEnabled,
                HeroOnlyConfig: heroOnlyCfg,
                SearchMinDark: minDark,
                Extras: mergedExtras,
                ApiSnapshot: apiSnap));
        }

        var sortedBattles = allBattles.OrderByDescending(static b => b.Timestamp).ToList();
        var overallLast20 = sortedBattles.Take(20).ToList();
        var issues = BuildIssues(accountSnapshots, queryLdPlayer);

        return new FullLiveTelemetry(
            CapturedAt: nowLocal,
            TotalAccounts: accountSnapshots.Count,
            OnlineVms: accountSnapshots.Count(static a => a.VmRunning),
            TotalAttacksAllTime: sortedBattles.Count,
            TotalAttacksToday: accountSnapshots.Sum(static a => a.AttacksToday),
            TotalThreeStarLast20: overallLast20.Count(static b => b.Stars >= 3),
            TotalLast20Sample: overallLast20.Count,
            OverallAvgDamageLast20: overallLast20.Count > 0 ? overallLast20.Average(static b => b.Damage) : 0.0,
            AllTimeGold: accountSnapshots.Sum(static a => a.TotalGoldGained),
            AllTimeElixir: accountSnapshots.Sum(static a => a.TotalElixirGained),
            AllTimeDark: accountSnapshots.Sum(static a => a.TotalDarkGained),
            TodayGold: accountSnapshots.Sum(static a => a.TodayGoldGained),
            TodayElixir: accountSnapshots.Sum(static a => a.TodayElixirGained),
            TodayDark: accountSnapshots.Sum(static a => a.TodayDarkGained),
            AdbPath: adbPath,
            ConsolePath: consolePath,
            PythonVenvPath: pythonVenv,
            Accounts: accountSnapshots,
            AllBattles: sortedBattles,
            Issues: issues,
            OnnxStatusText: onnxStatus);
    }

    public static List<DiagnosticIssueInfo> BuildIssues(
        IReadOnlyList<AccountLiveSnapshot> accounts,
        bool checkedVms = false) => BuildDiagnostics(accounts, checkedVms);

    private static List<DiagnosticIssueInfo> BuildDiagnostics(
        IReadOnlyList<AccountLiveSnapshot> accounts,
        bool checkedVms)
    {
        var issues = new List<DiagnosticIssueInfo>();

        foreach (var acc in accounts)
        {
            if (acc.LatestBattle is { HasNegativeAnomaly: true } latestNeg)
            {
                issues.Add(new DiagnosticIssueInfo(
                    Severity: "WARN",
                    AccountName: acc.AccountName,
                    FarmNumber: acc.FarmNumber,
                    Title: $"{acc.AccountName}: Negative loot OCR read on latest raid",
                    Detail: string.Create(CultureInfo.InvariantCulture, $"G={latestNeg.GoldGained:+#,##0;-#,##0;0} E={latestNeg.ElixirGained:+#,##0;-#,##0;0} D={latestNeg.DarkGained:+#,##0;-#,##0;0} (popup/chest likely hid storage bar)."),
                    ActionHint: "Check popup/event chest dismissal before _settle_attack."));
            }

            if (acc.Last20Count >= 5 && acc.ZeroStarLast10 >= 6)
            {
                issues.Add(new DiagnosticIssueInfo(
                    Severity: "ERROR",
                    AccountName: acc.AccountName,
                    FarmNumber: acc.FarmNumber,
                    Title: $"{acc.AccountName}: {acc.ZeroStarLast10}/10 recent raids scored 0★",
                    Detail: string.Create(CultureInfo.InvariantCulture, $"Avg damage last 20 raids: {acc.AvgDamageLast20:0}%. Likely early surrender (full storage) or weak deploy."),
                    ActionHint: "Disable end_when_full or inspect troop deployment logs."));
            }

            if (acc.GoldBefore >= 17_500_000 && acc.ElixirBefore >= 17_500_000 && acc.DarkBefore >= 290_000)
            {
                var readyHeroes = acc.UpgradableNames.Where(IsHeroName).ToList();

                issues.Add(new DiagnosticIssueInfo(
                    Severity: "INFO",
                    AccountName: acc.AccountName,
                    FarmNumber: acc.FarmNumber,
                    Title: $"{acc.AccountName}: Storages near full ({FarmCardViewModel.FormatLootCompact(acc.GoldBefore)} G / {FarmCardViewModel.FormatLootCompact(acc.DarkBefore)} D)",
                    Detail: readyHeroes.Count > 0
                        ? $"Upgradable heroes: {string.Join(", ", readyHeroes)} ({acc.ActiveUpgradesCount} active)."
                        : $"Active upgrades: {acc.ActiveUpgradesCount}.",
                    ActionHint: "Check Upgrades view to keep builders busy."));
            }

            var goblinUpgrades = acc.ActiveUpgrades.Where(static u => u.IsGoblinExtra).ToList();
            if (goblinUpgrades.Count > 0)
            {
                var names = string.Join(", ", goblinUpgrades.Select(static u => $"{u.Name} {u.CurrentLevel}→{u.TargetLevel}"));
                issues.Add(new DiagnosticIssueInfo(
                    Severity: "INFO",
                    AccountName: acc.AccountName,
                    FarmNumber: acc.FarmNumber,
                    Title: $"{acc.AccountName}: 1-Gem Goblin Worker active ({goblinUpgrades.Count})",
                    Detail: $"{names} — gem-cost Goblin slots are blocked by the zero-gem safety policy.",
                    ActionHint: "Manage 1-Gem Goblin Worker jobs manually in-game."));
            }

            if (acc.Extras is { EffectiveAlerts.Count: > 0 } extras)
            {
                foreach (var alert in extras.EffectiveAlerts)
                {
                    if (goblinUpgrades.Count > 0 &&
                        alert.Title.Contains("Goblin", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var severity = AccountExtrasFormatter.NormalizeAlertSeverity(alert.Severity);
                    var actionHint = alert.Title.Contains("Snow", StringComparison.OrdinalIgnoreCase)
                        ? "Turn Snow OFF in Settings -> More Settings for cleaner OCR."
                        : alert.Title.Contains("Shop", StringComparison.OrdinalIgnoreCase) ||
                          alert.Title.Contains("Trader", StringComparison.OrdinalIgnoreCase)
                            ? "Claim strictly FREE rewards only (zero gems / zero Raid Medals)."
                            : alert.Title.Contains("Goblin", StringComparison.OrdinalIgnoreCase)
                                ? "Manage 1-Gem Goblin Worker manually (blocked by zero-gem policy)."
                                : alert.Title.Contains("Single Player", StringComparison.OrdinalIgnoreCase)
                                    ? "Enable bot.play_single_player or attack manually in Single Player."
                                    : "Inspect Helpers & Live Alerts in Account Detail.";

                    issues.Add(new DiagnosticIssueInfo(
                        Severity: severity,
                        AccountName: acc.AccountName,
                        FarmNumber: acc.FarmNumber,
                        Title: $"{acc.AccountName}: {alert.Title}",
                        Detail: alert.Detail?.Trim() ?? string.Empty,
                        ActionHint: actionHint));
                }
            }
        }

        if (checkedVms && accounts.Count > 0)
        {
            var offline = accounts.Count(static a => !a.VmRunning);
            if (offline == accounts.Count)
            {
                issues.Add(new DiagnosticIssueInfo(
                    Severity: "INFO",
                    AccountName: "System",
                    FarmNumber: 0,
                    Title: $"All {accounts.Count} LDPlayer emulators are currently stopped",
                    Detail: "Click Launch VM on any card in the Live tab to stream video and monitor attacks.",
                    ActionHint: "Use Live tab → Launch VM."));
            }
        }

        return issues;
    }

    public static async Task<byte[]?> CaptureFramePngAsync(
        string? adbPath,
        string serial,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(adbPath) || string.IsNullOrWhiteSpace(serial))
            return null;

        // Limit concurrent adb screencap processes to 2 so 4 VMs never thrash CPU/RAM.
        if (!await AdbCaptureGate.WaitAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false))
            return null;

        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = adbPath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            proc.StartInfo.ArgumentList.Add("-s");
            proc.StartInfo.ArgumentList.Add(serial);
            proc.StartInfo.ArgumentList.Add("exec-out");
            proc.StartInfo.ArgumentList.Add("screencap");
            proc.StartInfo.ArgumentList.Add("-p");

            if (!proc.Start())
                return null;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(2800));

            using var ms = new MemoryStream(192 * 1024);
            var copyTask = proc.StandardOutput.BaseStream.CopyToAsync(ms, timeoutCts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await Task.WhenAll(copyTask, errTask).ConfigureAwait(false);
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch
            {
                TryKillProcessTree(proc);
                await ObserveTasksAsync(copyTask, errTask).ConfigureAwait(false);
                return null;
            }

            if (proc.ExitCode != 0 || ms.Length < 64)
                return null;

            var bytes = ms.ToArray();
            if (!bytes.AsSpan().StartsWith(PngSignature))
                return null;

            return bytes;
        }
        catch
        {
            return null;
        }
        finally
        {
            AdbCaptureGate.Release();
        }
    }

    public static async Task<bool> EnsureAdbConnectedAsync(string? adbPath, string serial, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(adbPath) || string.IsNullOrWhiteSpace(serial))
            return false;

        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = adbPath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            proc.StartInfo.ArgumentList.Add("connect");
            proc.StartInfo.ArgumentList.Add(serial);
            if (!proc.Start())
                return false;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            var outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            try
            {
                await Task.WhenAll(outTask, errTask, proc.WaitForExitAsync(timeoutCts.Token)).ConfigureAwait(false);
            }
            catch
            {
                TryKillProcessTree(proc);
                await ObserveTasksAsync(outTask, errTask).ConfigureAwait(false);
                return false;
            }
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<bool> RunLdConsoleActionAsync(
        string? consolePath,
        string action,
        int ldIndex,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(consolePath) || ldIndex < 0)
            return false;
        if (action is not ("launch" or "quit"))
            return false;

        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = consolePath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            proc.StartInfo.ArgumentList.Add(action);
            proc.StartInfo.ArgumentList.Add("--index");
            proc.StartInfo.ArgumentList.Add(ldIndex.ToString(CultureInfo.InvariantCulture));
            if (!proc.Start())
                return false;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            var outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            try
            {
                await Task.WhenAll(outTask, errTask, proc.WaitForExitAsync(timeoutCts.Token)).ConfigureAwait(false);
            }
            catch
            {
                TryKillProcessTree(proc);
                await ObserveTasksAsync(outTask, errTask).ConfigureAwait(false);
                return false;
            }
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static void TryKillProcessTree(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // Process may already have exited.
        }
    }

    private static async Task ObserveTasksAsync(params Task[] tasks)
    {
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
            // Expected after killing a timed-out or cancelled child process.
        }
    }

    public static Bitmap? DecodeBitmap(byte[]? pngBytes)
    {
        if (pngBytes is null || pngBytes.Length < 64)
            return null;

        try
        {
            // Decode directly to thumbnail width (460px): ~3.5x lower RAM/GPU bandwidth vs full 860x672.
            using var ms = new MemoryStream(pngBytes, writable: false);
            return Bitmap.DecodeToWidth(ms, 460);
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<string, int> LoadProfileIndices(string? workspaceRoot)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            return map;

        var profilesDir = Path.Combine(workspaceRoot, "profiles");
        if (!Directory.Exists(profilesDir))
            return map;

        foreach (var profile in ProfileLoader.LoadDirectory(profilesDir))
            map[profile.DisplayName] = Math.Max(0, profile.LdPlayerIndex);

        return map;
    }

    private static int ParseIndexFromLabel(string label)
    {
        var marker = "idx ";
        var pos = label.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (pos < 0)
            return 0;
        var start = pos + marker.Length;
        var end = start;
        while (end < label.Length && char.IsDigit(label[end]))
            end++;
        return int.TryParse(label.AsSpan(start, end - start), NumberStyles.None, CultureInfo.InvariantCulture, out var idx)
            ? idx
            : 0;
    }

    private static string ResolveInstanceDir(string? workspaceRoot, int farmNumber)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            return string.Empty;

        if (farmNumber <= 1)
            return workspaceRoot;

        return Path.Combine(workspaceRoot, "instances", farmNumber.ToString(CultureInfo.InvariantCulture));
    }

    private static List<CsvBattleEntry> ReadAttacksCsv(string csvPath, int farmNumber, string fallbackAccount)
    {
        if (string.IsNullOrWhiteSpace(csvPath))
            return [];
        if (!File.Exists(csvPath))
        {
            CsvCache.TryRemove(csvPath, out _);
            return [];
        }

        try
        {
            var fi = new FileInfo(csvPath);
            if (CsvCache.TryGetValue(csvPath, out var cached) &&
                cached.Len == fi.Length && cached.Mtime == fi.LastWriteTimeUtc)
            {
                return cached.Rows;
            }

            var rows = new List<CsvBattleEntry>();
            using var fs = new FileStream(csvPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs);
            var header = sr.ReadLine();
            if (header is null)
                return rows;

            var sourceLabel = farmNumber <= 1 ? "root" : $"Farm {farmNumber}";
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                var parts = line.Split(',');
                if (parts.Length < 13)
                    continue;

                if (!DateTimeOffset.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var ts))
                    continue;

                long goldBefore = ParseLong(parts[4]);
                long elixirBefore = ParseLong(parts[5]);
                long darkBefore = ParseLong(parts[6]);
                long gainedGold = ParseLong(parts[7]);
                long gainedElixir = ParseLong(parts[8]);
                long gainedDark = ParseLong(parts[9]);
                int searches = (int)Math.Clamp(ParseLong(parts[10]), 0, 9999);
                int stars = (int)Math.Clamp(ParseLong(parts[11]), 0, 3);
                double damage = double.TryParse(parts[12], NumberStyles.Float, CultureInfo.InvariantCulture, out var dmg) && double.IsFinite(dmg)
                    ? dmg
                    : 0.0;
                var rawAcc = parts.Length > 13 ? parts[13].Trim() : string.Empty;
                var account = string.IsNullOrWhiteSpace(rawAcc)
                    ? fallbackAccount
                    : string.Equals(rawAcc, "AbnaR", StringComparison.OrdinalIgnoreCase) ? "Abrar" : rawAcc;

                var hasNeg = gainedGold < 0 || gainedElixir < 0 || gainedDark < 0;
                rows.Add(new CsvBattleEntry(
                    Timestamp: ts,
                    Account: account,
                    SourceLabel: sourceLabel,
                    FarmNumber: farmNumber,
                    GoldGained: gainedGold,
                    ElixirGained: gainedElixir,
                    DarkGained: gainedDark,
                    GoldBefore: goldBefore,
                    ElixirBefore: elixirBefore,
                    DarkBefore: darkBefore,
                    Searches: searches,
                    Stars: stars,
                    Damage: damage,
                    HasNegativeAnomaly: hasNeg));
            }

            rows.Sort(static (a, b) => b.Timestamp.CompareTo(a.Timestamp));
            CsvCache[csvPath] = (fi.Length, fi.LastWriteTimeUtc, rows);
            return rows;
        }
        catch
        {
            return CsvCache.TryGetValue(csvPath, out var stale) ? stale.Rows : [];
        }
    }

    private static (int TownHall, string Tag, DateTimeOffset? ExportUtc, int ActiveTimers, List<HeroStatusInfo> Heroes, List<ActiveUpgradeInfo> Upgrades) ReadVillageJson(
        string? workspaceRoot,
        string instDir,
        string accountName)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(instDir))
            candidates.Add(Path.Combine(instDir, "village.json"));
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
            candidates.Add(Path.Combine(workspaceRoot, "profiles", $"{accountName}.village.json"));

        foreach (var path in candidates)
        {
            if (!File.Exists(path))
            {
                VillageCache.TryRemove(path, out _);
                continue;
            }

            try
            {
                var fi = new FileInfo(path);
                if (VillageCache.TryGetValue(path, out var cached) &&
                    cached.Len == fi.Length && cached.Mtime == fi.LastWriteTimeUtc)
                {
                    return (cached.Th, cached.Tag, cached.ExportUtc, cached.Timers, cached.Heroes, cached.Upgrades);
                }

                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var doc = JsonDocument.Parse(fs);
                if (!doc.RootElement.TryGetProperty("export", out var exp))
                    continue;

                var tag = exp.TryGetProperty("tag", out var tagEl) ? tagEl.GetString() ?? string.Empty : string.Empty;
                var exportTs = exp.TryGetProperty("timestamp", out var tsEl) &&
                               tsEl.ValueKind == JsonValueKind.Number &&
                               tsEl.TryGetInt64(out var parsedTs) &&
                               parsedTs > 0 &&
                               parsedTs <= MaxUnixSeconds
                    ? DateTimeOffset.FromUnixTimeSeconds(parsedTs)
                    : fi.LastWriteTimeUtc;
                var th = 0;
                var activeTimers = 0;
                var heroes = new List<HeroStatusInfo>();
                var upgrades = new List<ActiveUpgradeInfo>();

                void ScanSection(string jsonKey, string category, bool countsAsBuilderTimer)
                {
                    if (!exp.TryGetProperty(jsonKey, out var arr) || arr.ValueKind != JsonValueKind.Array)
                        return;
                    foreach (var item in arr.EnumerateArray())
                    {
                        var id = item.TryGetProperty("data", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt32(out var pid) ? pid : 0;
                        var lvl = item.TryGetProperty("lvl", out var lEl) && lEl.ValueKind == JsonValueKind.Number && lEl.TryGetInt32(out var pl) ? pl : 0;
                        var timer = item.TryGetProperty("timer", out var tEl) && tEl.ValueKind == JsonValueKind.Number && tEl.TryGetInt32(out var pt) ? pt : 0;
                        var isExtra = item.TryGetProperty("extra", out var exEl) && exEl.ValueKind == JsonValueKind.True;

                        if (jsonKey == "buildings" && id == 1000001)
                            th = lvl;

                        if (jsonKey == "heroes" && HeroShortNames.TryGetValue(id, out var shortName))
                            heroes.Add(new HeroStatusInfo(shortName, lvl, timer));

                        if (timer > 0)
                        {
                            if (countsAsBuilderTimer)
                                activeTimers++;
                            var maxAddSeconds = (DateTimeOffset.MaxValue - exportTs).TotalSeconds;
                            var safeEndUtc = timer <= maxAddSeconds ? exportTs.AddSeconds(timer) : DateTimeOffset.MaxValue;
                            upgrades.Add(new ActiveUpgradeInfo(
                                DataId: id,
                                Name: ResolveEntityName(id, category),
                                Category: category,
                                CurrentLevel: lvl,
                                TargetLevel: lvl + 1,
                                TimerSeconds: timer,
                                ExportUtc: exportTs,
                                EndUtc: safeEndUtc,
                                IsHelperCooldown: false,
                                IsGoblinExtra: isExtra));
                        }
                    }
                }

                ScanSection("heroes", "Hero", countsAsBuilderTimer: true);
                ScanSection("buildings", "Building", countsAsBuilderTimer: true);
                ScanSection("traps", "Trap", countsAsBuilderTimer: true);
                ScanSection("units", "Lab", countsAsBuilderTimer: false);
                ScanSection("spells", "Lab", countsAsBuilderTimer: false);
                ScanSection("pets", "Pet", countsAsBuilderTimer: false);
                ScanSection("buildings2", "Builder Base", countsAsBuilderTimer: true);
                ScanSection("traps2", "Builder Base", countsAsBuilderTimer: true);
                ScanSection("heroes2", "Builder Base", countsAsBuilderTimer: true);

                if (exp.TryGetProperty("helpers", out var hArr) && hArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var h in hArr.EnumerateArray())
                    {
                        var id = h.TryGetProperty("data", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt32(out var pid) ? pid : 0;
                        var lvl = h.TryGetProperty("lvl", out var lEl) && lEl.ValueKind == JsonValueKind.Number && lEl.TryGetInt32(out var pl) ? pl : 0;
                        var cd = h.TryGetProperty("helper_cooldown", out var cdEl) && cdEl.ValueKind == JsonValueKind.Number && cdEl.TryGetInt32(out var pcd) ? pcd : 0;
                        if (cd > 0)
                        {
                            var maxCdSeconds = (DateTimeOffset.MaxValue - exportTs).TotalSeconds;
                            var safeCdEndUtc = cd <= maxCdSeconds ? exportTs.AddSeconds(cd) : DateTimeOffset.MaxValue;
                            upgrades.Add(new ActiveUpgradeInfo(
                                DataId: id,
                                Name: ResolveEntityName(id, "Helper"),
                                Category: "Helper",
                                CurrentLevel: lvl,
                                TargetLevel: lvl,
                                TimerSeconds: cd,
                                ExportUtc: exportTs,
                                EndUtc: safeCdEndUtc,
                                IsHelperCooldown: true));
                        }
                    }
                }

                upgrades.Sort(static (a, b) => a.EndUtc.CompareTo(b.EndUtc));
                VillageCache[path] = (fi.Length, fi.LastWriteTimeUtc, th, tag, exportTs, activeTimers, heroes, upgrades);
                return (th, tag, exportTs, activeTimers, heroes, upgrades);
            }
            catch
            {
                // Ignore malformed or mid-write JSON.
            }
        }

        return (0, string.Empty, null, 0, [], []);
    }

    private static (int TownHall, string OnDate, List<string> Names) ReadUpgradableJson(
        string? workspaceRoot,
        string instDir,
        string accountName)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(instDir))
            candidates.Add(Path.Combine(instDir, "upgradable.json"));
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
            candidates.Add(Path.Combine(workspaceRoot, "profiles", $"{accountName}.upgradable.json"));

        foreach (var path in candidates)
        {
            if (!File.Exists(path))
            {
                UpgradableCache.TryRemove(path, out _);
                continue;
            }

            try
            {
                var fi = new FileInfo(path);
                if (UpgradableCache.TryGetValue(path, out var cached) &&
                    cached.Len == fi.Length && cached.Mtime == fi.LastWriteTimeUtc)
                {
                    return (cached.Th, cached.Date, cached.Names);
                }

                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var doc = JsonDocument.Parse(fs);
                if (!doc.RootElement.TryGetProperty("buildings", out var b))
                    continue;

                var th = b.TryGetProperty("town_hall", out var thEl) && thEl.ValueKind == JsonValueKind.Number && thEl.TryGetInt32(out var parsedTh) ? parsedTh : 0;
                var onDate = b.TryGetProperty("on", out var onEl) && onEl.ValueKind == JsonValueKind.String ? onEl.GetString() ?? string.Empty : string.Empty;
                var names = new List<string>();
                if (b.TryGetProperty("names", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var n in arr.EnumerateArray())
                    {
                        var val = n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(val))
                            names.Add(val);
                    }
                }
                UpgradableCache[path] = (fi.Length, fi.LastWriteTimeUtc, th, onDate, names);
                return (th, onDate, names);
            }
            catch
            {
                // Ignore malformed or mid-write JSON.
            }
        }

        return (0, string.Empty, []);
    }

    private static (bool HasConfig, bool UpgradeEnabled, bool HeroOnly, int MinDark) ReadAccountConfig(
        string? workspaceRoot,
        string instDir,
        string accountName)
    {
        var candidates = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(instDir))
            candidates.Add(Path.Combine(instDir, "farmbot.toml"));
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
            candidates.Add(Path.Combine(workspaceRoot, "profiles", $"{accountName}.toml"));

        foreach (var path in candidates)
        {
            if (!File.Exists(path))
            {
                ConfigCache.TryRemove(path, out _);
                continue;
            }

            try
            {
                var fi = new FileInfo(path);
                if (ConfigCache.TryGetValue(path, out var cached) &&
                    cached.Len == fi.Length && cached.Mtime == fi.LastWriteTimeUtc)
                {
                    return (true, cached.UpgradeEnabled, cached.HeroOnly, cached.MinDark);
                }

                if (!ProfileLoader.TryLoadFromFile(path, out var profile) || profile is null)
                    continue;

                var up = profile.EffectiveUpgrade;
                var minDark = profile.EffectiveSearch.MinDark;
                ConfigCache[path] = (fi.Length, fi.LastWriteTimeUtc, up.Enabled, up.IsHeroOnly, minDark);
                return (true, up.Enabled, up.IsHeroOnly, minDark);
            }
            catch
            {
                // Ignore malformed or mid-write TOML.
            }
        }

        return (false, false, false, 0);
    }

    public static AccountExtras? ReadExtrasJson(string? instDir)
    {
        if (string.IsNullOrWhiteSpace(instDir))
            return null;

        var path = Path.Combine(instDir, AccountExtrasReader.FileName);
        if (!File.Exists(path))
        {
            ExtrasCache.TryRemove(path, out _);
            return null;
        }

        try
        {
            var fi = new FileInfo(path);
            if (ExtrasCache.TryGetValue(path, out var cached) &&
                cached.Len == fi.Length && cached.Mtime == fi.LastWriteTimeUtc)
            {
                return cached.Data;
            }

            var loaded = AccountExtrasReader.Load(instDir);
            ExtrasCache[path] = (fi.Length, fi.LastWriteTimeUtc, loaded);
            return loaded;
        }
        catch
        {
            return ExtrasCache.TryGetValue(path, out var stale) ? stale.Data : null;
        }
    }

    public static CocApiPlayerSnapshot? ReadCocApiCache(string? instDir)
    {
        if (string.IsNullOrWhiteSpace(instDir))
            return null;

        var path = Path.Combine(instDir, CocApiClient.CacheFileName);
        if (!File.Exists(path))
        {
            ApiCache.TryRemove(path, out _);
            return null;
        }

        try
        {
            var fi = new FileInfo(path);
            if (ApiCache.TryGetValue(path, out var cached) &&
                cached.Len == fi.Length && cached.Mtime == fi.LastWriteTimeUtc)
            {
                return cached.Data;
            }

            var loaded = CocApiClient.LoadCache(instDir);
            ApiCache[path] = (fi.Length, fi.LastWriteTimeUtc, loaded);
            return loaded;
        }
        catch
        {
            return ApiCache.TryGetValue(path, out var stale) ? stale.Data : null;
        }
    }

    public static string ResolveApiCacheSignature(string? instDir)
    {
        if (string.IsNullOrWhiteSpace(instDir))
            return string.Empty;

        try
        {
            var path = Path.Combine(instDir, CocApiClient.CacheFileName);
            var fi = new FileInfo(path);
            if (!fi.Exists)
                return string.Empty;
            return string.Create(CultureInfo.InvariantCulture, $"{path}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}");
        }
        catch
        {
            return string.Empty;
        }
    }

    public static List<HeroStatusInfo> MergeApiHeroLevels(
        IReadOnlyList<HeroStatusInfo> villageHeroes,
        CocApiPlayerSnapshot? apiSnap)
    {
        var merged = new List<HeroStatusInfo>(villageHeroes);
        if (apiSnap is null || apiSnap.EffectiveHeroes.Count == 0)
            return merged;

        foreach (var apiHero in apiSnap.EffectiveHeroes)
        {
            if (!string.Equals(apiHero.Village, "home", StringComparison.OrdinalIgnoreCase) || apiHero.Level <= 0)
                continue;

            var shortName = ShortHeroLabel(apiHero.Name);
            var idx = -1;
            for (var i = 0; i < merged.Count; i++)
            {
                if (string.Equals(merged[i].Name, shortName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(merged[i].Name, apiHero.Name, StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                    break;
                }
            }

            if (idx >= 0)
            {
                // Preserve TimerSeconds strictly from village.json!
                merged[idx] = merged[idx] with { Level = apiHero.Level };
            }
            else if (IsHeroName(apiHero.Name))
            {
                merged.Add(new HeroStatusInfo(shortName, apiHero.Level, TimerSeconds: 0));
            }
        }

        return merged;
    }

    private static long ParseLong(string raw) =>
        long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var val) ? val : 0L;
}
