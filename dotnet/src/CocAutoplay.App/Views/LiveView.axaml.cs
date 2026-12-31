using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using CocAutoplay.App.ViewModels;

namespace CocAutoplay.App.Views;

public partial class LiveView : UserControl
{
    public LiveView()
    {
        InitializeComponent();
    }

    private void OnFullscreenClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: LiveAccountTileViewModel tile })
            FullscreenVideoWindow.ShowOrFocus(tile, TopLevel.GetTopLevel(this) as Window);
    }

    private void OnViewportDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Button)
            return;
        if (sender is Border { Tag: LiveAccountTileViewModel tile })
            FullscreenVideoWindow.ShowOrFocus(tile, TopLevel.GetTopLevel(this) as Window);
    }
}
