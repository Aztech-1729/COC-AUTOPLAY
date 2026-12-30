using CocAutoplay.App.ViewModels;
using CocAutoplay.Core;
using CocAutoplay.Vision;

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

/// <summary>
/// Bridges the Aurora Glass Avalonia UI to <see cref="ProfileLoader"/>,
/// <see cref="HistoryStore"/>, <see cref="RollingContext"/>, and <see cref="System2Config"/>.
/// Strictly read-only on <c>profiles/</c> and <c>history.db</c> (never creates stray DB files
/// and never invokes live ADB/emulator commands or external network calls).
/// </summary>
public sealed class WorkspaceDataService : IDisposable
{
    private readonly string? _workspaceRoot;
    private readonly RollingContext _rolling = new(CoreConstants.DefaultRollingLength);
    private bool _disposed;

    public WorkspaceDataService()
    {
        _workspaceRoot = FindWorkspaceRoot();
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
        if (_disposed)
            return;
        _disposed = true;
        _rolling.Clear();
    }
}
