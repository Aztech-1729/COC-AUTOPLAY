using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using CocAutoplay.App.ViewModels;

namespace CocAutoplay.App.Views;

public partial class FullscreenVideoWindow : Window
{
    private static readonly Dictionary<int, FullscreenVideoWindow> OpenWindows = new();

    private readonly int _farmNumber;
    private bool _stretched = true;
    private bool _isClosed;
    private bool _ownerClosed;

    public FullscreenVideoWindow()
    {
        InitializeComponent();
        KeyDown += OnWindowKeyDown;
    }

    public FullscreenVideoWindow(LiveAccountTileViewModel tile) : this()
    {
        _farmNumber = tile.FarmNumber;
        DataContext = tile;
    }

    public static void ShowOrFocus(LiveAccountTileViewModel tile, Window? owner)
    {
        if (tile is null)
            return;

        if (OpenWindows.TryGetValue(tile.FarmNumber, out var existing) && !existing._isClosed)
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.PositionOnOwnerMonitor(owner);
            existing.Show();
            existing.WindowState = WindowState.FullScreen;
            existing.Activate();
            return;
        }

        var win = new FullscreenVideoWindow(tile);
        OpenWindows[tile.FarmNumber] = win;

        EventHandler? closeWithOwner = null;
        if (owner is not null)
        {
            closeWithOwner = (_, _) =>
            {
                win._ownerClosed = true;
                if (!win._isClosed)
                    win.Close();
            };
            owner.Closed += closeWithOwner;
        }

        win.Closed += (_, _) =>
        {
            win._isClosed = true;
            OpenWindows.Remove(win._farmNumber);
            if (owner is not null && closeWithOwner is not null)
                owner.Closed -= closeWithOwner;
            if (owner is not null && !win._ownerClosed && owner.IsVisible)
                owner.Activate();
        };

        win.PositionOnOwnerMonitor(owner);
        win.Show();
        win.WindowState = WindowState.FullScreen;
        win.Activate();
    }

    private void PositionOnOwnerMonitor(Window? owner)
    {
        var screen = owner?.Screens?.ScreenFromWindow(owner) ?? owner?.Screens?.Primary;
        if (screen is null)
            return;

        var scaling = screen.Scaling > 0 ? screen.Scaling : 1.0;
        var bounds = screen.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return;

        // Move into target monitor bounds while Normal before entering FullScreen
        // so Win32 opens on the owner's monitor even under mixed DPI scaling.
        if (WindowState == WindowState.FullScreen)
            WindowState = WindowState.Normal;
        Position = bounds.TopLeft;
        Width = bounds.Width / scaling;
        Height = bounds.Height / scaling;
    }

    public void SetStretchMode(bool stretched)
    {
        _stretched = stretched;
        if (VideoImage is not null)
            VideoImage.Stretch = _stretched ? Stretch.Fill : Stretch.Uniform;
        if (StretchToggleBtn is not null)
            StretchToggleBtn.Content = _stretched ? "Fill (Stretched)" : "Fit (Aspect)";
    }

    private void OnToggleStretchClicked(object? sender, RoutedEventArgs e) => SetStretchMode(!_stretched);

    private void OnToggleHudClicked(object? sender, RoutedEventArgs e) => OverlayBar.IsVisible = !OverlayBar.IsVisible;

    private void OnExitClicked(object? sender, RoutedEventArgs e) => Close();

    private void OnVideoDoubleTapped(object? sender, TappedEventArgs e)
    {
        if ((e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is not null)
            return;
        Close();
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None)
            return;

        switch (e.Key)
        {
            case Key.Escape:
            case Key.F11:
                Close();
                e.Handled = true;
                break;
            case Key.S:
                SetStretchMode(!_stretched);
                e.Handled = true;
                break;
            case Key.H:
                OverlayBar.IsVisible = !OverlayBar.IsVisible;
                e.Handled = true;
                break;
        }
    }
}
