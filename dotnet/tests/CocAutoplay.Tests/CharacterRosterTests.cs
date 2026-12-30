using System.Globalization;
using CocAutoplay.App.Services;
using CocAutoplay.App.ViewModels;
using Xunit;

namespace CocAutoplay.Tests;

public sealed class CharacterRosterTests
{
    private const string SampleVillageJson = """
    {
      "export": {
        "tag": "#YQC0GPPU0",
        "timestamp": 1798598045,
        "buildings": [
          { "data": 1000001, "lvl": 13 }
        ],
        "buildings2": [
          { "data": 1000034, "lvl": 9 }
        ],
        "heroes": [
          { "data": 28000006, "lvl": 47, "timer": 158712 },
          { "data": 28000000, "lvl": 75 },
          { "data": 28000004, "lvl": 18, "timer": 28413 },
          { "data": 28000001, "lvl": 75 },
          { "data": 28000002, "lvl": 44, "timer": 158033 }
        ],
        "heroes2": [
          { "data": 28000005, "lvl": 16 },
          { "data": 28000003, "lvl": 30 }
        ],
        "units": [
          { "data": 4000195, "lvl": 3 },
          { "data": 4000011, "lvl": 10, "timer": 43200 },
          { "data": 4000008, "lvl": 8 },
          { "data": 4000000, "lvl": 9 },
          { "data": 4000051, "lvl": 2 }
        ],
        "siege_machines": [
          { "data": 4000087, "lvl": 4 },
          { "data": 4000052, "lvl": 4 },
          { "data": 4000051, "lvl": 3 }
        ],
        "spells": [
          { "data": 26000009, "lvl": 6 },
          { "data": 26000002, "lvl": 6, "timer": 7200 },
          { "data": 26000000, "lvl": 9 }
        ],
        "pets": [
          { "data": 73000003, "lvl": 5 }
        ],
        "equipment": [
          { "data": 90000000, "lvl": 9 },
          { "data": 90000010, "lvl": 13 },
          { "data": 90000017, "lvl": 18 },
          { "data": 90000015, "lvl": 13 },
          { "data": 90000062, "lvl": 1 },
          { "data": 90000004, "lvl": 13 }
        ],
        "units2": [
          { "data": 4000070, "lvl": 14 },
          { "data": 4000031, "lvl": 14 },
          { "data": 4000041, "lvl": 18 }
        ]
      }
    }
    """;

    private static readonly Dictionary<int, string> TestNames = new()
    {
        [28000000] = "Barbarian King",
        [28000001] = "Archer Queen",
        [28000002] = "Grand Warden",
        [28000003] = "Battle Machine",
        [28000004] = "Royal Champion",
        [28000005] = "Battle Copter",
        [28000006] = "Minion Prince",
        [4000000] = "Barbarian",
        [4000008] = "Dragon",
        [4000011] = "Hog Rider",
        [4000031] = "Raged Barbarian",
        [4000041] = "Baby Dragon",
        [4000051] = "Wall Wrecker",
        [4000052] = "Battle Blimp",
        [4000070] = "Hog Glider",
        [4000087] = "Log Launcher",
        [4000195] = "Barch Squad",
        [26000000] = "Lightning Spell",
        [26000002] = "Rage Spell",
        [26000009] = "Poison Spell",
        [73000003] = "Unicorn",
    };

    [Fact]
    public void ParseFromJson_CategorizesAndSortsFullVillage()
    {
        var roster = CharacterRosterService.ParseFromJson(SampleVillageJson, nameOverrides: TestNames);

        Assert.Equal("#YQC0GPPU0", roster.PlayerTag);
        Assert.Equal(13, roster.TownHall);
        Assert.Equal(9, roster.BuilderHall);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1798598045), roster.ExportUtc);

        // Home heroes strictly follow canonical order: BK, AQ, GW, RC, MP
        Assert.Equal([28000000, 28000001, 28000002, 28000004, 28000006], roster.HomeHeroes.Select(h => h.DataId).ToArray());
        Assert.Equal(158033, roster.HomeHeroes.Single(h => h.DataId == 28000002).TimerSeconds);

        // Builder heroes separated cleanly into BuilderHeroes (BM then BC)
        Assert.Equal([28000003, 28000005], roster.BuilderHeroes.Select(h => h.DataId).ToArray());
        Assert.All(roster.BuilderHeroes, h => Assert.Equal("heroes", h.SpriteCategory));

        // Home troops: Elixir -> Dark -> Squad; Siege ID 4000051 routed out to SiegeMachines once without duplication
        Assert.Equal([4000000, 4000008, 4000011, 4000195], roster.HomeTroops.Select(u => u.DataId).ToArray());
        Assert.Equal(["Elixir", "Elixir", "Dark", "Squad"], roster.HomeTroops.Select(u => u.SubGroup).ToArray());
        Assert.Equal(43200, roster.HomeTroops.Single(u => u.DataId == 4000011).TimerSeconds);

        // Sieges sorted by DataId and deduplicated
        Assert.Equal([4000051, 4000052, 4000087], roster.SiegeMachines.Select(s => s.DataId).ToArray());
        Assert.All(roster.SiegeMachines, s => Assert.Equal("sieges", s.SpriteCategory));

        // Spells: Elixir -> Dark
        Assert.Equal([26000000, 26000002, 26000009], roster.Spells.Select(s => s.DataId).ToArray());
        Assert.Equal(["Elixir", "Elixir", "Dark"], roster.Spells.Select(s => s.SubGroup).ToArray());

        // Pets
        Assert.Single(roster.Pets);
        Assert.Equal("Unicorn", roster.Pets[0].Name);
        Assert.Equal("pets", roster.Pets[0].SpriteCategory);

        // Equipment: highest level first, then Epic before Common, then name ascending
        Assert.Equal(
            [90000017, 90000015, 90000010, 90000004, 90000000, 90000062],
            roster.Equipment.Select(e => e.DataId).ToArray());
        Assert.Equal("Giant Arrow", roster.Equipment[0].Name);
        Assert.Equal(CharacterRosterService.CommonEquipmentMaxLevel, roster.Equipment[0].MaxLevel);
        Assert.True(roster.Equipment[1].IsEpicEquipment);
        Assert.Equal(CharacterRosterService.EpicEquipmentMaxLevel, roster.Equipment[1].MaxLevel);
        Assert.Equal("Equipment #62", roster.Equipment[^1].Name);
        Assert.Equal(0, roster.Equipment[^1].MaxLevel);

        // Builder troops sorted cleanly
        Assert.Equal([4000031, 4000041, 4000070], roster.BuilderTroops.Select(u => u.DataId).ToArray());
        Assert.Equal(5, roster.BuilderBaseCount);
        Assert.Equal(4 + 3 + 3 + 1 + 6 + 5, roster.TotalArmyCount);
    }

    [Fact]
    public void ParseFromJson_MissingOrCorrupted_ReturnsEmptyCleanly()
    {
        Assert.Same(VillageRoster.Empty, CharacterRosterService.ParseFromJson(null));
        Assert.Same(VillageRoster.Empty, CharacterRosterService.ParseFromJson("   "));
        Assert.Same(VillageRoster.Empty, CharacterRosterService.ParseFromJson("{not valid json"));
        Assert.Same(VillageRoster.Empty, CharacterRosterService.ParseFromJson("""{"other": true}"""));
        Assert.Same(VillageRoster.Empty, CharacterRosterService.ParseFromJson("""{"export": []}"""));
        Assert.Same(VillageRoster.Empty, CharacterRosterService.LoadFromFile(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.json")));
    }

    [Fact]
    public void BuildPortraitUri_And_InvariantFormatting_WorkUnderEnInCulture()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-IN");

            var uri = CharacterRosterService.BuildPortraitUri("heroes", 28000000);
            Assert.Equal("avares://CocAutoplay.App/Assets/characters/heroes/28000000.png", uri.OriginalString);

            Assert.Equal("BK", CharacterRosterService.BuildMonogram("Barbarian King"));
            Assert.Equal("PK", CharacterRosterService.BuildMonogram("P.E.K.K.A"));
            Assert.Equal("BA", CharacterRosterService.BuildMonogram("Barbarian"));
            Assert.Equal("#62", CharacterRosterService.BuildMonogram("Equipment #62"));

            var tile = new RosterTileViewModel
            {
                DataId = 90000017,
                Name = "Giant Arrow",
                ShortName = "Giant Arrow",
                Category = RosterCategory.Equipment,
                SpriteCategory = "equipment",
                Level = 18,
                MaxLevel = 18,
                IsEpic = false,
                IsUpgrading = false,
                IsGoblinExtra = false,
                Monogram = "GA",
                SubGroup = "Common",
                PortraitImage = null
            };
            Assert.Equal("MAX 18", tile.LevelBadgeText);
            Assert.True(tile.ShowMonogramFallback);
            Assert.False(tile.HasPortraitImage);
            Assert.Contains("Level 18/18", tile.AccessibilityName);
            Assert.DoesNotContain(',', tile.LevelBadgeText);

            var roster = CharacterRosterService.ParseFromJson(SampleVillageJson, nameOverrides: TestNames);
            var exportUtc = DateTimeOffset.FromUnixTimeSeconds(1798598045);
            var hogEntry = roster.HomeTroops.Single(u => u.DataId == 4000011);
            var labRow = new ActiveUpgradeRowViewModel
            {
                AccountName = "Rehaan",
                Name = "Hog Rider",
                Category = "Lab",
                CurrentLevel = 10,
                TargetLevel = 11,
                IsHelperCooldown = false,
                IsGoblinExtra = false,
                ExportUtc = exportUtc,
                EndUtc = exportUtc.AddSeconds(43200),
                InitialDurationSeconds = 43200
            };

            var matched = CharacterRosterService.MatchActiveUpgrade(hogEntry, [labRow]);
            Assert.Same(labRow, matched);
            var nonHeroMatch = CharacterRosterService.MatchActiveUpgrade(
                roster.BuilderHeroes.Single(h => h.DataId == 28000003),
                [labRow]);
            Assert.Null(nonHeroMatch);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void LoadFromFile_UsesCacheAndInvalidatesOnWrite()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"roster-cache-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tempPath, """{"export":{"tag":"#FIRST","heroes":[{"data":28000000,"lvl":10}]}}""");
            var first = CharacterRosterService.LoadFromFile(tempPath);
            var second = CharacterRosterService.LoadFromFile(tempPath);
            Assert.Same(first, second);
            Assert.Equal("#FIRST", first.PlayerTag);

            File.WriteAllText(tempPath, """{"export":{"tag":"#SECOND","heroes":[{"data":28000000,"lvl":42},{"data":28000001,"lvl":45}]}}""");
            var updated = CharacterRosterService.LoadFromFile(tempPath);
            Assert.NotSame(first, updated);
            Assert.Equal("#SECOND", updated.PlayerTag);
            Assert.Equal(2, updated.HomeHeroes.Count);

            File.Delete(tempPath);
            Assert.Same(VillageRoster.Empty, CharacterRosterService.LoadFromFile(tempPath));
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }
}
