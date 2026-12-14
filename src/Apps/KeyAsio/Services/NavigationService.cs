using CommunityToolkit.Mvvm.ComponentModel;
using KeyAsio.Configuration.Models;
using KeyAsio.ViewModels;

namespace KeyAsio.Services;

public enum PageId { Dashboard, Sync, Audio, Settings, About }

public sealed partial class NavigationService(AudioSettingsViewModel audio, ClientDialogs dialogs) : ObservableObject
{
    private bool _pending;

    public event Action<GameClientType>? SyncClientTabRequested;

    [ObservableProperty]
    public partial PageId CurrentPage { get; private set; }

    public async Task<bool> RequestAsync(PageId target)
    {
        if (CurrentPage == target) return true;
        if (!await CanLeaveAsync()) return false;
        CurrentPage = target;
        return true;
    }

    public async Task<bool> RequestSyncPageAsync(GameClientType clientTab)
    {
        if (!await RequestAsync(PageId.Sync)) return false;
        SyncClientTabRequested?.Invoke(clientTab);
        return true;
    }

    public async Task<bool> CanLeaveAsync()
    {
        if (_pending || dialogs.HasDialog || audio.Runtime.IsBusy) return false;
        if (CurrentPage != PageId.Audio || !audio.HasUnsavedAudioChanges) return true;

        _pending = true;
        try
        {
            switch (await dialogs.AskToLeaveAsync(audio.ApplyAudioSettingsCommand.CanExecute(null)))
            {
                case LeaveChoice.Apply:
                    return await audio.ApplyAudioSettings() && !audio.HasUnsavedAudioChanges;
                case LeaveChoice.Discard:
                    audio.DiscardAudioSettings();
                    return !audio.HasUnsavedAudioChanges;
                default:
                    return false;
            }
        }
        finally { _pending = false; }
    }
}
