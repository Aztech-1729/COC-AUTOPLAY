using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using CocAutoplay.App.Services;
using CocAutoplay.App.ViewModels;

namespace CocAutoplay.App.Views;

public partial class RewardsView : UserControl
{
    private readonly Dictionary<Button, CancellationTokenSource> _copyResetTimers = [];

    public RewardsView()
    {
        InitializeComponent();
        DetachedFromVisualTree += OnDetachedFromVisualTree;
    }

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        foreach (var cts in _copyResetTimers.Values)
        {
            cts.Cancel();
            cts.Dispose();
        }
        _copyResetTimers.Clear();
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
        if (!RewardsService.IsSafeUrl(item.Kind, item.Url))
            return;
        if (DataContext is not MainWindowViewModel vm || vm.CopyToClipboardHandler is null)
            return;

        if (_copyResetTimers.Remove(btn, out var previousCts))
        {
            previousCts.Cancel();
            previousCts.Dispose();
        }

        var cts = new CancellationTokenSource();
        _copyResetTimers[btn] = cts;
        var token = cts.Token;
        try
        {
            await vm.CopyToClipboardHandler(item.Url);
            if (token.IsCancellationRequested || TopLevel.GetTopLevel(btn) is null)
                return;

            btn.Content = "Copied!";
            await Task.Delay(1500, token);
            if (!token.IsCancellationRequested && TopLevel.GetTopLevel(btn) is not null)
                btn.Content = "Copy URL";
        }
        catch (OperationCanceledException)
        {
            // Superseded by another click or view detached.
        }
        catch
        {
            // clipboard unavailable
        }
        finally
        {
            if (_copyResetTimers.TryGetValue(btn, out var current) && ReferenceEquals(current, cts))
                _copyResetTimers.Remove(btn);
            cts.Dispose();
        }
    }
}
