using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KeyAsio.Application.Services;
using KeyAsio.Lang;
using KeyAsio.Services;
using SukiUI.Toasts;

namespace KeyAsio.ViewModels.Dialogs;

public sealed partial class PresetSelectionDialogViewModel(PresetManager presets, SettingsManager changes,
    ClientDialogs dialogs, ISukiToastManager toasts) : ObservableObject
{
    public bool DismissOnSelect { get; set; } = true;
    public bool ShowCloseButton { get; set; } = true;
    public Action? RequestClose { get; set; }
    public PresetMode? DraftMode { get; private set; }
    public IReadOnlyList<PresetModel> Presets => PresetModel.All;

    [ObservableProperty]
    public partial PresetMode? CurrentPresetMode { get; set; } = presets.GetCurrentPresetMode();

    [RelayCommand]
    public void SelectPreset(PresetModel preset)
    {
        if (!DismissOnSelect)
        {
            DraftMode = CurrentPresetMode = preset.Mode;
            return;
        }

        var previous = presets.Current;
        try
        {
            changes.Commit(() => presets.Apply(PresetManager.For(preset.Mode)), () => presets.Apply(previous));
        }
        catch (Exception error)
        {
            dialogs.ReportError(error);
            return;
        }

        CurrentPresetMode = preset.Mode;
        toasts.CreateSimpleInfoToast()
            .OfType(NotificationType.Success)
            .WithTitle(SR.Preset_AppliedTitle)
            .WithContent(string.Format(SR.Preset_AppliedContent, SR.ResourceManager.GetString(preset.Title)))
            .Dismiss().ByClicking()
            .Queue();
        Close();
    }

    [RelayCommand]
    public void Close() => RequestClose?.Invoke();
}
