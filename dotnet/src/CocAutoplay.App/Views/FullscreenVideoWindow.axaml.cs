using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using CocAutoplay.App.ViewModels;

namespace CocAutoplay.App.Views;

public partial class FullscreenVideoWindow : Window
{
    private static readonly Dictionary<int, FullscreenVideoWindow> OpenWindows = new();

    private readonly int _farmNumber;
    private bool _stretched = true;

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
        if (OpenWindows.TryGetValue(tile.FarmNumber, out var existing))
        {
            existing.WindowState = WindowState.FullScreen;
            existing.Show();
            existing.Activate();
            return;
        }

        var win = new FullscreenVideoWindow(tile);
        OpenWindows[tile.FarmNumber] = win;
        win.Closed += (_, _) => OpenWindows.Remove(win._farmNumber);

        if (owner is not null)
        {
            void CloseWithOwner(object? sender, EventArgs args)
            {
                if (win.IsVisible)
                    win.Close();
            }

            owner.Closed += CloseWithOwner;
            win.Closed += (_, _) => owner.Closed -= CloseWithOwner;

            // Place fullscreen window on the same monitor as the main window when possible.
            var screen = owner.Screens.ScreenFromWindow(owner);
            if (screen is not null)
                win.Position = screen.Bounds.TopLeft;
        }

        win.Show();
        win.Activate();
    }

    public void SetStretchMode(bool stretched)
    {
        _stretched = stretched;
        VideoImage.Stretch = _stretched ? Stretch.Fill : Stretch.Uniform;
        StretchToggleBtn.Content = _stretched ? "Fill (Stretched)" : "Fit (Aspect)";
    }

    private void OnToggleStretchClicked(object? sender, RoutedEventArgs e) => SetStretchMode(!_stretched);

    private void OnToggleHudClicked(object? sender, RoutedEventArgs e) => OverlayBar.IsVisible = !OverlayBar.IsVisible;

    private void OnExitClicked(object? sender, RoutedEventArgs e) => Close();

    private void OnVideoDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Button)
            return;
        Close();
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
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
