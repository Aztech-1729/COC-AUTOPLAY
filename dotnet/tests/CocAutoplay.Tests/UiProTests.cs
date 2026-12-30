using System.Globalization;
using System.Text;
using CocAutoplay.App.Services;
using CocAutoplay.App.ViewModels;
using Xunit;

namespace CocAutoplay.Tests;

public sealed class UiProTests
{
    [Fact]
    public void ProfileConfigEditor_RoundTripPreservesCommentsUnrelatedKeysAndCreatesBackup()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"uipro-toml-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var path = Path.Combine(tempDir, "farmbot.toml");
        try
        {
            const string original = """
                # Top-level profile comment
                [device]
                mode = "ldplayer" # keep emulator mode
                ldplayer_index = 2

                [search]
                min_gold = 600000
                min_dark = 2500   # keep inline dark comment

                [upgrade]
                enabled = false # disabled initially
                only = ["Air Defense", "Wizard Tower"]

                [bot]
                # keep bot comment
                warn_snow = true
                claim_season_pass = true
                """;

            File.WriteAllText(path, original.Replace("\r\n", "\n", StringComparison.Ordinal), new UTF8Encoding(false));

            Assert.True(ProfileConfigEditor.TryLoadFromFile(path, out var loaded, out var err), err);
            Assert.Equal(2500, loaded.SearchMinDark);
            Assert.False(loaded.UpgradeEnabled);
            Assert.True(loaded.UpgradeHeroes);
            Assert.True(loaded.UpgradeBuildings);
            Assert.False(loaded.BotClaimTraderFree);
            Assert.False(loaded.BotClaimShopFree);
            Assert.True(loaded.BotWarnSnow);

            var edited = new ProfileEditableConfig(
                SearchMinDark: 5500,
                UpgradeEnabled: true,
                UpgradeHeroes: true,
                UpgradeBuildings: false,
                BotClaimTraderFree: true,
                BotClaimShopFree: false,
                BotWarnSnow: false);

            var result = ProfileConfigEditor.SaveToFile(path, edited);
            Assert.True(result.Success, result.Message);
            Assert.NotNull(result.BackupPath);
            Assert.True(File.Exists(result.BackupPath));

            var backupContent = File.ReadAllText(result.BackupPath!, Encoding.UTF8);
            Assert.Equal(original.Replace("\r\n", "\n", StringComparison.Ordinal), backupContent);

            var updated = File.ReadAllText(path, Encoding.UTF8);
            Assert.Contains("# Top-level profile comment", updated);
            Assert.Contains("mode = \"ldplayer\" # keep emulator mode", updated);
            Assert.Contains("ldplayer_index = 2", updated);
            Assert.Contains("min_gold = 600000", updated);
            Assert.Contains("min_dark = 5500   # keep inline dark comment", updated);
            Assert.Contains("enabled = true # disabled initially", updated);
            Assert.Contains("only = [\"Air Defense\", \"Wizard Tower\"]", updated);
            Assert.Contains("heroes = true", updated);
            Assert.Contains("buildings = false", updated);
            Assert.Contains("# keep bot comment", updated);
            Assert.Contains("claim_trader_free = true", updated);
            Assert.Contains("claim_shop_free = false", updated);
            Assert.Contains("warn_snow = false", updated);
            Assert.Contains("claim_season_pass = true", updated);

            Assert.True(ProfileConfigEditor.TryLoadFromFile(path, out var reloaded, out _));
            Assert.Equal(edited, reloaded);

            // Reject invalid negative min_dark cleanly without corrupting file
            var bad = ProfileConfigEditor.SaveToFile(path, edited with { SearchMinDark = -1 });
            Assert.False(bad.Success);
            Assert.Equal(updated, File.ReadAllText(path, Encoding.UTF8));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ProfileConfigEditor_InsertsMissingSectionsWithoutCorruptingExistingLines()
    {
        const string minimal = "[device]\nmode = \"ldplayer\"\n";
        var updated = ProfileConfigEditor.ApplyEdits(minimal, new ProfileEditableConfig(
            SearchMinDark: 3000,
            UpgradeEnabled: true,
            UpgradeHeroes: true,
            UpgradeBuildings: true,
            BotClaimTraderFree: false,
            BotClaimShopFree: true,
            BotWarnSnow: true));

        Assert.StartsWith("[device]\nmode = \"ldplayer\"\n", updated);
        Assert.Contains("[search]\nmin_dark = 3000", updated);
        Assert.Contains("[upgrade]\nenabled = true\nheroes = true\nbuildings = true", updated);
        Assert.Contains("[bot]\nclaim_trader_free = false\nclaim_shop_free = true\nwarn_snow = true", updated);
        Assert.EndsWith("\n", updated);
    }

    [Fact]
    public void HeroMaxLevelLookup_UsesVerifiedTh19CapsOnlyAndNeverInventsOthers()
    {
        Assert.Equal(115, CharacterRosterService.GetHeroMaxLevelForTownHall(19, 28000000));
        Assert.Equal(115, CharacterRosterService.GetHeroMaxLevelForTownHall(19, 28000001));
        Assert.Equal(90, CharacterRosterService.GetHeroMaxLevelForTownHall(19, 28000002));
        Assert.Equal(60, CharacterRosterService.GetHeroMaxLevelForTownHall(19, 28000004));
        Assert.Equal(100, CharacterRosterService.GetHeroMaxLevelForTownHall(19, 28000006));
        Assert.Equal(30, CharacterRosterService.GetHeroMaxLevelForTownHall(19, 28000007));

        // Unknown TH levels must return null (no invented caps)
        Assert.Null(CharacterRosterService.GetHeroMaxLevelForTownHall(0, 28000000));
        Assert.Null(CharacterRosterService.GetHeroMaxLevelForTownHall(13, 28000000));
        Assert.Null(CharacterRosterService.GetHeroMaxLevelForTownHall(17, 28000001));

        var maxedCard = new HeroCardViewModel
        {
            DataId = 28000000,
            ShortName = "King",
            FullName = "Barbarian King",
            Level = 115,
            MaxLevelForTh = 115,
            IsPresent = true,
            IsLocked = false,
            IsUpgrading = false
        };
        Assert.True(maxedCard.IsMaxedForTh);
        Assert.Equal("Lv.115 / 115 MAX", maxedCard.LevelDisplay);
        Assert.Equal(100.0, maxedCard.MaxProgressPercent);

        var progressCard = new HeroCardViewModel
        {
            DataId = 28000002,
            ShortName = "Warden",
            FullName = "Grand Warden",
            Level = 45,
            MaxLevelForTh = 90,
            IsPresent = true,
            IsLocked = false,
            IsUpgrading = false
        };
        Assert.False(progressCard.IsMaxedForTh);
        Assert.Equal("Lv.45 / 90", progressCard.LevelDisplay);
        Assert.Equal(50.0, progressCard.MaxProgressPercent);

        var unknownCapCard = new HeroCardViewModel
        {
            DataId = 28000001,
            ShortName = "Queen",
            FullName = "Archer Queen",
            Level = 75,
            MaxLevelForTh = null,
            IsPresent = true,
            IsLocked = false,
            IsUpgrading = false
        };
        Assert.False(unknownCapCard.HasMaxLevelForTh);
        Assert.Equal("Lv.75", unknownCapCard.LevelDisplay);
    }

    [Fact]
    public void TopEquipmentForHero_MapsVerifiedGroupsAndFiltersUnobtainedEpicLv1()
    {
        Assert.Equal(28000000, CharacterRosterService.GetEquipmentHeroId("Giant Gauntlet"));
        Assert.Equal(28000001, CharacterRosterService.GetEquipmentHeroId("Giant Arrow"));
        Assert.Equal(28000002, CharacterRosterService.GetEquipmentHeroId("Eternal Tome"));
        Assert.Equal(28000004, CharacterRosterService.GetEquipmentHeroId("Electro Boots"));
        Assert.Equal(28000006, CharacterRosterService.GetEquipmentHeroId("Portal Pendant"));
        Assert.Equal(28000007, CharacterRosterService.GetEquipmentHeroId("Revenge Deck"));

        var equipment = new List<RosterEntry>
        {
            new(90000000, "Barbarian Puppet", RosterCategory.Equipment, "equipment", 12, 18, 0, false, false, "BP", "Common"),
            new(90000010, "Giant Gauntlet", RosterCategory.Equipment, "equipment", 1, 27, 0, false, true, "GG", "Epic"), // unobtained Epic Lv.1
            new(90000014, "Spiky Ball", RosterCategory.Equipment, "equipment", 18, 27, 0, false, true, "SB", "Epic"),
            new(90000008, "Earthquake Boots", RosterCategory.Equipment, "equipment", 15, 18, 0, false, false, "EB", "Common"),
            new(90000017, "Giant Arrow", RosterCategory.Equipment, "equipment", 18, 18, 0, false, false, "GA", "Common"),
        };

        var kingTop = CharacterRosterService.GetTopEquipmentForHero(28000000, equipment, limit: 2);
        Assert.Equal(["Spiky Ball", "Earthquake Boots"], kingTop.Select(e => e.Name).ToArray());

        var queenTop = CharacterRosterService.GetTopEquipmentForHero(28000001, equipment, limit: 2);
        Assert.Equal(["Giant Arrow"], queenTop.Select(e => e.Name).ToArray());
    }

    [Fact]
    public void UpgradeOptimizer_ComputesExactDeficitWallDumpAndZeroFakeCosts()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-IN");

            var (dReady, ready, sReady) = UpgradeOptimizer.ComputeDeficit(150_000, 120_000, "Dark");
            Assert.Equal(0L, dReady);
            Assert.True(ready);
            Assert.Equal("READY", sReady);

            var (dNeed, notReady, sNeed) = UpgradeOptimizer.ComputeDeficit(87_600, 100_000, "Dark");
            Assert.Equal(12_400L, dNeed);
            Assert.False(notReady);
            Assert.Equal("Need +12,400 Dark", sNeed);

            var (dNone, noneReady, sNone) = UpgradeOptimizer.ComputeDeficit(500_000, null, "Gold");
            Assert.Null(dNone);
            Assert.False(noneReady);
            Assert.Equal("Cost n/a", sNone);

            const string upgradableJson = """
            {
              "buildings": {
                "town_hall": 13,
                "lab": 11,
                "on": "2026-12-30",
                "names": ["Archer Queen", "Air Defense", "Cannon", "Laboratory", "Grand Warden", "Barbarian King"],
                "items": [
                  { "name": "Archer Queen", "cost": 100000, "resource": "Dark", "time": 216000 },
                  { "name": "Air Defense", "cost": 5000000, "resource": "Gold", "time": 345600 }
                ]
              }
            }
            """;

            var candidates = UpgradeOptimizer.ParseCandidatesFromJson(upgradableJson);
            var result = UpgradeOptimizer.Compute(
                candidates,
                gold: 17_200_000, goldCap: 18_000_000,     // 95.6% -> wall dump!
                elixir: 17_500_000, elixirCap: 18_000_000, // 97.2% -> wall dump!
                dark: 87_600,
                limit: 5);

            Assert.True(result.ShowWallDumpBadge);
            Assert.True(result.WallDumpGold);
            Assert.True(result.WallDumpElixir);
            Assert.Equal("WALL DUMP · G+E", result.WallDumpBadgeText);
            Assert.Equal(5, result.Items.Count);

            // Ready item (Air Defense) ranks first, then smallest deficit (Archer Queen), then heroes/core with honest "Cost n/a"
            Assert.Equal("Air Defense", result.Items[0].Name);
            Assert.True(result.Items[0].IsReady);
            Assert.Equal("READY", result.Items[0].StatusText);
            Assert.Equal("5,000,000 Gold · 4d 0h", result.Items[0].CostMetaText);

            Assert.Equal("Archer Queen", result.Items[1].Name);
            Assert.Equal("Need +12,400 Dark", result.Items[1].StatusText);

            Assert.Equal("Cost n/a", result.Items[2].StatusText);
            Assert.False(result.Items[2].HasCostMeta);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void DiagnosticFilterHelper_CollapsesInfoByDefaultAndExpandsOnToggle()
    {
        var items = new List<DiagnosticIssueViewModel>
        {
            new() { Severity = "ERROR", AccountName = "A", FarmNumber = 1, Title = "Err", Detail = "d", ActionHint = "h" },
            new() { Severity = "WARN", AccountName = "B", FarmNumber = 2, Title = "Warn", Detail = "d", ActionHint = "h" },
            new() { Severity = "INFO", AccountName = "C", FarmNumber = 3, Title = "Info 1", Detail = "d", ActionHint = "h" },
            new() { Severity = "INFO", AccountName = "D", FarmNumber = 4, Title = "Info 2", Detail = "d", ActionHint = "h" },
        };

        Assert.Equal(2, DiagnosticFilterHelper.CountActionable(items));
        Assert.Equal(2, DiagnosticFilterHelper.CountInfo(items));

        var collapsed = DiagnosticFilterHelper.Filter(items, showInfo: false);
        Assert.Equal(["ERROR", "WARN"], collapsed.Select(i => i.Severity).ToArray());

        var expanded = DiagnosticFilterHelper.Filter(items, showInfo: true);
        Assert.Equal(4, expanded.Count);
    }
}
