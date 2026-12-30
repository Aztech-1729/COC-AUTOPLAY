using System.Globalization;
using CocAutoplay.Core;
using Xunit;

namespace CocAutoplay.Tests;

public sealed class AccountExtrasTests : IDisposable
{
    private readonly string _tempDir;

    public AccountExtrasTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"cocautoplay_extras_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void Load_ValidFullPayload_ParsesAllFields()
    {
        const string json = """
            {
              "updated_at": "2026-12-30T19:30:00Z",
              "source": "live_audit",
              "player_tag": "#YQC0GPPU0",
              "xp_level": 172,
              "clan_name": "Iron Vanguard",
              "war_stars": 1412,
              "league": "Titan II",
              "gems": 2139,
              "raid_medals": 3250,
              "league_medals": 420,
              "ranked_medals": 1250,
              "ranked_medals_cap": 1500,
              "fancy_currency": 850,
              "fancy_currency_cap": 2000,
              "shiny_ore": 42500,
              "glowy_ore": 3180,
              "starry_ore": 145,
              "builder_base": {
                "bh_level": 9,
                "builders_free": 2,
                "builders_total": 2,
                "lab_free": 1,
                "lab_total": 1,
                "gold": 3450000,
                "elixir": 1234567,
                "trophies": 3120,
                "league": "Brass II",
                "star_bonus_earned": 4,
                "star_bonus_total": 9,
                "clock_tower_free": true
              },
              "helpers": [
                { "name": "Builder's Apprentice", "status": "Ready", "detail": "1h boost available" },
                { "name": "Lab Assistant", "status": "Cooldown", "detail": "Resets in 14h" },
                { "name": "Alchemist", "status": "Locked", "detail": null }
              ],
              "alerts": [
                { "severity": "reward", "title": "Free Shop bundle", "detail": "Claim 5 free items" },
                { "severity": "warn", "title": "Snow: ON", "detail": "Switch scenery for cleaner search" },
                { "severity": "info", "title": "Campaign loot available", "detail": "2M G/E uncollected" }
              ],
              "magic_items_full": ["Book of Heroes", "Wall Ring"]
            }
            """;

        File.WriteAllText(Path.Combine(_tempDir, AccountExtrasReader.FileName), json);

        var extras = AccountExtrasReader.Load(_tempDir);
        Assert.NotNull(extras);
        Assert.Equal("2026-12-30T19:30:00Z", extras.UpdatedAt);
        Assert.Equal("live_audit", extras.Source);
        Assert.Equal("#YQC0GPPU0", extras.PlayerTag);
        Assert.Equal(172, extras.XpLevel);
        Assert.Equal("Iron Vanguard", extras.ClanName);
        Assert.Equal(1412, extras.WarStars);
        Assert.Equal("Titan II", extras.League);
        Assert.Equal(2139, extras.Gems);
        Assert.Equal(3250, extras.RaidMedals);
        Assert.Equal(420, extras.LeagueMedals);
        Assert.Equal(1250, extras.RankedMedals);
        Assert.Equal(1500, extras.RankedMedalsCap);
        Assert.Equal(850, extras.FancyCurrency);
        Assert.Equal(2000, extras.FancyCurrencyCap);
        Assert.Equal(42500, extras.ShinyOre);
        Assert.Equal(3180, extras.GlowyOre);
        Assert.Equal(145, extras.StarryOre);
        Assert.True(extras.HasAnyCurrenciesOrOres);

        Assert.NotNull(extras.BuilderBase);
        Assert.True(extras.BuilderBase.HasAnyData);
        Assert.True(extras.BuilderBase.HasIdleBuilder);
        Assert.Equal(9, extras.BuilderBase.BhLevel);
        Assert.Equal(2, extras.BuilderBase.BuildersFree);
        Assert.Equal(2, extras.BuilderBase.BuildersTotal);
        Assert.Equal(1, extras.BuilderBase.LabFree);
        Assert.Equal(1, extras.BuilderBase.LabTotal);
        Assert.Equal(3_450_000L, extras.BuilderBase.Gold);
        Assert.Equal(1_234_567L, extras.BuilderBase.Elixir);
        Assert.Equal(3120, extras.BuilderBase.Trophies);
        Assert.Equal("Brass II", extras.BuilderBase.League);
        Assert.Equal(4, extras.BuilderBase.StarBonusEarned);
        Assert.Equal(9, extras.BuilderBase.StarBonusTotal);
        Assert.True(extras.BuilderBase.ClockTowerFree);

        Assert.Equal(3, extras.EffectiveHelpers.Count);
        Assert.Equal("Builder's Apprentice", extras.EffectiveHelpers[0].Name);
        Assert.Equal("Ready", extras.EffectiveHelpers[0].Status);
        Assert.Equal("1h boost available", extras.EffectiveHelpers[0].Detail);

        Assert.Equal(3, extras.EffectiveAlerts.Count);
        Assert.Equal("reward", extras.EffectiveAlerts[0].Severity);
        Assert.Equal("Free Shop bundle", extras.EffectiveAlerts[0].Title);
        Assert.Equal("warn", extras.EffectiveAlerts[1].Severity);

        Assert.Equal(["Book of Heroes", "Wall Ring"], extras.EffectiveMagicItemsFull);
    }

    [Fact]
    public void Load_MinimalPayload_LeavesMissingFieldsNullAndSanitizesNullEntries()
    {
        const string json = """
            {
              "clan_name": "",
              "helpers": [null, { "name": "  ", "status": "Ready" }, { "name": "Alchemist", "status": "  Free " }],
              "alerts": [null, { "severity": "", "title": "  No Clan  " }],
              "magic_items_full": ["", null, "  Builder Potion  "]
            }
            """;

        File.WriteAllText(Path.Combine(_tempDir, AccountExtrasReader.FileName), json);

        var extras = AccountExtrasReader.Load(_tempDir);
        Assert.NotNull(extras);
        Assert.Equal(string.Empty, extras.ClanName);
        Assert.Null(extras.Gems);
        Assert.Null(extras.BuilderBase);
        Assert.False(extras.HasAnyCurrenciesOrOres);

        var helper = Assert.Single(extras.EffectiveHelpers);
        Assert.Equal("Alchemist", helper.Name);
        Assert.Equal("Free", helper.Status);

        var alert = Assert.Single(extras.EffectiveAlerts);
        Assert.Equal("info", alert.Severity);
        Assert.Equal("No Clan", alert.Title);

        Assert.Equal(["Builder Potion"], extras.EffectiveMagicItemsFull);
    }

    [Fact]
    public void Load_MissingFileOrInvalidDirectory_ReturnsNull()
    {
        Assert.Null(AccountExtrasReader.Load(null));
        Assert.Null(AccountExtrasReader.Load(string.Empty));
        Assert.Null(AccountExtrasReader.Load("   "));
        Assert.Null(AccountExtrasReader.Load(_tempDir));
        Assert.Null(AccountExtrasReader.Load(Path.Combine(_tempDir, "does_not_exist")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n\t  ")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("42")]
    [InlineData("\"not-an-object\"")]
    [InlineData("{bad json")]
    [InlineData("{\"gems\": \"not-a-number\"}")]
    [InlineData("{\"gems\": 100,}")]
    [InlineData("{\"shiny_ore\": 500")]
    public void Load_MalformedJson_ReturnsNullWithoutThrowing(string content)
    {
        File.WriteAllText(Path.Combine(_tempDir, AccountExtrasReader.FileName), content);
        var result = AccountExtrasReader.Load(_tempDir);
        Assert.Null(result);
    }

    [Fact]
    public void Formatter_UsesInvariantCultureEvenUnderIndianLocale()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            var indian = CultureInfo.GetCultureInfo("en-IN");
            CultureInfo.CurrentCulture = indian;
            CultureInfo.CurrentUICulture = indian;

            Assert.Equal("1,234,567", AccountExtrasFormatter.FormatCount(1_234_567));
            Assert.Equal("12,345,678", AccountExtrasFormatter.FormatCount(12_345_678L));
            Assert.Equal("—", AccountExtrasFormatter.FormatCount((int?)null));
            Assert.Equal("—", AccountExtrasFormatter.FormatCount((long?)null));

            Assert.Equal("125,000 / 150,000", AccountExtrasFormatter.FormatRatio(125_000, 150_000));
            Assert.Equal("— / 1,500", AccountExtrasFormatter.FormatRatio(null, 1_500));
            Assert.Equal("42,500", AccountExtrasFormatter.FormatRatio(42_500, null));
            Assert.Equal("—", AccountExtrasFormatter.FormatRatio(null, null));

            Assert.Equal("2/6", AccountExtrasFormatter.FormatPair(2, 6));
            Assert.Equal("—/6", AccountExtrasFormatter.FormatPair(null, 6));
            Assert.Equal("3", AccountExtrasFormatter.FormatPair(3, null));
            Assert.Equal("—", AccountExtrasFormatter.FormatPair(null, null));

            var now = new DateTimeOffset(2026, 12, 30, 20, 0, 0, TimeSpan.Zero);
            Assert.Equal("Audit <1m ago", AccountExtrasFormatter.FormatSnapshotAge("2026-12-30T19:59:45Z", now));
            Assert.Equal("Audit 15m ago", AccountExtrasFormatter.FormatSnapshotAge("2026-12-30T19:45:00Z", now));
            Assert.Equal("Audit 2.5h ago", AccountExtrasFormatter.FormatSnapshotAge("2026-12-30T17:30:00Z", now));
            Assert.Equal("Audit 3d ago", AccountExtrasFormatter.FormatSnapshotAge("2026-12-27T19:00:00Z", now));
            Assert.Equal("Audit snapshot", AccountExtrasFormatter.FormatSnapshotAge("bad-date", now));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Fact]
    public void Formatter_NormalizesAlertSeverityAndHelperTone()
    {
        Assert.Equal("ERROR", AccountExtrasFormatter.NormalizeAlertSeverity("critical"));
        Assert.Equal("WARN", AccountExtrasFormatter.NormalizeAlertSeverity("warning"));
        Assert.Equal("REWARD", AccountExtrasFormatter.NormalizeAlertSeverity("free"));
        Assert.Equal("INFO", AccountExtrasFormatter.NormalizeAlertSeverity(null));

        Assert.Equal("READY", AccountExtrasFormatter.NormalizeHelperTone("Ready"));
        Assert.Equal("READY", AccountExtrasFormatter.NormalizeHelperTone("Free now"));
        Assert.Equal("BUSY", AccountExtrasFormatter.NormalizeHelperTone("Cooldown"));
        Assert.Equal("MUTED", AccountExtrasFormatter.NormalizeHelperTone("Locked"));
    }
}
