using Avalonia.Controls;
using Avalonia.Input;
using CocAutoplay.App.ViewModels;

namespace CocAutoplay.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        KeyDown += OnWindowKeyDown;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            vm.CopyToClipboardHandler = async text =>
            {
                if (Clipboard is not null)
                    await Clipboard.SetTextAsync(text);
            };
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || DataContext is not MainWindowViewModel vm)
            return;

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            switch (e.Key)
            {
                case Key.D1: vm.ActivePage = AppPage.Dashboard; e.Handled = true; return;
                case Key.D2: vm.ActivePage = AppPage.Farms; e.Handled = true; return;
                case Key.D3: vm.ActivePage = AppPage.History; e.Handled = true; return;
                case Key.D4: vm.ActivePage = AppPage.Upgrades; e.Handled = true; return;
                case Key.D5: vm.ActivePage = AppPage.Settings; e.Handled = true; return;
                case Key.R:
                    if (vm.ActivePage == AppPage.Farms)
                        vm.ReloadFarmsCommand.Execute(null);
                    else if (vm.ActivePage == AppPage.History)
                        vm.RefreshHistoryCommand.Execute(null);
                    else if (vm.ActivePage == AppPage.Settings)
                        vm.ProbeStreamCommand.Execute(null);
                    e.Handled = true;
                    return;
            }
        }
        else if (e.Key == Key.F5 && vm.CanStartOrResume)
        {
            vm.StartCommand.Execute(null);
            e.Handled = true;
        }
    }
}
