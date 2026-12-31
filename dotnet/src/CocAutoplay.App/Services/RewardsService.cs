using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace CocAutoplay.App.Services;

public sealed class RewardItemModel
{
    public required string Code { get; init; }
    public required string Kind { get; init; } // "voucher" | "store_gift"
    public required string Label { get; init; }
    public required string Url { get; init; }
    public required string IconName { get; init; }
    public bool IsOfficial { get; init; }
    public string Status { get; init; } = "active";
    public int SourceCount { get; init; }
    public string SourceName { get; init; } = string.Empty;
    public DateOnly? Posted { get; init; }
    public DateOnly? Expires { get; init; }
    public Bitmap? IconBitmap { get; init; }
    public IReadOnlyList<Bitmap> AllIcons { get; init; } = [];

    public string KindLabel => Kind == "voucher" ? "IN-GAME VOUCHER" : "STORE GIFT";
    public bool HasExtraMeta => IsOfficial || SourceCount > 0 || !string.IsNullOrWhiteSpace(Status);
    public string MetaLine
    {
        get
        {
            var parts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(Status))
                parts.Add(Status.ToUpperInvariant());
            if (IsOfficial)
                parts.Add("OFFICIAL");
            if (SourceCount > 0)
                parts.Add(SourceCount == 1 ? "1 source" : $"{SourceCount.ToString(CultureInfo.InvariantCulture)} sources");
            else if (!string.IsNullOrWhiteSpace(SourceName))
                parts.Add(SourceName);
            return string.Join(" · ", parts);
        }
    }
    public IBrush KindBg => Kind == "voucher"
        ? new SolidColorBrush(Color.Parse("#241E12"))
        : new SolidColorBrush(Color.Parse("#122117"));
    public IBrush KindBorder => Kind == "voucher"
        ? new SolidColorBrush(Color.Parse("#4A3D22"))
        : new SolidColorBrush(Color.Parse("#275336"));
    public IBrush KindFg => Kind == "voucher"
        ? new SolidColorBrush(Color.Parse("#E0AC3A"))
        : new SolidColorBrush(Color.Parse("#3FB968"));

    public string DatesLine
    {
        get
        {
            var posted = Posted.HasValue
                ? $"Posted {Posted.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"
                : "Active";
            if (!Expires.HasValue)
                return $"{posted} · No expiry listed";
            return $"{posted} · Ends {Expires.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
        }
    }

    public string ShortHost => Kind == "voucher" ? "link.clashofclans.com" : "store.supercell.com";
}

public static partial class RewardsService
{
    private const int MaxResponseBytes = 1 << 20; // 1 MB cap (feed is ~15 KB)
    private static readonly string[] FeedUrls =
    [
        "https://cdn.jsdelivr.net/gh/BilinP/coc-rewards@main/api/v1/rewards.json",
        "https://raw.githubusercontent.com/BilinP/coc-rewards/main/api/v1/rewards.json",
    ];

    private static readonly HttpClient SharedHttp = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(12),
    };

    private static readonly Dictionary<string, Bitmap?> IconCache = new(StringComparer.OrdinalIgnoreCase);

    static RewardsService()
    {
        SharedHttp.DefaultRequestHeaders.UserAgent.ParseAdd("COC-AUTOPLAY");
    }

    [GeneratedRegex(@"^https://link\.clashofclans\.com/(?:[a-z]{2}/)?\?action=voucher&code=[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}$")]
    private static partial Regex VoucherRegex();

    [GeneratedRegex(@"^https://store\.supercell\.com/clashofclans/product/[\w-]+/[\w-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex StoreRegex();

    private static readonly (string Icon, Regex Pattern)[] ItemRules =
    [
        ("rune_of_builder_gold", new(@"\brunes? of builder gold\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("rune_of_builder_elixir", new(@"\brunes? of builder elixir\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("rune_of_dark_elixir", new(@"\brunes? of dark elixir\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("rune_of_elixir", new(@"\brunes? of elixir\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("rune_of_gold", new(@"\brunes?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("book_of_building", new(@"\bbooks? of building\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("book_of_fighting", new(@"\bbooks? of fighting\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("book_of_heroes", new(@"\bbooks? of heroes\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("book_of_spells", new(@"\bbooks? of spells\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("book_of_everything", new(@"\bbooks?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("hammer_of_fighting", new(@"\bhammers? of fighting\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("hammer_of_heroes", new(@"\bhammers? of heroes\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("hammer_of_spells", new(@"\bhammers? of spells\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("treasure_chest_legendary", new(@"\blegendary (?:\w+ )?chests?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("treasure_chest_epic", new(@"\bepic (?:\w+ )?chests?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("treasure_chest_rare", new(@"\brare (?:\w+ )?chests?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("treasure_chest_common", new(@"\bchests?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("hammer_of_building", new(@"\bhammers?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("builder_potion", new(@"\bbuilder potions?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("clock_tower_potion", new(@"\bclock tower potions?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("hero_potion", new(@"\bhero potions?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("pet_potion", new(@"\bpet potions?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("power_potion", new(@"\bpower potions?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("research_potion", new(@"\bresearch potions?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("resource_potion", new(@"\bresource potions?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("super_potion", new(@"\bsuper potions?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("potion", new(@"\bpotions?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("builder_bite", new(@"\bbuilder bites?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("clan_castle_cake", new(@"\b(?:clan castle )?cakes?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("loot_cart_lolly", new(@"\bloll(?:y|ies)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("power_pancakes", new(@"\bpancakes?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("star_bonus_snack", new(@"\bstar bonus snacks?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("study_soup", new(@"\bsoups?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("training_treat", new(@"\btreats?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("battle_bake", new(@"\bbakes?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("mighty_morsel", new(@"\b(?:morsels?|snacks?)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("glowy_ore", new(@"\bglowy ores?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("starry_ore", new(@"\bstarry ores?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("shiny_ore", new(@"\bores?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("builder_star_jar", new(@"\bstar jars?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("shovel_of_obstacles", new(@"\bshovels?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("wall_ring", new(@"\brings?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("shield_banner", new(@"\bbanners?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("clashmas_sleigh", new(@"\bsleighs?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("scenery", new(@"\b(?:scener(?:y|ies)|decorations?|statues?)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("raid_medal", new(@"\braid medals?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("gem", new(@"\bgems?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("gift", new(@"\b(?:sweet|sour) elixir|medals?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("dark_elixir", new(@"\bdark elixir\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("elixir", new(@"\belixir\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("gold", new(@"\bgold\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
    ];

    public static bool IsSafeUrl(string kind, string url) => kind switch
    {
        "voucher" => VoucherRegex().IsMatch(url),
        "store_gift" => StoreRegex().IsMatch(url),
        _ => false,
    };

    public static string ClassifyIcon(string label)
    {
        foreach (var (icon, regex) in ItemRules)
        {
            if (regex.IsMatch(label))
                return icon;
        }
        return "gift";
    }

    public static IReadOnlyList<string> ClassifyAllIcons(string label)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var part in Regex.Split(label, @"\+|\band\b|,(?!\d)", RegexOptions.IgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(part))
                continue;
            var icon = ClassifyIcon(part);
            if (seen.Add(icon))
                result.Add(icon);
        }
        if (result.Count == 0)
            result.Add("gift");
        return result;
    }

    public static Bitmap? LoadRewardIcon(string iconName)
    {
        lock (IconCache)
        {
            if (IconCache.TryGetValue(iconName, out var cached))
                return cached;
            try
            {
                var uri = new Uri($"avares://CocAutoplay.App/Assets/rewards/{iconName}.png");
                if (AssetLoader.Exists(uri))
                {
                    using var stream = AssetLoader.Open(uri);
                    var bmp = new Bitmap(stream);
                    IconCache[iconName] = bmp;
                    return bmp;
                }
            }
            catch
            {
                // fall back to gift.png below
            }
            if (!string.Equals(iconName, "gift", StringComparison.OrdinalIgnoreCase))
            {
                var fallback = LoadRewardIcon("gift");
                IconCache[iconName] = fallback;
                return fallback;
            }
            IconCache[iconName] = null;
            return null;
        }
    }

    public static async Task<(IReadOnlyList<RewardItemModel> Items, string? UpdatedAt, string? Error)> FetchAsync(CancellationToken ct = default)
    {
        foreach (var url in FeedUrls)
        {
            try
            {
                using var resp = await SharedHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    continue;
                if (resp.Content.Headers.ContentLength is > MaxResponseBytes)
                    continue;
                var bytes = await ReadBoundedAsync(resp.Content, MaxResponseBytes, ct).ConfigureAwait(false);
                if (bytes is null)
                    continue;
                var json = System.Text.Encoding.UTF8.GetString(bytes);
                var (items, updated) = ParseJsonWithMeta(json, DateOnly.FromDateTime(DateTime.UtcNow));
                return (items, updated, null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // try fallback CDN/raw host
            }
        }
        return ([], null, "Could not reach coc-rewards feed. Check internet connection and try Refresh.");
    }

    private static async Task<byte[]?> ReadBoundedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
                return ms.ToArray();
            total += read;
            if (total > maxBytes)
                return null;
            ms.Write(buffer, 0, read);
        }
    }

    public static IReadOnlyList<RewardItemModel> ParseJson(string json, DateOnly todayUtc)
        => ParseJsonWithMeta(json, todayUtc).Items;

    public static (IReadOnlyList<RewardItemModel> Items, string? UpdatedAt) ParseJsonWithMeta(string json, DateOnly todayUtc)
    {
        using var doc = JsonDocument.Parse(json);
        var updatedAt = doc.RootElement.TryGetProperty("updated", out var upd) && upd.ValueKind == JsonValueKind.String
            ? upd.GetString()
            : null;
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return ([], updatedAt);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<RewardItemModel>();
        foreach (var el in data.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object)
                continue;
            var kind = el.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() ?? "" : "";
            var url = el.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() ?? "" : "";
            if (!IsSafeUrl(kind, url) || !seen.Add(url))
                continue;

            DateOnly? expires = TryParseDate(el, "expires");
            if (expires.HasValue && expires.Value < todayUtc)
                continue;

            var rawLabel = el.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() ?? "" : "";
            var label = string.IsNullOrWhiteSpace(rawLabel) ? "Free Reward" : rawLabel.Trim();
            var iconNames = ClassifyAllIcons(label);
            var iconName = iconNames[0];
            var bitmaps = new List<Bitmap>(iconNames.Count);
            foreach (var name in iconNames)
            {
                var bmp = LoadRewardIcon(name);
                if (bmp is not null)
                    bitmaps.Add(bmp);
            }

            var isOfficial = el.TryGetProperty("official", out var off) && off.ValueKind == JsonValueKind.True;
            var status = el.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() ?? "active" : "active";
            var sourceCount = el.TryGetProperty("source_count", out var sc) && sc.ValueKind == JsonValueKind.Number && sc.TryGetInt32(out var scVal)
                ? Math.Max(0, scVal)
                : 0;
            var sourceName = string.Empty;
            if (el.TryGetProperty("sources", out var srcs) && srcs.ValueKind == JsonValueKind.Array && srcs.GetArrayLength() > 0)
            {
                var first = srcs[0];
                if (first.ValueKind == JsonValueKind.Object && first.TryGetProperty("name", out var sn) && sn.ValueKind == JsonValueKind.String)
                    sourceName = sn.GetString() ?? string.Empty;
            }

            var parts = url.Split(['=', '/'], StringSplitOptions.RemoveEmptyEntries);
            var code = parts.Length > 0 ? parts[^1].ToLowerInvariant() : url;

            list.Add(new RewardItemModel
            {
                Code = code,
                Kind = kind,
                Label = label,
                Url = url,
                IconName = iconName,
                IsOfficial = isOfficial,
                Status = status,
                SourceCount = sourceCount,
                SourceName = sourceName,
                Posted = TryParseDate(el, "posted"),
                Expires = expires,
                IconBitmap = bitmaps.Count > 0 ? bitmaps[0] : null,
                AllIcons = bitmaps,
            });
            if (list.Count >= 100)
                break;
        }
        return (list, updatedAt);
    }

    private static DateOnly? TryParseDate(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v) || v.ValueKind != JsonValueKind.String)
            return null;
        return DateOnly.TryParseExact(v.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d
            : null;
    }
}
