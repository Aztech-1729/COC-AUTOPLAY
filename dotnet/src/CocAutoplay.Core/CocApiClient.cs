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
    HttpError
}

public sealed record CocApiConfig(
    bool Enabled = false,
    string Token = "",
    int PollMinutes = CocApiClient.DefaultPollMinutes,
    string BaseUrl = CocApiClient.DefaultBaseUrl)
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
            $"CocApiConfig(Enabled={Enabled}, PollMinutes={EffectivePollMinutes}, BaseUrl={EffectiveBaseUrl}, Token={(string.IsNullOrWhiteSpace(Token) ? "(unset)" : "(set)")})");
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

/// <summary>
/// Read-only client for the Official Clash of Clans Developer API
/// (<c>GET /v1/players/%23TAG</c>, plus optional static-IP proxy via <c>base_url</c>).
/// Requires zero emulator RAM, honors <c>COC_API_TOKEN</c> over gitignored <c>coc_api.toml</c>,
/// disables HTTP redirects so Bearer tokens cannot leak, and never throws on API/network errors.
/// </summary>
public sealed class CocApiClient : IDisposable
{
    public const string DefaultBaseUrl = "https://api.clashofclans.com/v1";
    public const string ConfigFileName = "coc_api.toml";
    public const string CacheFileName = "coc_api_cache.json";
    public const string TokenEnvVar = "COC_API_TOKEN";
    public const string OfficialSource = "official_api";
    public const int DefaultPollMinutes = 5;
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
            return new CocApiResult(
                Success: false,
                Player: null,
                StatusCode: null,
                ErrorKind: CocApiErrorKind.Timeout,
                Message: "API request timed out; keeping cached data.");
        }
        catch (HttpRequestException ex)
        {
            var safe = SanitizeMessage(ex.Message, _token);
            return new CocApiResult(
                Success: false,
                Player: null,
                StatusCode: null,
                ErrorKind: CocApiErrorKind.NetworkError,
                Message: string.IsNullOrWhiteSpace(safe)
                    ? "Network error reaching Clash of Clans API; keeping cached data."
                    : $"Network error: {safe}; keeping cached data.");
        }
        catch (Exception ex)
        {
            var safe = SanitizeMessage(ex.Message, _token);
            return new CocApiResult(
                Success: false,
                Player: null,
                StatusCode: null,
                ErrorKind: CocApiErrorKind.NetworkError,
                Message: $"API request failed ({ex.GetType().Name}): {safe}");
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
                return new CocApiResult(
                    Success: false,
                    Player: null,
                    StatusCode: code,
                    ErrorKind: CocApiErrorKind.InvalidResponse,
                    Message: $"Failed reading API response ({ex.GetType().Name}).");
            }

            if (code is >= 300 and <= 399)
            {
                return new CocApiResult(
                    Success: false,
                    Player: null,
                    StatusCode: code,
                    ErrorKind: CocApiErrorKind.HttpError,
                    Message: string.Create(
                        CultureInfo.InvariantCulture,
                        $"HTTP {code} redirect refused (Bearer token protection). Check base_url."));
            }

            if (!response.IsSuccessStatusCode)
                return MapHttpError(code, tag, body, _token);

            try
            {
                var snapshot = ParsePlayerJson(body, DateTimeOffset.UtcNow);
                if (snapshot is null)
                {
                    return new CocApiResult(
                        Success: false,
                        Player: null,
                        StatusCode: code,
                        ErrorKind: CocApiErrorKind.InvalidResponse,
                        Message: "Invalid player JSON payload from Clash of Clans API.");
                }

                return new CocApiResult(
                    Success: true,
                    Player: snapshot,
                    StatusCode: code,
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
                    StatusCode: code,
                    ErrorKind: CocApiErrorKind.InvalidResponse,
                    Message: $"Malformed player JSON ({ex.Message}).");
            }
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

    /// <summary>
    /// Overlays live API identity/clan/league/XP/war-stars/builder-base stats onto an
    /// existing <see cref="AccountExtras"/> snapshot in memory without erasing cached
    /// Gems, Ores, Raid/CWL Medals, BuildersFree, BB storages, helpers, alerts, or magic items.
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
            ? api.League.Name
            : existing?.League;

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

    public static CocApiPlayerSnapshot? LoadCache(string? instanceDir)
    {
        if (string.IsNullOrWhiteSpace(instanceDir))
            return null;

        try
        {
            var path = Path.Combine(instanceDir, CacheFileName);
            if (!File.Exists(path))
                return null;

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length == 0)
                return null;

            return JsonSerializer.Deserialize<CocApiPlayerSnapshot>(fs, CacheJsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public static bool SaveCache(string? instanceDir, CocApiPlayerSnapshot player)
    {
        if (string.IsNullOrWhiteSpace(instanceDir) || player is null)
            return false;

        try
        {
            Directory.CreateDirectory(instanceDir);
            var target = Path.Combine(instanceDir, CacheFileName);
            var tempPath = Path.Combine(instanceDir, $".{CacheFileName}.{Guid.NewGuid():N}.tmp");
            var json = JsonSerializer.Serialize(player, CacheJsonOptions) + "\n";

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

        return new CocApiConfig(enabled, token, poll, baseUrl);
    }

    private static string EscapeTomlBasicString(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);

    private static CocApiResult MapHttpError(int statusCode, string tag, string body, string token)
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
                Message: $"Player {tag} not found (404)."),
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
