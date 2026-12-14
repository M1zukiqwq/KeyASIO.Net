using CommunityToolkit.Mvvm.Input;
using KeyAsio.Application.Localization;
using KeyAsio.Application.Models;
using KeyAsio.Configuration;
using KeyAsio.Configuration.Models;
using KeyAsio.Core.Audio;
using KeyAsio.Core.Audio.SampleProviders.BalancePans;
using KeyAsio.Lang;
using KeyAsio.Services;
using KeyAsio.ViewModels.Dialogs;
using KeyAsio.Views.Dialogs;
using SukiUI.Dialogs;

namespace KeyAsio.ViewModels;

public sealed partial class DashboardViewModel(AppSettings settings, AudioRuntimeViewModel runtime,
    SyncDisplayViewModel syncDisplay, PluginManagerViewModel plugins, KeyBindingViewModel keys,
    NavigationService navigation, ClientDialogs dialogs)
{
    public AppSettingsSync Sync => settings.Sync;
    public AudioRuntimeViewModel Runtime => runtime;
    public SyncDisplayViewModel SyncDisplay => syncDisplay;
    public PluginManagerViewModel PluginManager => plugins;
    public KeyBindingViewModel KeyBinding => keys;

    [RelayCommand]
    private Task NavigateToAudioEngine() => navigation.RequestAsync(PageId.Audio);

    [RelayCommand]
    private Task ShowDeviceError() => Runtime.DeviceFullErrorMessage is { } error
        ? dialogs.ShowErrorAsync(error) : Task.CompletedTask;

    [RelayCommand]
    private Task ShowSyncPermissionGuide() => dialogs.ShowSyncPermissionGuideAsync(SyncDisplay.CurrentPermissionSnapshot);
}

public sealed class SyncModeViewModel(AppSettings settings, ApplicationState shared)
{
    public ApplicationState Shared => shared;
    public AppSettingsSync Sync => settings.Sync;
    public AppSettingsPaths Paths => settings.Paths;
    public SliderTailPlaybackBehavior[] SliderTailBehaviors { get; } = Enum.GetValues<SliderTailPlaybackBehavior>();
    public LimiterType[] AvailableLimiterTypes { get; } = Enum.GetValues<LimiterType>();
    public BalanceMode[] AvailableBalanceModes { get; } = Enum.GetValues<BalanceMode>();
}

public sealed class MixerViewModel(AppSettings settings)
{
    public AppSettingsAudio Audio => settings.Audio;
}

public sealed record WizardSession(WizardViewModel Model, IDisposable Lifetime) : IDisposable
{
    public void Dispose() => Lifetime.Dispose();
}

public sealed partial class SettingsPageViewModel(AppSettings settings, LanguageManager language,
    ISukiDialogManager manager, ClientDialogs dialogs, Func<WizardSession> createWizard,
    Func<PresetSelectionDialogViewModel> createPreset)
{
    private Task? _wizard;
    public AppSettingsGeneral General => settings.General;
    public AppSettingsInput Input => settings.Input;
    public AppSettingsPaths Paths => settings.Paths;
    public AppSettingsPerformance Performance => settings.Performance;
    public AppSettingsLogging Logging => settings.Logging;
    public AppSettingsSync Sync => settings.Sync;
    public AppSettingsAudio Audio => settings.Audio;
    public LanguageManager LanguageManager => language;
    public AppTheme[] AvailableThemes { get; } = Enum.GetValues<AppTheme>();
    public Task PendingWizard => _wizard ?? Task.CompletedTask;

    [RelayCommand]
    public Task OpenWizard() => _wizard is { IsCompleted: false } ? _wizard : _wizard = RunWizardAsync();

    private async Task RunWizardAsync()
    {
        if (dialogs.HasDialog) return;
        using var session = createWizard();
        var wizard = session.Model;
        var builder = manager.CreateDialog().WithContent(new WizardDialogView { DataContext = wizard });
        void Close() => manager.TryDismissDialog(builder.Dialog);
        wizard.OnRequestClose += Close;
        try
        {
            await dialogs.PresentAsync(builder, onClosed: wizard.CancelPending);
        }
        catch (Exception e) { dialogs.ReportError(e); }
        finally
        {
            wizard.OnRequestClose -= Close;
            await wizard.CloseAsync();
        }
    }

    [RelayCommand]
    private async Task OpenPresetSelection()
    {
        var vm = createPreset();
        var builder = manager.CreateDialog().WithTitle(SR.Preset_SelectionTitle)
            .WithContent(new PresetSelectionDialog { DataContext = vm });
        vm.RequestClose = () => manager.TryDismissDialog(builder.Dialog);
        await dialogs.PresentAsync(builder);
    }
}
