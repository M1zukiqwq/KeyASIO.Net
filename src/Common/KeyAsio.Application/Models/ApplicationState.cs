using KeyAsio.Common;
using KeyAsio.Configuration;
using KeyAsio.Configuration.Models;
using KeyAsio.Core.Audio;
using KeyAsio.Sync.Abstractions;

namespace KeyAsio.Application.Models;

public class ApplicationState : ViewModelBase, IPlaybackRuntimeState
{
    public ApplicationState(AppSettings appSettings)
    {
        AppSettings = appSettings;
    }

    public ObservableRangeCollection<SkinDescription> StableSkins { get; } = [SkinDescription.Internal];

    public ObservableRangeCollection<SkinDescription> LazerSkins { get; } = [SkinDescription.Internal];

    public SkinDescription? SelectedStableSkin
    {
        get;
        set
        {
            if (!SetField(ref field, value)) return;
            if (ActiveClientType == GameClientType.Stable)
            {
                OnPropertyChanged(nameof(SelectedSkin));
                OnPropertyChanged(nameof(SelectedSkinFolder));
                SelectedSkinChanged?.Invoke();
            }
        }
    } = SkinDescription.Internal;

    public SkinDescription? SelectedLazerSkin
    {
        get;
        set
        {
            if (!SetField(ref field, value)) return;
            if (ActiveClientType == GameClientType.Lazer)
            {
                OnPropertyChanged(nameof(SelectedSkin));
                OnPropertyChanged(nameof(SelectedSkinFolder));
                SelectedSkinChanged?.Invoke();
            }
        }
    } = SkinDescription.Internal;

    public GameClientType ActiveClientType
    {
        get;
        set
        {
            if (!SetField(ref field, value)) return;
            OnPropertyChanged(nameof(Skins));
            OnPropertyChanged(nameof(SelectedSkin));
            OnPropertyChanged(nameof(SelectedSkinFolder));
            SelectedSkinChanged?.Invoke();
        }
    } = GameClientType.Stable;

    public ObservableRangeCollection<SkinDescription> Skins =>
        ActiveClientType == GameClientType.Lazer ? LazerSkins : StableSkins;

    public SkinDescription? SelectedSkin
    {
        get => ActiveClientType == GameClientType.Lazer ? SelectedLazerSkin : SelectedStableSkin;
        set
        {
            if (ActiveClientType == GameClientType.Lazer)
                SelectedLazerSkin = value;
            else
                SelectedStableSkin = value;
        }
    }

    public string SelectedSkinFolder => SelectedSkin?.Folder ?? string.Empty;

    public event Action? SelectedSkinChanged;

    public DeviceDescription? DeviceDescription
    {
        get;
        set => SetField(ref field, value);
    }

    public int FramesPerBuffer
    {
        get;
        set => SetField(ref field, value);
    }

    public int PlaybackLatency
    {
        get;
        set => SetField(ref field, value);
    }

    public bool AutoMode { get; set; }

    public string DefaultFolder { get; } = Path.Combine(Environment.CurrentDirectory, "resources", "default");
    public AppSettings AppSettings { get; }
}
