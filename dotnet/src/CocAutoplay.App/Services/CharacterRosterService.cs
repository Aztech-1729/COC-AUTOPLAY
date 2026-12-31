using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CocAutoplay.App.ViewModels;

namespace CocAutoplay.App.Services;

public enum RosterCategory
{
    HomeHero,
    HomeTroop,
    Spell,
    SiegeMachine,
    Pet,
    Equipment,
    BuilderHero,
    BuilderTroop
}

public sealed record RosterEntry(
    int DataId,
    string Name,
    RosterCategory Category,
    string SpriteCategory,
    int Level,
    int MaxLevel,
    int TimerSeconds,
    bool IsGoblinExtra,
    bool IsEpicEquipment,
    string Monogram,
    string SubGroup);

public sealed record VillageRoster(
    string PlayerTag,
    int TownHall,
    int BuilderHall,
    DateTimeOffset? ExportUtc,
    IReadOnlyList<RosterEntry> HomeHeroes,
    IReadOnlyList<RosterEntry> HomeTroops,
    IReadOnlyList<RosterEntry> Spells,
    IReadOnlyList<RosterEntry> SiegeMachines,
    IReadOnlyList<RosterEntry> Pets,
    IReadOnlyList<RosterEntry> Equipment,
    IReadOnlyList<RosterEntry> BuilderHeroes,
    IReadOnlyList<RosterEntry> BuilderTroops)
{
    public static VillageRoster Empty { get; } = new(
        string.Empty, 0, 0, null, [], [], [], [], [], [], [], []);

    public int BuilderBaseCount => BuilderHeroes.Count + BuilderTroops.Count;

    public int TotalArmyCount =>
        HomeTroops.Count + Spells.Count + SiegeMachines.Count +
        Pets.Count + Equipment.Count + BuilderBaseCount;
}

/// <summary>
/// Read-only parser and stat-cached loader for each account's <c>village.json</c>
/// character roster (heroes, troops, spells, sieges, pets, hero equipment, and Builder Base),
/// paired with safe <c>avares://</c> portrait loading and monogram fallbacks.
/// </summary>
public static class CharacterRosterService
{
    public const int CommonEquipmentMaxLevel = 18;
    public const int EpicEquipmentMaxLevel = 27;

    private static readonly int[] HomeHeroOrder =
    [
        28000000, // Barbarian King
        28000001, // Archer Queen
        28000002, // Grand Warden
        28000004, // Royal Champion
        28000006, // Minion Prince
        28000007, // Dragon Duke
    ];

    private static readonly HashSet<int> BuilderHeroIds =
    [
        28000003, // Battle Machine
        28000005, // Battle Copter
    ];

    private static readonly HashSet<int> SiegeMachineIds =
    [
        4000051, // Wall Wrecker
        4000052, // Battle Blimp
        4000062, // Stone Slammer
        4000075, // Siege Barracks
        4000087, // Log Launcher
        4000091, // Flame Flinger
        4000092, // Battle Drill
        4000135, // Troop Launcher
        4000188, // Sky Wagon
    ];

    private static readonly HashSet<int> DarkTroopIds =
    [
        4000010, // Minion
        4000011, // Hog Rider
        4000012, // Valkyrie
        4000013, // Golem
        4000015, // Witch
        4000017, // Lava Hound
        4000022, // Bowler
        4000058, // Ice Golem
        4000082, // Headhunter
        4000097, // Apprentice Warden
        4000123, // Druid
        4000150, // Furnace
    ];

    private static readonly HashSet<int> DarkSpellIds =
    [
        26000009, // Poison Spell
        26000010, // Earthquake Spell
        26000011, // Haste Spell
        26000017, // Skeleton Spell
        26000028, // Bat Spell
        26000070, // Overgrowth Spell
        26000109, // Ice Block Spell
    ];

    // Verified against farmbot/gamedata.py (Clash static data + Nov 2026 update).
    private static readonly Dictionary<int, string> EquipmentNames = new()
    {
        [90000000] = "Barbarian Puppet",
        [90000001] = "Rage Vial",
        [90000002] = "Archer Puppet",
        [90000003] = "Invisibility Vial",
        [90000004] = "Eternal Tome",
        [90000005] = "Life Gem",
        [90000006] = "Seeking Shield",
        [90000007] = "Royal Gem",
        [90000008] = "Earthquake Boots",
        [90000009] = "Hog Rider Puppet",
        [90000010] = "Giant Gauntlet",
        [90000011] = "Vampstache",
        [90000012] = "Haste Vial",
        [90000013] = "Rocket Spear",
        [90000014] = "Spiky Ball",
        [90000015] = "Frozen Arrow",
        [90000016] = "Monolith Arrow",
        [90000017] = "Giant Arrow",
        [90000019] = "Heroic Torch",
        [90000020] = "Healer Puppet",
        [90000022] = "Fireball",
        [90000024] = "Rage Gem",
        [90000032] = "Snake Bracelet",
        [90000034] = "Healing Tome",
        [90000035] = "Dark Crown",
        [90000039] = "Magic Mirror",
        [90000040] = "Electro Boots",
        [90000041] = "Lavaloon Puppet",
        [90000042] = "Henchmen Puppet",
        [90000043] = "Dark Orb",
        [90000044] = "Metal Pants",
        [90000047] = "Noble Iron",
        [90000048] = "Action Figure",
        [90000049] = "Meteor Staff",
        [90000050] = "Frost Flake",
        [90000051] = "Stick Horse",
        [90000052] = "Fire Heart",
        [90000053] = "Rocket Backpack",
        [90000056] = "Stun Blaster",
        [90000057] = "Flame Blower",
        [90000059] = "Electro Fangs",
        [90000060] = "Revenge Deck",
        [90000061] = "Portal Pendant",
    };

    private static readonly HashSet<string> EpicEquipmentNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Giant Gauntlet", "Spiky Ball", "Snake Bracelet", "Stick Horse",
        "Frozen Arrow", "Magic Mirror", "Action Figure", "Monolith Arrow",
        "Fireball", "Lavaloon Puppet", "Heroic Torch",
        "Rocket Spear", "Electro Boots", "Frost Flake",
        "Dark Crown", "Meteor Staff", "Portal Pendant",
        "Rocket Backpack", "Revenge Deck",
    };

    private static readonly Dictionary<int, string> FallbackHeroNames = new()
    {
        [28000000] = "Barbarian King",
        [28000001] = "Archer Queen",
        [28000002] = "Grand Warden",
        [28000003] = "Battle Machine",
        [28000004] = "Royal Champion",
        [28000005] = "Battle Copter",
        [28000006] = "Minion Prince",
        [28000007] = "Dragon Duke",
    };

    // Verified against farmbot/coc_caps.py (TH19_MAX_LEVELS). Only verified TH caps are listed;
    // unknown TH levels return null rather than inventing numbers.
    private static readonly Dictionary<int, int> Th19HeroMaxLevels = new()
    {
        [28000000] = 115, // Barbarian King
        [28000001] = 115, // Archer Queen
        [28000002] = 90,  // Grand Warden
        [28000004] = 60,  // Royal Champion
        [28000006] = 100, // Minion Prince
        [28000007] = 30,  // Dragon Duke
    };

    // Verified against farmbot/tasks/row_names.py (_BY_HERO).
    private static readonly Dictionary<int, string[]> EquipmentNamesByHeroId = new()
    {
        [28000000] = ["Barbarian Puppet", "Rage Vial", "Earthquake Boots", "Vampstache", "Giant Gauntlet", "Spiky Ball", "Snake Bracelet", "Stick Horse"],
        [28000001] = ["Archer Puppet", "Invisibility Vial", "Giant Arrow", "Healer Puppet", "Frozen Arrow", "Magic Mirror", "Action Figure", "Monolith Arrow"],
        [28000002] = ["Eternal Tome", "Life Gem", "Rage Gem", "Healing Tome", "Fireball", "Lavaloon Puppet", "Heroic Torch"],
        [28000004] = ["Royal Gem", "Seeking Shield", "Haste Vial", "Hog Rider Puppet", "Rocket Spear", "Electro Boots", "Frost Flake"],
        [28000006] = ["Henchmen Puppet", "Dark Orb", "Metal Pants", "Noble Iron", "Dark Crown", "Meteor Staff", "Portal Pendant"],
        [28000007] = ["Fire Heart", "Flame Blower", "Stun Blaster", "Electro Fangs", "Rocket Backpack", "Revenge Deck"],
    };

    private static readonly Dictionary<string, int> HeroIdByEquipmentName = BuildHeroIdByEquipmentName();

    private static Dictionary<string, int> BuildHeroIdByEquipmentName()
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (heroId, names) in EquipmentNamesByHeroId)
        {
            foreach (var name in names)
                map[name] = heroId;
        }
        return map;
    }

    private static readonly ConcurrentDictionary<string, (long Length, DateTime LastWriteUtc, VillageRoster Roster)> RosterCache
        = new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, Bitmap?> PortraitCache
        = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Lazy<Dictionary<int, string>> EntityNames = new(LoadEntityNames);

    public static Uri BuildPortraitUri(string spriteCategory, int dataId) =>
        new($"avares://CocAutoplay.App/Assets/characters/{spriteCategory}/{dataId.ToString(CultureInfo.InvariantCulture)}.png");

    /// <summary>
    /// Returns a shared cached portrait <see cref="Bitmap"/> when embedded at
    /// <c>avares://CocAutoplay.App/Assets/characters/{spriteCategory}/{dataId}.png</c>,
    /// or <c>null</c> so callers render a clean monogram fallback. Never dispose the returned instance.
    /// </summary>
    public static Bitmap? TryGetPortraitBitmap(string spriteCategory, int dataId)
    {
        if (string.IsNullOrWhiteSpace(spriteCategory) || dataId <= 0)
            return null;

        var key = string.Create(CultureInfo.InvariantCulture, $"{spriteCategory}/{dataId}");
        return PortraitCache.GetOrAdd(key, static (_, args) => LoadPortraitBitmap(args.Category, args.DataId), (Category: spriteCategory, DataId: dataId));
    }

    private static Bitmap? LoadPortraitBitmap(string spriteCategory, int dataId)
    {
        try
        {
            var uri = BuildPortraitUri(spriteCategory, dataId);
            if (!AssetLoader.Exists(uri))
                return null;

            using var stream = AssetLoader.Open(uri);
            return new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }

    public static string BuildCacheSignature(string? workspaceRoot, string? instanceDir, string accountName)
    {
        var path = ResolveVillagePath(workspaceRoot, instanceDir, accountName);
        if (path is null)
            return string.Empty;

        try
        {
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

    public static string? ResolveVillagePath(string? workspaceRoot, string? instanceDir, string accountName)
    {
        if (!string.IsNullOrWhiteSpace(instanceDir))
        {
            var primary = Path.Combine(instanceDir, "village.json");
            if (File.Exists(primary))
                return primary;
        }

        if (!string.IsNullOrWhiteSpace(workspaceRoot) && !string.IsNullOrWhiteSpace(accountName))
        {
            var fallback = Path.Combine(workspaceRoot, "profiles", $"{accountName}.village.json");
            if (File.Exists(fallback))
                return fallback;
        }

        return null;
    }

    public static VillageRoster LoadFromInstance(string? workspaceRoot, string? instanceDir, string accountName)
    {
        var path = ResolveVillagePath(workspaceRoot, instanceDir, accountName);
        return path is null ? VillageRoster.Empty : LoadFromFile(path);
    }

    public static VillageRoster LoadFromFile(string villagePath)
    {
        if (string.IsNullOrWhiteSpace(villagePath) || !File.Exists(villagePath))
        {
            if (!string.IsNullOrWhiteSpace(villagePath))
                RosterCache.TryRemove(villagePath, out _);
            return VillageRoster.Empty;
        }

        try
        {
            var fi = new FileInfo(villagePath);
            if (RosterCache.TryGetValue(villagePath, out var cached) &&
                cached.Length == fi.Length && cached.LastWriteUtc == fi.LastWriteTimeUtc)
            {
                return cached.Roster;
            }

            var json = File.ReadAllText(villagePath);
            var roster = ParseFromJson(json, new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero));
            RosterCache[villagePath] = (fi.Length, fi.LastWriteTimeUtc, roster);
            return roster;
        }
        catch
        {
            return VillageRoster.Empty;
        }
    }

    public static VillageRoster ParseFromJson(
        string? json,
        DateTimeOffset? fallbackUtc = null,
        IReadOnlyDictionary<int, string>? nameOverrides = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            return VillageRoster.Empty;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("export", out var exp) ||
                exp.ValueKind != JsonValueKind.Object)
            {
                return VillageRoster.Empty;
            }

            var tag = exp.TryGetProperty("tag", out var tagEl) && tagEl.ValueKind == JsonValueKind.String
                ? tagEl.GetString() ?? string.Empty
                : string.Empty;

            DateTimeOffset? exportUtc = fallbackUtc;
            if (exp.TryGetProperty("timestamp", out var tsEl) &&
                tsEl.ValueKind == JsonValueKind.Number &&
                tsEl.TryGetInt64(out var unixSec) &&
                unixSec > 0 &&
                unixSec <= 253_402_300_799L)
            {
                exportUtc = DateTimeOffset.FromUnixTimeSeconds(unixSec);
            }

            var th = FindBuildingLevel(exp, "buildings", 1000001);
            var bh = FindBuildingLevel(exp, "buildings2", 1000034);

            var homeHeroes = new List<RosterEntry>();
            var homeTroops = new List<RosterEntry>();
            var spells = new List<RosterEntry>();
            var sieges = new List<RosterEntry>();
            var pets = new List<RosterEntry>();
            var equipment = new List<RosterEntry>();
            var builderHeroes = new List<RosterEntry>();
            var builderTroops = new List<RosterEntry>();

            foreach (var (id, lvl, timer, extra) in EnumerateSection(exp, "heroes"))
            {
                if (BuilderHeroIds.Contains(id))
                    builderHeroes.Add(CreateEntry(id, lvl, timer, extra, RosterCategory.BuilderHero, "heroes", "BB Hero", nameOverrides));
                else
                    homeHeroes.Add(CreateEntry(id, lvl, timer, extra, RosterCategory.HomeHero, "heroes", "Hero", nameOverrides));
            }

            foreach (var (id, lvl, timer, extra) in EnumerateSection(exp, "heroes2"))
            {
                builderHeroes.Add(CreateEntry(id, lvl, timer, extra, RosterCategory.BuilderHero, "heroes", "BB Hero", nameOverrides));
            }

            foreach (var (id, lvl, timer, extra) in EnumerateSection(exp, "units"))
            {
                if (SiegeMachineIds.Contains(id))
                {
                    sieges.Add(CreateEntry(id, lvl, timer, extra, RosterCategory.SiegeMachine, "sieges", "Siege", nameOverrides));
                }
                else
                {
                    var sub = id >= 4000195 && id <= 4000206
                        ? "Squad"
                        : DarkTroopIds.Contains(id) ? "Dark" : "Elixir";
                    homeTroops.Add(CreateEntry(id, lvl, timer, extra, RosterCategory.HomeTroop, "units", sub, nameOverrides));
                }
            }

            foreach (var (id, lvl, timer, extra) in EnumerateSection(exp, "siege_machines"))
            {
                if (sieges.All(s => s.DataId != id))
                    sieges.Add(CreateEntry(id, lvl, timer, extra, RosterCategory.SiegeMachine, "sieges", "Siege", nameOverrides));
            }

            foreach (var (id, lvl, timer, extra) in EnumerateSection(exp, "spells"))
            {
                var sub = DarkSpellIds.Contains(id) ? "Dark" : "Elixir";
                spells.Add(CreateEntry(id, lvl, timer, extra, RosterCategory.Spell, "spells", sub, nameOverrides));
            }

            foreach (var (id, lvl, timer, extra) in EnumerateSection(exp, "pets"))
            {
                pets.Add(CreateEntry(id, lvl, timer, extra, RosterCategory.Pet, "pets", "Pet", nameOverrides));
            }

            foreach (var (id, lvl, timer, extra) in EnumerateSection(exp, "equipment"))
            {
                equipment.Add(CreateEquipmentEntry(id, lvl, timer, extra, nameOverrides));
            }

            foreach (var (id, lvl, timer, extra) in EnumerateSection(exp, "units2"))
            {
                builderTroops.Add(CreateEntry(id, lvl, timer, extra, RosterCategory.BuilderTroop, "units", "BB Troop", nameOverrides));
            }

            homeHeroes.Sort(CompareHomeHeroes);
            homeTroops.Sort(CompareHomeTroops);
            spells.Sort(CompareSpells);
            sieges.Sort(static (a, b) => a.DataId.CompareTo(b.DataId));
            pets.Sort(static (a, b) => a.DataId.CompareTo(b.DataId));
            equipment.Sort(CompareEquipment);
            builderHeroes.Sort(static (a, b) => a.DataId.CompareTo(b.DataId));
            builderTroops.Sort(static (a, b) => a.DataId.CompareTo(b.DataId));

            return new VillageRoster(
                PlayerTag: tag,
                TownHall: th,
                BuilderHall: bh,
                ExportUtc: exportUtc,
                HomeHeroes: homeHeroes,
                HomeTroops: homeTroops,
                Spells: spells,
                SiegeMachines: sieges,
                Pets: pets,
                Equipment: equipment,
                BuilderHeroes: builderHeroes,
                BuilderTroops: builderTroops);
        }
        catch
        {
            return VillageRoster.Empty;
        }
    }

    public static string ResolveName(
        int dataId,
        RosterCategory category,
        IReadOnlyDictionary<int, string>? nameOverrides = null)
    {
        if (nameOverrides is not null && nameOverrides.TryGetValue(dataId, out var overridden) && !string.IsNullOrWhiteSpace(overridden))
            return overridden;

        if (category == RosterCategory.Equipment)
        {
            if (EquipmentNames.TryGetValue(dataId, out var eqName))
                return eqName;
            var shortNum = dataId >= 90000000 ? dataId - 90000000 : dataId;
            return string.Create(CultureInfo.InvariantCulture, $"Equipment #{shortNum}");
        }

        if (EntityNames.Value.TryGetValue(dataId, out var fromData) && !string.IsNullOrWhiteSpace(fromData))
            return fromData;

        if (FallbackHeroNames.TryGetValue(dataId, out var heroName))
            return heroName;

        var prefix = category switch
        {
            RosterCategory.HomeHero or RosterCategory.BuilderHero => "Hero",
            RosterCategory.Spell => "Spell",
            RosterCategory.SiegeMachine => "Siege",
            RosterCategory.Pet => "Pet",
            RosterCategory.BuilderTroop => "BB Troop",
            _ => "Troop"
        };
        return string.Create(CultureInfo.InvariantCulture, $"{prefix} #{dataId}");
    }

    public static bool IsEpicEquipment(int dataId, string? resolvedName = null)
    {
        var name = resolvedName ?? ResolveName(dataId, RosterCategory.Equipment);
        return EpicEquipmentNames.Contains(name);
    }

    /// <summary>
    /// Returns the verified maximum hero level for <paramref name="townHall"/> from
    /// <c>farmbot/coc_caps.py</c>, or <c>null</c> when that Town Hall's cap is not verified there.
    /// Never invents caps.
    /// </summary>
    public static int? GetHeroMaxLevelForTownHall(int townHall, int heroDataId) =>
        townHall == 19 && Th19HeroMaxLevels.TryGetValue(heroDataId, out var max) ? max : null;

    /// <summary>
    /// Returns the canonical hero DataId that owns <paramref name="equipmentName"/> per
    /// <c>farmbot/tasks/row_names.py</c> (<c>_BY_HERO</c>), or <c>null</c> if ungrouped.
    /// </summary>
    public static int? GetEquipmentHeroId(string? equipmentName) =>
        !string.IsNullOrWhiteSpace(equipmentName) && HeroIdByEquipmentName.TryGetValue(equipmentName.Trim(), out var id)
            ? id
            : null;

    /// <summary>
    /// Selects up to <paramref name="limit"/> highest-level owned equipment pieces belonging to
    /// <paramref name="heroDataId"/> (Epic pieces at Lv.1 are excluded per <c>farmbot/upgradable.py</c>,
    /// since the export lists unobtained Epics at Lv.1).
    /// </summary>
    public static IReadOnlyList<RosterEntry> GetTopEquipmentForHero(
        int heroDataId,
        IReadOnlyList<RosterEntry> equipment,
        int limit = 2)
    {
        if (heroDataId <= 0 || equipment.Count == 0 || limit <= 0)
            return [];

        return equipment
            .Where(e => e.Category == RosterCategory.Equipment &&
                        GetEquipmentHeroId(e.Name) == heroDataId &&
                        (!e.IsEpicEquipment || e.Level > 1))
            .OrderByDescending(static e => e.Level)
            .ThenByDescending(static e => e.IsEpicEquipment)
            .ThenBy(static e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToList();
    }

    public static string? ResolveUpgradablePath(string? workspaceRoot, string? instanceDir, string accountName)
    {
        if (!string.IsNullOrWhiteSpace(instanceDir))
        {
            var primary = Path.Combine(instanceDir, "upgradable.json");
            if (File.Exists(primary))
                return primary;
        }

        if (!string.IsNullOrWhiteSpace(workspaceRoot) && !string.IsNullOrWhiteSpace(accountName))
        {
            var fallback = Path.Combine(workspaceRoot, "profiles", $"{accountName}.upgradable.json");
            if (File.Exists(fallback))
                return fallback;
        }

        return null;
    }

    public static string BuildUpgradableCacheSignature(string? workspaceRoot, string? instanceDir, string accountName)
    {
        var path = ResolveUpgradablePath(workspaceRoot, instanceDir, accountName);
        if (path is null)
            return string.Empty;

        try
        {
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

    public static string BuildMonogram(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "??";

        var trimmed = name.Trim();
        switch (trimmed)
        {
            case "P.E.K.K.A": return "PK";
            case "Power P.E.K.K.A": return "PP";
            case "M.E.C.H.A": return "MC";
            case "C.O.O.K.I.E": return "CK";
            case "K.A.N.E": return "KN";
            case "L.A.S.S.I": return "LA";
            case "Balloon": return "BL";
            case "Bomber": return "BM";
            case "Bowler": return "BW";
            case "Giant": return "GN";
            case "Goblin": return "GB";
        }
        var hashIdx = trimmed.IndexOf('#');
        if (hashIdx >= 0 && hashIdx < trimmed.Length - 1)
        {
            var digits = trimmed[(hashIdx + 1)..];
            return digits.Length <= 3 ? $"#{digits}" : $"#{digits[^2..]}";
        }

        // Split into meaningful alphanumeric tokens (handles "P.E.K.K.A", "Wall Breaker", "L.A.S.S.I").
        var tokens = trimmed.Split([' ', '.', '-', '_'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length >= 2)
        {
            var c1 = char.ToUpperInvariant(tokens[0][0]);
            var c2 = char.ToUpperInvariant(tokens[1][0]);
            return string.Concat(c1, c2);
        }

        var single = tokens.Length == 1 ? tokens[0] : trimmed;
        if (single.Length >= 2)
            return single[..2].ToUpperInvariant();
        return single.ToUpperInvariant();
    }

    public static ActiveUpgradeRowViewModel? MatchActiveUpgrade(
        RosterEntry entry,
        IReadOnlyList<CocAutoplay.App.ViewModels.ActiveUpgradeRowViewModel> activeRows)
    {
        for (var i = 0; i < activeRows.Count; i++)
        {
            var row = activeRows[i];
            if (row.IsHelperCooldown)
                continue;

            var categoryMatches = entry.Category switch
            {
                RosterCategory.HomeHero => row.Category == "Hero",
                RosterCategory.BuilderHero => row.Category == "Builder Base",
                RosterCategory.BuilderTroop => row.Category == "Builder Base",
                RosterCategory.HomeTroop => row.Category == "Lab",
                RosterCategory.Spell => row.Category == "Lab",
                RosterCategory.SiegeMachine => row.Category == "Lab",
                RosterCategory.Pet => row.Category == "Pet",
                _ => false
            };

            if (categoryMatches && string.Equals(row.Name, entry.Name, StringComparison.OrdinalIgnoreCase))
                return row;
        }

        return null;
    }

    public static string CompactDisplayName(string name) => name switch
    {
        "Lightning Spell" => "Lightning",
        "Healing Spell" => "Healing",
        "Rage Spell" => "Rage",
        "Jump Spell" => "Jump",
        "Freeze Spell" => "Freeze",
        "Poison Spell" => "Poison",
        "Earthquake Spell" => "Earthquake",
        "Haste Spell" => "Haste",
        "Clone Spell" => "Clone",
        "Skeleton Spell" => "Skeleton",
        "Bat Spell" => "Bat",
        "Invisibility Spell" => "Invisibility",
        "Recall Spell" => "Recall",
        "Overgrowth Spell" => "Overgrowth",
        "Revive Spell" => "Revive",
        "Ice Block Spell" => "Ice Block",
        "Totem Spell" => "Totem",
        "Angry Spell" => "Angry",
        "Heroic Spell" => "Heroic",
        "Raged Barbarian" => "Raged Barb",
        "Sneaky Archer" => "Sneaky Arch",
        "Apprentice Warden" => "App. Warden",
        "Giant Wizard Squad" => "Giant Wiz",
        "Wall Breaker Squad" => "WB Squad",
        "Barbarian Puppet" => "Barb Puppet",
        "Archer Puppet" => "Arch Puppet",
        "Invisibility Vial" => "Invis Vial",
        "Earthquake Boots" => "EQ Boots",
        "Hog Rider Puppet" => "Hog Puppet",
        "Henchmen Puppet" => "Henchmen",
        "Lavaloon Puppet" => "Lavaloon",
        "Healer Puppet" => "Healer Pup.",
        "Rocket Backpack" => "Rocket Pack",
        "Electro Boots" => "Electro Bts",
        "Snake Bracelet" => "Snake Brac.",
        "Barbarian King" => "King",
        "Archer Queen" => "Queen",
        "Grand Warden" => "Warden",
        "Royal Champion" => "Royal Champ",
        "Minion Prince" => "Minion Pr.",
        "Battle Machine" => "Battle Mach",
        "Battle Copter" => "Battle Cop.",
        "Stone Slammer" => "Slammer",
        "Siege Barracks" => "Siege Bks",
        "Flame Flinger" => "F. Flinger",
        "Troop Launcher" => "Troop Lnch",
        _ => name
    };

    private static RosterEntry CreateEntry(
        int id,
        int level,
        int timer,
        bool isExtra,
        RosterCategory category,
        string spriteCategory,
        string subGroup,
        IReadOnlyDictionary<int, string>? nameOverrides)
    {
        var name = ResolveName(id, category, nameOverrides);
        return new RosterEntry(
            DataId: id,
            Name: name,
            Category: category,
            SpriteCategory: spriteCategory,
            Level: level,
            MaxLevel: 0,
            TimerSeconds: timer,
            IsGoblinExtra: isExtra,
            IsEpicEquipment: false,
            Monogram: BuildMonogram(name),
            SubGroup: subGroup);
    }

    private static RosterEntry CreateEquipmentEntry(
        int id,
        int level,
        int timer,
        bool isExtra,
        IReadOnlyDictionary<int, string>? nameOverrides)
    {
        var name = ResolveName(id, RosterCategory.Equipment, nameOverrides);
        var isKnown = (nameOverrides is not null && nameOverrides.ContainsKey(id)) || EquipmentNames.ContainsKey(id);
        var isEpic = isKnown && EpicEquipmentNames.Contains(name);
        var maxLevel = isKnown ? (isEpic ? EpicEquipmentMaxLevel : CommonEquipmentMaxLevel) : 0;

        return new RosterEntry(
            DataId: id,
            Name: name,
            Category: RosterCategory.Equipment,
            SpriteCategory: "equipment",
            Level: level,
            MaxLevel: maxLevel,
            TimerSeconds: timer,
            IsGoblinExtra: isExtra,
            IsEpicEquipment: isEpic,
            Monogram: BuildMonogram(name),
            SubGroup: isKnown ? (isEpic ? "Epic" : "Common") : "Unknown");
    }

    private static int FindBuildingLevel(JsonElement exp, string sectionKey, int buildingDataId)
    {
        if (!exp.TryGetProperty(sectionKey, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return 0;

        var maxLvl = 0;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.TryGetProperty("data", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt32(out var id) && id == buildingDataId &&
                item.TryGetProperty("lvl", out var lvlEl) && lvlEl.ValueKind == JsonValueKind.Number && lvlEl.TryGetInt32(out var lvl) && lvl > maxLvl)
            {
                maxLvl = lvl;
            }
        }
        return maxLvl;
    }

    private static IEnumerable<(int DataId, int Level, int TimerSeconds, bool IsExtra)> EnumerateSection(
        JsonElement exp,
        string sectionKey)
    {
        if (!exp.TryGetProperty(sectionKey, out var arr) || arr.ValueKind != JsonValueKind.Array)
            yield break;

        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            var id = item.TryGetProperty("data", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt32(out var parsedId) ? parsedId : 0;
            if (id <= 0)
                continue;

            var lvl = item.TryGetProperty("lvl", out var lvlEl) && lvlEl.ValueKind == JsonValueKind.Number && lvlEl.TryGetInt32(out var parsedLvl) ? Math.Max(0, parsedLvl) : 0;
            var timer = item.TryGetProperty("timer", out var tEl) && tEl.ValueKind == JsonValueKind.Number && tEl.TryGetInt32(out var parsedTimer) ? Math.Max(0, parsedTimer) : 0;
            var isExtra = item.TryGetProperty("extra", out var exEl) && exEl.ValueKind == JsonValueKind.True;
            yield return (id, lvl, timer, isExtra);
        }
    }

    private static int CompareHomeHeroes(RosterEntry a, RosterEntry b)
    {
        var ia = Array.IndexOf(HomeHeroOrder, a.DataId);
        var ib = Array.IndexOf(HomeHeroOrder, b.DataId);
        if (ia >= 0 && ib >= 0) return ia.CompareTo(ib);
        if (ia >= 0) return -1;
        if (ib >= 0) return 1;
        return a.DataId.CompareTo(b.DataId);
    }

    private static int CompareHomeTroops(RosterEntry a, RosterEntry b)
    {
        var ga = TroopGroupRank(a.SubGroup);
        var gb = TroopGroupRank(b.SubGroup);
        var cmp = ga.CompareTo(gb);
        return cmp != 0 ? cmp : a.DataId.CompareTo(b.DataId);
    }

    private static int TroopGroupRank(string subGroup) => subGroup switch
    {
        "Elixir" => 0,
        "Dark" => 1,
        "Squad" => 2,
        _ => 3
    };

    private static int CompareSpells(RosterEntry a, RosterEntry b)
    {
        var ga = a.SubGroup == "Elixir" ? 0 : 1;
        var gb = b.SubGroup == "Elixir" ? 0 : 1;
        var cmp = ga.CompareTo(gb);
        return cmp != 0 ? cmp : a.DataId.CompareTo(b.DataId);
    }

    private static int CompareEquipment(RosterEntry a, RosterEntry b)
    {
        var lvlCmp = b.Level.CompareTo(a.Level);
        if (lvlCmp != 0) return lvlCmp;

        var epicCmp = b.IsEpicEquipment.CompareTo(a.IsEpicEquipment);
        if (epicCmp != 0) return epicCmp;

        return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
    }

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
            // Headless unit tests without Avalonia resource host use FallbackHeroNames + nameOverrides.
        }
        return map;
    }
}
