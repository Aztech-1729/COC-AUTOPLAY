using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CocAutoplay.App.Services;
using CocAutoplay.App.ViewModels;

namespace CocAutoplay.App.Views;

public partial class RewardsView : UserControl
{
    public RewardsView()
    {
        InitializeComponent();
    }

    private void OnOpenRewardClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: RewardItemModel item })
            return;
        if (!RewardsService.IsSafeUrl(item.Kind, item.Url))
            return;
        try
        {
            Process.Start(new ProcessStartInfo(item.Url) { UseShellExecute = true });
        }
        catch
        {
            // browser unavailable
        }
    }

    private async void OnCopyRewardClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: RewardItemModel item } btn)
            return;
        if (DataContext is not MainWindowViewModel vm || vm.CopyToClipboardHandler is null)
            return;
        try
        {
            await vm.CopyToClipboardHandler(item.Url);
            btn.Content = "Copied!";
            await Task.Delay(1500);
            await Dispatcher.UIThread.InvokeAsync(() => btn.Content = "Copy URL");
        }
        catch
        {
            // clipboard unavailable
        }
    }
}
