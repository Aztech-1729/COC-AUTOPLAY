using System.Globalization;
using System.Text.Json;

namespace CocAutoplay.App.Services;

public sealed record IntelligenceFarmCandidate(
    string Key,
    string Label,
    int FarmNumber,
    string InstanceDir);

public sealed record LearnerArmSnapshot(
    string Arm,
    int Count,
    double? MeanReward,
    double? LastReward,
    int? StarsSum,
    IReadOnlyDictionary<string, int> Failures);

public sealed record LearnerArchetypeSnapshot(
    string Archetype,
    string? BestArm,
    int TotalEpisodes,
    IReadOnlyList<LearnerArmSnapshot> Arms);

public sealed record LearnerEpisodeSnapshot(
    string TimeRaw,
    string Archetype,
    string Arm,
    double? Reward,
    int? Stars,
    double? Damage,
    double? Taken,
    IReadOnlyList<string> Failures,
    int? SweepersHit);

public sealed record StarLearnerSnapshot(
    bool Found,
    bool ParseError,
    string? ErrorMessage,
    string? FilePath,
    int? Version,
    int TotalEpisodes,
    int? AnomaliesCount,
    IReadOnlyList<LearnerArchetypeSnapshot> Archetypes,
    IReadOnlyList<LearnerEpisodeSnapshot> History,
    IReadOnlyDictionary<string, int> FailureCounts,
    string FailureSourceLabel);

public sealed record CompanionIntelligenceSnapshot(
    bool Found,
    bool ParseError,
    string? ErrorMessage,
    string? FilePath,
    string? Status,
    IReadOnlyList<string> Events,
    IReadOnlyList<string> Versions,
    string? Vision,
    string? Agents);

public sealed record FarmIntelligenceSnapshot(
    string FarmKey,
    string FarmLabel,
    string ResolvedDirectory,
    StarLearnerSnapshot Learner,
    CompanionIntelligenceSnapshot Companion);

/// <summary>
/// Read-only loader for per-farm <c>star_learner.json</c> and companion
/// <c>intelligence.json</c>. Supports missing, partial, or malformed files
/// without fabricating any metrics or status values.
/// </summary>
public static class IntelligenceService
{
    public const string LearnerFileName = "star_learner.json";
    public const string CompanionFileName = "intelligence.json";

    public static string ResolveLearnerDirectory(string? instanceDir, string? workspaceRoot = null)
    {
        var baseDir = !string.IsNullOrWhiteSpace(instanceDir)
            ? instanceDir.Trim()
            : (!string.IsNullOrWhiteSpace(workspaceRoot) ? workspaceRoot.Trim() : string.Empty);

        if (string.IsNullOrWhiteSpace(baseDir))
            return string.Empty;

        // If farmbot.toml defines bot.history, star_learner.json (and companion intelligence.json)
        // live right beside that resolved history path (mirroring farmbot/learner.py).
        var tomlPath = Path.Combine(baseDir, "farmbot.toml");
        if (File.Exists(tomlPath))
        {
            var customHistory = TryReadHistoryPathFromToml(tomlPath);
            if (!string.IsNullOrWhiteSpace(customHistory))
            {
                var resolvedHistory = Path.IsPathRooted(customHistory)
                    ? customHistory
                    : Path.Combine(baseDir, customHistory);
                var historyDir = Path.GetDirectoryName(resolvedHistory);
                if (!string.IsNullOrWhiteSpace(historyDir))
                {
                    var candidateLearner = Path.Combine(historyDir, LearnerFileName);
                    var candidateCompanion = Path.Combine(historyDir, CompanionFileName);
                    if (File.Exists(candidateLearner) || File.Exists(candidateCompanion))
                        return historyDir;

                    // If baseDir itself does not contain either file, still report the TOML-resolved folder.
                    if (!File.Exists(Path.Combine(baseDir, LearnerFileName)) &&
                        !File.Exists(Path.Combine(baseDir, CompanionFileName)))
                    {
                        return historyDir;
                    }
                }
            }
        }

        return baseDir;
    }

    public static List<IntelligenceFarmCandidate> DiscoverFarms(
        string? workspaceRoot,
        IEnumerable<(int FarmNumber, string AccountName, string InstanceDir)>? liveAccounts = null)
    {
        var result = new List<IntelligenceFarmCandidate>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(int farmNumber, string label, string? instanceDir)
        {
            if (string.IsNullOrWhiteSpace(instanceDir))
                return;

            string normalized;
            try
            {
                normalized = Path.GetFullPath(instanceDir);
            }
            catch
            {
                normalized = instanceDir.Trim();
            }

            if (!seenDirs.Add(normalized))
                return;

            var key = farmNumber > 0
                ? $"farm:{farmNumber.ToString(CultureInfo.InvariantCulture)}"
                : $"dir:{normalized}";
            var displayLabel = string.IsNullOrWhiteSpace(label)
                ? (farmNumber > 0 ? $"Farm {farmNumber.ToString(CultureInfo.InvariantCulture)}" : Path.GetFileName(normalized))
                : label.Trim();

            result.Add(new IntelligenceFarmCandidate(key, displayLabel, farmNumber, normalized));
        }

        if (liveAccounts is not null)
        {
            foreach (var (farmNumber, accountName, instanceDir) in liveAccounts.OrderBy(static x => x.FarmNumber))
            {
                var label = farmNumber > 0
                    ? $"Farm {farmNumber.ToString(CultureInfo.InvariantCulture)} · {accountName}"
                    : accountName;
                TryAdd(farmNumber, label, instanceDir);
            }
        }

        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            var rootHasFiles =
                File.Exists(Path.Combine(workspaceRoot, LearnerFileName)) ||
                File.Exists(Path.Combine(workspaceRoot, CompanionFileName)) ||
                File.Exists(Path.Combine(workspaceRoot, "history.db"));
            if (rootHasFiles || result.Count == 0)
            {
                TryAdd(1, "Farm 1 · Root", workspaceRoot);
            }

            var instancesDir = Path.Combine(workspaceRoot, "instances");
            if (Directory.Exists(instancesDir))
            {
                try
                {
                    var dirs = Directory.GetDirectories(instancesDir)
                        .Select(d => new { Path = d, Name = Path.GetFileName(d) })
                        .OrderBy(x => int.TryParse(x.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : int.MaxValue)
                        .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase);

                    foreach (var d in dirs)
                    {
                        var farmNum = int.TryParse(d.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                            ? parsed
                            : 0;
                        var label = farmNum > 0
                            ? $"Farm {farmNum.ToString(CultureInfo.InvariantCulture)} (instances/{d.Name})"
                            : d.Name;
                        TryAdd(farmNum, label, d.Path);
                    }
                }
                catch
                {
                    // Skip unreadable instances directory.
                }
            }
        }

        return result;
    }

    public static FarmIntelligenceSnapshot LoadFarm(
        string farmKey,
        string farmLabel,
        string? instanceDir,
        string? workspaceRoot = null)
    {
        var resolvedDir = ResolveLearnerDirectory(instanceDir, workspaceRoot);
        if (string.IsNullOrWhiteSpace(resolvedDir))
        {
            return new FarmIntelligenceSnapshot(
                FarmKey: farmKey,
                FarmLabel: farmLabel,
                ResolvedDirectory: string.Empty,
                Learner: MissingLearner(null),
                Companion: MissingCompanion(null));
        }

        var learnerPath = Path.Combine(resolvedDir, LearnerFileName);
        var companionPath = Path.Combine(resolvedDir, CompanionFileName);

        var exportPath = Path.Combine(resolvedDir, "evolution_dashboard.json");
        if (File.Exists(exportPath) && File.GetLastWriteTimeUtc(exportPath) >= File.GetLastWriteTimeUtc(learnerPath))
            learnerPath = exportPath;
        var learner = LoadStarLearner(learnerPath);
        var companion = LoadCompanion(companionPath);

        return new FarmIntelligenceSnapshot(
            FarmKey: farmKey,
            FarmLabel: farmLabel,
            ResolvedDirectory: resolvedDir,
            Learner: learner,
            Companion: companion);
    }

    public static StarLearnerSnapshot LoadStarLearner(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return MissingLearner(string.IsNullOrWhiteSpace(filePath) ? null : filePath);

        string json;
        try
        {
            json = ReadSharedUtf8Text(filePath);
        }
        catch (Exception ex)
        {
            return ErrorLearner(filePath, $"Could not read {LearnerFileName} ({ex.GetType().Name}).");
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return ErrorLearner(filePath, $"{LearnerFileName} root must be a JSON object.");

            var root = doc.RootElement;
            int? version = TryGetInt(root, "version");
            int? rawAnomalies = TryGetInt(root, "anomalies");

            var archetypes = new List<LearnerArchetypeSnapshot>();
            var armFailureTotals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var totalEpisodes = 0;

            if (TryGetProperty(root, "archetypes", out var archEl) && archEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var archProp in archEl.EnumerateObject())
                {
                    if (archProp.Value.ValueKind != JsonValueKind.Object)
                        continue;

                    var arms = new List<LearnerArmSnapshot>();
                    var archEpisodes = 0;
                    string? bestArm = null;
                    double bestMean = double.NegativeInfinity;

                    foreach (var armProp in archProp.Value.EnumerateObject())
                    {
                        if (armProp.Value.ValueKind != JsonValueKind.Object)
                            continue;

                        var stats = armProp.Value;
                        var n = Math.Max(0, TryGetInt(stats, "n") ?? 0);
                        var meanReward = TryGetDouble(stats, "mean_reward");
                        var lastReward = TryGetDouble(stats, "last_reward");
                        var starsSum = TryGetInt(stats, "stars_sum");

                        var failures = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        if (TryGetProperty(stats, "failures", out var failEl) && failEl.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var fProp in failEl.EnumerateObject())
                            {
                                var count = TryGetInt(fProp.Value);
                                if (count is > 0 && !string.IsNullOrWhiteSpace(fProp.Name))
                                {
                                    var tag = fProp.Name.Trim();
                                    failures[tag] = count.Value;
                                    armFailureTotals[tag] = armFailureTotals.TryGetValue(tag, out var prev)
                                        ? prev + count.Value
                                        : count.Value;
                                }
                            }
                        }

                        archEpisodes += n;
                        if (n > 0 && meanReward.HasValue && meanReward.Value > bestMean)
                        {
                            bestMean = meanReward.Value;
                            bestArm = armProp.Name;
                        }

                        arms.Add(new LearnerArmSnapshot(
                            Arm: armProp.Name,
                            Count: n,
                            MeanReward: meanReward,
                            LastReward: lastReward,
                            StarsSum: starsSum,
                            Failures: failures));
                    }

                    // If no arm had mean_reward yet, fall back to highest n if > 0; otherwise null.
                    if (bestArm is null && arms.Count > 0)
                    {
                        var mostTried = arms.OrderByDescending(static a => a.Count).First();
                        if (mostTried.Count > 0)
                            bestArm = mostTried.Arm;
                    }

                    var orderedArms = arms
                        .OrderByDescending(static a => a.MeanReward ?? double.NegativeInfinity)
                        .ThenByDescending(static a => a.Count)
                        .ThenBy(static a => a.Arm, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    totalEpisodes += archEpisodes;
                    archetypes.Add(new LearnerArchetypeSnapshot(
                        Archetype: archProp.Name,
                        BestArm: bestArm,
                        TotalEpisodes: archEpisodes,
                        Arms: orderedArms));
                }
            }

            var orderedArchetypes = archetypes
                .OrderByDescending(static a => a.TotalEpisodes)
                .ThenBy(static a => a.Archetype, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var history = new List<LearnerEpisodeSnapshot>();
            var historyFailureTotals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            if (TryGetProperty(root, "history", out var histEl) && histEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in histEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;

                    var timeRaw = TryGetString(item, "time") ?? string.Empty;
                    var arch = TryGetString(item, "archetype") ?? string.Empty;
                    var arm = TryGetString(item, "arm") ?? string.Empty;
                    var reward = TryGetDouble(item, "reward");
                    var stars = TryGetInt(item, "stars");
                    var damage = TryGetDouble(item, "damage");
                    var taken = TryGetDouble(item, "taken");
                    var sweepersHit = TryGetInt(item, "sweepers_hit");

                    var failures = new List<string>();
                    if (TryGetProperty(item, "failures", out var fArr) && fArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var fItem in fArr.EnumerateArray())
                        {
                            if (fItem.ValueKind == JsonValueKind.String)
                            {
                                var tag = fItem.GetString()?.Trim();
                                if (!string.IsNullOrWhiteSpace(tag))
                                {
                                    failures.Add(tag);
                                    historyFailureTotals[tag] = historyFailureTotals.TryGetValue(tag, out var prev)
                                        ? prev + 1
                                        : 1;
                                }
                            }
                        }
                    }

                    history.Add(new LearnerEpisodeSnapshot(
                        TimeRaw: timeRaw,
                        Archetype: arch,
                        Arm: arm,
                        Reward: reward,
                        Stars: stars,
                        Damage: damage,
                        Taken: taken,
                        Failures: failures,
                        SweepersHit: sweepersHit));
                }
            }

            // Prefer lifetime failure counts aggregated across archetype arms (history is capped at 1000).
            var useArmFailures = armFailureTotals.Count > 0;
            var failureCounts = useArmFailures ? armFailureTotals : historyFailureTotals;
            var failureSource = useArmFailures
                ? "Lifetime arm counters"
                : historyFailureTotals.Count > 0
                    ? "Episode history"
                    : "None recorded";

            int? anomalies = rawAnomalies ?? (failureCounts.Count > 0 ? failureCounts.Values.Sum() : null);

            return new StarLearnerSnapshot(
                Found: true,
                ParseError: false,
                ErrorMessage: null,
                FilePath: filePath,
                Version: version,
                TotalEpisodes: totalEpisodes,
                AnomaliesCount: anomalies,
                Archetypes: orderedArchetypes,
                History: history,
                FailureCounts: failureCounts,
                FailureSourceLabel: failureSource);
        }
        catch (JsonException ex)
        {
            return ErrorLearner(filePath, $"Invalid JSON in {LearnerFileName} ({Truncate(ex.Message, 96)}).");
        }
        catch (Exception ex)
        {
            return ErrorLearner(filePath, $"Failed to parse {LearnerFileName} ({ex.GetType().Name}).");
        }
    }

    public static CompanionIntelligenceSnapshot LoadCompanion(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return MissingCompanion(string.IsNullOrWhiteSpace(filePath) ? null : filePath);

        string json;
        try
        {
            json = ReadSharedUtf8Text(filePath);
        }
        catch (Exception ex)
        {
            return ErrorCompanion(filePath, $"Could not read {CompanionFileName} ({ex.GetType().Name}).");
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return ErrorCompanion(filePath, $"{CompanionFileName} root must be a JSON object.");

            var root = doc.RootElement;
            var status = NormalizeOptionalString(TryGetString(root, "status"));
            var vision = NormalizeOptionalString(TryGetString(root, "vision"));
            var agents = NormalizeOptionalString(TryGetString(root, "agents"));
            var events = ReadStringArray(root, "events");
            var versions = ReadStringArray(root, "versions");

            return new CompanionIntelligenceSnapshot(
                Found: true,
                ParseError: false,
                ErrorMessage: null,
                FilePath: filePath,
                Status: status,
                Events: events,
                Versions: versions,
                Vision: vision,
                Agents: agents);
        }
        catch (JsonException ex)
        {
            return ErrorCompanion(filePath, $"Invalid JSON in {CompanionFileName} ({Truncate(ex.Message, 96)}).");
        }
        catch (Exception ex)
        {
            return ErrorCompanion(filePath, $"Failed to parse {CompanionFileName} ({ex.GetType().Name}).");
        }
    }

    private static string ReadSharedUtf8Text(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string? TryReadHistoryPathFromToml(string tomlPath)
    {
        try
        {
            var lines = File.ReadAllLines(tomlPath);
            var section = string.Empty;
            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                    continue;
                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    section = line[1..^1].Trim().ToLowerInvariant();
                    continue;
                }
                if (section != "bot")
                    continue;

                var eq = line.IndexOf('=');
                if (eq <= 0)
                    continue;
                var key = line[..eq].Trim();
                if (!string.Equals(key, "history", StringComparison.OrdinalIgnoreCase))
                    continue;

                var val = line[(eq + 1)..].Trim();
                // Strip inline comment outside quotes
                val = StripTomlComment(val).Trim();
                if (val.Length >= 2 &&
                    ((val[0] == '"' && val[^1] == '"') || (val[0] == '\'' && val[^1] == '\'')))
                {
                    var unquoted = val[1..^1];
                    return val[0] == '"' ? unquoted.Replace(@"\\", @"\", StringComparison.Ordinal) : unquoted;
                }
            }
        }
        catch
        {
            // Ignore unreadable TOML and fall back to baseDir.
        }
        return null;
    }

    private static string StripTomlComment(string value)
    {
        var inDouble = false;
        var inSingle = false;
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch == '\\' && inDouble && i + 1 < value.Length)
            {
                i++;
                continue;
            }
            if (ch == '"' && !inSingle) inDouble = !inDouble;
            else if (ch == '\'' && !inDouble) inSingle = !inSingle;
            else if (ch == '#' && !inDouble && !inSingle) return value[..i];
        }
        return value;
    }

    private static StarLearnerSnapshot MissingLearner(string? path) => new(
        Found: false,
        ParseError: false,
        ErrorMessage: null,
        FilePath: path,
        Version: null,
        TotalEpisodes: 0,
        AnomaliesCount: null,
        Archetypes: [],
        History: [],
        FailureCounts: new Dictionary<string, int>(),
        FailureSourceLabel: "No learner file");

    private static StarLearnerSnapshot ErrorLearner(string path, string message) => new(
        Found: true,
        ParseError: true,
        ErrorMessage: message,
        FilePath: path,
        Version: null,
        TotalEpisodes: 0,
        AnomaliesCount: null,
        Archetypes: [],
        History: [],
        FailureCounts: new Dictionary<string, int>(),
        FailureSourceLabel: "Parse error");

    private static CompanionIntelligenceSnapshot MissingCompanion(string? path) => new(
        Found: false,
        ParseError: false,
        ErrorMessage: null,
        FilePath: path,
        Status: null,
        Events: [],
        Versions: [],
        Vision: null,
        Agents: null);

    private static CompanionIntelligenceSnapshot ErrorCompanion(string path, string message) => new(
        Found: true,
        ParseError: true,
        ErrorMessage: message,
        FilePath: path,
        Status: null,
        Events: [],
        Versions: [],
        Vision: null,
        Agents: null);

    private static bool TryGetProperty(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
            return true;
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? TryGetString(JsonElement obj, string name)
    {
        if (!TryGetProperty(obj, name, out var el))
            return null;
        return el.ValueKind == JsonValueKind.String ? el.GetString() : null;
    }

    private static string? NormalizeOptionalString(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static IReadOnlyList<string> ReadStringArray(JsonElement obj, string name)
    {
        if (!TryGetProperty(obj, name, out var el) || el.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                continue;
            var text = item.GetString()?.Trim();
            if (!string.IsNullOrWhiteSpace(text))
                list.Add(text);
        }
        return list;
    }

    private static int? TryGetInt(JsonElement obj, string name)
    {
        if (!TryGetProperty(obj, name, out var el))
            return null;
        return TryGetInt(el);
    }

    private static int? TryGetInt(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Number)
            return null;
        if (el.TryGetInt32(out var i))
            return i;
        if (el.TryGetDouble(out var d) && double.IsFinite(d) && d >= int.MinValue && d <= int.MaxValue)
            return (int)Math.Round(d);
        return null;
    }

    private static double? TryGetDouble(JsonElement obj, string name)
    {
        if (!TryGetProperty(obj, name, out var el) || el.ValueKind != JsonValueKind.Number)
            return null;
        return el.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "unknown error";
        var single = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length <= maxLength ? single : single[..maxLength] + "...";
    }
}
