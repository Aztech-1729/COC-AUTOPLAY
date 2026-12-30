using System.Globalization;
using Tomlyn;
using Tomlyn.Model;

namespace CocAutoplay.Core;

/// <summary>
/// Loads Clash of Clans profile TOML files (matching <c>farmbot/config.py</c>)
/// with safe defaults for missing optional keys and tolerance for unknown keys.
/// Sensitive sections such as <c>[notify]</c> and <c>[web]</c> are intentionally ignored.
/// </summary>
public static class ProfileLoader
{
    public static FarmProfile LoadFromFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        var content = File.ReadAllText(fullPath);
        var fallbackName = Path.GetFileNameWithoutExtension(fullPath);
        return Parse(content, fallbackName, fullPath);
    }

    public static bool TryLoadFromFile(string path, out FarmProfile? profile)
    {
        profile = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }
        try
        {
            profile = LoadFromFile(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static IReadOnlyList<FarmProfile> LoadDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return [];
        }

        var files = Directory.EnumerateFiles(directory, "*.toml", SearchOption.TopDirectoryOnly)
            .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase);

        var profiles = new List<FarmProfile>();
        foreach (var file in files)
        {
            if (TryLoadFromFile(file, out var profile) && profile is not null)
            {
                profiles.Add(profile);
            }
        }
        return profiles;
    }

    public static FarmProfile Parse(string toml, string name = "", string sourcePath = "")
    {
        ArgumentNullException.ThrowIfNull(toml);

        var root = string.IsNullOrWhiteSpace(toml)
            ? new TomlTable()
            : TomlSerializer.Deserialize<TomlTable>(toml) ?? new TomlTable();

        var device = GetTable(root, "device");
        var search = GetTable(root, "search");
        var upgrade = GetTable(root, "upgrade");
        var attack = GetTable(root, "attack");
        var bot = GetTable(root, "bot");
        var walls = GetTable(root, "walls");
        var storage = GetTable(root, "storage");
        var profilesSection = GetTable(root, "profiles");

        var account = GetString(profilesSection, "active", "");
        var profileName = !string.IsNullOrWhiteSpace(name)
            ? name
            : (!string.IsNullOrWhiteSpace(account) ? account : "default");

        return new FarmProfile(
            Name: profileName,
            SourcePath: sourcePath,
            Account: account,
            DeviceMode: GetString(device, "mode", "bluestacks"),
            LdPlayer: GetString(device, "ldplayer", ""),
            LdPlayerIndex: GetInt(device, "ldplayer_index", 0),
            MumuIndex: GetInt(device, "mumu_index", 0),
            Serial: GetString(device, "serial", "127.0.0.1:5555"),
            Package: GetString(device, "package", CoreConstants.DefaultGamePackage),
            BotMode: GetString(bot, "mode", "home"),
            WallsEnabled: GetBool(walls, "enabled", false),
            Search: ParseSearch(search),
            Upgrade: ParseUpgrade(upgrade),
            Attack: ParseAttack(attack),
            Storage: ParseStorage(storage));
    }

    private static SearchConfig ParseSearch(TomlTable? table) => new(
        MinGold: GetInt(table, "min_gold", 300_000),
        MinElixir: GetInt(table, "min_elixir", 300_000),
        MinDark: GetInt(table, "min_dark", 0),
        MinimumsByHand: GetBool(table, "minimums_by_hand", false),
        MatchAny: GetBool(table, "match_any", false),
        MaxSearches: GetInt(table, "max_searches", 150),
        LowerAfter: GetInt(table, "lower_after", 0),
        LowerBy: GetDouble(table, "lower_by", 0.1),
        MinLootReach: GetDouble(table, "min_loot_reach", 0.0),
        NextDelay: GetDouble(table, "next_delay", 2.5),
        SettleReads: GetInt(table, "settle_reads", 4),
        FastSearch: GetBool(table, "fast_search", true),
        MinTotalLoot: GetInt(table, "min_total_loot", 0),
        DeadBaseOnly: GetBool(table, "dead_base_only", false),
        DeadMinTotal: GetInt(table, "dead_min_total", 0),
        RangeEnabled: GetBool(table, "range_enabled", false),
        RangeMode: GetString(table, "range_mode", "balanced"),
        RangeGold: GetInt(table, "range_gold", 0),
        RangeElixir: GetInt(table, "range_elixir", 0),
        RangeDark: GetInt(table, "range_dark", 0),
        SoundOnMatch: GetBool(table, "sound_on_match", false),
        MinOwnGoldShare: GetDouble(table, "min_own_gold_share", 0.01),
        MaintainOnly: GetBool(table, "maintain_only", false));

    private static UpgradeConfig ParseUpgrade(TomlTable? table) => new(
        Enabled: GetBool(table, "enabled", false),
        StartGold: GetInt(table, "start_gold", 0),
        StartElixir: GetInt(table, "start_elixir", 0),
        StartDark: GetInt(table, "start_dark", 0),
        Order: GetStringList(table, "order") ?? UpgradeConfig.DefaultOrder,
        Pets: GetBool(table, "pets", true),
        Heroes: GetBool(table, "heroes", true),
        Lab: GetBool(table, "lab", true),
        Buildings: GetBool(table, "buildings", true),
        First: GetString(table, "first", "none"),
        Only: GetStringList(table, "only") ?? [],
        ResearchOnly: GetStringList(table, "research_only") ?? [],
        PetsOnly: GetStringList(table, "pets_only") ?? [],
        Equipment: GetBool(table, "equipment", false),
        EquipmentOnly: GetStringList(table, "equipment_only") ?? [],
        NewBuildings: GetBool(table, "new_buildings", true),
        TownHall: GetBool(table, "town_hall", true),
        WaitForTownHall: GetBool(table, "wait_for_town_hall", true),
        WakeUp: GetBool(table, "wake_up", false),
        PauseWhenIdle: GetBool(table, "pause_when_idle", false),
        Apprentice: GetBool(table, "apprentice", true),
        LabAssistant: GetBool(table, "lab_assistant", true),
        Builders: GetInt(table, "builders", 0));

    private static AttackConfig ParseAttack(TomlTable? table)
    {
        var rawSides = GetStringList(table, "sides");
        List<string>? cleanedSides = null;
        if (rawSides is { Count: > 0 })
        {
            cleanedSides = new List<string>(rawSides.Count);
            foreach (var side in rawSides)
            {
                if (!string.IsNullOrWhiteSpace(side))
                {
                    cleanedSides.Add(side.Trim());
                }
            }
        }

        return new AttackConfig(
            Recipe: GetString(table, "recipe", ""),
            ArmyName: GetString(table, "army_name", ""),
            Sides: cleanedSides is { Count: > 0 } ? cleanedSides : AttackConfig.DefaultSides,
            PairSides: GetBool(table, "pair_sides", false),
            Waves: GetInt(table, "waves", 1),
            Objective: GetString(table, "objective", "farming"),
            Placement: GetString(table, "placement", "spread"),
            TroopSpeed: GetInt(table, "troop_speed", 7),
            WaveSpeed: GetInt(table, "wave_speed", 8),
            UseSiege: GetBool(table, "use_siege", false),
            SuperTroops: GetBool(table, "super_troops", false),
            HeroAbilities: GetBool(table, "hero_abilities", true),
            HeroAbilityDelay: GetDouble(table, "hero_ability_delay", 10.0),
            AbilityHealth: GetDouble(table, "ability_health", 0.0),
            AbilityMaxWait: GetDouble(table, "ability_max_wait", 45.0),
            HeroWalk: GetString(table, "hero_walk", "off"),
            SpeedUp: GetBool(table, "speed_up", true),
            StarBonus: GetBool(table, "star_bonus", true),
            EndWhenNoLoot: GetBool(table, "end_when_no_loot", true),
            NoLootSeconds: GetDouble(table, "no_loot_seconds", 15.0),
            EndAtLootShare: GetDouble(table, "end_at_loot_share", 0.9),
            EndAtDamage: GetDouble(table, "end_at_damage", 0.0),
            EndAtStars: GetInt(table, "end_at_stars", 0),
            EndWhenFull: GetBool(table, "end_when_full", true),
            TapsPerBatch: GetInt(table, "taps_per_batch", 6),
            MaxBatchesPerCard: GetInt(table, "max_batches_per_card", 12),
            BattleTimeout: GetDouble(table, "battle_timeout", 180.0),
            SpellPlacement: GetString(table, "spell_placement", "together"),
            SpellReach: GetDouble(table, "spell_reach", 0.45),
            Spells: GetString(table, "spells", "auto"),
            SmartSpells: GetBool(table, "smart_spells", true),
            TacticalAi: GetBool(table, "tactical_ai", true),
            TacticalFunnel: GetBool(table, "tactical_funnel", true),
            TacticalSpells: GetBool(table, "tactical_spells", true),
            ZapsPerTarget: GetInt(table, "zaps_per_target", 4),
            ConcurrentSpeedUp: GetBool(table, "concurrent_speed_up", true),
            Cookbook: GetString(table, "cookbook", ""));
    }

    private static StorageConfig ParseStorage(TomlTable? table) => new(
        Gold: GetLong(table, "gold", 0),
        Elixir: GetLong(table, "elixir", 0),
        Dark: GetLong(table, "dark", 0),
        Read: GetBool(table, "read", true),
        ReadOn: GetString(table, "read_on", ""),
        BuilderGold: GetLong(table, "builder_gold", 0),
        BuilderElixir: GetLong(table, "builder_elixir", 0),
        BuilderRead: GetBool(table, "builder_read", true),
        BuilderReadOn: GetString(table, "builder_read_on", ""));

    private static TomlTable? GetTable(TomlTable root, string key) =>
        root.TryGetValue(key, out var val) && val is TomlTable table ? table : null;

    private static string GetString(TomlTable? table, string key, string fallback)
    {
        if (table is null || !table.TryGetValue(key, out var val) || val is null)
        {
            return fallback;
        }
        return val switch
        {
            string s => s,
            bool b => b ? "true" : "false",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => fallback
        };
    }

    private static bool GetBool(TomlTable? table, string key, bool fallback)
    {
        if (table is null || !table.TryGetValue(key, out var val) || val is null)
        {
            return fallback;
        }
        return val switch
        {
            bool b => b,
            string s when bool.TryParse(s, out var parsed) => parsed,
            _ => fallback
        };
    }

    private static int GetInt(TomlTable? table, string key, int fallback)
    {
        var value = GetLong(table, key, fallback);
        return value is >= int.MinValue and <= int.MaxValue ? (int)value : fallback;
    }

    private static long GetLong(TomlTable? table, string key, long fallback)
    {
        if (table is null || !table.TryGetValue(key, out var val) || val is null)
        {
            return fallback;
        }
        return val switch
        {
            long l => l,
            int i => i,
            short s => s,
            byte b => b,
            double d when double.IsFinite(d) && d >= long.MinValue && d <= long.MaxValue => (long)Math.Round(d),
            string str when long.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => fallback
        };
    }

    private static double GetDouble(TomlTable? table, string key, double fallback)
    {
        if (table is null || !table.TryGetValue(key, out var val) || val is null)
        {
            return fallback;
        }
        return val switch
        {
            double d when double.IsFinite(d) => d,
            float f when float.IsFinite(f) => f,
            long l => l,
            int i => i,
            string str when double.TryParse(str, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed) => parsed,
            _ => fallback
        };
    }

    private static IReadOnlyList<string>? GetStringList(TomlTable? table, string key)
    {
        if (table is null || !table.TryGetValue(key, out var val) || val is not TomlArray arr)
        {
            return null;
        }

        var items = new List<string>(arr.Count);
        foreach (var entry in arr)
        {
            if (entry is string s)
            {
                items.Add(s);
            }
            else if (entry is IFormattable f)
            {
                items.Add(f.ToString(null, CultureInfo.InvariantCulture));
            }
        }
        return items;
    }
}
