namespace CocAutoplay.Core;

public static class CoreConstants
{
    public const string Version = "1.14.0";
    public const int DefaultRollingLength = 16;
    public const string DefaultGamePackage = "com.supercell.clashofclans";
}

public sealed record SearchConfig(
    int MinGold = 300_000,
    int MinElixir = 300_000,
    int MinDark = 0,
    bool MinimumsByHand = false,
    bool MatchAny = false,
    int MaxSearches = 150,
    int LowerAfter = 0,
    double LowerBy = 0.1,
    double MinLootReach = 0.0,
    double NextDelay = 2.5,
    int SettleReads = 4,
    bool FastSearch = true,
    int MinTotalLoot = 0,
    bool DeadBaseOnly = false,
    int DeadMinTotal = 0,
    bool RangeEnabled = false,
    string RangeMode = "balanced",
    int RangeGold = 0,
    int RangeElixir = 0,
    int RangeDark = 0,
    bool SoundOnMatch = false,
    double MinOwnGoldShare = 0.01,
    bool MaintainOnly = false);

public sealed record UpgradeConfig(
    bool Enabled = false,
    int StartGold = 0,
    int StartElixir = 0,
    int StartDark = 0,
    IReadOnlyList<string>? Order = null,
    bool Pets = true,
    bool Heroes = true,
    bool Lab = true,
    bool Buildings = true,
    string First = "none",
    IReadOnlyList<string>? Only = null,
    IReadOnlyList<string>? ResearchOnly = null,
    IReadOnlyList<string>? PetsOnly = null,
    bool Equipment = false,
    IReadOnlyList<string>? EquipmentOnly = null,
    bool NewBuildings = true,
    bool TownHall = true,
    bool WaitForTownHall = true,
    bool WakeUp = false,
    bool PauseWhenIdle = false,
    bool Apprentice = true,
    bool LabAssistant = true,
    int Builders = 0)
{
    public static readonly IReadOnlySet<string> HeroNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Barbarian King",
        "Archer Queen",
        "Grand Warden",
        "Royal Champion",
        "Minion Prince",
        "Dragon Duke",
    };

    public static readonly IReadOnlyList<string> DefaultOrder =
        ["pets", "hero", "research", "equipment", "building", "walls"];

    public IReadOnlyList<string> EffectiveOrder => Order ?? DefaultOrder;
    public IReadOnlyList<string> EffectiveOnly => Only ?? [];
    public IReadOnlyList<string> EffectiveResearchOnly => ResearchOnly ?? [];
    public IReadOnlyList<string> EffectivePetsOnly => PetsOnly ?? [];
    public IReadOnlyList<string> EffectiveEquipmentOnly => EquipmentOnly ?? [];
    public bool IsHeroOnly =>
        Enabled &&
        ((Heroes && !Buildings) ||
         (EffectiveOnly.Count > 0 && EffectiveOnly.All(static name => !string.IsNullOrWhiteSpace(name) && HeroNames.Contains(name.Trim()))));
}

public sealed record AttackConfig(
    string Recipe = "",
    string ArmyName = "",
    IReadOnlyList<string>? Sides = null,
    bool PairSides = false,
    int Waves = 1,
    string Objective = "farming",
    string Placement = "spread",
    int TroopSpeed = 7,
    int WaveSpeed = 8,
    bool UseSiege = false,
    bool SuperTroops = false,
    bool HeroAbilities = true,
    double HeroAbilityDelay = 10.0,
    double AbilityHealth = 0.0,
    double AbilityMaxWait = 45.0,
    string HeroWalk = "off",
    bool SpeedUp = true,
    bool StarBonus = true,
    bool EndWhenNoLoot = true,
    double NoLootSeconds = 15.0,
    double EndAtLootShare = 0.9,
    double EndAtDamage = 0.0,
    int EndAtStars = 0,
    bool EndWhenFull = true,
    int TapsPerBatch = 6,
    int MaxBatchesPerCard = 12,
    double BattleTimeout = 180.0,
    string SpellPlacement = "together",
    double SpellReach = 0.45,
    string Spells = "auto",
    bool SmartSpells = true,
    bool TacticalAi = true,
    bool TacticalFunnel = true,
    bool TacticalSpells = true,
    int ZapsPerTarget = 4,
    bool ConcurrentSpeedUp = true,
    string Cookbook = "")
{
    public static readonly IReadOnlyList<string> DefaultSides = ["nw", "ne", "sw", "se"];

    public IReadOnlyList<string> EffectiveSides => Sides is { Count: > 0 } ? Sides : DefaultSides;
}

public sealed record StorageConfig(
    long Gold = 0,
    long Elixir = 0,
    long Dark = 0,
    bool Read = true,
    string ReadOn = "",
    long BuilderGold = 0,
    long BuilderElixir = 0,
    bool BuilderRead = true,
    string BuilderReadOn = "");

public sealed record FarmProfile(
    string Name,
    string SourcePath = "",
    string Account = "",
    string DeviceMode = "bluestacks",
    string LdPlayer = "",
    int LdPlayerIndex = 0,
    int MumuIndex = 0,
    string Serial = "127.0.0.1:5555",
    string Package = CoreConstants.DefaultGamePackage,
    string BotMode = "home",
    bool WallsEnabled = false,
    SearchConfig? Search = null,
    UpgradeConfig? Upgrade = null,
    AttackConfig? Attack = null,
    StorageConfig? Storage = null)
{
    public SearchConfig EffectiveSearch => Search ?? new SearchConfig();
    public UpgradeConfig EffectiveUpgrade => Upgrade ?? new UpgradeConfig();
    public AttackConfig EffectiveAttack => Attack ?? new AttackConfig();
    public StorageConfig EffectiveStorage => Storage ?? new StorageConfig();
    public string DisplayName => !string.IsNullOrWhiteSpace(Account) ? Account : Name;
}

public sealed record HistoryEvent(
    long? Id = null,
    double Ts = 0.0,
    string Farm = "",
    string Account = "",
    string Kind = "event",
    string Screen = "",
    string Message = "",
    IReadOnlyDictionary<string, object?>? Meta = null,
    string FramePath = "")
{
    private static readonly IReadOnlyDictionary<string, object?> EmptyMeta =
        new Dictionary<string, object?>();

    public IReadOnlyDictionary<string, object?> EffectiveMeta => Meta ?? EmptyMeta;

    public HistoryEvent CloneWithMetaCopy() => this with
    {
        Meta = Meta is null ? EmptyMeta : new Dictionary<string, object?>(Meta)
    };
}

public sealed record BattleRecord(
    long? Id = null,
    double Ts = 0.0,
    string Farm = "",
    string Account = "",
    long Gold = 0,
    long Elixir = 0,
    long Dark = 0,
    int? Stars = null,
    double? Damage = null,
    double? DurationS = null,
    string StrategyArm = "",
    string Result = "",
    string Notes = "");

public sealed record HistorySummary(
    string? Farm,
    double? Since,
    int Events,
    IReadOnlyDictionary<string, int> EventsByKind,
    int Battles,
    int Wins,
    int Losses,
    long Gold,
    long Elixir,
    long Dark,
    double? AvgStars,
    double? AvgDamage,
    double? AvgDurationS,
    double AvgGold,
    double AvgElixir,
    double AvgDark);

public sealed record InterruptEvent(
    string Kind,
    string Reason,
    string Package = "",
    double Timestamp = 0.0,
    byte[]? Frame = null);

public sealed record VerifyResult(
    bool Verified,
    double Elapsed,
    double ChangeRatio,
    string? InterruptReason = null,
    string? InterruptKind = null,
    byte[]? Frame = null);

public sealed record System2Decision
{
    public string Action { get; init; }
    public string Reason { get; init; }
    public int? X { get; init; }
    public int? Y { get; init; }
    public string Text { get; init; }
    public double Confidence { get; init; }
    public string Source { get; init; }

    public System2Decision(
        string action = "noop",
        string reason = "",
        int? x = null,
        int? y = null,
        string text = "",
        double confidence = 0.0,
        string source = "system2")
    {
        if (!System2Advisor.AllowedActions.Contains(action))
        {
            throw new ArgumentException($"Unsupported System 2 action: '{action}'", nameof(action));
        }
        if (!System2Advisor.AllowedSources.Contains(source))
        {
            throw new ArgumentException($"Unsupported System 2 source: '{source}'", nameof(source));
        }

        Action = action;
        Reason = reason;
        X = x;
        Y = y;
        Text = text;
        Confidence = confidence;
        Source = source;
    }
}

public sealed record HeroStatus(
    string Name,
    int? Level = null,
    int? MaxLevel = null,
    bool IsUpgrading = false,
    double? UpgradeSecondsRemaining = null,
    string Resource = "dark",
    long? UpgradeCost = null);
