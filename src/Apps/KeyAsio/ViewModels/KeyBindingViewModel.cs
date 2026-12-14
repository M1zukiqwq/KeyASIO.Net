using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KeyAsio.Application.Localization;
using KeyAsio.Application.Services;
using KeyAsio.Configuration;
using KeyAsio.Lang;
using KeyAsio.Services;
using KeyAsio.Views.Dialogs;
using Milki.Extensions.MouseKeyHook;
using SukiUI.Dialogs;

namespace KeyAsio.ViewModels;

public sealed partial class KeyBindingViewModel(AppSettings settings, KeyboardBindingInitializer keyboard,
    SettingsManager changes, ISukiDialogManager manager, ClientDialogs dialogs) : ObservableObject
{
    private KeyEditorDialogViewModel? _editor;
    private bool _active;

    public List<string> Modes { get; } =
    [
        "standard", "taiko", "catch",
        "mania 4K", "mania 5K", "mania 6K", "mania 7K",
        "mania 8K", "mania 9K", "mania 10K"
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BoundKeys))]
    public partial string SelectedMode { get; set; } = "standard";

    public IReadOnlyList<HookKeys> BoundKeys => Read(SelectedMode);

    private static int Columns(string mode) => mode.StartsWith("mania ", StringComparison.Ordinal)
        && int.TryParse(mode.AsSpan(6, mode.Length - 7), out var n) ? n : 0;

    private List<HookKeys> Read(string mode) => mode switch
    {
        "taiko" => settings.Input.TaikoKeys,
        "catch" => settings.Input.CatchKeys,
        _ when Columns(mode) is > 0 and var count => settings.Input.ManiaKeys.GetValueOrDefault(count) ?? [],
        _ => settings.Input.OsuKeys
    };

    private void Write(string mode, List<HookKeys> keys, bool strict)
    {
        switch (mode)
        {
            case "standard": settings.Input.OsuKeys = keys; break;
            case "taiko": settings.Input.TaikoKeys = keys; break;
            case "catch": settings.Input.CatchKeys = keys; break;
            default: settings.Input.ManiaKeys[Columns(mode)] = keys; break;
        }
        keyboard.UnregisterAll();
        keyboard.RegisterAllKeys(strict);
    }

    public void SetWindowActive(bool active)
    {
        _active = active;
        _editor?.SetRecording(active);
    }

    [RelayCommand]
    private async Task AddKey()
    {
        if (dialogs.HasDialog || keyboard.KeyboardHook is null) return;
        var mode = SelectedMode;
        var original = Read(mode);
        using var editor = new KeyEditorDialogViewModel(keyboard.KeyboardHook, original, Columns(mode));
        var builder = manager.CreateDialog()
            .WithContent(new KeyEditorDialogView { DataContext = editor })
            .WithTitle(SR.KeyBinding_EditBindings)
            .WithActionButton(SR.Common_Cancel, _ => { }, true)
            .WithActionButton(SR.Common_OK, dialog =>
            {
                if (!editor.IsValid)
                {
                    editor.Message = UiText.Get("EditColumns", Columns(mode));
                    return;
                }
                var next = editor.Draft.Distinct().ToList();
                try
                {
                    if (!original.SequenceEqual(next))
                        changes.Commit(() => Write(mode, next, true), () => Write(mode, original, false));
                    OnPropertyChanged(nameof(BoundKeys));
                    manager.TryDismissDialog(dialog);
                }
                catch (Exception e) { dialogs.ReportError(e); }
            }, false);
        try
        {
            _editor = editor;
            await dialogs.PresentAsync(builder, () => editor.SetRecording(_active), editor.Dispose);
        }
        finally { _editor = null; }
    }
}
