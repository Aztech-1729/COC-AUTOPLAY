using System.Text;
using CocAutoplay.App.Services;
using CocAutoplay.App.ViewModels;
using Xunit;

namespace CocAutoplay.Tests;

public sealed class IntelligenceTests
{
    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"coc-intel-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void SafeDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup races.
        }
    }

    [Fact]
    public void LoadFarm_ReadsRealStarLearnerAndCompanionIntelligenceSchemas()
    {
        var dir = CreateTempDir("full");
        try
        {
            const string learnerJson = """
                {
                  "version": 1,
                  "anomalies": 5,
                  "archetypes": {
                    "th14+|wide|core|air": {
                      "balanced_th": {
                        "n": 4,
                        "mean_reward": 0.625,
                        "last_reward": 0.54,
                        "stars_sum": 8,
                        "failures": { "spells_unused": 2 }
                      },
                      "th_rush": {
                        "n": 6,
                        "mean_reward": 0.8812,
                        "last_reward": 0.98,
                        "stars_sum": 17,
                        "failures": { "sweeper_headwind": 1, "spells_unused": 2 }
                      }
                    }
                  },
                  "history": [
                    {
                      "time": "2027-01-01T10:15:00",
                      "archetype": "th14+|wide|core|air",
                      "arm": "balanced_th",
                      "reward": 0.54,
                      "stars": 1,
                      "damage": 62,
                      "taken": 0.71,
                      "failures": ["spells_unused"],
                      "sweepers_hit": 1
                    },
                    {
                      "time": "2027-01-01T10:35:00",
                      "archetype": "th14+|wide|core|air",
                      "arm": "th_rush",
                      "reward": 0.98,
                      "stars": 3,
                      "damage": 100,
                      "taken": 0.94,
                      "failures": [],
                      "sweepers_hit": 0
                    }
                  ]
                }
                """;

            const string companionJson = """
                {
                  "status": "Candidate v2.1 promoted after +9.4% triple rate",
                  "events": [
                    "00:02 Deployed funnel dragons on NW edge",
                    "00:14 Dropped rage + warden eternal tome at core",
                    "01:18 Town Hall destroyed (100% 3★)"
                  ],
                  "versions": ["v1.9", "v2.0", "v2.1"],
                  "vision": "v5_640.onnx · DirectML · 52 classes",
                  "agents": "Planner: active · Critic: idle · Trainer: queued"
                }
                """;

            File.WriteAllText(Path.Combine(dir, "star_learner.json"), learnerJson, Encoding.UTF8);
            File.WriteAllText(Path.Combine(dir, "intelligence.json"), companionJson, Encoding.UTF8);

            var snap = IntelligenceService.LoadFarm("farm:1", "Farm 1 · Main", dir);

            Assert.True(snap.Learner.Found);
            Assert.False(snap.Learner.ParseError);
            Assert.Equal(1, snap.Learner.Version);
            Assert.Equal(10, snap.Learner.TotalEpisodes);
            Assert.Equal(5, snap.Learner.AnomaliesCount);
            Assert.Single(snap.Learner.Archetypes);

            var arch = snap.Learner.Archetypes[0];
            Assert.Equal("th_rush", arch.BestArm);
            Assert.Equal(10, arch.TotalEpisodes);
            Assert.Equal("th_rush", arch.Arms[0].Arm);

            // Lifetime arm failure totals: spells_unused = 2 + 2 = 4, sweeper_headwind = 1
            Assert.Equal("Lifetime arm counters", snap.Learner.FailureSourceLabel);
            Assert.Equal(4, snap.Learner.FailureCounts["spells_unused"]);
            Assert.Equal(1, snap.Learner.FailureCounts["sweeper_headwind"]);

            Assert.Equal(2, snap.Learner.History.Count);
            Assert.True(snap.Companion.Found);
            Assert.False(snap.Companion.ParseError);
            Assert.Equal("Candidate v2.1 promoted after +9.4% triple rate", snap.Companion.Status);
            Assert.Equal(3, snap.Companion.Events.Count);
            Assert.Equal(["v1.9", "v2.0", "v2.1"], snap.Companion.Versions);
            Assert.Equal("v5_640.onnx · DirectML · 52 classes", snap.Companion.Vision);
            Assert.Equal("Planner: active · Critic: idle · Trainer: queued", snap.Companion.Agents);
        }
        finally
        {
            SafeDelete(dir);
        }
    }

    [Fact]
    public void LoadFarm_MissingBothFiles_ReturnsHonestEmptyStateWithoutFabrication()
    {
        var dir = CreateTempDir("missing");
        try
        {
            var snap = IntelligenceService.LoadFarm("farm:2", "Farm 2 · Empty", dir);

            Assert.False(snap.Learner.Found);
            Assert.False(snap.Learner.ParseError);
            Assert.Equal(0, snap.Learner.TotalEpisodes);
            Assert.Null(snap.Learner.AnomaliesCount);
            Assert.Empty(snap.Learner.Archetypes);
            Assert.Empty(snap.Learner.History);
            Assert.Empty(snap.Learner.FailureCounts);

            Assert.False(snap.Companion.Found);
            Assert.False(snap.Companion.ParseError);
            Assert.Null(snap.Companion.Status);
            Assert.Empty(snap.Companion.Events);
            Assert.Empty(snap.Companion.Versions);
            Assert.Null(snap.Companion.Vision);
            Assert.Null(snap.Companion.Agents);

            using var vm = new MainWindowViewModel(enableLivePolling: false);
            vm.ApplyIntelligenceSnapshot(snap);

            Assert.Equal("NO DATA", vm.IntelSourceBadgeText);
            Assert.Equal("—", vm.IntelTotalEpisodesText);
            Assert.Equal("—", vm.IntelArchetypesCountText);
            Assert.Equal("—", vm.IntelAvgRewardText);
            Assert.Equal("—", vm.IntelAnomaliesText);
            Assert.Equal("UNAVAILABLE", vm.IntelEvolutionBadgeText);
            Assert.False(vm.IntelHasArchetypes);
            Assert.False(vm.IntelHasTrendBars);
            Assert.False(vm.IntelHasFailures);
            Assert.False(vm.IntelHasReplayEvents);
            Assert.False(vm.IntelHasVersions);
            Assert.False(vm.IntelHasRecentEpisodes);
        }
        finally
        {
            SafeDelete(dir);
        }
    }

    [Fact]
    public void LoadFarm_PartialFiles_HandlesLearnerOnlyAndCompanionOnly()
    {
        var learnerOnlyDir = CreateTempDir("learner-only");
        var companionOnlyDir = CreateTempDir("companion-only");
        try
        {
            File.WriteAllText(Path.Combine(learnerOnlyDir, "star_learner.json"), """
                {
                  "version": 1,
                  "archetypes": {},
                  "history": [
                    {
                      "time": "2027-01-01T11:00:00",
                      "archetype": "th11_13|std|mixed|air",
                      "arm": "anti_sweeper_flank",
                      "reward": 0.42,
                      "stars": 1,
                      "damage": 48,
                      "taken": null,
                      "failures": ["deploy_refused", "low_loot_taken"]
                    }
                  ]
                }
                """, Encoding.UTF8);

            var learnerSnap = IntelligenceService.LoadFarm("farm:3", "Farm 3", learnerOnlyDir);
            Assert.True(learnerSnap.Learner.Found);
            Assert.False(learnerSnap.Companion.Found);
            // Falls back to history failure counts when archetype failure counters are empty
            Assert.Equal("Episode history", learnerSnap.Learner.FailureSourceLabel);
            Assert.Equal(1, learnerSnap.Learner.FailureCounts["deploy_refused"]);
            Assert.Equal(1, learnerSnap.Learner.FailureCounts["low_loot_taken"]);
            Assert.Equal(2, learnerSnap.Learner.AnomaliesCount);

            File.WriteAllText(Path.Combine(companionOnlyDir, "intelligence.json"), """
                {
                  "status": "Waiting for baseline",
                  "events": ["Scout frame captured", 42, null, "  "],
                  "versions": ["v1.0", 7],
                  "vision": null,
                  "agents": "idle"
                }
                """, Encoding.UTF8);

            var companionSnap = IntelligenceService.LoadFarm("farm:4", "Farm 4", companionOnlyDir);
            Assert.False(companionSnap.Learner.Found);
            Assert.True(companionSnap.Companion.Found);
            Assert.Equal("Waiting for baseline", companionSnap.Companion.Status);
            // Non-string and blank array elements are dropped cleanly
            Assert.Equal(["Scout frame captured"], companionSnap.Companion.Events);
            Assert.Equal(["v1.0"], companionSnap.Companion.Versions);
            Assert.Null(companionSnap.Companion.Vision);
            Assert.Equal("idle", companionSnap.Companion.Agents);

            using var vm = new MainWindowViewModel(enableLivePolling: false);
            vm.ApplyIntelligenceSnapshot(learnerSnap);
            Assert.Equal("LEARNER ONLY", vm.IntelSourceBadgeText);
            Assert.Equal("MISSING", vm.IntelCompanionBadgeText);

            vm.ApplyIntelligenceSnapshot(companionSnap);
            Assert.Equal("INTEL ONLY", vm.IntelSourceBadgeText);
            Assert.Equal("LINKED", vm.IntelCompanionBadgeText);
            Assert.Equal("Not reported in intelligence.json.", vm.IntelVisionStatusText);
            Assert.Equal("idle", vm.IntelAgentsStatusText);
        }
        finally
        {
            SafeDelete(learnerOnlyDir);
            SafeDelete(companionOnlyDir);
        }
    }

    [Fact]
    public void LoadFarm_MalformedJsonAndWrongTypes_SetsParseErrorWithoutThrowing()
    {
        var dir = CreateTempDir("malformed");
        try
        {
            File.WriteAllText(Path.Combine(dir, "star_learner.json"), "{ invalid json", Encoding.UTF8);
            File.WriteAllText(Path.Combine(dir, "intelligence.json"), "[1, 2, 3]", Encoding.UTF8);

            var snap = IntelligenceService.LoadFarm("farm:5", "Farm 5", dir);

            Assert.True(snap.Learner.Found);
            Assert.True(snap.Learner.ParseError);
            Assert.NotNull(snap.Learner.ErrorMessage);
            Assert.True(snap.Companion.Found);
            Assert.True(snap.Companion.ParseError);
            Assert.NotNull(snap.Companion.ErrorMessage);

            using var vm = new MainWindowViewModel(enableLivePolling: false);
            vm.ApplyIntelligenceSnapshot(snap);
            Assert.Equal("PARTIAL ERROR", vm.IntelSourceBadgeText);
            Assert.True(vm.IntelHasWarning);
            Assert.Equal("ERR", vm.IntelTotalEpisodesText);
            Assert.Equal("PARSE ERROR", vm.IntelEvolutionBadgeText);
        }
        finally
        {
            SafeDelete(dir);
        }
    }

    [Fact]
    public void ResolveLearnerDirectory_FollowsBotHistoryFromFarmbotToml()
    {
        var dir = CreateTempDir("toml-resolve");
        try
        {
            var dataDir = Path.Combine(dir, "telemetry");
            Directory.CreateDirectory(dataDir);
            File.WriteAllText(Path.Combine(dir, "farmbot.toml"), """
                [bot]
                history = "telemetry/attacks.csv" # custom path
                """, Encoding.UTF8);
            File.WriteAllText(Path.Combine(dataDir, "star_learner.json"), """{"version":1,"archetypes":{},"history":[]}""", Encoding.UTF8);

            var resolved = IntelligenceService.ResolveLearnerDirectory(dir);
            Assert.Equal(Path.GetFullPath(dataDir), Path.GetFullPath(resolved));

            var snap = IntelligenceService.LoadFarm("farm:1", "Farm 1", dir);
            Assert.True(snap.Learner.Found);
            Assert.Equal(1, snap.Learner.Version);
        }
        finally
        {
            SafeDelete(dir);
        }
    }

    [Fact]
    public void DiscoverFarms_DeduplicatesDirectoriesAcrossLiveAccountsAndInstances()
    {
        var root = CreateTempDir("discover");
        try
        {
            var inst2 = Path.Combine(root, "instances", "2");
            var inst3 = Path.Combine(root, "instances", "3");
            Directory.CreateDirectory(inst2);
            Directory.CreateDirectory(inst3);
            File.WriteAllText(Path.Combine(root, "star_learner.json"), "{}", Encoding.UTF8);

            var discovered = IntelligenceService.DiscoverFarms(
                root,
                liveAccounts:
                [
                    (1, "Alpha", root),
                    (2, "Bravo", inst2)
                ]);

            Assert.Equal(3, discovered.Count);
            Assert.Contains(discovered, f => f.FarmNumber == 1 && f.Label == "Farm 1 · Alpha");
            Assert.Contains(discovered, f => f.FarmNumber == 2 && f.Label == "Farm 2 · Bravo");
            Assert.Contains(discovered, f => f.FarmNumber == 3);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public void MainWindowViewModel_NavigatesToIntelligencePageCleanly()
    {
        using var vm = new MainWindowViewModel(enableLivePolling: false);
        vm.ActivePage = AppPage.Intelligence;

        Assert.True(vm.IsIntelligenceActive);
        Assert.False(vm.IsDashboardActive);
        Assert.Equal("Intelligence", vm.ActivePageTitle);
    }
}
