using System.Text;
using CocAutoplay.Adb;
using CocAutoplay.Core;
using CocAutoplay.Engine;
using CocAutoplay.Vision;
using OpenCvSharp;
using Xunit;

namespace CocAutoplay.Tests;

public sealed class EngineSafetyTests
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

    private static string FindRepoRootDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string templatesDir = Path.Combine(dir.FullName, "templates");
            if (Directory.Exists(Path.Combine(templatesDir, "buttons")) &&
                Directory.Exists(Path.Combine(templatesDir, "trader")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing templates/ directory.");
    }

    private static string FindRepoTemplatesDirectory() =>
        Path.Combine(FindRepoRootDirectory(), "templates");

    private static Mat LoadBgr(string fullPath)
    {
        Mat mat = Cv2.ImRead(fullPath, ImreadModes.Color);
        Assert.False(mat.Empty(), $"Failed to load image '{fullPath}'.");
        return mat;
    }

    private static void StampPattern(Mat destination, Mat patch, int topLeftX, int topLeftY)
    {
        using var roi = new Mat(destination, new Rect(topLeftX, topLeftY, patch.Cols, patch.Rows));
        patch.CopyTo(roi);
    }

    private static byte[] EncodePatternScreen(int width, int height, Action<Mat> draw)
    {
        using var screen = new Mat(height, width, MatType.CV_8UC3, new Scalar(20, 20, 20));
        draw(screen);
        Cv2.ImEncode(".png", screen, out byte[] bytes);
        return bytes;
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
            farmName: "safety_test",
            accountName: "Tester",
            frontCheckInterval: TimeSpan.FromSeconds(3),
            restartStopDelay: TimeSpan.Zero,
            ownsResources: false);
    }

    // ---------------------------------------------------------------------
    // Pure PopupSafetyGuard decision invariants
    // ---------------------------------------------------------------------

    [Fact]
    public void ConfirmExit_ReturnsCancelAction_NeverOkay()
    {
        var title = new TemplateMatch(PopupSafetyGuard.ConfirmExitTitleTemplate, 588, 315, 0.99, 305, 54);
        var cancel = new TemplateMatch(PopupSafetyGuard.ConfirmExitCancelTemplate, 442, 566, 0.95, 225, 92);
        var okay = new TemplateMatch("buttons/okay/large", 731, 567, 1.00, 108, 40);

        var action = PopupSafetyGuard.EvaluateMatches(
            confirmExitTitle: title,
            confirmExitCancel: cancel,
            buyDealTitle: null,
            closeButtons: null,
            okayButton: okay,
            allowGenericOkay: true);

        Assert.Equal(PopupActionKind.Tap, action.Kind);
        Assert.True(action.Handled);
        Assert.True(action.ShouldTap);
        Assert.Equal("confirm_exit", action.Modal);
        Assert.Equal(PopupSafetyGuard.ConfirmExitCancelTemplate, action.TemplateName);
        Assert.Equal(442, action.X);
        Assert.Equal(566, action.Y);
    }

    [Fact]
    public void ConfirmExit_WithoutCancel_RefusesOkay()
    {
        var title = new TemplateMatch(PopupSafetyGuard.ConfirmExitTitleTemplate, 588, 315, 0.99, 305, 54);
        var okay = new TemplateMatch("buttons/okay/large", 731, 567, 1.00, 108, 40);

        var action = PopupSafetyGuard.EvaluateMatches(
            confirmExitTitle: title,
            confirmExitCancel: null,
            buyDealTitle: null,
            closeButtons: null,
            okayButton: okay,
            allowGenericOkay: true);

        Assert.Equal(PopupActionKind.Refuse, action.Kind);
        Assert.True(action.Handled);
        Assert.False(action.ShouldTap);
        Assert.Equal("confirm_exit", action.Modal);
        Assert.Null(action.TemplateName);
        Assert.Contains("refusing", action.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuyDeal_ReturnsNearestCloseXAction_NeverConfirmOrOkay()
    {
        var title = new TemplateMatch("buttons/buy_deal_title/raid", 597, 315, 0.99, 215, 54);
        var outerX = new TemplateMatch("buttons/close/shop", 1106, 149, 0.99, 44, 46);
        var innerX = new TemplateMatch("buttons/close/events", 855, 316, 0.91, 44, 46);
        var okay = new TemplateMatch("buttons/okay/large", 588, 560, 1.00, 120, 45);

        var action = PopupSafetyGuard.EvaluateMatches(
            confirmExitTitle: null,
            confirmExitCancel: null,
            buyDealTitle: title,
            closeButtons: [outerX, innerX],
            okayButton: okay,
            screenWidth: PopupSafetyGuard.CanonicalBuyDealReferenceWidth,
            allowGenericOkay: true);

        Assert.Equal(PopupActionKind.Tap, action.Kind);
        Assert.True(action.Handled);
        Assert.True(action.ShouldTap);
        Assert.Equal("buy_deal", action.Modal);
        Assert.Equal("buttons/close/events", action.TemplateName);
        Assert.Equal(855, action.X);
        Assert.Equal(316, action.Y);
    }

    [Fact]
    public void BuyDeal_WithoutCloseX_RefusesConfirmOrOkay()
    {
        var title = new TemplateMatch("buttons/buy_deal_title/gem", 597, 315, 0.99, 215, 54);
        var okay = new TemplateMatch("buttons/okay/large", 588, 560, 1.00, 120, 45);

        var action = PopupSafetyGuard.EvaluateMatches(
            confirmExitTitle: null,
            confirmExitCancel: null,
            buyDealTitle: title,
            closeButtons: [],
            okayButton: okay,
            allowGenericOkay: true);

        Assert.Equal(PopupActionKind.Refuse, action.Kind);
        Assert.True(action.Handled);
        Assert.False(action.ShouldTap);
        Assert.Equal("buy_deal", action.Modal);
        Assert.Null(action.TemplateName);
    }

    [Fact]
    public void EvaluateMatches_EnforcesPriorityOrder_ConfirmExitBeforeBuyDealBeforeOkay()
    {
        var exitTitle = new TemplateMatch(PopupSafetyGuard.ConfirmExitTitleTemplate, 588, 315, 0.99, 305, 54);
        var exitCancel = new TemplateMatch(PopupSafetyGuard.ConfirmExitCancelTemplate, 442, 566, 0.99, 225, 92);
        var dealTitle = new TemplateMatch("buttons/buy_deal_title/gem", 597, 315, 0.99, 215, 54);
        var closeX = new TemplateMatch("buttons/close/magic", 855, 316, 0.99, 44, 46);
        var okay = new TemplateMatch("buttons/okay/small", 731, 567, 0.99, 108, 40);

        var exitWins = PopupSafetyGuard.EvaluateMatches(exitTitle, exitCancel, dealTitle, [closeX], okay, allowGenericOkay: true);
        Assert.Equal("confirm_exit", exitWins.Modal);

        var genericBlocked = PopupSafetyGuard.EvaluateMatches(null, null, null, null, okay, allowGenericOkay: false);
        Assert.Equal(PopupActionKind.None, genericBlocked.Kind);

        var genericAllowed = PopupSafetyGuard.EvaluateMatches(null, null, null, null, okay, allowGenericOkay: true);
        Assert.Equal(PopupActionKind.Tap, genericAllowed.Kind);
        Assert.Equal("generic_okay", genericAllowed.Modal);
        Assert.Equal("buttons/okay/small", genericAllowed.TemplateName);
    }

    // ---------------------------------------------------------------------
    // Real TemplateMatcher & directory template resolution
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("templates/buttons/confirm_exit_title.png", "buttons/confirm_exit_title")]
    [InlineData("templates/buttons/confirm_exit_cancel.png", "buttons/confirm_exit_cancel")]
    [InlineData("templates/buttons/buy_deal_title/raid.png", "buttons/buy_deal_title/raid")]
    [InlineData("templates/buttons/buy_deal_title/gem.png", "buttons/buy_deal_title/gem")]
    [InlineData("templates/buttons/close/events.png", "buttons/close/events")]
    [InlineData("templates/buttons/close/magic.png", "buttons/close/magic")]
    [InlineData("templates/buttons/close/shop.png", "buttons/close/shop")]
    [InlineData("templates/trader/title.png", "trader/title")]
    [InlineData("templates/trader/free_label.png", "trader/free_label")]
    public void AuditTemplates_ExistOnDiskAndLoadViaTemplateMatcher(string relativeFile, string templateKey)
    {
        string repoRoot = FindRepoRootDirectory();
        string fullPath = Path.Combine(repoRoot, relativeFile.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(fullPath), $"Missing audit template file: {fullPath}");
        Assert.True(new FileInfo(fullPath).Length > 0, $"Audit template file is empty: {fullPath}");

        using var matcher = new TemplateMatcher(Path.Combine(repoRoot, "templates"));
        Assert.True(matcher.HasTemplate(templateKey), $"TemplateMatcher could not resolve '{templateKey}'.");
    }

    [Fact]
    public void TemplateMatcher_ResolvesDirectoryTemplatesConsistentlyWithBattleExecutor()
    {
        using var matcher = new TemplateMatcher(FindRepoTemplatesDirectory());

        Assert.Equal(
            [PopupSafetyGuard.BuyDealTitleTemplate],
            BattleExecutor.ResolveExistingTemplates(matcher, ["buy_deal_title"]));
        Assert.Equal(
            [PopupSafetyGuard.CloseTemplate],
            BattleExecutor.ResolveExistingTemplates(matcher, ["close"]));
        Assert.Equal(
            ["buttons/okay/large", "buttons/okay/small"],
            BattleExecutor.ResolveExistingTemplates(matcher, ["okay"]));

        Assert.True(matcher.HasTemplate(PopupSafetyGuard.BuyDealTitleTemplate));
        Assert.True(matcher.HasTemplate(PopupSafetyGuard.CloseTemplate));
        Assert.True(matcher.HasTemplate(PopupSafetyGuard.OkayTemplate));
        Assert.Equal(
            [PopupSafetyGuard.ConfirmExitTitleTemplate],
            BattleExecutor.ResolveExistingTemplates(matcher, ["confirm_exit_title"]));
        Assert.Equal(
            [PopupSafetyGuard.ConfirmExitCancelTemplate],
            BattleExecutor.ResolveExistingTemplates(matcher, ["confirm_exit_cancel"]));
    }

    [Fact]
    public void EvaluateScreen_RealTemplates_ConfirmExitAndBuyDeal()
    {
        string templatesDir = FindRepoTemplatesDirectory();
        using var matcher = new TemplateMatcher(templatesDir);
        using var exitTitle = LoadBgr(Path.Combine(templatesDir, "buttons", "confirm_exit_title.png"));
        using var exitCancel = LoadBgr(Path.Combine(templatesDir, "buttons", "confirm_exit_cancel.png"));
        using var okayLarge = LoadBgr(Path.Combine(templatesDir, "buttons", "okay", "large.png"));
        using var dealRaid = LoadBgr(Path.Combine(templatesDir, "buttons", "buy_deal_title", "raid.png"));
        using var dealGem = LoadBgr(Path.Combine(templatesDir, "buttons", "buy_deal_title", "gem.png"));
        using var innerClose = LoadBgr(Path.Combine(templatesDir, "buttons", "close", "events.png"));
        using var outerClose = LoadBgr(Path.Combine(templatesDir, "buttons", "close", "shop.png"));
        using var confirm = LoadBgr(Path.Combine(templatesDir, "buttons", "confirm.png"));

        // Confirm Exit + Cancel + Okay -> MUST tap Cancel.
        using (var screen = new Mat(920, 1177, MatType.CV_8UC3, new Scalar(25, 25, 25)))
        {
            StampPattern(screen, exitTitle, 435, 288);
            StampPattern(screen, exitCancel, 330, 520);
            StampPattern(screen, okayLarge, 680, 540);

            var action = PopupSafetyGuard.EvaluateScreen(matcher, screen, allowGenericOkay: true);
            Assert.Equal(PopupActionKind.Tap, action.Kind);
            Assert.Equal(PopupSafetyGuard.ConfirmExitCancelTemplate, action.TemplateName);
            Assert.Equal(330 + (exitCancel.Cols / 2), action.X);
            Assert.Equal(520 + (exitCancel.Rows / 2), action.Y);
        }

        // Confirm Exit + Okay (no Cancel) -> MUST refuse Okay.
        using (var screen = new Mat(920, 1177, MatType.CV_8UC3, new Scalar(25, 25, 25)))
        {
            StampPattern(screen, exitTitle, 435, 288);
            StampPattern(screen, okayLarge, 680, 540);

            var action = PopupSafetyGuard.EvaluateScreen(matcher, screen, allowGenericOkay: true);
            Assert.Equal(PopupActionKind.Refuse, action.Kind);
            Assert.Null(action.TemplateName);
        }

        // Buy Deal? (raid AND gem variants) + inner/outer X + confirm -> MUST pick nearest inner X.
        foreach (Mat dealPatch in new[] { dealRaid, dealGem })
        {
            using var screen = new Mat(920, 1177, MatType.CV_8UC3, new Scalar(25, 25, 25));
            StampPattern(screen, dealPatch, 490, 288);
            StampPattern(screen, innerClose, 833, 293);
            StampPattern(screen, outerClose, 1084, 126);
            StampPattern(screen, confirm, 530, 540);

            var action = PopupSafetyGuard.EvaluateScreen(matcher, screen, allowGenericOkay: true);
            Assert.Equal(PopupActionKind.Tap, action.Kind);
            Assert.Equal("buy_deal", action.Modal);
            Assert.StartsWith("buttons/close/", action.TemplateName, StringComparison.Ordinal);
            Assert.Equal(833 + (innerClose.Cols / 2), action.X);
            Assert.Equal(293 + (innerClose.Rows / 2), action.Y);
        }
    }

    // ---------------------------------------------------------------------
    // VillageCycle & BattleExecutor integration safety checks
    // ---------------------------------------------------------------------

    [Fact]
    public async Task VillageCycle_DismissesConfirmExitSafely_AndPausesWhenRefused()
    {
        string templatesDir = FindRepoTemplatesDirectory();
        using var matcher = new TemplateMatcher(templatesDir);
        using var exitTitle = LoadBgr(Path.Combine(templatesDir, "buttons", "confirm_exit_title.png"));
        using var exitCancel = LoadBgr(Path.Combine(templatesDir, "buttons", "confirm_exit_cancel.png"));
        using var okayLarge = LoadBgr(Path.Combine(templatesDir, "buttons", "okay", "large.png"));

        byte[] exitWithCancelFrame = EncodePatternScreen(1177, 920, s =>
        {
            StampPattern(s, exitTitle, 435, 288);
            StampPattern(s, exitCancel, 330, 520);
            StampPattern(s, okayLarge, 680, 540);
        });
        byte[] cleanFrame = EncodePatternScreen(1177, 920, _ => { });
        byte[] exitWithoutCancelFrame = EncodePatternScreen(1177, 920, s =>
        {
            StampPattern(s, exitTitle, 435, 288);
            StampPattern(s, okayLarge, 680, 540);
        });

        using var session = CreateSession();
        var profile = new FarmProfile(Name: "safety_farm");

        // Case 1: Confirm Exit with Cancel is dismissed safely via Cancel before village work proceeds.
        int frameCall = 0;
        var taps = new List<(int X, int Y)>();
        bool collected = false;
        var recovered = await VillageCycle.RunRoundAsync(
            session,
            profile,
            CancellationToken.None,
            new VillageCycleHooks(
                CollectResourcesAsync: _ =>
                {
                    collected = true;
                    return Task.FromResult(1);
                },
                Templates: matcher,
                CaptureFrameAsync: _ => Task.FromResult<byte[]?>(frameCall++ == 0 ? exitWithCancelFrame : cleanFrame),
                TapAsync: (x, y, _) =>
                {
                    taps.Add((x, y));
                    return Task.CompletedTask;
                },
                DelayAsync: (_, _) => Task.CompletedTask,
                AllowGenericOkayPopup: true,
                PopupSettleDelay: TimeSpan.Zero));

        Assert.Equal(RoundStatus.NoMatchFound, recovered.Status);
        Assert.Equal(1, recovered.PopupsHandled);
        Assert.False(recovered.PopupRefused);
        Assert.True(collected);
        Assert.Single(taps);
        Assert.Equal((330 + (exitCancel.Cols / 2), 520 + (exitCancel.Rows / 2)), taps[0]);

        // Case 2: Confirm Exit without Cancel refuses Okay and pauses before collecting.
        var refusedTaps = new List<(int X, int Y)>();
        bool collectedOnRefuse = false;
        var refused = await VillageCycle.RunRoundAsync(
            session,
            profile,
            CancellationToken.None,
            new VillageCycleHooks(
                CollectResourcesAsync: _ =>
                {
                    collectedOnRefuse = true;
                    return Task.FromResult(1);
                },
                Templates: matcher,
                CaptureFrameAsync: _ => Task.FromResult<byte[]?>(exitWithoutCancelFrame),
                TapAsync: (x, y, _) =>
                {
                    refusedTaps.Add((x, y));
                    return Task.CompletedTask;
                },
                DelayAsync: (_, _) => Task.CompletedTask,
                AllowGenericOkayPopup: true,
                PopupSettleDelay: TimeSpan.Zero));

        Assert.Equal(RoundStatus.Paused, refused.Status);
        Assert.True(refused.PopupRefused);
        Assert.Equal(0, refused.PopupsHandled);
        Assert.Empty(refusedTaps);
        Assert.False(collectedOnRefuse);
    }

    [Fact]
    public async Task BattleExecutor_SurrenderConfirm_RefusesOkayOnConfirmExitModal()
    {
        string templatesDir = FindRepoTemplatesDirectory();
        using var matcher = new TemplateMatcher(templatesDir);
        using var surrenderPatch = LoadBgr(Path.Combine(templatesDir, "buttons", "end_battle", "surrender.png"));
        using var exitTitle = LoadBgr(Path.Combine(templatesDir, "buttons", "confirm_exit_title.png"));
        using var okayLarge = LoadBgr(Path.Combine(templatesDir, "buttons", "okay", "large.png"));
        using var returnHome = LoadBgr(Path.Combine(templatesDir, "buttons", "return_home", "return_home.png"));

        byte[] surrenderFrame = EncodePatternScreen(1177, 920, s => StampPattern(s, surrenderPatch, 20, 620));
        byte[] exitConfirmFrame = EncodePatternScreen(1177, 920, s =>
        {
            StampPattern(s, exitTitle, 435, 288);
            StampPattern(s, okayLarge, 680, 540);
        });
        byte[] returnHomeFrame = EncodePatternScreen(1177, 920, s => StampPattern(s, returnHome, 480, 740));

        // Sequence: scout -> poll -> surrender capture -> confirm-exit trap frame -> return home frame.
        byte[][] frames = [surrenderFrame, surrenderFrame, surrenderFrame, exitConfirmFrame, returnHomeFrame];
        int frameIdx = 0;
        var taps = new List<(int X, int Y)>();

        using var session = CreateSession();
        await BattleExecutor.ExecuteBattleAsync(
            session,
            new AttackConfig(EndWhenFull: true, HeroAbilities: false),
            new LootOffer(500_000, 500_000, 0),
            fullNoSurrender: false,
            CancellationToken.None,
            new BattleHooks(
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
                DiscoverCardsAsync: (_, _) => Task.FromResult<IReadOnlyList<BattleCardSlot>>([new("troop", 100, 840)]),
                PollBattleAsync: (_, _, _) => Task.FromResult(new BattlePollState(false, new LootOffer(50, 50, 0), StoragesFull: true)),
                Templates: matcher,
                PollInterval: TimeSpan.Zero,
                ActionDelay: TimeSpan.Zero,
                WaveDelay: TimeSpan.Zero,
                SpellDelay: TimeSpan.Zero));

        int okayCenterX = 680 + (okayLarge.Cols / 2);
        int okayCenterY = 540 + (okayLarge.Rows / 2);
        Assert.DoesNotContain(taps, t => t.X == okayCenterX && t.Y == okayCenterY);
    }
}
