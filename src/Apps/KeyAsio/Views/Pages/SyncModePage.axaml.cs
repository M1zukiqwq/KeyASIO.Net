using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using KeyAsio.Application.Localization;
using KeyAsio.Lang;
using KeyAsio.ViewModels;

namespace KeyAsio.Views.Pages;

public partial class SyncModePage : UserControl
{
    public SyncModePage()
    {
        InitializeComponent();
    }

    private async void OnBrowseStableFolderClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SyncModeViewModel viewModel) return;
        var path = await PickFolderAsync(SR.Settings_SelectOsuFolder_Title);
        if (!string.IsNullOrWhiteSpace(path))
        {
            viewModel.Sync.Stable.InstallDirectory = path;
        }
    }

    private async void OnBrowseLazerDataFolderClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SyncModeViewModel viewModel) return;
        var path = await PickFolderAsync(UiText.Get("Wizard_SelectLazerData"));
        if (!string.IsNullOrWhiteSpace(path))
        {
            viewModel.Sync.Lazer.DataDirectory = path;
        }
    }

    private async void OnBrowseLazerExeFolderClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SyncModeViewModel viewModel) return;
        var path = await PickFolderAsync(UiText.Get("Sync_LazerExeDirectory"));
        if (!string.IsNullOrWhiteSpace(path))
        {
            viewModel.Sync.Lazer.ExecutableDirectory = path;
        }
    }

    private async Task<string?> PickFolderAsync(string title)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null) return null;

        var result = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });

        return result.Count > 0 ? result[0].Path.LocalPath : null;
    }
}
