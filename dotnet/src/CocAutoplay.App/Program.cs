using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CocAutoplay.App.ViewModels;

namespace CocAutoplay.App;

internal static class Program
{
    private const int ShotWidth = 1280;
    private const int ShotHeight = 860;

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--smoke-test", StringComparer.OrdinalIgnoreCase))
        {
            BuildAvaloniaApp().SetupWithoutStarting();
            using var vm = new MainWindowViewModel(enableLivePolling: false);
            var window = new MainWindow { DataContext = vm };
            Console.WriteLine(
                $"SMOKE_OK window={window.Width}x{window.Height} farms={vm.Farms.Count} live={vm.LiveAccounts.Count} battles={vm.FilteredBattles.Count} presets={vm.StrategyPresets.Count}");
            window.DataContext = null;
            return 0;
        }

        var shotDir = TryGetRenderShotsDir(args, out var missingDirError);
        if (missingDirError is not null)
        {
            Console.Error.WriteLine(missingDirError);
            return 2;
        }

        if (shotDir is not null)
        {
            return RenderShots(shotDir);
        }

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    private static string? TryGetRenderShotsDir(string[] args, out string? error)
    {
        error = null;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--render-shots", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    error = "ERROR: --render-shots requires an <outputDir> path argument.";
                    return null;
                }
                return args[i + 1];
            }

            if (arg.StartsWith("--render-shots=", StringComparison.OrdinalIgnoreCase))
            {
                var value = arg["--render-shots=".Length..];
                if (string.IsNullOrWhiteSpace(value))
                {
                    error = "ERROR: --render-shots= requires a non-empty <outputDir> path.";
                    return null;
                }
                return value;
            }
        }

        return null;
    }

    private static int RenderShots(string outputDir)
    {
        var resolvedDir = Path.GetFullPath(outputDir);
        Directory.CreateDirectory(resolvedDir);

        BuildAvaloniaApp().SetupWithoutStarting();

        var size = new Size(ShotWidth, ShotHeight);
        var rect = new Rect(size);

        using var vm = new MainWindowViewModel(enableLivePolling: false);
        vm.RefreshLiveTelemetryAsync(queryLdPlayer: true).GetAwaiter().GetResult();

        var window = new MainWindow
        {
            DataContext = vm,
            Width = ShotWidth,
            Height = ShotHeight
        };

        try
        {
            window.ApplyTemplate();
            window.Measure(size);
            window.Arrange(rect);
            Dispatcher.UIThread.RunJobs();

            var rootVisual = window.Content as Control ?? throw new InvalidOperationException("MainWindow.Content is null.");

            var scaling = window.RenderScaling > 0 ? window.RenderScaling : 1.0;
            var targetPixelSize = new PixelSize(
                (int)Math.Round(ShotWidth * scaling),
                (int)Math.Round(ShotHeight * scaling));
            var targetDpi = new Vector(96.0 * scaling, 96.0 * scaling);

            var pages = new (AppPage Page, string FileName)[]
            {
                (AppPage.Dashboard, "dashboard.png"),
                (AppPage.Live, "live.png"),
                (AppPage.Farms, "farms.png"),
                (AppPage.History, "history.png"),
                (AppPage.Upgrades, "upgrades.png"),
                (AppPage.Rewards, "rewards.png"),
                (AppPage.Intelligence, "intelligence.png"),
                (AppPage.Settings, "settings.png"),
                (AppPage.AccountDetail, "account_detail.png")
            };

            var savedPaths = new List<string>(pages.Length + 1);
            foreach (var (page, fileName) in pages)
            {
                if (page == AppPage.AccountDetail && vm.SelectedAccountTile is null)
                {
                    var sample = vm.LiveAccounts
                        .OrderByDescending(static a => a.Extras is not null)
                        .ThenByDescending(static a => a.TotalRosterArmyCount)
                        .ThenByDescending(static a => a.ActiveUpgradeRows.Count)
                        .ThenByDescending(static a => a.TotalAttacks)
                        .FirstOrDefault();
                    if (sample is not null)
                    {
                        sample.SelectedRosterTab = "all";
                        vm.SelectAccount(sample);
                    }
                }
                vm.ActivePage = page;
                if (page == AppPage.Rewards && string.Equals(Environment.GetEnvironmentVariable("COCAUTOPLAY_SHOTS_FETCH_REWARDS"), "1", StringComparison.Ordinal))
                {
                    var (rewardItems, updatedAt, _) = Services.RewardsService.FetchAsync().GetAwaiter().GetResult();
                    if (rewardItems.Count > 0)
                        vm.LoadRewardsItems(rewardItems, updatedAt);
                }
                Dispatcher.UIThread.RunJobs();

                var mainScroll = rootVisual.GetVisualDescendants()
                    .OfType<ScrollViewer>()
                    .FirstOrDefault(sv => sv.GetVisualAncestors().OfType<UserControl>().All(uc => uc.GetType().Namespace != "CocAutoplay.App.Views"));
                if (mainScroll is not null)
                    mainScroll.Offset = Vector.Zero;

                ForceLayoutTree(rootVisual);
                rootVisual.Measure(size);
                rootVisual.Arrange(rect);
                rootVisual.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                ForceLayoutTree(rootVisual);
                rootVisual.Measure(size);
                rootVisual.Arrange(rect);
                rootVisual.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var activeView = rootVisual.GetVisualDescendants()
                    .OfType<UserControl>()
                    .FirstOrDefault(uc => uc.GetType().Namespace == "CocAutoplay.App.Views" && uc.IsVisible);

                var outPath = Path.Combine(resolvedDir, fileName);
                using var rtb = new RenderTargetBitmap(targetPixelSize, targetDpi);
                rtb.Render(rootVisual);
                rtb.Save(outPath);
                savedPaths.Add(outPath);
                Console.WriteLine($"SHOT_META page={page} scaling={scaling:0.##} rootBounds={rootVisual.Bounds.Width:0}x{rootVisual.Bounds.Height:0} view={activeView?.GetType().Name ?? "none"} viewBounds={(activeView?.Bounds.Width ?? 0):0}x{(activeView?.Bounds.Height ?? 0):0} px={targetPixelSize.Width}x{targetPixelSize.Height}");

                if (page == AppPage.AccountDetail && mainScroll is not null && activeView is not null)
                {
                    var rosterBorder = activeView.GetVisualDescendants()
                        .OfType<Border>()
                        .FirstOrDefault(b => string.Equals(b.Name, "RosterSection", StringComparison.Ordinal));
                    var scrollContent = mainScroll.Content as Visual;
                    if (rosterBorder is not null && scrollContent is not null)
                    {
                        var origin = rosterBorder.TranslatePoint(new Point(0, 0), scrollContent);
                        if (origin is { } pt)
                        {
                            var maxScroll = Math.Max(0.0, mainScroll.Extent.Height - mainScroll.Viewport.Height);
                            var targetY = Math.Clamp(pt.Y + 8.0, 0.0, maxScroll);
                            var prevTransform = scrollContent.RenderTransform;
                            var prevClip = mainScroll.ClipToBounds;
                            try
                            {
                                mainScroll.ClipToBounds = true;
                                scrollContent.RenderTransform = new Avalonia.Media.TranslateTransform(0, -targetY);
                                scrollContent.InvalidateVisual();
                                rootVisual.UpdateLayout();
                                Dispatcher.UIThread.RunJobs();

                                var rosterOutPath = Path.Combine(resolvedDir, "account_roster.png");
                                using var rosterRtb = new RenderTargetBitmap(targetPixelSize, targetDpi);
                                rosterRtb.Render(rootVisual);
                                rosterRtb.Save(rosterOutPath);
                                savedPaths.Add(rosterOutPath);
                                Console.WriteLine($"SHOT_META page=AccountRoster scrollY={targetY:0} extent={mainScroll.Extent.Height:0} viewport={mainScroll.Viewport.Height:0} px={targetPixelSize.Width}x{targetPixelSize.Height}");
                            }
                            finally
                            {
                                scrollContent.RenderTransform = prevTransform;
                                mainScroll.ClipToBounds = prevClip;
                            }
                        }
                    }
                }
            }

            Console.WriteLine($"SHOTS_OK count={savedPaths.Count} size={targetPixelSize.Width}x{targetPixelSize.Height} dir={resolvedDir}");
            foreach (var path in savedPaths)
                Console.WriteLine($"SHOT {path}");
            return 0;
        }
        finally
        {
            window.DataContext = null;
        }
    }

    private static void ForceLayoutTree(Visual root)
    {
        if (root is Control ctrl)
        {
            ctrl.ApplyTemplate();
            ctrl.InvalidateMeasure();
            ctrl.InvalidateArrange();
            ctrl.InvalidateVisual();
        }

        foreach (var child in root.GetVisualChildren())
        {
            if (child.IsVisible)
                ForceLayoutTree(child);
        }
    }
}
