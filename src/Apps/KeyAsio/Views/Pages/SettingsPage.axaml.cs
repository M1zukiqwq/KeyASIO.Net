using Avalonia.Controls;
using Avalonia.Interactivity;
using KeyAsio.ViewModels;

namespace KeyAsio.Views.Pages;

public partial class SettingsPage : UserControl
{
    public SettingsPage()
    {
        InitializeComponent();
    }

    private async void OnExportJsonClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsPageViewModel viewModel) return;
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider is not { } storageProvider) return;
        await viewModel.ExportConfigJsonAsync(storageProvider);
    }
}
