using Avalonia.Controls;
using CocAutoplay.App.ViewModels;

namespace CocAutoplay.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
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
}
