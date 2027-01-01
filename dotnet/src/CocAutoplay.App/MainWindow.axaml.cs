using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using CocAutoplay.App.ViewModels;
using CocAutoplay.App.Views;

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

        if (e.KeyModifiers == KeyModifiers.Control)
        {
            switch (e.Key)
            {
                case Key.D1:
                case Key.NumPad1:
                    vm.ActivePage = AppPage.Dashboard; e.Handled = true; return;
                case Key.D2:
                case Key.NumPad2:
                    vm.ActivePage = AppPage.Live; e.Handled = true; return;
                case Key.D3:
                case Key.NumPad3:
                    vm.ActivePage = AppPage.Farms; e.Handled = true; return;
                case Key.D4:
                case Key.NumPad4:
                    vm.ActivePage = AppPage.History; e.Handled = true; return;
                case Key.D5:
                case Key.NumPad5:
                    vm.ActivePage = AppPage.Upgrades; e.Handled = true; return;
                case Key.D6:
                case Key.NumPad6:
                    vm.ActivePage = AppPage.Settings; e.Handled = true; return;
                case Key.D7:
                case Key.NumPad7:
                    vm.ActivePage = AppPage.Rewards; e.Handled = true; return;
                case Key.D8:
                case Key.NumPad8:
                    vm.ActivePage = AppPage.Intelligence; e.Handled = true; return;
                case Key.R:
                    vm.RefreshLiveCommand.Execute(null);
                    e.Handled = true;
                    return;
            }
        }
        else if (e.KeyModifiers == KeyModifiers.None)
        {
            var focused = FocusManager?.GetFocusedElement();
            if (e.Key == Key.F5 && vm.CanStartOrResume)
            {
                vm.StartCommand.Execute(null);
                e.Handled = true;
            }
            else if (e.Key == Key.F11 && vm.ActivePage == AppPage.Live)
            {
                var target = vm.SelectedAccountTile
                    ?? vm.LiveAccounts.FirstOrDefault(a => a.VmRunning)
                    ?? vm.LiveAccounts.FirstOrDefault();
                if (target is not null)
                {
                    FullscreenVideoWindow.ShowOrFocus(target, this);
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.Escape && focused is not TextBox && vm.ActivePage == AppPage.AccountDetail)
            {
                vm.ActivePage = AppPage.Dashboard;
                e.Handled = true;
            }
            else if (e.Key == Key.Space
                && focused is not TextBox
                && focused is not Button
                && focused is not ToggleSwitch
                && focused is not ComboBox
                && focused is not CheckBox
                && focused is not SelectingItemsControl
                && focused is not SelectableTextBlock)
            {
                vm.ToggleLivePollingCommand.Execute(null);
                e.Handled = true;
            }
        }
    }
}
