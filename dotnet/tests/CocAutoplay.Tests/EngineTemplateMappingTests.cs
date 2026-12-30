using System.Text;
using CocAutoplay.Adb;
using CocAutoplay.Core;
using CocAutoplay.Engine;
using CocAutoplay.Vision;
using OpenCvSharp;
using Xunit;

namespace CocAutoplay.Tests;

public sealed class EngineTemplateMappingTests
{
    private sealed class MockAdbRunner(Func<IReadOnlyList<string>, AdbCommandResult> handler) : IAdbRunner
    {
        public Task<AdbCommandResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(handler(arguments));
        }
    }

    private static string FindRepoTemplatesDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "templates");
            if (Directory.Exists(Path.Combine(candidate, "buttons")) &&
                Directory.Exists(Path.Combine(candidate, "cards")))
            {
                return candidate;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository templates/ directory.");
    }

    private static string CreateTempDir()
    {
        string path = Path.Combine(Path.GetTempPath(), "coc_tpl_map_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static void WriteSolidPng(string path, int width, int height, Scalar bgr)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var mat = new Mat(height, width, MatType.CV_8UC3, bgr);
        Cv2.ImWrite(path, mat);
    }

    private static byte[] EncodePatternScreen(int width, int height, Action<Mat> draw)
    {
        using var screen = new Mat(height, width, MatType.CV_8UC3, new Scalar(20, 20, 20));
        draw(screen);
        Cv2.ImEncode(".png", screen, out byte[] bytes);
        return bytes;
    }

    private static void StampPattern(Mat destination, Mat patch, int topLeftX, int topLeftY)
    {
        using var roi = new Mat(destination, new Rect(topLeftX, topLeftY, patch.Cols, patch.Rows));
        patch.CopyTo(roi);
    }

    private static Mat LoadBgr(string fullPath)
    {
        Mat mat = Cv2.ImRead(fullPath, ImreadModes.Color);
        Assert.False(mat.Empty(), $"Failed to load image '{fullPath}'.");
        return mat;
    }

    private static GameSession CreateSession()
    {
        var runner = new MockAdbRunner(_ => new AdbCommandResult(
            0,
            Encoding.UTF8.GetBytes($"  mCurrentFocus=Window{{1234 u0 {CoreConstants.DefaultGamePackage}/com.example.MainActivity}}\n"),
            string.Empty));
        var device = new AdbDevice("127.0.0.1:5555", "adb.exe", runner, 15037, killDelay: TimeSpan.Zero, startDelay: TimeSpan.Zero);
        return new GameSession(
            device: device,
            frameStream: new AdbScreencapStream(device),
            watcher: new FrameWatcher(package: CoreConstants.DefaultGamePackage),
            gamePackage: CoreConstants.DefaultGamePackage,
            farmName: "tpl_test",
            accountName: "Tester",
            frontCheckInterval: TimeSpan.FromSeconds(3),
            restartStopDelay: TimeSpan.Zero,
            ownsResources: false);
    }

    // ---------------------------------------------------------------------
    // Real templates/buttons/ alias resolution
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("lockout_return_home", "buttons/lockout_return_home")]
    [InlineData("buttons/lockout_return_home", "buttons/lockout_return_home")]
    [InlineData("confirm", "buttons/confirm")]
    [InlineData("attack", "buttons/attack")]
    [InlineData("next", "buttons/next")]
    [InlineData("find_match", "buttons/find_match")]
    [InlineData("chest_skip", "buttons/chest_skip")]
    [InlineData("chest_tap", "buttons/chest_tap")]
    [InlineData("event_chest", "buttons/event_chest")]
    [InlineData("continue", "buttons/continue")]
    [InlineData("pick_reward", "buttons/pick_reward")]
    [InlineData("star_bonus_claim", "buttons/star_bonus_claim")]
    [InlineData("daily_reward_claim", "buttons/daily_reward_claim")]
    [InlineData("unable_to_attack", "buttons/unable_to_attack")]
    [InlineData("layout_obstructed", "buttons/layout_obstructed")]
    [InlineData("obstructed_attack", "buttons/obstructed_attack")]
    [InlineData("speed_1x", "buttons/speed_1x")]
    [InlineData("speed_4x", "buttons/speed_4x")]
    [InlineData("try_again", "buttons/try_again")]
    [InlineData("reload", "buttons/reload")]
    [InlineData("new_content", "buttons/new_content")]
    [InlineData("new_content_refresh", "buttons/new_content_refresh")]
    [InlineData("return_home", "buttons/return_home/return_home")]
    [InlineData("battle/return_home", "buttons/return_home/return_home")]
    [InlineData("battle/end", "buttons/return_home/return_home")]
    [InlineData("end_battle", "buttons/end_battle/end_battle_860x672")]
    [InlineData("surrender", "buttons/end_battle/surrender")]
    [InlineData("buttons/surrender", "buttons/end_battle/surrender")]
    [InlineData("okay", "buttons/okay/large")]
    [InlineData("battle", "buttons/battle/battle")]
    public void ResolveExistingTemplates_MapsAliasesOntoRealRepositoryButtons(string alias, string expectedFirst)
    {
        string repoTemplates = FindRepoTemplatesDirectory();
        using var matcher = new TemplateMatcher(repoTemplates);

        IReadOnlyList<string> resolved = BattleExecutor.ResolveExistingTemplates(matcher, [alias]);

        Assert.NotEmpty(resolved);
        Assert.Equal(expectedFirst, resolved[0]);
        Assert.All(resolved, name => Assert.True(matcher.HasTemplate(name), $"Resolved template '{name}' does not exist."));
        Assert.DoesNotContain("buttons/return_home/war_map", resolved);
    }

    [Fact]
    public void ResolveExistingTemplates_ExcludesWarMapAndSupportsLegacyFallbackNames()
    {
        string repoTemplates = FindRepoTemplatesDirectory();
        using (var realMatcher = new TemplateMatcher(repoTemplates))
        {
            IReadOnlyList<string> battleEnd = BattleExecutor.ResolveExistingTemplates(realMatcher, ["battle_end", "return_home"]);
            Assert.Equal(["buttons/return_home/return_home", "buttons/return_home/claim_reward"], battleEnd);

            IReadOnlyList<string> surrender = BattleExecutor.ResolveExistingTemplates(realMatcher, ["end_battle", "surrender"]);
            Assert.Contains("buttons/end_battle/end_battle_860x672", surrender);
            Assert.Contains("buttons/end_battle/end_battle", surrender);
            Assert.Contains("buttons/end_battle/surrender", surrender);
            Assert.DoesNotContain("buttons/surrender", surrender);
        }

        string tempDir = CreateTempDir();
        try
        {
            WriteSolidPng(Path.Combine(tempDir, "battle", "return_home.png"), 20, 12, new Scalar(10, 180, 20));
            WriteSolidPng(Path.Combine(tempDir, "battle", "end.png"), 20, 12, new Scalar(20, 20, 190));
            WriteSolidPng(Path.Combine(tempDir, "buttons", "surrender.png"), 20, 12, new Scalar(190, 20, 20));
            WriteSolidPng(Path.Combine(tempDir, "buttons", "custom_btn.png"), 16, 10, new Scalar(120, 120, 120));

            using var legacyMatcher = new TemplateMatcher(tempDir);
            Assert.Equal(["battle/return_home"], BattleExecutor.ResolveExistingTemplates(legacyMatcher, ["return_home"]));
            Assert.Equal(["battle/return_home", "battle/end"], BattleExecutor.ResolveExistingTemplates(legacyMatcher, ["battle/end"]));
            Assert.Equal(["buttons/surrender"], BattleExecutor.ResolveExistingTemplates(legacyMatcher, ["end_battle"]));
            Assert.Equal(["buttons/custom_btn"], BattleExecutor.ResolveExistingTemplates(legacyMatcher, ["buttons/custom_btn.png"]));
        }
        finally
        {
            DeleteTempDir(tempDir);
        }
    }

    [Fact]
    public void ResolveTemplateAliases_NormalizesSeparatorsAndPreservesUnknownNames()
    {
        Assert.Empty(BattleExecutor.ResolveTemplateAliases("  "));
        Assert.Equal(["buttons/lockout_return_home", "buttons/return_home/return_home", "buttons/return_home"],
            BattleExecutor.ResolveTemplateAliases("buttons\\lockout_return_home.png"));
        Assert.Equal(["custom/my_button"], BattleExecutor.ResolveTemplateAliases("/custom\\my_button.png"));
        Assert.Empty(BattleExecutor.ResolveExistingTemplates(null, ["attack", "confirm"]));
    }

    [Fact]
    public async Task ExecuteBattleAsync_MatchesRealEndBattleConfirmAndReturnHomeButtons()
    {
        string repoTemplates = FindRepoTemplatesDirectory();
        using var matcher = new TemplateMatcher(repoTemplates);
        using var surrenderPatch = LoadBgr(Path.Combine(repoTemplates, "buttons", "end_battle", "surrender.png"));
        using var confirmPatch = LoadBgr(Path.Combine(repoTemplates, "buttons", "confirm.png"));
        using var returnHomePatch = LoadBgr(Path.Combine(repoTemplates, "buttons", "return_home", "return_home.png"));

        byte[] surrenderFrame = EncodePatternScreen(860, 672, s => StampPattern(s, surrenderPatch, 20, 500));
        byte[] confirmFrame = EncodePatternScreen(860, 672, s => StampPattern(s, confirmPatch, 360, 320));
        byte[] returnHomeFrame = EncodePatternScreen(860, 672, s => StampPattern(s, returnHomePatch, 340, 540));
        // Sequence: scout -> poll -> surrender capture -> confirm capture -> return home capture.
        byte[][] frames = [surrenderFrame, surrenderFrame, surrenderFrame, confirmFrame, returnHomeFrame];
        int frameIdx = 0;

        var taps = new List<(int X, int Y)>();
        using var session = CreateSession();
        var hooks = new BattleHooks(
            CaptureFrameAsync: _ =>
            {
                byte[] current = frames[Math.Min(frameIdx, frames.Length - 1)];
                frameIdx++;
                return Task.FromResult<byte[]?>(current);
            },
            TapAsync: (x, y, _) =>
            {
                taps.Add((x, y));
                return Task.CompletedTask;
            },
            DelayAsync: (_, _) => Task.CompletedTask,
            DiscoverCardsAsync: (_, _) => Task.FromResult<IReadOnlyList<BattleCardSlot>>([new("troop", 100, 620)]),
            PollBattleAsync: (_, _, _) => Task.FromResult(new BattlePollState(false, new LootOffer(50, 50, 0), StoragesFull: true)),
            Templates: matcher,
            PollInterval: TimeSpan.Zero,
            ActionDelay: TimeSpan.Zero,
            WaveDelay: TimeSpan.Zero,
            SpellDelay: TimeSpan.Zero);

        var record = await BattleExecutor.ExecuteBattleAsync(
            session,
            new AttackConfig(EndWhenFull: true, HeroAbilities: false),
            new LootOffer(500_000, 500_000, 0),
            fullNoSurrender: false,
            CancellationToken.None,
            hooks);

        Assert.Equal("early_exit", record.Result);
        Assert.Contains(taps, t => t.X == 20 + (surrenderPatch.Cols / 2) && t.Y == 500 + (surrenderPatch.Rows / 2));
        Assert.Contains(taps, t => t.X == 360 + (confirmPatch.Cols / 2) && t.Y == 320 + (confirmPatch.Rows / 2));
        Assert.Contains(taps, t => t.X == 340 + (returnHomePatch.Cols / 2) && t.Y == 540 + (returnHomePatch.Rows / 2));
    }

    // ---------------------------------------------------------------------
    // CardBarSlotMapper
    // ---------------------------------------------------------------------

    [Fact]
    public void CardBarSlotMapper_ComputeCardBarRoi_AndFallbackSlotScaleSafely()
    {
        Rect empty = CardBarSlotMapper.ComputeCardBarRoi(0, 672);
        Assert.Equal(0, empty.Width);
        Assert.Equal(0, empty.Height);

        Rect canonicalBand = CardBarSlotMapper.ComputeCardBarRoi(1280, 920, includeBottomMargin: false);
        Assert.Equal(new Rect(0, 760, 1280, 110), canonicalBand);

        Rect canonicalFull = CardBarSlotMapper.ComputeCardBarRoi(860, 672, includeBottomMargin: true);
        Assert.Equal(0, canonicalFull.X);
        Assert.Equal(860, canonicalFull.Width);
        Assert.InRange(canonicalFull.Y, 540, 570);
        Assert.Equal(672, canonicalFull.Y + canonicalFull.Height);

        BattleCardSlot defaultSlot = CardBarSlotMapper.ComputeFallbackTroopSlot(860, 672);
        Assert.Equal(new BattleCardSlot("troop", 110, 622, 1, "default_troop"), defaultSlot);

        BattleCardSlot scaledSlot = CardBarSlotMapper.ComputeFallbackTroopSlot(1280, 920);
        Assert.Equal("troop", scaledSlot.Kind);
        Assert.InRange(scaledSlot.X, 0, 1279);
        Assert.InRange(scaledSlot.Y, 760, 919);
    }

    [Theory]
    [InlineData("cards/air/dragon", "troop")]
    [InlineData("cards/ground/giant", "troop")]
    [InlineData("cards/units/barch_squad", "troop")]
    [InlineData("cards/units/rage_spell", "spell")]
    [InlineData("cards/units/lightning_spell/2", "spell")]
    [InlineData("cards/bat_spell.png", "spell")]
    [InlineData("cards/heroes/king", "hero")]
    [InlineData("cards/archer_queen", "hero")]
    [InlineData("log_launcher", "siege")]
    [InlineData("clan_castle", "cc")]
    [InlineData("single", "hero")]
    [InlineData("cards/troop", "troop")]
    [InlineData("cards/siege", "siege")]
    [InlineData("cards/hero", "hero")]
    [InlineData("cards/cc", "cc")]
    [InlineData("cards/spell", "spell")]
    [InlineData("cards/rocket_spear", null)]
    [InlineData("cards/warden_air", null)]
    [InlineData("cannon", null)]
    [InlineData("townhall", null)]
    [InlineData("", null)]
    public void CardBarSlotMapper_ClassifyCardKind_HandlesRealPathsOnnxLabelsAndExclusions(string input, string? expected)
    {
        Assert.Equal(expected, CardBarSlotMapper.ClassifyCardKind(input));
    }

    [Fact]
    public void CardBarSlotMapper_MapFromDetections_FiltersRoiBuildingsDeduplicatesAndSortsLeftToRight()
    {
        var detections = new Detection[]
        {
            // Outside card bar ROI -> ignored.
            new(0, "dragon", "dragon", 0.95f, new BoundingBox(100, 100, 160, 160)),
            // Building inside ROI (e.g. v5_640.onnx) -> ignored.
            new(1, "cannon", "cannon", 0.99f, new BoundingBox(80, 580, 140, 640)),
            // Low confidence -> ignored.
            new(2, "wizard", "wizard", 0.10f, new BoundingBox(10, 580, 60, 640)),
            // Valid slots given out of order, plus lower-confidence duplicate over king slot.
            new(3, "rage_spell", "rage_spell", 0.88f, new BoundingBox(490, 580, 550, 645)),
            new(4, "clan_castle", "clan_castle", 0.81f, new BoundingBox(380, 580, 440, 645)),
            new(5, "king", "barbarian_king", 0.72f, new BoundingBox(272, 582, 332, 642)),
            new(6, "king", "king", 0.93f, new BoundingBox(270, 580, 330, 645)),
            new(7, "log_launcher", "log_launcher", 0.85f, new BoundingBox(160, 580, 220, 645)),
            new(8, "dragon", "dragon", 0.91f, new BoundingBox(50, 580, 110, 645)),
        };

        IReadOnlyList<BattleCardSlot> slots = CardBarSlotMapper.MapFromDetections(detections, 860, 672);

        Assert.Equal(5, slots.Count);
        Assert.Equal(["troop", "siege", "hero", "cc", "spell"], slots.Select(s => s.Kind));
        Assert.Equal(["dragon", "log_launcher", "king", "clan_castle", "rage_spell"], slots.Select(s => s.Label));
        Assert.True(slots[0].X < slots[1].X && slots[1].X < slots[2].X && slots[2].X < slots[3].X && slots[3].X < slots[4].X);

        Assert.Empty(CardBarSlotMapper.MapFromDetections(null, 860, 672));
        Assert.Empty(CardBarSlotMapper.MapFromDetections(detections, 0, 672));
    }

    [Fact]
    public void CardBarSlotMapper_DiscoverCardSlots_FindsRealCardTemplatesAndDegradesSafelyWithoutDeps()
    {
        // Null/empty screen and missing templates/ONNX never throw.
        IReadOnlyList<BattleCardSlot> emptyFallback = CardBarSlotMapper.DiscoverCardSlots(null, templates: null, detector: null);
        Assert.Single(emptyFallback);
        Assert.Equal("troop", emptyFallback[0].Kind);
        Assert.Equal(110, emptyFallback[0].X);
        Assert.Equal(622, emptyFallback[0].Y);
        Assert.Empty(CardBarSlotMapper.DiscoverCardSlots(null, templates: null, detector: null, includeDefaultFallback: false));

        string repoTemplates = FindRepoTemplatesDirectory();
        using var matcher = new TemplateMatcher(repoTemplates);
        using var dragonCard = LoadBgr(Path.Combine(repoTemplates, "cards", "air", "dragon.png"));
        using var kingCard = LoadBgr(Path.Combine(repoTemplates, "cards", "heroes", "king.png"));
        using var rageCard = LoadBgr(Path.Combine(repoTemplates, "cards", "units", "rage_spell.png"));

        using var screen = new Mat(672, 860, MatType.CV_8UC3, new Scalar(15, 15, 15));
        StampPattern(screen, dragonCard, 40, 585);
        StampPattern(screen, kingCard, 200, 575);
        StampPattern(screen, rageCard, 360, 575);

        IReadOnlyList<BattleCardSlot> found = CardBarSlotMapper.DiscoverCardSlots(screen, matcher, detector: null);

        Assert.Equal(3, found.Count);
        Assert.Equal(["troop", "hero", "spell"], found.Select(s => s.Kind));
        Assert.Equal(["dragon", "king", "rage_spell"], found.Select(s => s.Label));

        // Real template match mapping filters out-of-ROI hits and honors forcedKind.
        TemplateMatch[] matches =
        [
            new("cards/air/dragon", 70, 120, 0.99, 68, 28), // outside ROI
            new("cards/air/dragon", 74, 599, 0.95, 68, 28),
            new("cards/heroes/king", 234, 604, 0.92, 68, 58),
            new("cards/custom_override", 400, 604, 0.85, 60, 50),
        ];
        IReadOnlyList<BattleCardSlot> mapped = CardBarSlotMapper.MapFromTemplateMatches(matches, 860, 672);
        Assert.Equal(2, mapped.Count);
        Assert.Equal(["troop", "hero"], mapped.Select(s => s.Kind));

        IReadOnlyList<BattleCardSlot> forced = CardBarSlotMapper.MapFromTemplateMatches(matches, 860, 672, forcedKind: "cc");
        Assert.Equal(3, forced.Count);
        Assert.All(forced, s => Assert.Equal("cc", s.Kind));
    }

    [Fact]
    public void CardBarSlotMapper_DiscoverCardSlots_SupportsLegacyCardTemplates()
    {
        string tempDir = CreateTempDir();
        try
        {
            using var troopPatch = new Mat(28, 30, MatType.CV_8UC3, new Scalar(20, 120, 220));
            using var siegePatch = new Mat(28, 30, MatType.CV_8UC3, new Scalar(210, 190, 40));
            using var heroPatch = new Mat(28, 30, MatType.CV_8UC3, new Scalar(180, 50, 180));
            using var ccPatch = new Mat(28, 30, MatType.CV_8UC3, new Scalar(200, 220, 90));
            using var spellPatch = new Mat(28, 30, MatType.CV_8UC3, new Scalar(220, 40, 120));

            // Stamp small gradient markers so CCoeffNormed has non-zero variance.
            Cv2.Rectangle(troopPatch, new Rect(4, 4, 12, 12), new Scalar(250, 250, 250), -1);
            Cv2.Rectangle(siegePatch, new Rect(6, 6, 14, 10), new Scalar(10, 20, 30), -1);
            Cv2.Rectangle(heroPatch, new Rect(2, 10, 16, 8), new Scalar(240, 240, 40), -1);
            Cv2.Rectangle(ccPatch, new Rect(8, 2, 10, 18), new Scalar(15, 15, 250), -1);
            Cv2.Rectangle(spellPatch, new Rect(10, 8, 12, 12), new Scalar(255, 200, 10), -1);

            Directory.CreateDirectory(Path.Combine(tempDir, "cards"));
            Cv2.ImWrite(Path.Combine(tempDir, "cards", "troop.png"), troopPatch);
            Cv2.ImWrite(Path.Combine(tempDir, "cards", "siege.png"), siegePatch);
            Cv2.ImWrite(Path.Combine(tempDir, "cards", "hero.png"), heroPatch);
            Cv2.ImWrite(Path.Combine(tempDir, "cards", "cc.png"), ccPatch);
            Cv2.ImWrite(Path.Combine(tempDir, "cards", "spell.png"), spellPatch);

            using var screen = new Mat(672, 860, MatType.CV_8UC3, new Scalar(15, 15, 15));
            StampPattern(screen, troopPatch, 40, 590);
            StampPattern(screen, siegePatch, 140, 590);
            StampPattern(screen, heroPatch, 240, 590);
            StampPattern(screen, ccPatch, 340, 590);
            StampPattern(screen, spellPatch, 440, 590);

            using var matcher = new TemplateMatcher(tempDir);
            IReadOnlyList<BattleCardSlot> found = CardBarSlotMapper.DiscoverCardSlots(screen, matcher);

            Assert.Equal(5, found.Count);
            Assert.Equal(["troop", "siege", "hero", "cc", "spell"], found.Select(s => s.Kind));
        }
        finally
        {
            DeleteTempDir(tempDir);
        }
    }

    [Fact]
    public async Task ExecuteBattleAsync_DefaultCardDiscovery_UsesRealCardTemplatesAndHandlesNullTemplates()
    {
        string repoTemplates = FindRepoTemplatesDirectory();
        using var matcher = new TemplateMatcher(repoTemplates);
        using var dragonCard = LoadBgr(Path.Combine(repoTemplates, "cards", "air", "dragon.png"));
        using var kingCard = LoadBgr(Path.Combine(repoTemplates, "cards", "heroes", "king.png"));
        using var rageCard = LoadBgr(Path.Combine(repoTemplates, "cards", "units", "rage_spell.png"));

        byte[] scoutFrame = EncodePatternScreen(860, 672, s =>
        {
            StampPattern(s, dragonCard, 40, 585);
            StampPattern(s, kingCard, 200, 575);
            StampPattern(s, rageCard, 360, 575);
        });

        var taps = new List<(int X, int Y)>();
        using var session = CreateSession();
        var record = await BattleExecutor.ExecuteBattleAsync(
            session,
            new AttackConfig(Waves: 1, TapsPerBatch: 1, HeroAbilities: false),
            new LootOffer(400_000, 400_000, 4_000),
            fullNoSurrender: true,
            CancellationToken.None,
            new BattleHooks(
                CaptureFrameAsync: _ => Task.FromResult<byte[]?>(scoutFrame),
                TapAsync: (x, y, _) =>
                {
                    taps.Add((x, y));
                    return Task.CompletedTask;
                },
                DelayAsync: (_, _) => Task.CompletedTask,
                PollBattleAsync: (_, _, _) => Task.FromResult(new BattlePollState(true, new LootOffer(0, 0, 0), Stars: 3)),
                ClickReturnHomeAsync: _ => Task.FromResult(true),
                Templates: matcher,
                PollInterval: TimeSpan.Zero,
                ActionDelay: TimeSpan.Zero,
                WaveDelay: TimeSpan.Zero,
                SpellDelay: TimeSpan.Zero));

        Assert.Equal("win", record.Result);
        Assert.Contains(taps, t => t.X == 40 + (dragonCard.Cols / 2) && t.Y == 585 + (dragonCard.Rows / 2));
        Assert.Contains(taps, t => t.X == 200 + (kingCard.Cols / 2) && t.Y == 575 + (kingCard.Rows / 2));
        Assert.Contains(taps, t => t.X == 360 + (rageCard.Cols / 2) && t.Y == 575 + (rageCard.Rows / 2));

        using var emptyMat = new Mat();
        using var dummyMat = new Mat(20, 20, MatType.CV_8UC3);
        Assert.Null(BattleExecutor.FindBestButton(matcher, emptyMat, ["attack"]));
        Assert.Null(BattleExecutor.FindBestButton(null, dummyMat, ["attack"]));

        // Null templates + invalid scout frame bytes gracefully use fallback troop slot.
        var fallbackTaps = new List<(int X, int Y)>();
        await BattleExecutor.ExecuteBattleAsync(
            session,
            new AttackConfig(Waves: 1, TapsPerBatch: 1, HeroAbilities: false),
            new LootOffer(100_000, 100_000, 0),
            fullNoSurrender: true,
            CancellationToken.None,
            new BattleHooks(
                CaptureFrameAsync: _ => Task.FromResult<byte[]?>([1, 2, 3, 4]),
                TapAsync: (x, y, _) =>
                {
                    fallbackTaps.Add((x, y));
                    return Task.CompletedTask;
                },
                DelayAsync: (_, _) => Task.CompletedTask,
                PollBattleAsync: (_, _, _) => Task.FromResult(new BattlePollState(true, new LootOffer(0, 0, 0))),
                ClickReturnHomeAsync: _ => Task.FromResult(true),
                PollInterval: TimeSpan.Zero,
                ActionDelay: TimeSpan.Zero,
                WaveDelay: TimeSpan.Zero,
                SpellDelay: TimeSpan.Zero));

        Assert.Contains(fallbackTaps, t => t.X == CardBarSlotMapper.DefaultFallbackTroopX && t.Y == CardBarSlotMapper.DefaultFallbackTroopY);
    }
}
