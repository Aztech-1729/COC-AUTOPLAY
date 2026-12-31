using System.Globalization;
using System.Net;
using System.Text;
using CocAutoplay.App.Services;
using CocAutoplay.Core;
using Xunit;

namespace CocAutoplay.Tests;

public sealed class CocApiTests : IDisposable
{
    private const string FakeTag = "#ABC12345";
    private const string FakeToken = "fake-jwt-token-for-unit-test";
    private readonly string _tempDir;

    private const string SamplePlayerJson = """
        {
          "tag": "#ABC12345",
          "name": "TestVillage",
          "townHallLevel": 17,
          "townHallWeaponLevel": 5,
          "expLevel": 215,
          "trophies": 5120,
          "bestTrophies": 5480,
          "warStars": 1412,
          "attackWins": 42,
          "defenseWins": 3,
          "donations": 1200,
          "donationsReceived": 950,
          "clanCapitalContributions": 123456,
          "builderHallLevel": 10,
          "builderBaseTrophies": 3850,
          "bestBuilderBaseTrophies": 4010,
          "role": "coLeader",
          "warPreference": "in",
          "clan": {
            "tag": "#CLAN999",
            "name": "Test Clan",
            "clanLevel": 22,
            "badgeUrls": {
              "small": "https://example.invalid/badge_sm.png",
              "medium": "https://example.invalid/badge_md.png"
            }
          },
          "leagueTier": {
            "id": 105000030,
            "name": "Dragon League 30",
            "iconUrls": {
              "small": "https://example.invalid/tier_sm.png"
            }
          },
          "league": {
            "id": 29000022,
            "name": "Legend League",
            "iconUrls": {
              "small": "https://example.invalid/legacy_sm.png"
            }
          },
          "builderBaseLeague": {
            "id": 44000020,
            "name": "Steel League I"
          },
          "heroes": [
            {
              "name": "Barbarian King",
              "level": 95,
              "maxLevel": 100,
              "village": "home",
              "equipment": [
                { "name": "Giant Gauntlet", "level": 27, "maxLevel": 27, "village": "home" },
                { "name": "Spiky Ball", "level": 24, "maxLevel": 27, "village": "home" }
              ]
            },
            {
              "name": "Archer Queen",
              "level": 98,
              "maxLevel": 100,
              "village": "home",
              "equipment": [
                { "name": "Frozen Arrow", "level": 27, "maxLevel": 27, "village": "home" }
              ]
            },
            {
              "name": "Battle Machine",
              "level": 35,
              "maxLevel": 35,
              "village": "builderBase"
            }
          ],
          "heroEquipment": [
            { "name": "Giant Gauntlet", "level": 27, "maxLevel": 27, "village": "home" },
            { "name": "Spiky Ball", "level": 24, "maxLevel": 27, "village": "home" },
            { "name": "Frozen Arrow", "level": 27, "maxLevel": 27, "village": "home" },
            { "name": "Rage Vial", "level": 18, "maxLevel": 18, "village": "home" }
          ],
          "troops": [
            { "name": "Barbarian", "level": 12, "maxLevel": 12, "village": "home" },
            { "name": "Sneaky Goblin", "level": 9, "maxLevel": 9, "village": "home", "superTroopIsActive": true },
            { "name": "Log Launcher", "level": 5, "maxLevel": 5, "village": "home" },
            { "name": "Troop Launcher", "level": 4, "maxLevel": 4, "village": "home" },
            { "name": "Spirit Fox", "level": 10, "maxLevel": 10, "village": "home" },
            { "name": "Sneezy", "level": 8, "maxLevel": 10, "village": "home" },
            { "name": "Raged Barbarian", "level": 20, "maxLevel": 20, "village": "builderBase" }
          ],
          "spells": [
            { "name": "Rage Spell", "level": 6, "maxLevel": 6, "village": "home" },
            { "name": "Ice Block Spell", "level": 4, "maxLevel": 5, "village": "home" }
          ]
        }
        """;

    public CocApiTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"cocautoplay_api_tests_{Guid.NewGuid():N}");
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
    public async Task GetPlayerAsync_ValidResponse_EncodesTagAndParsesFullPayload()
    {
        Uri? capturedUri = null;
        string? capturedAuth = null;
        string? capturedAccept = null;

        using var handler = new StubHttpMessageHandler((req, _) =>
        {
            capturedUri = req.RequestUri;
            capturedAuth = req.Headers.Authorization?.ToString();
            capturedAccept = req.Headers.Accept.ToString();
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, SamplePlayerJson));
        });
        using var http = new HttpClient(handler);
        using var client = new CocApiClient(http, FakeToken);

        var result = await client.GetPlayerAsync("  abc12345  ");

        Assert.True(result.Success);
        Assert.Equal(CocApiErrorKind.None, result.ErrorKind);
        Assert.Equal(200, result.StatusCode);
        Assert.NotNull(capturedUri);
        Assert.Equal("https://api.clashofclans.com/v1/players/%23ABC12345", capturedUri!.AbsoluteUri);
        Assert.Equal($"Bearer {FakeToken}", capturedAuth);
        Assert.Contains("application/json", capturedAccept);

        var p = Assert.IsType<CocApiPlayerSnapshot>(result.Player);
        Assert.Equal(FakeTag, p.Tag);
        Assert.Equal("TestVillage", p.Name);
        Assert.Equal(17, p.TownHallLevel);
        Assert.Equal(5, p.TownHallWeaponLevel);
        Assert.Equal(215, p.ExpLevel);
        Assert.Equal(5120, p.Trophies);
        Assert.Equal(5480, p.BestTrophies);
        Assert.Equal(1412, p.WarStars);
        Assert.Equal(42, p.AttackWins);
        Assert.Equal(3, p.DefenseWins);
        Assert.Equal(10, p.BuilderHallLevel);
        Assert.Equal(3850, p.BuilderBaseTrophies);
        Assert.Equal("Steel League I", p.BuilderBaseLeague);
        Assert.Equal("coLeader", p.Role);

        Assert.NotNull(p.Clan);
        Assert.Equal("Test Clan", p.Clan.Name);
        Assert.Equal("#CLAN999", p.Clan.Tag);
        Assert.Equal(22, p.Clan.Level);
        Assert.Equal("coLeader", p.Clan.Role);

        // Oct 2025 Ranked Battles: leagueTier preferred over legacy league.
        Assert.NotNull(p.League);
        Assert.True(p.League.IsLeagueTier);
        Assert.Equal(105000030, p.League.Id);
        Assert.Equal("Dragon League 30", p.League.Name);

        Assert.Equal(3, p.EffectiveHeroes.Count);
        Assert.Equal(2, p.EffectiveHeroes[0].EffectiveEquipment.Count);
        Assert.Equal("Giant Gauntlet", p.EffectiveHeroes[0].EffectiveEquipment[0].Name);
        Assert.Equal(4, p.EffectiveHeroEquipment.Count);

        // Raw troops[] split into home troops, siege machines, pets, and builder base troops.
        Assert.Equal(2, p.EffectiveTroops.Count);
        Assert.Contains(p.EffectiveTroops, static t => t.Name == "Sneaky Goblin" && t.SuperTroopIsActive);
        Assert.Equal(2, p.EffectiveSiegeMachines.Count);
        Assert.Contains(p.EffectiveSiegeMachines, static s => s.Name == "Log Launcher");
        Assert.Contains(p.EffectiveSiegeMachines, static s => s.Name == "Troop Launcher");
        Assert.Equal(2, p.EffectivePets.Count);
        Assert.Contains(p.EffectivePets, static pet => pet.Name == "Spirit Fox");
        Assert.Contains(p.EffectivePets, static pet => pet.Name == "Sneezy");
        Assert.Single(p.EffectiveBuilderTroops);
        Assert.Equal("Raged Barbarian", p.EffectiveBuilderTroops[0].Name);
        Assert.Equal(2, p.EffectiveSpells.Count);
    }

    [Fact]
    public void ParsePlayerJson_LegacyLeagueOnly_FallsBackGracefully()
    {
        const string legacyJson = """
            {
              "tag": "#ABC12345",
              "name": "LegacyPlayer",
              "townHallLevel": 15,
              "expLevel": 180,
              "league": { "id": 29000021, "name": "Titan League I" }
            }
            """;

        var parsed = CocApiClient.ParsePlayerJson(legacyJson);
        Assert.NotNull(parsed);
        Assert.NotNull(parsed.League);
        Assert.False(parsed.League.IsLeagueTier);
        Assert.Equal("Titan League I", parsed.League.Name);
    }

    [Fact]
    public async Task GetPlayerAsync_403InvalidIp_SurfacesCallerIpWithoutLeakingToken()
    {
        const string errJson = """
            {
              "reason": "accessDenied.invalidIp",
              "message": "Invalid authorization: API key does not allow access from IP 203.0.113.42"
            }
            """;
        using var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(JsonResponse(HttpStatusCode.Forbidden, errJson)));
        using var http = new HttpClient(handler);
        using var client = new CocApiClient(http, FakeToken);

        var result = await client.GetPlayerAsync(FakeTag);

        Assert.False(result.Success);
        Assert.Equal(403, result.StatusCode);
        Assert.Equal(CocApiErrorKind.InvalidIp, result.ErrorKind);
        Assert.Contains("203.0.113.42", result.Message);
        Assert.Contains("developer.clashofclans.com", result.Message);
        Assert.DoesNotContain(FakeToken, result.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, CocApiErrorKind.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound, CocApiErrorKind.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests, CocApiErrorKind.RateLimited)]
    [InlineData(HttpStatusCode.ServiceUnavailable, CocApiErrorKind.Maintenance)]
    [InlineData(HttpStatusCode.Redirect, CocApiErrorKind.HttpError)]
    public async Task GetPlayerAsync_HttpErrorCodes_MapGracefully(HttpStatusCode code, CocApiErrorKind expectedKind)
    {
        using var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(JsonResponse(code, """{"reason":"testError","message":"details"}""")));
        using var http = new HttpClient(handler);
        using var client = new CocApiClient(http, FakeToken);

        var result = await client.GetPlayerAsync(FakeTag);

        Assert.False(result.Success);
        Assert.Equal((int)code, result.StatusCode);
        Assert.Equal(expectedKind, result.ErrorKind);
        Assert.DoesNotContain(FakeToken, result.Message);
    }

    [Fact]
    public async Task GetPlayerAsync_MissingToken_SkipsHttpCall()
    {
        var called = false;
        using var handler = new StubHttpMessageHandler((_, _) =>
        {
            called = true;
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, SamplePlayerJson));
        });
        using var http = new HttpClient(handler);
        using var client = new CocApiClient(http, token: "");

        var result = await client.GetPlayerAsync(FakeTag);

        Assert.False(called);
        Assert.False(result.Success);
        Assert.Equal(CocApiErrorKind.MissingToken, result.ErrorKind);
    }

    [Fact]
    public async Task GetPlayerAsync_NetworkErrorAndTimeout_HandleGracefully()
    {
        using var netHandler = new StubHttpMessageHandler((_, _) =>
            throw new HttpRequestException($"socket down {FakeToken}"));
        using var netHttp = new HttpClient(netHandler);
        using var netClient = new CocApiClient(netHttp, FakeToken);

        var netResult = await netClient.GetPlayerAsync(FakeTag);
        Assert.False(netResult.Success);
        Assert.Equal(CocApiErrorKind.NetworkError, netResult.ErrorKind);
        Assert.DoesNotContain(FakeToken, netResult.Message);

        using var timeoutHandler = new StubHttpMessageHandler((_, _) =>
            throw new TaskCanceledException("simulated timeout"));
        using var timeoutHttp = new HttpClient(timeoutHandler);
        using var timeoutClient = new CocApiClient(timeoutHttp, FakeToken);

        var timeoutResult = await timeoutClient.GetPlayerAsync(FakeTag);
        Assert.False(timeoutResult.Success);
        Assert.Equal(CocApiErrorKind.Timeout, timeoutResult.ErrorKind);
    }

    [Fact]
    public void Config_TomlRoundTripAndEnvPrecedence()
    {
        var cfgPath = Path.Combine(_tempDir, CocApiClient.ConfigFileName);
        var original = new CocApiConfig(
            Enabled: true,
            Token: "file-token-value",
            PollMinutes: 10,
            BaseUrl: "https://cocproxy.royaleapi.dev/v1/");

        Assert.True(CocApiClient.SaveConfigFile(cfgPath, original, out var msg), msg);
        var loaded = CocApiClient.LoadConfigFile(cfgPath);

        Assert.True(loaded.Enabled);
        Assert.Equal("file-token-value", loaded.Token);
        Assert.Equal(10, loaded.EffectivePollMinutes);
        Assert.Equal("https://cocproxy.royaleapi.dev/v1", loaded.EffectiveBaseUrl);
        Assert.DoesNotContain("file-token-value", loaded.ToString());

        Assert.Equal("env-wins-token", loaded.ResolveEffectiveToken("env-wins-token"));
        Assert.True(loaded.IsTokenFromEnvironment("env-wins-token"));
        Assert.Equal("file-token-value", loaded.ResolveEffectiveToken(""));
        Assert.False(loaded.IsTokenFromEnvironment(""));
    }

    [Fact]
    public void Cache_RoundTripAndCorruptHandling()
    {
        var snap = CocApiClient.ParsePlayerJson(
            SamplePlayerJson,
            new DateTimeOffset(2026, 12, 31, 9, 0, 0, TimeSpan.Zero));
        Assert.NotNull(snap);
        Assert.True(CocApiClient.SaveCache(_tempDir, snap));

        var loaded = CocApiClient.LoadCache(_tempDir);
        Assert.NotNull(loaded);
        Assert.Equal(FakeTag, loaded.Tag);
        Assert.Equal(17, loaded.TownHallLevel);
        Assert.Equal("Dragon League 30", loaded.League?.Name);
        Assert.Equal(2, loaded.EffectiveSiegeMachines.Count);
        Assert.Equal(2, loaded.EffectivePets.Count);

        File.WriteAllText(Path.Combine(_tempDir, CocApiClient.CacheFileName), "{not-valid");
        Assert.Null(CocApiClient.LoadCache(_tempDir));
    }

    [Fact]
    public void HybridMerge_PreservesExtrasCurrenciesAndVillageTimers()
    {
        var existingExtras = new AccountExtras(
            PlayerTag: FakeTag,
            XpLevel: 200,
            ClanName: "Old Clan",
            WarStars: 1000,
            League: "Titan II",
            Gems: 846,
            RaidMedals: 3100,
            ShinyOre: 25000,
            GlowyOre: 1800,
            StarryOre: 90,
            BuilderBase: new BuilderBaseSnapshot(
                BhLevel: 9,
                BuildersFree: 1,
                BuildersTotal: 2,
                Gold: 500_000,
                Elixir: 400_000,
                Trophies: 3200,
                League: "Old BB"),
            Helpers: [new HelperSnapshot("Lab Assistant", "Ready")],
            Alerts: [new AccountAlert("warn", "Snow: ON")],
            MagicItemsFull: ["Book of Heroes"]);

        var api = CocApiClient.ParsePlayerJson(SamplePlayerJson);
        Assert.NotNull(api);

        var merged = CocApiClient.MergeOntoExtras(existingExtras, api);
        Assert.Equal(215, merged.XpLevel);
        Assert.Equal("Test Clan", merged.ClanName);
        Assert.Equal(1412, merged.WarStars);
        Assert.Equal("Dragon League 30", merged.League);
        Assert.Equal(846, merged.Gems);
        Assert.Equal(3100, merged.RaidMedals);
        Assert.Equal(25000, merged.ShinyOre);
        Assert.Equal(1800, merged.GlowyOre);
        Assert.Equal(90, merged.StarryOre);
        Assert.Equal(10, merged.BuilderBase?.BhLevel);
        Assert.Equal(3850, merged.BuilderBase?.Trophies);
        Assert.Equal("Steel League I", merged.BuilderBase?.League);
        Assert.Equal(1, merged.BuilderBase?.BuildersFree);
        Assert.Equal(2, merged.BuilderBase?.BuildersTotal);
        Assert.Equal(500_000, merged.BuilderBase?.Gold);
        Assert.Single(merged.EffectiveHelpers);
        Assert.Single(merged.EffectiveAlerts);
        Assert.Single(merged.EffectiveMagicItemsFull);

        var villageHeroes = new List<HeroStatusInfo>
        {
            new("King", Level: 94, TimerSeconds: 3600),
            new("Queen", Level: 97, TimerSeconds: 0)
        };
        var mergedHeroes = LiveTelemetryService.MergeApiHeroLevels(villageHeroes, api);
        Assert.Equal(95, mergedHeroes[0].Level);
        Assert.Equal(3600, mergedHeroes[0].TimerSeconds);
        Assert.Equal(98, mergedHeroes[1].Level);
        Assert.Equal(0, mergedHeroes[1].TimerSeconds);
    }

    [Fact]
    public void Formatting_UsesInvariantCultureUnderCommaDecimalLocale()
    {
        var prev = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var now = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
            var age = CocApiClient.FormatApiAge(now.AddHours(-2.5), now);
            Assert.Equal("API 2.5h ago", age);
            Assert.Equal("4m 5s", CocApiClient.FormatCountdownShort(TimeSpan.FromSeconds(245)));
            Assert.Equal("2h 15m", CocApiClient.FormatCountdownShort(TimeSpan.FromMinutes(135)));
        }
        finally
        {
            CultureInfo.CurrentCulture = prev;
        }
    }

    [Fact]
    public void HybridMerge_WhenApiOmitsBothLeagueTierAndLeague_ClearsStaleLeague()
    {
        const string unrankedJson = """
            {
              "tag": "#ABC12345",
              "name": "UnrankedPlayer",
              "townHallLevel": 16,
              "expLevel": 200,
              "warStars": 900
            }
            """;

        var existingExtras = new AccountExtras(
            PlayerTag: FakeTag,
            XpLevel: 190,
            ClanName: "Old Clan",
            WarStars: 800,
            League: "Titan League I",
            Gems: 1234,
            ShinyOre: 15000,
            GlowyOre: 900,
            StarryOre: 45,
            RaidMedals: 2500,
            BuilderBase: new BuilderBaseSnapshot(BhLevel: 9, BuildersFree: 1, BuildersTotal: 2, Gold: 123_456));

        var api = CocApiClient.ParsePlayerJson(unrankedJson);
        Assert.NotNull(api);
        Assert.Null(api.League);

        var merged = CocApiClient.MergeOntoExtras(existingExtras, api);
        Assert.Null(merged.League);
        Assert.Equal(string.Empty, merged.ClanName);
        Assert.Equal(200, merged.XpLevel);
        Assert.Equal(900, merged.WarStars);
        // Preserves Gems, Ores, Medals, BuilderBase strictly untouched.
        Assert.Equal(1234, merged.Gems);
        Assert.Equal(15000, merged.ShinyOre);
        Assert.Equal(900, merged.GlowyOre);
        Assert.Equal(45, merged.StarryOre);
        Assert.Equal(2500, merged.RaidMedals);
        Assert.Equal(1, merged.BuilderBase?.BuildersFree);
        Assert.Equal(123_456, merged.BuilderBase?.Gold);
    }

    [Fact]
    public async Task GetCurrentWarAsync_InWar_ParsesScoresAndTimestamps()
    {
        const string warJson = """
            {
              "state": "inWar",
              "teamSize": 15,
              "attacksPerMember": 2,
              "preparationStartTime": "20261230T100000.000Z",
              "startTime": "20261231T100000.000Z",
              "endTime": "20270101T100000.000Z",
              "clan": {
                "tag": "#CLAN999",
                "name": "Test Clan",
                "clanLevel": 22,
                "attacks": 24,
                "stars": 38,
                "destructionPercentage": 89.45
              },
              "opponent": {
                "tag": "#OPP888",
                "name": "Rival Clan",
                "clanLevel": 19,
                "attacks": 22,
                "stars": 34,
                "destructionPercentage": 84.10
              }
            }
            """;

        Uri? capturedUri = null;
        string? capturedAuth = null;
        using var handler = new StubHttpMessageHandler((req, _) =>
        {
            capturedUri = req.RequestUri;
            capturedAuth = req.Headers.Authorization?.ToString();
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, warJson));
        });
        using var http = new HttpClient(handler);
        using var client = new CocApiClient(http, FakeToken);

        var res = await client.GetCurrentWarAsync(" clan999 ");

        Assert.True(res.Success);
        Assert.False(res.IsPrivateWarLog);
        Assert.Equal("https://api.clashofclans.com/v1/clans/%23CLAN999/currentwar", capturedUri?.AbsoluteUri);
        Assert.Equal($"Bearer {FakeToken}", capturedAuth);

        var war = Assert.IsType<CocApiCurrentWarSnapshot>(res.War);
        Assert.Equal("inWar", war.State);
        Assert.Equal(15, war.TeamSize);
        Assert.Equal(2, war.AttacksPerMember);
        Assert.Equal(38, war.Clan?.Stars);
        Assert.Equal(89.45, war.Clan?.DestructionPercentage ?? 0.0, precision: 2);
        Assert.Equal("Rival Clan", war.Opponent?.Name);
        Assert.Equal(34, war.Opponent?.Stars);
        Assert.Equal(new DateTimeOffset(2027, 1, 1, 10, 0, 0, TimeSpan.Zero), war.EndTimeUtc);
    }

    [Fact]
    public async Task GetCurrentWarAsync_403PrivateWarLog_HandledGracefully()
    {
        const string privJson = """{"reason":"accessDenied","message":"Access denied"}""";
        using var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(JsonResponse(HttpStatusCode.Forbidden, privJson)));
        using var http = new HttpClient(handler);
        using var client = new CocApiClient(http, FakeToken);

        var res = await client.GetCurrentWarAsync("#CLAN999");

        Assert.False(res.Success);
        Assert.True(res.IsPrivateWarLog);
        Assert.Equal(403, res.StatusCode);
        Assert.Equal(CocApiErrorKind.PrivateWarLog, res.ErrorKind);
        Assert.Equal("War log private", res.Message);
        Assert.NotNull(res.War);
        Assert.True(res.War.WarLogPrivate);
        Assert.Equal("War log private", res.War.StatusMessage);
        Assert.DoesNotContain(FakeToken, res.Message);
    }

    [Fact]
    public async Task GetCurrentWarAsync_403InvalidIp_StillReportsInvalidIp()
    {
        const string ipJson = """{"reason":"accessDenied.invalidIp","message":"bad IP 203.0.113.99"}""";
        using var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(JsonResponse(HttpStatusCode.Forbidden, ipJson)));
        using var http = new HttpClient(handler);
        using var client = new CocApiClient(http, FakeToken);

        var res = await client.GetCurrentWarAsync("#CLAN999");

        Assert.False(res.Success);
        Assert.False(res.IsPrivateWarLog);
        Assert.Equal(CocApiErrorKind.InvalidIp, res.ErrorKind);
        Assert.Null(res.War);
        Assert.Contains("203.0.113.99", res.Message);
    }

    [Fact]
    public async Task GetCapitalRaidSeasonsAsync_MatchesNormalizedPlayerTag()
    {
        const string raidJson = """
            {
              "items": [
                {
                  "state": "ongoing",
                  "startTime": "20261229T070000.000Z",
                  "endTime": "20270101T070000.000Z",
                  "capitalTotalLoot": 512340,
                  "raidsCompleted": 8,
                  "totalAttacks": 144,
                  "enemyDistrictsDestroyed": 55,
                  "offensiveReward": 265,
                  "defensiveReward": 310,
                  "members": [
                    {
                      "tag": "#OTHER111",
                      "name": "OtherPlayer",
                      "attacks": 6,
                      "attackLimit": 5,
                      "bonusAttackLimit": 1,
                      "capitalResourcesLooted": 21000
                    },
                    {
                      "tag": "#ABC12345",
                      "name": "TestVillage",
                      "attacks": 5,
                      "attackLimit": 5,
                      "bonusAttackLimit": 1,
                      "capitalResourcesLooted": 24800
                    }
                  ]
                }
              ]
            }
            """;

        Uri? capturedUri = null;
        using var handler = new StubHttpMessageHandler((req, _) =>
        {
            capturedUri = req.RequestUri;
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, raidJson));
        });
        using var http = new HttpClient(handler);
        using var client = new CocApiClient(http, FakeToken);

        var res = await client.GetCapitalRaidSeasonsAsync("#CLAN999", "  abc12345 ");

        Assert.True(res.Success);
        Assert.Equal("https://api.clashofclans.com/v1/clans/%23CLAN999/capitalraidseasons?limit=1", capturedUri?.AbsoluteUri);

        var raid = Assert.IsType<CocApiCapitalRaidSeasonSnapshot>(res.RaidSeason);
        Assert.Equal("ongoing", raid.State);
        Assert.Equal(512340, raid.CapitalTotalLoot);
        Assert.Equal(8, raid.RaidsCompleted);
        Assert.Equal(144, raid.TotalAttacks);
        Assert.NotNull(raid.PlayerProgress);
        Assert.Equal(FakeTag, raid.PlayerProgress.Tag);
        Assert.Equal(5, raid.PlayerProgress.Attacks);
        Assert.Equal(6, raid.PlayerProgress.TotalAttackLimit);
        Assert.Equal(24800, raid.PlayerProgress.CapitalResourcesLooted);
    }

    [Fact]
    public void WarCache_RoundTripAndCorruptHandling()
    {
        var cache = new CocApiWarCache(
            ClanTag: "#CLAN999",
            ClanName: "Test Clan",
            PlayerTag: FakeTag,
            CurrentWar: new CocApiCurrentWarSnapshot(
                State: "preparation",
                TeamSize: 10,
                Opponent: new CocApiWarClanSummary(Tag: "#OPP888", Name: "Rival Clan")),
            CapitalRaid: new CocApiCapitalRaidSeasonSnapshot(
                State: "ended",
                CapitalTotalLoot: 250000,
                RaidsCompleted: 4,
                TotalAttacks: 80,
                PlayerProgress: new CocApiCapitalMemberProgress(FakeTag, "TestVillage", 6, 5, 1, 19500)),
            ClashKingWarStats: new ClashKingWarStats(
                PlayerTag: FakeTag,
                WarsTracked: 5,
                TotalAttacks: 10,
                ThreeStars: 7,
                TotalStars: 26,
                AvgStars: 2.6,
                AvgDestruction: 94.5,
                ThreeStarRate: 70.0),
            FetchedAtUtc: new DateTimeOffset(2026, 12, 31, 10, 0, 0, TimeSpan.Zero));

        Assert.True(CocApiClient.SaveWarCache(_tempDir, cache));
        var loaded = CocApiClient.LoadWarCache(_tempDir);
        Assert.NotNull(loaded);
        Assert.Equal("#CLAN999", loaded.ClanTag);
        Assert.Equal("preparation", loaded.CurrentWar?.State);
        Assert.Equal(19500, loaded.CapitalRaid?.PlayerProgress?.CapitalResourcesLooted);
        Assert.Equal(7, loaded.ClashKingWarStats?.ThreeStars);

        File.WriteAllText(Path.Combine(_tempDir, CocApiClient.WarCacheFileName), "{corrupt");
        Assert.Null(CocApiClient.LoadWarCache(_tempDir));
    }

    [Fact]
    public void ComputeNextPollDelay_AppliesExponentialBackoffWithCap()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), CocApiClient.ComputeNextPollDelay(5, 0));
        Assert.Equal(TimeSpan.FromMinutes(10), CocApiClient.ComputeNextPollDelay(5, 1));
        Assert.Equal(TimeSpan.FromMinutes(20), CocApiClient.ComputeNextPollDelay(5, 2));
        Assert.Equal(TimeSpan.FromMinutes(40), CocApiClient.ComputeNextPollDelay(5, 3));
        Assert.Equal(TimeSpan.FromMinutes(60), CocApiClient.ComputeNextPollDelay(5, 4));
        Assert.Equal(TimeSpan.FromMinutes(60), CocApiClient.ComputeNextPollDelay(5, 10));
        Assert.Equal(TimeSpan.FromMinutes(1), CocApiClient.ComputeNextPollDelay(0, 0));
        Assert.Equal(TimeSpan.FromMinutes(60), CocApiClient.ComputeNextPollDelay(999, 0));
    }

    [Fact]
    public async Task GetPlayerAsync_HonorsCancellationToken()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        using var handler = new StubHttpMessageHandler((_, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, SamplePlayerJson));
        });
        using var http = new HttpClient(handler);
        using var client = new CocApiClient(http, FakeToken);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetPlayerAsync(FakeTag, cts.Token));
    }

    [Fact]
    public async Task ClashKingClient_ParsesWarStats_HandlesEffectNaNStrings_AndSendsNoAuthHeader()
    {
        const string ckJson = """
            {
              "items": [
                {
                  "teamSize": 15,
                  "attacksPerMember": 2,
                  "preparationStartTime": "20261228T100000.000Z",
                  "endTime": "20261230T100000.000Z",
                  "type": "regular",
                  "clan": { "tag": "#CLAN999", "name": "Test Clan", "clanLevel": 22, "attacks": 28, "stars": 42, "destructionPercentage": 94.5 },
                  "opponent": { "tag": "#OPP888", "name": "Rival", "clanLevel": 20, "attacks": 25, "stars": 36, "destructionPercentage": 88.2 },
                  "player": { "tag": "#ABC12345", "name": "TestVillage", "townhallLevel": 17, "mapPosition": 3 },
                  "attacks": [
                    { "stars": 3, "destructionPercentage": 100, "order": 4, "duration": 145, "fresh": true },
                    { "stars": 2, "destructionPercentage": "NaN", "order": 19, "duration": "Infinity", "fresh": false }
                  ],
                  "defenses": [
                    { "stars": 2, "destructionPercentage": 81.5, "order": 8, "duration": 160, "fresh": true },
                    { "stars": "Infinity", "destructionPercentage": "-Infinity", "order": 21, "duration": 120, "fresh": false }
                  ]
                }
              ]
            }
            """;

        Uri? capturedUri = null;
        string? capturedAuth = "should-be-cleared";
        using var handler = new StubHttpMessageHandler((req, _) =>
        {
            capturedUri = req.RequestUri;
            capturedAuth = req.Headers.Authorization?.ToString();
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, ckJson));
        });
        using var http = new HttpClient(handler);
        using var ck = new ClashKingClient(http);

        var res = await ck.GetPlayerWarStatsAsync(" abc12345 ", limit: 10);

        Assert.True(res.Success);
        Assert.Equal("https://api.clashk.ing/v2/player/%23ABC12345/war/stats?limit=10", capturedUri?.AbsoluteUri);
        Assert.Null(capturedAuth);

        var stats = Assert.IsType<ClashKingWarStats>(res.Stats);
        Assert.Equal(FakeTag, stats.PlayerTag);
        Assert.Equal(1, stats.WarsTracked);
        Assert.Equal(2, stats.TotalAttacks);
        Assert.Equal(1, stats.ThreeStars);
        Assert.Equal(5, stats.TotalStars);
        Assert.Equal(2.5, stats.AvgStars, precision: 2);
        Assert.Equal(100.0, stats.AvgDestruction, precision: 2); // NaN string skipped cleanly!
        Assert.Equal(50.0, stats.ThreeStarRate, precision: 2);
        Assert.Equal(2, stats.TotalDefenses);
        Assert.Equal(1.0, stats.AvgDefenseStars, precision: 2); // "Infinity" -> 0 stars, finite!
    }

    [Fact]
    public void Config_ClashKingEnabled_TomlRoundTrip()
    {
        var cfgPath = Path.Combine(_tempDir, CocApiClient.ConfigFileName);
        var original = new CocApiConfig(
            Enabled: true,
            Token: "tok",
            PollMinutes: 7,
            BaseUrl: "https://api.clashofclans.com/v1",
            ClashKingEnabled: true);

        Assert.True(CocApiClient.SaveConfigFile(cfgPath, original, out var msg), msg);
        var loaded = CocApiClient.LoadConfigFile(cfgPath);

        Assert.True(loaded.ClashKingEnabled);
        Assert.Equal(7, loaded.EffectivePollMinutes);
    }

    [Fact]
    public void DefaultHandler_DisablesAutoRedirect()
    {
        using var handler = CocApiClient.CreateDefaultHandler();
        Assert.False(handler.AllowAutoRedirect);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
