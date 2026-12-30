using Avalonia;
using CocAutoplay.App.ViewModels;

namespace CocAutoplay.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--smoke-test", StringComparer.OrdinalIgnoreCase))
        {
            BuildAvaloniaApp().SetupWithoutStarting();
            using var vm = new MainWindowViewModel();
            var window = new MainWindow { DataContext = vm };
            Console.WriteLine(
                $"SMOKE_OK window={window.Width}x{window.Height} farms={vm.Farms.Count} battles={vm.FilteredBattles.Count} presets={vm.StrategyPresets.Count}");
            return 0;
        }

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
