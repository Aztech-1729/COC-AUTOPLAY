using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CocAutoplay.Core;

public sealed record BuilderBaseSnapshot(
    [property: JsonPropertyName("bh_level")] int? BhLevel = null,
    [property: JsonPropertyName("builders_free")] int? BuildersFree = null,
    [property: JsonPropertyName("builders_total")] int? BuildersTotal = null,
    [property: JsonPropertyName("lab_free")] int? LabFree = null,
    [property: JsonPropertyName("lab_total")] int? LabTotal = null,
    [property: JsonPropertyName("gold")] long? Gold = null,
    [property: JsonPropertyName("elixir")] long? Elixir = null,
    [property: JsonPropertyName("trophies")] int? Trophies = null,
    [property: JsonPropertyName("league")] string? League = null,
    [property: JsonPropertyName("star_bonus_earned")] int? StarBonusEarned = null,
    [property: JsonPropertyName("star_bonus_total")] int? StarBonusTotal = null,
    [property: JsonPropertyName("clock_tower_free")] bool? ClockTowerFree = null)
{
    [JsonIgnore]
    public bool HasAnyData =>
        BhLevel.HasValue ||
        BuildersFree.HasValue ||
        BuildersTotal.HasValue ||
        LabFree.HasValue ||
        LabTotal.HasValue ||
        Gold.HasValue ||
        Elixir.HasValue ||
        Trophies.HasValue ||
        !string.IsNullOrWhiteSpace(League) ||
        StarBonusEarned.HasValue ||
        StarBonusTotal.HasValue ||
        ClockTowerFree.HasValue;

    [JsonIgnore]
    public bool HasIdleBuilder => BuildersFree is > 0;
}

public sealed record HelperSnapshot(
    [property: JsonPropertyName("name")] string Name = "",
    [property: JsonPropertyName("status")] string Status = "",
    [property: JsonPropertyName("detail")] string? Detail = null);

public sealed record AccountAlert(
    [property: JsonPropertyName("severity")] string Severity = "info",
    [property: JsonPropertyName("title")] string Title = "",
    [property: JsonPropertyName("detail")] string? Detail = null);

public sealed record AccountExtras(
    [property: JsonPropertyName("updated_at")] string? UpdatedAt = null,
    [property: JsonPropertyName("source")] string? Source = null,
    [property: JsonPropertyName("player_tag")] string? PlayerTag = null,
    [property: JsonPropertyName("xp_level")] int? XpLevel = null,
    [property: JsonPropertyName("clan_name")] string? ClanName = null,
    [property: JsonPropertyName("war_stars")] int? WarStars = null,
    [property: JsonPropertyName("league")] string? League = null,
    [property: JsonPropertyName("gems")] int? Gems = null,
    [property: JsonPropertyName("raid_medals")] int? RaidMedals = null,
    [property: JsonPropertyName("league_medals")] int? LeagueMedals = null,
    [property: JsonPropertyName("ranked_medals")] int? RankedMedals = null,
    [property: JsonPropertyName("ranked_medals_cap")] int? RankedMedalsCap = null,
    [property: JsonPropertyName("fancy_currency")] int? FancyCurrency = null,
    [property: JsonPropertyName("fancy_currency_cap")] int? FancyCurrencyCap = null,
    [property: JsonPropertyName("shiny_ore")] int? ShinyOre = null,
    [property: JsonPropertyName("glowy_ore")] int? GlowyOre = null,
    [property: JsonPropertyName("starry_ore")] int? StarryOre = null,
    [property: JsonPropertyName("builder_base")] BuilderBaseSnapshot? BuilderBase = null,
    [property: JsonPropertyName("helpers")] IReadOnlyList<HelperSnapshot>? Helpers = null,
    [property: JsonPropertyName("alerts")] IReadOnlyList<AccountAlert>? Alerts = null,
    [property: JsonPropertyName("magic_items_full")] IReadOnlyList<string>? MagicItemsFull = null)
{
    [JsonIgnore]
    public IReadOnlyList<HelperSnapshot> EffectiveHelpers => Helpers ?? [];

    [JsonIgnore]
    public IReadOnlyList<AccountAlert> EffectiveAlerts => Alerts ?? [];

    [JsonIgnore]
    public IReadOnlyList<string> EffectiveMagicItemsFull => MagicItemsFull ?? [];

    [JsonIgnore]
    public bool HasAnyCurrenciesOrOres =>
        ShinyOre.HasValue ||
        GlowyOre.HasValue ||
        StarryOre.HasValue ||
        Gems.HasValue ||
        RaidMedals.HasValue ||
        LeagueMedals.HasValue ||
        RankedMedals.HasValue ||
        RankedMedalsCap.HasValue ||
        FancyCurrency.HasValue ||
        FancyCurrencyCap.HasValue;
}

public static class AccountExtrasReader
{
    public const string FileName = "extras.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false
    };

    public static AccountExtras? Load(string? instanceDir)
    {
        if (string.IsNullOrWhiteSpace(instanceDir))
            return null;

        try
        {
            var path = Path.Combine(instanceDir, FileName);
            if (!File.Exists(path))
                return null;

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length == 0)
                return null;

            using var doc = JsonDocument.Parse(fs);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            var parsed = doc.RootElement.Deserialize<AccountExtras>(JsonOptions);
            return parsed is null ? null : Sanitize(parsed);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static AccountExtras Sanitize(AccountExtras raw)
    {
        IReadOnlyList<HelperSnapshot>? helpers = null;
        if (raw.Helpers is { Count: > 0 })
        {
            var clean = new List<HelperSnapshot>(raw.Helpers.Count);
            foreach (var h in raw.Helpers)
            {
                if (h is not null && !string.IsNullOrWhiteSpace(h.Name))
                {
                    clean.Add(h with
                    {
                        Name = h.Name.Trim(),
                        Status = (h.Status ?? string.Empty).Trim(),
                        Detail = string.IsNullOrWhiteSpace(h.Detail) ? null : h.Detail.Trim()
                    });
                }
            }
            helpers = clean;
        }

        IReadOnlyList<AccountAlert>? alerts = null;
        if (raw.Alerts is { Count: > 0 })
        {
            var clean = new List<AccountAlert>(raw.Alerts.Count);
            foreach (var a in raw.Alerts)
            {
                if (a is not null && !string.IsNullOrWhiteSpace(a.Title))
                {
                    var sev = string.IsNullOrWhiteSpace(a.Severity) ? "info" : a.Severity.Trim();
                    clean.Add(a with
                    {
                        Severity = sev,
                        Title = a.Title.Trim(),
                        Detail = string.IsNullOrWhiteSpace(a.Detail) ? null : a.Detail.Trim()
                    });
                }
            }
            alerts = clean;
        }

        IReadOnlyList<string>? fullItems = null;
        if (raw.MagicItemsFull is { Count: > 0 })
        {
            var clean = new List<string>(raw.MagicItemsFull.Count);
            foreach (var item in raw.MagicItemsFull)
            {
                if (!string.IsNullOrWhiteSpace(item))
                    clean.Add(item.Trim());
            }
            fullItems = clean;
        }

        return raw with
        {
            Helpers = helpers,
            Alerts = alerts,
            MagicItemsFull = fullItems
        };
    }
}

public static class AccountExtrasFormatter
{
    public const string MissingPlaceholder = "—";

    public static string FormatCount(int? value) =>
        value.HasValue ? value.Value.ToString("N0", CultureInfo.InvariantCulture) : MissingPlaceholder;

    public static string FormatCount(long? value) =>
        value.HasValue ? value.Value.ToString("N0", CultureInfo.InvariantCulture) : MissingPlaceholder;

    public static string FormatRatio(int? current, int? cap)
    {
        if (!current.HasValue && !cap.HasValue)
            return MissingPlaceholder;
        if (!cap.HasValue || cap.Value <= 0)
            return FormatCount(current);
        return $"{FormatCount(current)} / {FormatCount(cap)}";
    }

    public static string FormatPair(int? free, int? total)
    {
        if (!free.HasValue && !total.HasValue)
            return MissingPlaceholder;
        if (!total.HasValue || total.Value <= 0)
            return free.HasValue ? free.Value.ToString(CultureInfo.InvariantCulture) : MissingPlaceholder;
        var left = free.HasValue ? free.Value.ToString(CultureInfo.InvariantCulture) : MissingPlaceholder;
        return $"{left}/{total.Value.ToString(CultureInfo.InvariantCulture)}";
    }

    public static string FormatSnapshotAge(string? updatedAt, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(updatedAt))
            return "Audit snapshot";

        if (!DateTimeOffset.TryParse(
                updatedAt.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            return "Audit snapshot";
        }

        var elapsed = nowUtc - parsed;
        if (elapsed < TimeSpan.FromMinutes(1))
            return "Audit <1m ago";
        if (elapsed < TimeSpan.FromHours(1))
            return $"Audit {Math.Floor(elapsed.TotalMinutes).ToString("0", CultureInfo.InvariantCulture)}m ago";
        if (elapsed < TimeSpan.FromDays(1))
            return $"Audit {elapsed.TotalHours.ToString("0.0", CultureInfo.InvariantCulture)}h ago";
        return $"Audit {Math.Floor(elapsed.TotalDays).ToString("0", CultureInfo.InvariantCulture)}d ago";
    }

    public static string NormalizeAlertSeverity(string? severity)
    {
        if (string.IsNullOrWhiteSpace(severity))
            return "INFO";

        return severity.Trim().ToUpperInvariant() switch
        {
            "ERROR" or "ERR" or "CRIT" or "CRITICAL" => "ERROR",
            "WARN" or "WARNING" => "WARN",
            "REWARD" or "FREE" or "BONUS" or "CLAIM" or "OK" or "SUCCESS" => "REWARD",
            _ => "INFO"
        };
    }

    public static string NormalizeHelperTone(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
            return "MUTED";

        var normalized = status.Trim().ToUpperInvariant();
        if (normalized.Contains("READY", StringComparison.Ordinal) ||
            normalized.Contains("FREE", StringComparison.Ordinal) ||
            normalized.Contains("IDLE", StringComparison.Ordinal) ||
            normalized.Contains("AVAIL", StringComparison.Ordinal))
        {
            return "READY";
        }

        if (normalized.Contains("BUSY", StringComparison.Ordinal) ||
            normalized.Contains("WORK", StringComparison.Ordinal) ||
            normalized.Contains("COOL", StringComparison.Ordinal) ||
            normalized.Contains("ACTIVE", StringComparison.Ordinal) ||
            normalized.Contains("USED", StringComparison.Ordinal))
        {
            return "BUSY";
        }

        return "MUTED";
    }
}
