using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tomlyn;
using Tomlyn.Model;

namespace CocAutoplay.Core;

public enum CocApiErrorKind
{
    None,
    MissingToken,
    InvalidTag,
    InvalidIp,
    Unauthorized,
    NotFound,
    RateLimited,
    Maintenance,
    NetworkError,
    Timeout,
    InvalidResponse,
    HttpError,
    PrivateWarLog
}

public sealed record CocApiConfig(
    bool Enabled = false,
    string Token = "",
    int PollMinutes = CocApiClient.DefaultPollMinutes,
    string BaseUrl = CocApiClient.DefaultBaseUrl,
    bool ClashKingEnabled = false)
{
    public string ResolveEffectiveToken(string? envTokenOverride = null)
    {
        var envVal = envTokenOverride ?? Environment.GetEnvironmentVariable(CocApiClient.TokenEnvVar);
        if (!string.IsNullOrWhiteSpace(envVal))
            return envVal.Trim();
        return string.IsNullOrWhiteSpace(Token) ? string.Empty : Token.Trim();
    }

    public bool IsTokenFromEnvironment(string? envTokenOverride = null)
    {
        var envVal = envTokenOverride ?? Environment.GetEnvironmentVariable(CocApiClient.TokenEnvVar);
        return !string.IsNullOrWhiteSpace(envVal);
    }

    public int EffectivePollMinutes => Math.Clamp(PollMinutes, 1, 60);

    public string EffectiveBaseUrl => CocApiClient.NormalizeBaseUrl(BaseUrl);

    public override string ToString() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"CocApiConfig(Enabled={Enabled}, PollMinutes={EffectivePollMinutes}, BaseUrl={EffectiveBaseUrl}, ClashKingEnabled={ClashKingEnabled}, Token={(string.IsNullOrWhiteSpace(Token) ? "(unset)" : "(set)")})");
}

public sealed record CocApiClanInfo(
    [property: JsonPropertyName("tag")] string Tag = "",
    [property: JsonPropertyName("name")] string Name = "",
    [property: JsonPropertyName("level")] int Level = 0,
    [property: JsonPropertyName("role")] string? Role = null,
    [property: JsonPropertyName("badge_url")] string? BadgeUrl = null);

public sealed record CocApiLeagueInfo(
    [property: JsonPropertyName("id")] int? Id = null,
    [property: JsonPropertyName("name")] string Name = "",
    [property: JsonPropertyName("icon_url")] string? IconUrl = null,
    [property: JsonPropertyName("is_league_tier")] bool IsLeagueTier = false);

public sealed record CocApiItemLevel(
    [property: JsonPropertyName("name")] string Name = "",
    [property: JsonPropertyName("level")] int Level = 0,
    [property: JsonPropertyName("max_level")] int MaxLevel = 0,
    [property: JsonPropertyName("village")] string Village = "home",
    [property: JsonPropertyName("super_troop_is_active")] bool SuperTroopIsActive = false);

public sealed record CocApiHeroInfo(
    [property: JsonPropertyName("name")] string Name = "",
    [property: JsonPropertyName("level")] int Level = 0,
    [property: JsonPropertyName("max_level")] int MaxLevel = 0,
    [property: JsonPropertyName("village")] string Village = "home",
    [property: JsonPropertyName("equipment")] IReadOnlyList<CocApiItemLevel>? Equipment = null)
{
    [JsonIgnore]
    public IReadOnlyList<CocApiItemLevel> EffectiveEquipment => Equipment ?? [];
}

public sealed record CocApiPlayerSnapshot(
    [property: JsonPropertyName("tag")] string Tag = "",
    [property: JsonPropertyName("name")] string Name = "",
    [property: JsonPropertyName("town_hall_level")] int TownHallLevel = 0,
    [property: JsonPropertyName("town_hall_weapon_level")] int? TownHallWeaponLevel = null,
    [property: JsonPropertyName("exp_level")] int ExpLevel = 0,
    [property: JsonPropertyName("trophies")] int Trophies = 0,
    [property: JsonPropertyName("best_trophies")] int BestTrophies = 0,
    [property: JsonPropertyName("war_stars")] int WarStars = 0,
    [property: JsonPropertyName("attack_wins")] int AttackWins = 0,
    [property: JsonPropertyName("defense_wins")] int DefenseWins = 0,
    [property: JsonPropertyName("donations")] int Donations = 0,
    [property: JsonPropertyName("donations_received")] int DonationsReceived = 0,
    [property: JsonPropertyName("clan_capital_contributions")] int ClanCapitalContributions = 0,
    [property: JsonPropertyName("builder_hall_level")] int? BuilderHallLevel = null,
    [property: JsonPropertyName("builder_base_trophies")] int? BuilderBaseTrophies = null,
    [property: JsonPropertyName("best_builder_base_trophies")] int? BestBuilderBaseTrophies = null,
    [property: JsonPropertyName("builder_base_league")] string? BuilderBaseLeague = null,
    [property: JsonPropertyName("role")] string? Role = null,
    [property: JsonPropertyName("war_preference")] string? WarPreference = null,
    [property: JsonPropertyName("clan")] CocApiClanInfo? Clan = null,
    [property: JsonPropertyName("league")] CocApiLeagueInfo? League = null,
    [property: JsonPropertyName("heroes")] IReadOnlyList<CocApiHeroInfo>? Heroes = null,
    [property: JsonPropertyName("hero_equipment")] IReadOnlyList<CocApiItemLevel>? HeroEquipment = null,
    [property: JsonPropertyName("troops")] IReadOnlyList<CocApiItemLevel>? Troops = null,
    [property: JsonPropertyName("spells")] IReadOnlyList<CocApiItemLevel>? Spells = null,
    [property: JsonPropertyName("siege_machines")] IReadOnlyList<CocApiItemLevel>? SiegeMachines = null,
    [property: JsonPropertyName("pets")] IReadOnlyList<CocApiItemLevel>? Pets = null,
    [property: JsonPropertyName("builder_troops")] IReadOnlyList<CocApiItemLevel>? BuilderTroops = null,
    [property: JsonPropertyName("fetched_at")] DateTimeOffset FetchedAtUtc = default,
    [property: JsonPropertyName("source")] string Source = CocApiClient.OfficialSource)
{
    [JsonIgnore]
    public IReadOnlyList<CocApiHeroInfo> EffectiveHeroes => Heroes ?? [];

    [JsonIgnore]
    public IReadOnlyList<CocApiItemLevel> EffectiveHeroEquipment => HeroEquipment ?? [];

    [JsonIgnore]
    public IReadOnlyList<CocApiItemLevel> EffectiveTroops => Troops ?? [];

    [JsonIgnore]
    public IReadOnlyList<CocApiItemLevel> EffectiveSpells => Spells ?? [];

    [JsonIgnore]
    public IReadOnlyList<CocApiItemLevel> EffectiveSiegeMachines => SiegeMachines ?? [];

    [JsonIgnore]
    public IReadOnlyList<CocApiItemLevel> EffectivePets => Pets ?? [];

    [JsonIgnore]
    public IReadOnlyList<CocApiItemLevel> EffectiveBuilderTroops => BuilderTroops ?? [];
}

public sealed record CocApiResult(
    bool Success,
    CocApiPlayerSnapshot? Player,
    int? StatusCode,
    CocApiErrorKind ErrorKind,
    string Message,
    bool FromCache = false);

public sealed record CocApiWarClanSummary(
    [property: JsonPropertyName("tag")] string Tag = "",
    [property: JsonPropertyName("name")] string Name = "",
    [property: JsonPropertyName("clan_level")] int ClanLevel = 0,
    [property: JsonPropertyName("stars")] int Stars = 0,
    [property: JsonPropertyName("destruction_percentage")] double DestructionPercentage = 0.0,
    [property: JsonPropertyName("attacks")] int Attacks = 0);

public sealed record CocApiCurrentWarSnapshot(
    [property: JsonPropertyName("state")] string State = "unknown",
    [property: JsonPropertyName("team_size")] int TeamSize = 0,
    [property: JsonPropertyName("attacks_per_member")] int AttacksPerMember = 0,
    [property: JsonPropertyName("preparation_start_time")] DateTimeOffset? PreparationStartTimeUtc = null,
    [property: JsonPropertyName("start_time")] DateTimeOffset? StartTimeUtc = null,
    [property: JsonPropertyName("end_time")] DateTimeOffset? EndTimeUtc = null,
    [property: JsonPropertyName("clan")] CocApiWarClanSummary? Clan = null,
    [property: JsonPropertyName("opponent")] CocApiWarClanSummary? Opponent = null,
    [property: JsonPropertyName("war_log_private")] bool WarLogPrivate = false,
    [property: JsonPropertyName("status_message")] string? StatusMessage = null,
    [property: JsonPropertyName("fetched_at")] DateTimeOffset FetchedAtUtc = default);

public sealed record CocApiCapitalMemberProgress(
    [property: JsonPropertyName("tag")] string Tag = "",
    [property: JsonPropertyName("name")] string Name = "",
    [property: JsonPropertyName("attacks")] int Attacks = 0,
    [property: JsonPropertyName("attack_limit")] int AttackLimit = 0,
    [property: JsonPropertyName("bonus_attack_limit")] int BonusAttackLimit = 0,
    [property: JsonPropertyName("capital_resources_looted")] int CapitalResourcesLooted = 0)
{
    [JsonIgnore]
    public int TotalAttackLimit => Math.Max(0, AttackLimit) + Math.Max(0, BonusAttackLimit);
}

public sealed record CocApiCapitalRaidSeasonSnapshot(
    [property: JsonPropertyName("state")] string State = "unknown",
    [property: JsonPropertyName("start_time")] DateTimeOffset? StartTimeUtc = null,
    [property: JsonPropertyName("end_time")] DateTimeOffset? EndTimeUtc = null,
    [property: JsonPropertyName("capital_total_loot")] int CapitalTotalLoot = 0,
    [property: JsonPropertyName("raids_completed")] int RaidsCompleted = 0,
    [property: JsonPropertyName("total_attacks")] int TotalAttacks = 0,
    [property: JsonPropertyName("enemy_districts_destroyed")] int EnemyDistrictsDestroyed = 0,
    [property: JsonPropertyName("offensive_reward")] int OffensiveReward = 0,
    [property: JsonPropertyName("defensive_reward")] int DefensiveReward = 0,
    [property: JsonPropertyName("player_progress")] CocApiCapitalMemberProgress? PlayerProgress = null,
    [property: JsonPropertyName("fetched_at")] DateTimeOffset FetchedAtUtc = default);

public sealed record ClashKingWarStats(
    [property: JsonPropertyName("player_tag")] string PlayerTag = "",
    [property: JsonPropertyName("wars_tracked")] int WarsTracked = 0,
    [property: JsonPropertyName("total_attacks")] int TotalAttacks = 0,
    [property: JsonPropertyName("three_stars")] int ThreeStars = 0,
    [property: JsonPropertyName("total_stars")] int TotalStars = 0,
    [property: JsonPropertyName("avg_stars")] double AvgStars = 0.0,
    [property: JsonPropertyName("avg_destruction")] double AvgDestruction = 0.0,
    [property: JsonPropertyName("three_star_rate")] double ThreeStarRate = 0.0,
    [property: JsonPropertyName("total_defenses")] int TotalDefenses = 0,
    [property: JsonPropertyName("avg_defense_stars")] double AvgDefenseStars = 0.0,
    [property: JsonPropertyName("fetched_at")] DateTimeOffset FetchedAtUtc = default,
    [property: JsonPropertyName("source")] string Source = ClashKingClient.SourceName);

public sealed record ClashKingWarStatsResult(
    bool Success,
    ClashKingWarStats? Stats,
    int? StatusCode,
    CocApiErrorKind ErrorKind,
    string Message);

public sealed record CocApiWarCache(
    [property: JsonPropertyName("clan_tag")] string ClanTag = "",
    [property: JsonPropertyName("clan_name")] string ClanName = "",
    [property: JsonPropertyName("player_tag")] string PlayerTag = "",
    [property: JsonPropertyName("current_war")] CocApiCurrentWarSnapshot? CurrentWar = null,
    [property: JsonPropertyName("capital_raid")] CocApiCapitalRaidSeasonSnapshot? CapitalRaid = null,
    [property: JsonPropertyName("clashking_war_stats")] ClashKingWarStats? ClashKingWarStats = null,
    [property: JsonPropertyName("fetched_at")] DateTimeOffset FetchedAtUtc = default,
    [property: JsonPropertyName("source")] string Source = CocApiClient.OfficialSource)
{
    [JsonIgnore]
    public bool HasAnyWarOrRaid => CurrentWar is not null || CapitalRaid is not null || ClashKingWarStats is not null;
}

public sealed record CocApiCurrentWarResult(
    bool Success,
    CocApiCurrentWarSnapshot? War,
    int? StatusCode,
    CocApiErrorKind ErrorKind,
    string Message,
    bool IsPrivateWarLog = false);

public sealed record CocApiCapitalRaidResult(
    bool Success,
    CocApiCapitalRaidSeasonSnapshot? RaidSeason,
    int? StatusCode,
    CocApiErrorKind ErrorKind,
    string Message);

/// <summary>
/// Read-only client for the Official Clash of Clans Developer API
/// (<c>GET /v1/players/%23TAG</c>, <c>/clans/%23CLANTAG/currentwar</c>,
/// <c>/clans/%23CLANTAG/capitalraidseasons?limit=1</c>, plus optional static-IP proxy via <c>base_url</c>).
/// Requires zero emulator RAM, honors <c>COC_API_TOKEN</c> over gitignored <c>coc_api.toml</c>,
/// disables HTTP redirects so Bearer tokens cannot leak, and never throws on API/network errors.
/// </summary>
public sealed class CocApiClient : IDisposable
{
    public const string DefaultBaseUrl = "https://api.clashofclans.com/v1";
    public const string ConfigFileName = "coc_api.toml";
    public const string CacheFileName = "coc_api_cache.json";
    public const string WarCacheFileName = "coc_api_war_cache.json";
    public const string TokenEnvVar = "COC_API_TOKEN";
    public const string OfficialSource = "official_api";
    public const int DefaultPollMinutes = 5;
    public const int MaxBackoffMinutes = 60;
    public const double DefaultTimeoutSeconds = 12.0;
    public const int MaxResponseBytes = 2_000_000;

    private static readonly HashSet<string> SiegeMachineNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Wall Wrecker",
        "Battle Blimp",
        "Stone Slammer",
        "Siege Barracks",
        "Log Launcher",
        "Flame Flinger",
        "Battle Drill",
        "Troop Launcher",
        "Sky Wagon",
    };

    private static readonly HashSet<string> PetNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "L.A.S.S.I",
        "Mighty Yak",
        "Electro Owl",
        "Unicorn",
        "Phoenix",
        "Poison Lizard",
        "Diggy",
        "Frosty",
        "Spirit Fox",
        "Angry Jelly",
        "Sneezy",
        "Greedy Raven",
    };

    private static readonly JsonSerializerOptions CacheJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _token;
    private readonly string _baseUrl;
    private bool _disposed;

    public string BaseUrl => _baseUrl;
    public bool HasToken => !string.IsNullOrWhiteSpace(_token);

    public CocApiClient(
        HttpClient httpClient,
        string? token = null,
        string? baseUrl = null,
        bool ownsHttpClient = false)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
        _ownsHttpClient = ownsHttpClient;
        _token = string.IsNullOrWhiteSpace(token) ? string.Empty : token.Trim();
        _baseUrl = NormalizeBaseUrl(baseUrl);
    }

    public CocApiClient(
        CocApiConfig config,
        HttpMessageHandler? handler = null,
        string? envTokenOverride = null,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        _token = config.ResolveEffectiveToken(envTokenOverride);
        _baseUrl = config.EffectiveBaseUrl;

        var effectiveHandler = handler ?? CreateDefaultHandler();
        _httpClient = new HttpClient(effectiveHandler, disposeHandler: handler is null)
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(DefaultTimeoutSeconds)
        };
        _ownsHttpClient = true;
    }

    /// <summary>
    /// Creates an <see cref="HttpClientHandler"/> with redirects disabled so Bearer
    /// credentials cannot leak across redirect targets.
    /// </summary>
    public static HttpClientHandler CreateDefaultHandler() => new()
    {
        AllowAutoRedirect = false
    };

    public static string NormalizeBaseUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return DefaultBaseUrl;

        var trimmed = rawUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return DefaultBaseUrl;

        if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase))
        {
            return DefaultBaseUrl;
        }

        if (string.IsNullOrWhiteSpace(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo))
            return DefaultBaseUrl;

        return trimmed;
    }

    public static string NormalizePlayerTag(string? rawTag)
    {
        if (string.IsNullOrWhiteSpace(rawTag))
            return string.Empty;

        var sb = new StringBuilder(rawTag.Length + 1);
        foreach (var ch in rawTag)
        {
            if (char.IsWhiteSpace(ch))
                continue;
            sb.Append(char.ToUpperInvariant(ch));
        }

        var compact = sb.ToString();
        if (compact.Length == 0)
            return string.Empty;

        if (!compact.StartsWith('#'))
            compact = "#" + compact;

        if (compact.Length < 2)
            return string.Empty;

        for (var i = 1; i < compact.Length; i++)
        {
            var c = compact[i];
            if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z')))
                return string.Empty;
        }

        return compact;
    }

    public static string EncodePlayerTag(string normalizedTag) => Uri.EscapeDataString(normalizedTag);

    public static Uri BuildPlayerUri(string baseUrl, string rawTag)
    {
        var normalized = NormalizePlayerTag(rawTag);
        if (string.IsNullOrEmpty(normalized))
            throw new ArgumentException("Invalid Clash of Clans player tag.", nameof(rawTag));

        var cleanBase = NormalizeBaseUrl(baseUrl);
        return new Uri($"{cleanBase}/players/{EncodePlayerTag(normalized)}", UriKind.Absolute);
    }

    public static Uri BuildCurrentWarUri(string baseUrl, string rawClanTag)
    {
        var normalized = NormalizePlayerTag(rawClanTag);
        if (string.IsNullOrEmpty(normalized))
            throw new ArgumentException("Invalid Clash of Clans clan tag.", nameof(rawClanTag));

        var cleanBase = NormalizeBaseUrl(baseUrl);
        return new Uri($"{cleanBase}/clans/{EncodePlayerTag(normalized)}/currentwar", UriKind.Absolute);
    }

    public static Uri BuildCapitalRaidSeasonsUri(string baseUrl, string rawClanTag, int limit = 1)
    {
        var normalized = NormalizePlayerTag(rawClanTag);
        if (string.IsNullOrEmpty(normalized))
            throw new ArgumentException("Invalid Clash of Clans clan tag.", nameof(rawClanTag));

        var clampedLimit = Math.Clamp(limit, 1, 10);
        var cleanBase = NormalizeBaseUrl(baseUrl);
        return new Uri(
            string.Create(
                CultureInfo.InvariantCulture,
                $"{cleanBase}/clans/{EncodePlayerTag(normalized)}/capitalraidseasons?limit={clampedLimit}"),
            UriKind.Absolute);
    }

    /// <summary>
    /// Computes the next background auto-poll delay using exponential backoff on failures,
    /// capped at <see cref="MaxBackoffMinutes"/> minutes.
    /// </summary>
    public static TimeSpan ComputeNextPollDelay(int basePollMinutes, int consecutiveFailures)
    {
        var clampedBase = Math.Clamp(basePollMinutes, 1, 60);
        if (consecutiveFailures <= 0)
            return TimeSpan.FromMinutes(clampedBase);

        var exponent = Math.Min(consecutiveFailures, 6);
        var scaledMinutes = clampedBase * Math.Pow(2.0, exponent);
        return TimeSpan.FromMinutes(Math.Min(scaledMinutes, MaxBackoffMinutes));
    }

    public static bool IsRetryableError(CocApiErrorKind kind) =>
        kind is CocApiErrorKind.RateLimited
            or CocApiErrorKind.Maintenance
            or CocApiErrorKind.NetworkError
            or CocApiErrorKind.Timeout;

    public static string FormatCountdownShort(TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero)
            return "0m 0s";
        var totalSeconds = (int)Math.Ceiling(remaining.TotalSeconds);
        var hours = totalSeconds / 3600;
        var mins = (totalSeconds % 3600) / 60;
        var secs = totalSeconds % 60;
        if (hours > 0)
            return string.Create(CultureInfo.InvariantCulture, $"{hours}h {mins}m");
        return string.Create(CultureInfo.InvariantCulture, $"{mins}m {secs}s");
    }

    public static bool IsSiegeMachineName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && SiegeMachineNames.Contains(name.Trim());

    public static bool IsPetName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && PetNames.Contains(name.Trim());

    public async Task<CocApiResult> GetPlayerAsync(string? rawTag, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrWhiteSpace(_token))
        {
            return new CocApiResult(
                Success: false,
                Player: null,
                StatusCode: null,
                ErrorKind: CocApiErrorKind.MissingToken,
                Message: "API token not configured. Set COC_API_TOKEN or save a key from developer.clashofclans.com.");
        }

        if (ContainsControlChars(_token))
        {
            return new CocApiResult(
                Success: false,
                Player: null,
                StatusCode: null,
                ErrorKind: CocApiErrorKind.Unauthorized,
                Message: "API token contains invalid newline/control characters.");
        }

        var tag = NormalizePlayerTag(rawTag);
        if (string.IsNullOrEmpty(tag))
        {
            return new CocApiResult(
                Success: false,
                Player: null,
                StatusCode: null,
                ErrorKind: CocApiErrorKind.InvalidTag,
                Message: "Player tag is missing or invalid (expected format like #ABC12345).");
        }

        var endpoint = BuildPlayerUri(_baseUrl, tag);
        var (ok, body, statusCode, errorKind, errorMessage) =
            await SendGetJsonAsync(endpoint, tag, isClanEndpoint: false, isCurrentWarEndpoint: false, cancellationToken)
                .ConfigureAwait(false);
        if (!ok)
        {
            return new CocApiResult(
                Success: false,
                Player: null,
                StatusCode: statusCode,
                ErrorKind: errorKind,
                Message: errorMessage);
        }

        try
        {
            var snapshot = ParsePlayerJson(body, DateTimeOffset.UtcNow);
            if (snapshot is null)
            {
                return new CocApiResult(
                    Success: false,
                    Player: null,
                    StatusCode: statusCode,
                    ErrorKind: CocApiErrorKind.InvalidResponse,
                    Message: "Invalid player JSON payload from Clash of Clans API.");
            }

            return new CocApiResult(
                Success: true,
                Player: snapshot,
                StatusCode: statusCode,
                ErrorKind: CocApiErrorKind.None,
                Message: string.Create(
                    CultureInfo.InvariantCulture,
                    $"Synced {snapshot.Tag} (TH{snapshot.TownHallLevel})"));
        }
        catch (JsonException ex)
        {
            return new CocApiResult(
                Success: false,
                Player: null,
                StatusCode: statusCode,
                ErrorKind: CocApiErrorKind.InvalidResponse,
                Message: $"Malformed player JSON ({ex.Message}).");
        }
    }

    public async Task<CocApiCurrentWarResult> GetCurrentWarAsync(
        string? rawClanTag,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var clanTag = NormalizePlayerTag(rawClanTag);
        if (string.IsNullOrWhiteSpace(_token))
        {
            return new CocApiCurrentWarResult(
                false, null, null, CocApiErrorKind.MissingToken,
                "API token not configured. Set COC_API_TOKEN or save a key from developer.clashofclans.com.");
        }
        if (ContainsControlChars(_token))
        {
            return new CocApiCurrentWarResult(
                false, null, null, CocApiErrorKind.Unauthorized,
                "API token contains invalid newline/control characters.");
        }
        if (string.IsNullOrEmpty(clanTag))
        {
            return new CocApiCurrentWarResult(
                false, null, null, CocApiErrorKind.InvalidTag,
                "Clan tag is missing or invalid (expected format like #CLAN999).");
        }

        var endpoint = BuildCurrentWarUri(_baseUrl, clanTag);
        var (ok, body, statusCode, errorKind, errorMessage) =
            await SendGetJsonAsync(endpoint, clanTag, isClanEndpoint: true, isCurrentWarEndpoint: true, cancellationToken)
                .ConfigureAwait(false);

        if (!ok)
        {
            if (statusCode == 403 && errorKind == CocApiErrorKind.PrivateWarLog)
            {
                var priv = new CocApiCurrentWarSnapshot(
                    State: "privateWarLog",
                    WarLogPrivate: true,
                    StatusMessage: "War log private",
                    FetchedAtUtc: DateTimeOffset.UtcNow);
                return new CocApiCurrentWarResult(
                    Success: false,
                    War: priv,
                    StatusCode: 403,
                    ErrorKind: CocApiErrorKind.PrivateWarLog,
                    Message: "War log private",
                    IsPrivateWarLog: true);
            }

            return new CocApiCurrentWarResult(false, null, statusCode, errorKind, errorMessage);
        }

        try
        {
            var war = ParseCurrentWarJson(body, DateTimeOffset.UtcNow);
            if (war is null)
            {
                return new CocApiCurrentWarResult(
                    false, null, statusCode, CocApiErrorKind.InvalidResponse,
                    "Invalid currentwar JSON payload from Clash of Clans API.");
            }

            return new CocApiCurrentWarResult(
                Success: true,
                War: war,
                StatusCode: statusCode,
                ErrorKind: CocApiErrorKind.None,
                Message: $"War state: {war.State}");
        }
        catch (JsonException ex)
        {
            return new CocApiCurrentWarResult(
                false, null, statusCode, CocApiErrorKind.InvalidResponse,
                $"Malformed currentwar JSON ({ex.Message}).");
        }
    }

    public async Task<CocApiCapitalRaidResult> GetCapitalRaidSeasonsAsync(
        string? rawClanTag,
        string? rawPlayerTag = null,
        int limit = 1,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var clanTag = NormalizePlayerTag(rawClanTag);
        if (string.IsNullOrWhiteSpace(_token))
        {
            return new CocApiCapitalRaidResult(
                false, null, null, CocApiErrorKind.MissingToken,
                "API token not configured. Set COC_API_TOKEN or save a key from developer.clashofclans.com.");
        }
        if (ContainsControlChars(_token))
        {
            return new CocApiCapitalRaidResult(
                false, null, null, CocApiErrorKind.Unauthorized,
                "API token contains invalid newline/control characters.");
        }
        if (string.IsNullOrEmpty(clanTag))
        {
            return new CocApiCapitalRaidResult(
                false, null, null, CocApiErrorKind.InvalidTag,
                "Clan tag is missing or invalid (expected format like #CLAN999).");
        }

        var endpoint = BuildCapitalRaidSeasonsUri(_baseUrl, clanTag, limit);
        var (ok, body, statusCode, errorKind, errorMessage) =
            await SendGetJsonAsync(endpoint, clanTag, isClanEndpoint: true, isCurrentWarEndpoint: false, cancellationToken)
                .ConfigureAwait(false);

        if (!ok)
            return new CocApiCapitalRaidResult(false, null, statusCode, errorKind, errorMessage);

        try
        {
            var raid = ParseCapitalRaidSeasonJson(body, rawPlayerTag, DateTimeOffset.UtcNow);
            if (raid is null)
            {
                return new CocApiCapitalRaidResult(
                    false, null, statusCode, CocApiErrorKind.InvalidResponse,
                    "No capital raid season data returned by Clash of Clans API.");
            }

            return new CocApiCapitalRaidResult(
                Success: true,
                RaidSeason: raid,
                StatusCode: statusCode,
                ErrorKind: CocApiErrorKind.None,
                Message: $"Capital raid: {raid.State}");
        }
        catch (JsonException ex)
        {
            return new CocApiCapitalRaidResult(
                false, null, statusCode, CocApiErrorKind.InvalidResponse,
                $"Malformed capitalraidseasons JSON ({ex.Message}).");
        }
    }

    private async Task<(bool Ok, string Body, int? StatusCode, CocApiErrorKind ErrorKind, string Message)> SendGetJsonAsync(
        Uri endpoint,
        string tagLabel,
        bool isClanEndpoint,
        bool isCurrentWarEndpoint,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        HttpResponseMessage response;
        try
        {
            response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            return (false, string.Empty, null, CocApiErrorKind.Timeout,
                "API request timed out; keeping cached data.");
        }
        catch (HttpRequestException ex)
        {
            var safe = SanitizeMessage(ex.Message, _token);
            return (false, string.Empty, null, CocApiErrorKind.NetworkError,
                string.IsNullOrWhiteSpace(safe)
                    ? "Network error reaching Clash of Clans API; keeping cached data."
                    : $"Network error: {safe}; keeping cached data.");
        }
        catch (Exception ex)
        {
            var safe = SanitizeMessage(ex.Message, _token);
            return (false, string.Empty, null, CocApiErrorKind.NetworkError,
                $"API request failed ({ex.GetType().Name}): {safe}");
        }

        using (response)
        {
            var code = (int)response.StatusCode;
            string body;
            try
            {
                body = await ReadBoundedStringAsync(response.Content, MaxResponseBytes, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return (false, string.Empty, code, CocApiErrorKind.InvalidResponse,
                    $"Failed reading API response ({ex.GetType().Name}).");
            }

            if (code is >= 300 and <= 399)
            {
                return (false, string.Empty, code, CocApiErrorKind.HttpError,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"HTTP {code} redirect refused (Bearer token protection). Check base_url."));
            }

            if (!response.IsSuccessStatusCode)
            {
                var mapped = MapHttpError(code, tagLabel, body, _token, isClanEndpoint, isCurrentWarEndpoint);
                return (false, string.Empty, mapped.StatusCode, mapped.ErrorKind, mapped.Message);
            }

            return (true, body, code, CocApiErrorKind.None, string.Empty);
        }
    }

    public static CocApiPlayerSnapshot? ParsePlayerJson(string json, DateTimeOffset? fetchedAtUtc = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        var rawTag = ReadString(root, "tag");
        var th = ReadInt(root, "townHallLevel");
        if (string.IsNullOrWhiteSpace(rawTag) || th <= 0)
            return null;

        var tag = NormalizePlayerTag(rawTag);
        if (string.IsNullOrEmpty(tag))
            tag = rawTag.Trim();

        var role = ReadOptionalString(root, "role");

        CocApiClanInfo? clan = null;
        if (root.TryGetProperty("clan", out var clanEl) && clanEl.ValueKind == JsonValueKind.Object)
        {
            var clanName = ReadString(clanEl, "name");
            var clanTag = ReadString(clanEl, "tag");
            var clanLevel = ReadInt(clanEl, "clanLevel");
            string? badgeUrl = null;
            if (clanEl.TryGetProperty("badgeUrls", out var badges) && badges.ValueKind == JsonValueKind.Object)
            {
                badgeUrl = ReadOptionalString(badges, "medium")
                           ?? ReadOptionalString(badges, "small")
                           ?? ReadOptionalString(badges, "large");
            }

            if (!string.IsNullOrWhiteSpace(clanName) || !string.IsNullOrWhiteSpace(clanTag))
            {
                clan = new CocApiClanInfo(
                    Tag: string.IsNullOrWhiteSpace(clanTag) ? string.Empty : NormalizePlayerTag(clanTag),
                    Name: clanName,
                    Level: clanLevel,
                    Role: role,
                    BadgeUrl: badgeUrl);
            }
        }

        // Oct 2025 Ranked Battles update introduced leagueTier alongside/replacing legacy league.
        CocApiLeagueInfo? league = ParseLeagueObject(root, "leagueTier", isLeagueTier: true)
                                   ?? ParseLeagueObject(root, "league", isLeagueTier: false);

        string? builderBaseLeague = null;
        if (root.TryGetProperty("builderBaseLeague", out var bbLeagueEl) && bbLeagueEl.ValueKind == JsonValueKind.Object)
            builderBaseLeague = ReadOptionalString(bbLeagueEl, "name");

        var heroes = ParseHeroes(root);
        var heroEquipment = ParseItems(root, "heroEquipment");
        var spells = ParseItems(root, "spells");

        // Raw official API returns pets, sieges, and Builder Base troops inside troops[].
        var normalTroops = new List<CocApiItemLevel>();
        var sieges = new List<CocApiItemLevel>();
        var pets = new List<CocApiItemLevel>();
        var builderTroops = new List<CocApiItemLevel>();

        var seenSieges = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenPets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in ParseItems(root, "troops"))
        {
            if (string.Equals(item.Village, "builderBase", StringComparison.OrdinalIgnoreCase))
            {
                builderTroops.Add(item);
            }
            else if (IsSiegeMachineName(item.Name))
            {
                if (seenSieges.Add(item.Name))
                    sieges.Add(item);
            }
            else if (IsPetName(item.Name))
            {
                if (seenPets.Add(item.Name))
                    pets.Add(item);
            }
            else
            {
                normalTroops.Add(item);
            }
        }

        // Optional fallback if a wrapped payload supplies top-level siegeMachines / heroPets arrays.
        foreach (var siege in ParseItems(root, "siegeMachines"))
        {
            if (seenSieges.Add(siege.Name))
                sieges.Add(siege);
        }

        foreach (var pet in ParseItems(root, "heroPets"))
        {
            if (seenPets.Add(pet.Name))
                pets.Add(pet);
        }

        return new CocApiPlayerSnapshot(
            Tag: tag,
            Name: ReadString(root, "name"),
            TownHallLevel: th,
            TownHallWeaponLevel: ReadOptionalInt(root, "townHallWeaponLevel"),
            ExpLevel: ReadInt(root, "expLevel"),
            Trophies: ReadInt(root, "trophies"),
            BestTrophies: ReadInt(root, "bestTrophies"),
            WarStars: ReadInt(root, "warStars"),
            AttackWins: ReadInt(root, "attackWins"),
            DefenseWins: ReadInt(root, "defenseWins"),
            Donations: ReadInt(root, "donations"),
            DonationsReceived: ReadInt(root, "donationsReceived"),
            ClanCapitalContributions: ReadInt(root, "clanCapitalContributions"),
            BuilderHallLevel: ReadOptionalInt(root, "builderHallLevel"),
            BuilderBaseTrophies: ReadOptionalInt(root, "builderBaseTrophies"),
            BestBuilderBaseTrophies: ReadOptionalInt(root, "bestBuilderBaseTrophies"),
            BuilderBaseLeague: builderBaseLeague,
            Role: role,
            WarPreference: ReadOptionalString(root, "warPreference"),
            Clan: clan,
            League: league,
            Heroes: heroes,
            HeroEquipment: heroEquipment,
            Troops: normalTroops,
            Spells: spells,
            SiegeMachines: sieges,
            Pets: pets,
            BuilderTroops: builderTroops,
            FetchedAtUtc: fetchedAtUtc ?? DateTimeOffset.UtcNow,
            Source: OfficialSource);
    }

    public static CocApiCurrentWarSnapshot? ParseCurrentWarJson(string json, DateTimeOffset? fetchedAtUtc = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        var state = ReadString(root, "state");
        if (string.IsNullOrWhiteSpace(state))
            return null;

        return new CocApiCurrentWarSnapshot(
            State: state,
            TeamSize: ReadInt(root, "teamSize"),
            AttacksPerMember: ReadInt(root, "attacksPerMember"),
            PreparationStartTimeUtc: ParseCocTimestamp(ReadOptionalString(root, "preparationStartTime")),
            StartTimeUtc: ParseCocTimestamp(ReadOptionalString(root, "startTime")),
            EndTimeUtc: ParseCocTimestamp(ReadOptionalString(root, "endTime")),
            Clan: ParseWarClan(root, "clan"),
            Opponent: ParseWarClan(root, "opponent"),
            WarLogPrivate: false,
            StatusMessage: null,
            FetchedAtUtc: fetchedAtUtc ?? DateTimeOffset.UtcNow);
    }

    public static CocApiCapitalRaidSeasonSnapshot? ParseCapitalRaidSeasonJson(
        string json,
        string? playerTag = null,
        DateTimeOffset? fetchedAtUtc = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        var targetEl = root;
        if (root.TryGetProperty("items", out var itemsEl))
        {
            if (itemsEl.ValueKind != JsonValueKind.Array || itemsEl.GetArrayLength() == 0)
                return null;
            targetEl = itemsEl[0];
        }

        if (targetEl.ValueKind != JsonValueKind.Object)
            return null;

        var state = ReadString(targetEl, "state", "unknown");
        var normalizedPlayer = NormalizePlayerTag(playerTag);
        CocApiCapitalMemberProgress? playerProgress = null;

        if (!string.IsNullOrEmpty(normalizedPlayer) &&
            targetEl.TryGetProperty("members", out var membersEl) &&
            membersEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var member in membersEl.EnumerateArray())
            {
                if (member.ValueKind != JsonValueKind.Object)
                    continue;
                var memberTag = NormalizePlayerTag(ReadString(member, "tag"));
                if (!string.Equals(memberTag, normalizedPlayer, StringComparison.Ordinal))
                    continue;

                playerProgress = new CocApiCapitalMemberProgress(
                    Tag: memberTag,
                    Name: ReadString(member, "name"),
                    Attacks: ReadInt(member, "attacks"),
                    AttackLimit: ReadInt(member, "attackLimit"),
                    BonusAttackLimit: ReadInt(member, "bonusAttackLimit"),
                    CapitalResourcesLooted: ReadInt(member, "capitalResourcesLooted"));
                break;
            }
        }

        return new CocApiCapitalRaidSeasonSnapshot(
            State: state,
            StartTimeUtc: ParseCocTimestamp(ReadOptionalString(targetEl, "startTime")),
            EndTimeUtc: ParseCocTimestamp(ReadOptionalString(targetEl, "endTime")),
            CapitalTotalLoot: ReadInt(targetEl, "capitalTotalLoot"),
            RaidsCompleted: ReadInt(targetEl, "raidsCompleted"),
            TotalAttacks: ReadInt(targetEl, "totalAttacks"),
            EnemyDistrictsDestroyed: ReadInt(targetEl, "enemyDistrictsDestroyed"),
            OffensiveReward: ReadInt(targetEl, "offensiveReward"),
            DefensiveReward: ReadInt(targetEl, "defensiveReward"),
            PlayerProgress: playerProgress,
            FetchedAtUtc: fetchedAtUtc ?? DateTimeOffset.UtcNow);
    }

    public static DateTimeOffset? ParseCocTimestamp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        string[] cocFormats =
        [
            "yyyyMMdd'T'HHmmss.fff'Z'",
            "yyyyMMdd'T'HHmmss'Z'"
        ];
        if (DateTimeOffset.TryParseExact(
                trimmed,
                cocFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var exact))
        {
            return exact;
        }

        if (DateTimeOffset.TryParse(
                trimmed,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var general))
        {
            return general;
        }

        return null;
    }

    /// <summary>
    /// Overlays live API identity/clan/league/XP/war-stars/builder-base stats onto an
    /// existing <see cref="AccountExtras"/> snapshot in memory without erasing cached
    /// Gems, Ores, Raid/CWL Medals, BuildersFree, BB storages, helpers, alerts, or magic items.
    /// Clears stale <see cref="AccountExtras.League"/> when the API omits both <c>leagueTier</c> and <c>league</c>.
    /// </summary>
    public static AccountExtras MergeOntoExtras(AccountExtras? existing, CocApiPlayerSnapshot? api)
    {
        if (api is null)
            return existing ?? new AccountExtras();

        var existingBb = existing?.BuilderBase;
        BuilderBaseSnapshot? mergedBb = existingBb;
        if (api.BuilderHallLevel is > 0 || api.BuilderBaseTrophies.HasValue || !string.IsNullOrWhiteSpace(api.BuilderBaseLeague))
        {
            mergedBb = (existingBb ?? new BuilderBaseSnapshot()) with
            {
                BhLevel = api.BuilderHallLevel is > 0 ? api.BuilderHallLevel : existingBb?.BhLevel,
                Trophies = api.BuilderBaseTrophies ?? existingBb?.Trophies,
                League = !string.IsNullOrWhiteSpace(api.BuilderBaseLeague) ? api.BuilderBaseLeague : existingBb?.League
            };
        }

        var clanName = api.Clan is not null ? api.Clan.Name : string.Empty;
        var leagueName = api.League is not null && !string.IsNullOrWhiteSpace(api.League.Name)
            ? api.League.Name.Trim()
            : null;

        return (existing ?? new AccountExtras()) with
        {
            PlayerTag = !string.IsNullOrWhiteSpace(api.Tag) ? api.Tag : existing?.PlayerTag,
            XpLevel = api.ExpLevel > 0 ? api.ExpLevel : existing?.XpLevel,
            ClanName = clanName,
            WarStars = api.WarStars >= 0 ? api.WarStars : existing?.WarStars,
            League = leagueName,
            BuilderBase = mergedBb
        };
    }

    public static string FormatApiAge(DateTimeOffset fetchedAtUtc, DateTimeOffset nowUtc)
    {
        if (fetchedAtUtc == default)
            return "API cached";

        var elapsed = nowUtc - fetchedAtUtc;
        if (elapsed < TimeSpan.FromMinutes(1))
            return "API <1m ago";
        if (elapsed < TimeSpan.FromHours(1))
            return string.Create(CultureInfo.InvariantCulture, $"API {Math.Floor(elapsed.TotalMinutes):0}m ago");
        if (elapsed < TimeSpan.FromDays(1))
            return string.Create(CultureInfo.InvariantCulture, $"API {elapsed.TotalHours:0.0}h ago");
        return string.Create(CultureInfo.InvariantCulture, $"API {Math.Floor(elapsed.TotalDays):0}d ago");
    }

    public static CocApiConfig LoadConfig(string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            return new CocApiConfig();

        var path = Path.Combine(workspaceRoot, ConfigFileName);
        return LoadConfigFile(path);
    }

    public static CocApiConfig LoadConfigFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return new CocApiConfig();

        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            return ParseConfigToml(text);
        }
        catch
        {
            return new CocApiConfig();
        }
    }

    public static CocApiConfig ParseConfigToml(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return new CocApiConfig();

        try
        {
            var model = TomlSerializer.Deserialize<TomlTable>(content);
            if (model is null)
                return new CocApiConfig();
            if (model.TryGetValue("coc_api", out var sectionObj) && sectionObj is TomlTable section)
                return ExtractConfig(section);
            return ExtractConfig(model);
        }
        catch
        {
            return new CocApiConfig();
        }
    }

    public static bool SaveConfig(string? workspaceRoot, CocApiConfig config, out string message)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            message = "Workspace root unavailable; cannot save coc_api.toml.";
            return false;
        }

        var path = Path.Combine(workspaceRoot, ConfigFileName);
        return SaveConfigFile(path, config, out message);
    }

    public static bool SaveConfigFile(string path, CocApiConfig config, out string message)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (string.IsNullOrWhiteSpace(path))
        {
            message = "Invalid coc_api.toml path.";
            return false;
        }

        var dir = Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(dir))
        {
            message = "Invalid coc_api.toml directory.";
            return false;
        }

        Directory.CreateDirectory(dir);
        var tempPath = Path.Combine(dir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");

        var enabledStr = config.Enabled ? "true" : "false";
        var clashKingStr = config.ClashKingEnabled ? "true" : "false";
        var pollMinutes = config.EffectivePollMinutes.ToString(CultureInfo.InvariantCulture);
        var cleanToken = ContainsControlChars(config.Token) ? string.Empty : (config.Token ?? string.Empty).Trim();
        var cleanBase = config.EffectiveBaseUrl;

        var content = string.Create(
            CultureInfo.InvariantCulture,
            $"# Official Clash of Clans API config (gitignored — NEVER commit tokens!)\n" +
            $"# Create a free IP-bound key at https://developer.clashofclans.com/\n" +
            $"# Environment variable {TokenEnvVar} takes priority over token below.\n" +
            $"enabled = {enabledStr}\n" +
            $"poll_minutes = {pollMinutes}\n" +
            $"base_url = \"{EscapeTomlBasicString(cleanBase)}\"\n" +
            $"clashking_enabled = {clashKingStr}\n" +
            $"token = \"{EscapeTomlBasicString(cleanToken)}\"\n");

        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var sw = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                sw.Write(content);
                sw.Flush();
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, path, overwrite: true);
            message = "Saved coc_api.toml (gitignored).";
            return true;
        }
        catch (Exception ex)
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // Best-effort temp cleanup.
            }

            message = $"Save failed ({ex.GetType().Name}).";
            return false;
        }
    }

    public static CocApiPlayerSnapshot? LoadCache(string? instanceDir) =>
        LoadJsonAtomic<CocApiPlayerSnapshot>(instanceDir, CacheFileName);

    public static bool SaveCache(string? instanceDir, CocApiPlayerSnapshot player) =>
        player is not null && SaveJsonAtomic(instanceDir, CacheFileName, player);

    public static CocApiWarCache? LoadWarCache(string? instanceDir) =>
        LoadJsonAtomic<CocApiWarCache>(instanceDir, WarCacheFileName);

    public static bool SaveWarCache(string? instanceDir, CocApiWarCache warCache) =>
        warCache is not null && SaveJsonAtomic(instanceDir, WarCacheFileName, warCache);

    private static T? LoadJsonAtomic<T>(string? instanceDir, string fileName) where T : class
    {
        if (string.IsNullOrWhiteSpace(instanceDir))
            return null;

        try
        {
            var path = Path.Combine(instanceDir, fileName);
            if (!File.Exists(path))
                return null;

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length == 0)
                return null;

            return JsonSerializer.Deserialize<T>(fs, CacheJsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static bool SaveJsonAtomic<T>(string? instanceDir, string fileName, T value) where T : class
    {
        if (string.IsNullOrWhiteSpace(instanceDir) || value is null)
            return false;

        try
        {
            Directory.CreateDirectory(instanceDir);
            var target = Path.Combine(instanceDir, fileName);
            var tempPath = Path.Combine(instanceDir, $".{fileName}.{Guid.NewGuid():N}.tmp");
            var json = JsonSerializer.Serialize(value, CacheJsonOptions) + "\n";

            try
            {
                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var sw = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                {
                    sw.Write(json);
                    sw.Flush();
                    fs.Flush(flushToDisk: true);
                }

                File.Move(tempPath, target, overwrite: true);
                return true;
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch
                {
                    // Best-effort temp cleanup.
                }

                return false;
            }
        }
        catch
        {
            return false;
        }
    }

    public static bool ContainsControlChars(string? value) =>
        value is not null && (value.Contains('\r') || value.Contains('\n'));

    public static string SanitizeMessage(string? text, string? token)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        var clean = string.IsNullOrEmpty(token) ? text : text.Replace(token, "<hidden>", StringComparison.Ordinal);
        return clean.Length > 260 ? clean[..260] + "…" : clean;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }

    private static CocApiConfig ExtractConfig(TomlTable table)
    {
        var enabled = false;
        if (table.TryGetValue("enabled", out var enObj) && enObj is bool b)
            enabled = b;

        var poll = DefaultPollMinutes;
        if (table.TryGetValue("poll_minutes", out var pmObj))
        {
            poll = pmObj switch
            {
                long l => (int)Math.Clamp(l, 1, 60),
                int i => Math.Clamp(i, 1, 60),
                double d when double.IsFinite(d) => (int)Math.Clamp(d, 1, 60),
                _ => DefaultPollMinutes
            };
        }

        var token = table.TryGetValue("token", out var tObj) && tObj is string ts ? ts.Trim() : string.Empty;
        var baseUrl = table.TryGetValue("base_url", out var uObj) && uObj is string us
            ? NormalizeBaseUrl(us)
            : DefaultBaseUrl;
        var clashKingEnabled = table.TryGetValue("clashking_enabled", out var ckObj) && ckObj is bool ckb && ckb;

        return new CocApiConfig(enabled, token, poll, baseUrl, clashKingEnabled);
    }

    private static string EscapeTomlBasicString(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);

    private static CocApiResult MapHttpError(
        int statusCode,
        string tag,
        string body,
        string token,
        bool isClanEndpoint = false,
        bool isCurrentWarEndpoint = false)
    {
        var (reason, apiMessage) = TryReadApiError(body);
        var safeMsg = SanitizeMessage(apiMessage, token);

        if (statusCode == 403 && string.Equals(reason, "accessDenied.invalidIp", StringComparison.OrdinalIgnoreCase))
        {
            var detail = string.IsNullOrWhiteSpace(safeMsg) ? "Caller IP is not whitelisted on this key." : safeMsg;
            return new CocApiResult(
                Success: false,
                Player: null,
                StatusCode: statusCode,
                ErrorKind: CocApiErrorKind.InvalidIp,
                Message: $"IP mismatch (403): {detail} — update key at developer.clashofclans.com.");
        }

        if (statusCode == 403 && isCurrentWarEndpoint &&
            !string.Equals(reason, "accessDenied.invalidAuth", StringComparison.OrdinalIgnoreCase) &&
            !safeMsg.Contains("authorization", StringComparison.OrdinalIgnoreCase))
        {
            return new CocApiResult(
                Success: false,
                Player: null,
                StatusCode: statusCode,
                ErrorKind: CocApiErrorKind.PrivateWarLog,
                Message: "War log private");
        }

        return statusCode switch
        {
            401 or 403 => new CocApiResult(
                Success: false,
                Player: null,
                StatusCode: statusCode,
                ErrorKind: CocApiErrorKind.Unauthorized,
                Message: string.Create(
                    CultureInfo.InvariantCulture,
                    $"Unauthorized ({statusCode}): {(string.IsNullOrWhiteSpace(safeMsg) ? "verify Bearer token at developer.clashofclans.com." : safeMsg)}")),
            404 => new CocApiResult(
                Success: false,
                Player: null,
                StatusCode: statusCode,
                ErrorKind: CocApiErrorKind.NotFound,
                Message: isClanEndpoint || isCurrentWarEndpoint
                    ? $"Clan {tag} not found (404)."
                    : $"Player {tag} not found (404)."),
            429 => new CocApiResult(
                Success: false,
                Player: null,
                StatusCode: statusCode,
                ErrorKind: CocApiErrorKind.RateLimited,
                Message: "Rate limited (429): backing off; keeping cached data."),
            503 => new CocApiResult(
                Success: false,
                Player: null,
                StatusCode: statusCode,
                ErrorKind: CocApiErrorKind.Maintenance,
                Message: "Clash of Clans API maintenance (503); keeping cached data."),
            _ => new CocApiResult(
                Success: false,
                Player: null,
                StatusCode: statusCode,
                ErrorKind: CocApiErrorKind.HttpError,
                Message: string.Create(
                    CultureInfo.InvariantCulture,
                    $"HTTP {statusCode}: {(string.IsNullOrWhiteSpace(safeMsg) ? "request failed." : safeMsg)}"))
        };
    }

    private static CocApiWarClanSummary? ParseWarClan(JsonElement root, string key)
    {
        if (!root.TryGetProperty(key, out var el) || el.ValueKind != JsonValueKind.Object)
            return null;

        var rawTag = ReadString(el, "tag");
        var name = ReadString(el, "name");
        if (string.IsNullOrWhiteSpace(rawTag) && string.IsNullOrWhiteSpace(name))
            return null;

        return new CocApiWarClanSummary(
            Tag: string.IsNullOrWhiteSpace(rawTag) ? string.Empty : NormalizePlayerTag(rawTag),
            Name: name,
            ClanLevel: ReadInt(el, "clanLevel"),
            Stars: ReadInt(el, "stars"),
            DestructionPercentage: ReadDouble(el, "destructionPercentage"),
            Attacks: ReadInt(el, "attacks"));
    }

    private static double ReadDouble(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) ? ReadFiniteDouble(el) : 0.0;

    internal static bool TryReadFiniteDouble(JsonElement el, out double value)
    {
        value = 0.0;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var num) && double.IsFinite(num))
        {
            value = num;
            return true;
        }
        if (el.ValueKind == JsonValueKind.String)
        {
            var raw = el.GetString()?.Trim();
            if (!string.IsNullOrEmpty(raw) &&
                !string.Equals(raw, "NaN", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(raw, "Infinity", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(raw, "-Infinity", StringComparison.OrdinalIgnoreCase) &&
                double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
                double.IsFinite(parsed))
            {
                value = parsed;
                return true;
            }
        }
        return false;
    }

    internal static double ReadFiniteDouble(JsonElement el) =>
        TryReadFiniteDouble(el, out var value) ? value : 0.0;

    internal static int ReadSafeInt(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el))
            return 0;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var val))
            return val;
        var finite = ReadFiniteDouble(el);
        if (finite > int.MinValue && finite < int.MaxValue)
            return (int)Math.Round(finite, MidpointRounding.AwayFromZero);
        return 0;
    }

    internal static async Task<string> ReadBoundedBodyAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken cancellationToken) =>
        await ReadBoundedStringAsync(content, maxBytes, cancellationToken).ConfigureAwait(false);

    private static (string Reason, string Message) TryReadApiError(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return (string.Empty, string.Empty);

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return (string.Empty, string.Empty);
            return (ReadString(doc.RootElement, "reason"), ReadString(doc.RootElement, "message"));
        }
        catch
        {
            return (string.Empty, string.Empty);
        }
    }

    private static CocApiLeagueInfo? ParseLeagueObject(JsonElement root, string key, bool isLeagueTier)
    {
        if (!root.TryGetProperty(key, out var el) || el.ValueKind != JsonValueKind.Object)
            return null;

        var name = ReadString(el, "name");
        if (string.IsNullOrWhiteSpace(name))
            return null;

        string? iconUrl = null;
        if (el.TryGetProperty("iconUrls", out var icons) && icons.ValueKind == JsonValueKind.Object)
        {
            iconUrl = ReadOptionalString(icons, "small")
                      ?? ReadOptionalString(icons, "tiny")
                      ?? ReadOptionalString(icons, "medium")
                      ?? ReadOptionalString(icons, "large");
        }

        return new CocApiLeagueInfo(
            Id: ReadOptionalInt(el, "id"),
            Name: name,
            IconUrl: iconUrl,
            IsLeagueTier: isLeagueTier);
    }

    private static List<CocApiHeroInfo> ParseHeroes(JsonElement root)
    {
        var list = new List<CocApiHeroInfo>();
        if (!root.TryGetProperty("heroes", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object)
                continue;
            var name = ReadString(el, "name");
            if (string.IsNullOrWhiteSpace(name))
                continue;

            var equipped = ParseItems(el, "equipment");
            list.Add(new CocApiHeroInfo(
                Name: name,
                Level: ReadInt(el, "level"),
                MaxLevel: ReadInt(el, "maxLevel"),
                Village: ReadString(el, "village", "home"),
                Equipment: equipped));
        }

        return list;
    }

    private static List<CocApiItemLevel> ParseItems(JsonElement parent, string key)
    {
        var list = new List<CocApiItemLevel>();
        if (!parent.TryGetProperty(key, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object)
                continue;
            var name = ReadString(el, "name");
            if (string.IsNullOrWhiteSpace(name))
                continue;

            var superActive = el.TryGetProperty("superTroopIsActive", out var stEl) && stEl.ValueKind == JsonValueKind.True;
            list.Add(new CocApiItemLevel(
                Name: name,
                Level: ReadInt(el, "level"),
                MaxLevel: ReadInt(el, "maxLevel"),
                Village: ReadString(el, "village", "home"),
                SuperTroopIsActive: superActive));
        }

        return list;
    }

    private static async Task<string> ReadBoundedStringAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + read > maxBytes)
                throw new InvalidOperationException("Response exceeds maximum allowed size.");
            ms.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static string ReadString(JsonElement obj, string prop, string fallback = "") =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? (el.GetString() ?? fallback).Trim()
            : fallback;

    private static string? ReadOptionalString(JsonElement obj, string prop)
    {
        var val = ReadString(obj, prop);
        return string.IsNullOrWhiteSpace(val) ? null : val;
    }

    private static int ReadInt(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var val)
            ? val
            : 0;

    private static int? ReadOptionalInt(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var val)
            ? val
            : null;
}

/// <summary>
/// Read-only opt-in client for ClashKing public historical war stats
/// (<c>GET https://api.clashk.ing/v2/player/%23TAG/war/stats?limit=10</c>).
/// Strictly no auth headers (never shares Supercell Bearer JWT), HTTPS pinned,
/// redirects disabled, short timeout, and guards Effect <c>"NaN"</c>/<c>"Infinity"</c> strings.
/// Credit: Creator Code <c>ClashKing</c>.
/// </summary>
public sealed class ClashKingClient : IDisposable
{
    public const string BaseUrl = "https://api.clashk.ing";
    public const string SourceName = "clashking_v2";
    public const double DefaultTimeoutSeconds = 6.0;
    public const int DefaultLimit = 10;

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private bool _disposed;

    public ClashKingClient(HttpClient httpClient, bool ownsHttpClient = false)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
        _ownsHttpClient = ownsHttpClient;
    }

    public ClashKingClient(HttpMessageHandler? handler = null, TimeSpan? timeout = null)
    {
        var effectiveHandler = handler ?? CocApiClient.CreateDefaultHandler();
        _httpClient = new HttpClient(effectiveHandler, disposeHandler: handler is null)
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(DefaultTimeoutSeconds)
        };
        _ownsHttpClient = true;
    }

    public static Uri BuildWarStatsUri(string rawPlayerTag, int limit = DefaultLimit)
    {
        var normalized = CocApiClient.NormalizePlayerTag(rawPlayerTag);
        if (string.IsNullOrEmpty(normalized))
            throw new ArgumentException("Invalid Clash of Clans player tag.", nameof(rawPlayerTag));

        var clampedLimit = Math.Clamp(limit, 1, 25);
        return new Uri(
            string.Create(
                CultureInfo.InvariantCulture,
                $"{BaseUrl}/v2/player/{CocApiClient.EncodePlayerTag(normalized)}/war/stats?limit={clampedLimit}"),
            UriKind.Absolute);
    }

    public async Task<ClashKingWarStatsResult> GetPlayerWarStatsAsync(
        string? rawPlayerTag,
        int limit = DefaultLimit,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var tag = CocApiClient.NormalizePlayerTag(rawPlayerTag);
        if (string.IsNullOrEmpty(tag))
        {
            return new ClashKingWarStatsResult(
                false, null, null, CocApiErrorKind.InvalidTag,
                "Player tag is missing or invalid for ClashKing lookup.");
        }

        var endpoint = BuildWarStatsUri(tag, limit);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        // Explicitly never attach Authorization headers to third-party ClashKing requests.
        request.Headers.Authorization = null;

        HttpResponseMessage response;
        try
        {
            response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            return new ClashKingWarStatsResult(
                false, null, null, CocApiErrorKind.Timeout,
                "ClashKing request timed out.");
        }
        catch (Exception ex)
        {
            return new ClashKingWarStatsResult(
                false, null, null, CocApiErrorKind.NetworkError,
                $"ClashKing unavailable ({ex.GetType().Name}).");
        }

        using (response)
        {
            var code = (int)response.StatusCode;
            if (code is >= 300 and <= 399)
            {
                return new ClashKingWarStatsResult(
                    false, null, code, CocApiErrorKind.HttpError,
                    string.Create(CultureInfo.InvariantCulture, $"ClashKing HTTP {code} redirect refused."));
            }

            if (code == 404)
            {
                return new ClashKingWarStatsResult(
                    false, null, code, CocApiErrorKind.NotFound,
                    $"No ClashKing war history for {tag}.");
            }

            if (code == 429)
            {
                return new ClashKingWarStatsResult(
                    false, null, code, CocApiErrorKind.RateLimited,
                    "ClashKing rate limited (429).");
            }

            if (!response.IsSuccessStatusCode)
            {
                return new ClashKingWarStatsResult(
                    false, null, code, CocApiErrorKind.HttpError,
                    string.Create(CultureInfo.InvariantCulture, $"ClashKing HTTP {code}."));
            }

            string body;
            try
            {
                body = await CocApiClient.ReadBoundedBodyAsync(
                        response.Content, CocApiClient.MaxResponseBytes, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new ClashKingWarStatsResult(
                    false, null, code, CocApiErrorKind.InvalidResponse,
                    $"Failed reading ClashKing response ({ex.GetType().Name}).");
            }

            try
            {
                var stats = ParseWarStatsJson(body, tag, DateTimeOffset.UtcNow);
                if (stats is null)
                {
                    return new ClashKingWarStatsResult(
                        false, null, code, CocApiErrorKind.InvalidResponse,
                        "Invalid ClashKing war stats payload.");
                }

                return new ClashKingWarStatsResult(
                    true, stats, code, CocApiErrorKind.None,
                    string.Create(CultureInfo.InvariantCulture, $"ClashKing: {stats.WarsTracked} wars, {stats.TotalAttacks} atk"));
            }
            catch (JsonException ex)
            {
                return new ClashKingWarStatsResult(
                    false, null, code, CocApiErrorKind.InvalidResponse,
                    $"Malformed ClashKing JSON ({ex.Message}).");
            }
        }
    }

    public static ClashKingWarStats? ParseWarStatsJson(
        string json,
        string? playerTag = null,
        DateTimeOffset? fetchedAtUtc = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        if (!root.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
            return null;

        var normalizedTag = CocApiClient.NormalizePlayerTag(playerTag);
        var warsTracked = 0;
        var totalAttacks = 0;
        var threeStars = 0;
        var totalStars = 0;
        var destructionSum = 0.0;
        var destructionCount = 0;
        var totalDefenses = 0;
        var defenseStarsSum = 0;

        foreach (var war in itemsEl.EnumerateArray())
        {
            if (war.ValueKind != JsonValueKind.Object)
                continue;
            warsTracked++;

            if (string.IsNullOrEmpty(normalizedTag) &&
                war.TryGetProperty("player", out var playerEl) &&
                playerEl.ValueKind == JsonValueKind.Object &&
                playerEl.TryGetProperty("tag", out var ptEl) &&
                ptEl.ValueKind == JsonValueKind.String)
            {
                normalizedTag = CocApiClient.NormalizePlayerTag(ptEl.GetString());
            }

            if (war.TryGetProperty("attacks", out var attacksEl) && attacksEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var atk in attacksEl.EnumerateArray())
                {
                    if (atk.ValueKind != JsonValueKind.Object)
                        continue;
                    var stars = Math.Clamp(CocApiClient.ReadSafeInt(atk, "stars"), 0, 3);
                    totalAttacks++;
                    totalStars += stars;
                    if (stars == 3)
                        threeStars++;

                    if (atk.TryGetProperty("destructionPercentage", out var dEl) &&
                        CocApiClient.TryReadFiniteDouble(dEl, out var pct))
                    {
                        destructionSum += Math.Clamp(pct, 0.0, 100.0);
                        destructionCount++;
                    }
                }
            }

            if (war.TryGetProperty("defenses", out var defsEl) && defsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var def in defsEl.EnumerateArray())
                {
                    if (def.ValueKind != JsonValueKind.Object)
                        continue;
                    var stars = Math.Clamp(CocApiClient.ReadSafeInt(def, "stars"), 0, 3);
                    totalDefenses++;
                    defenseStarsSum += stars;
                }
            }
        }

        return new ClashKingWarStats(
            PlayerTag: normalizedTag,
            WarsTracked: warsTracked,
            TotalAttacks: totalAttacks,
            ThreeStars: threeStars,
            TotalStars: totalStars,
            AvgStars: totalAttacks > 0 ? (double)totalStars / totalAttacks : 0.0,
            AvgDestruction: destructionCount > 0 ? destructionSum / destructionCount : 0.0,
            ThreeStarRate: totalAttacks > 0 ? (double)threeStars * 100.0 / totalAttacks : 0.0,
            TotalDefenses: totalDefenses,
            AvgDefenseStars: totalDefenses > 0 ? (double)defenseStarsSum / totalDefenses : 0.0,
            FetchedAtUtc: fetchedAtUtc ?? DateTimeOffset.UtcNow,
            Source: SourceName);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }
}
