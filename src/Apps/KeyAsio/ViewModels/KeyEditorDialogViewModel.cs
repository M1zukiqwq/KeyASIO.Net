using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KeyAsio.Lang;
using KeyAsio.Application.Localization;
using Milki.Extensions.MouseKeyHook;

namespace KeyAsio.ViewModels;

public partial class KeyEditorDialogViewModel : ViewModelBase, IDisposable
{
    private readonly IKeyboardHook _keyboardHook;
    private readonly int _columns;
    private KeyboardCallback? _capture;
    private int _generation;
    private bool _disposed;

    public KeyEditorDialogViewModel(IKeyboardHook keyboardHook, IEnumerable<HookKeys> keys, int columns = 0)
    {
        _keyboardHook = keyboardHook;
        _columns = columns;
        foreach (var key in keys.Take(columns == 0 ? int.MaxValue : columns))
            DisplayKeys.Add(new KeyItemWrapper(key));
        while (DisplayKeys.Count < columns) DisplayKeys.Add(new KeyItemWrapper(HookKeys.None));
        Message = columns == 0 ? SR.KeyBinding_Message : UiText.Get("EditColumns", columns);
    }

    public ObservableCollection<KeyItemWrapper> DisplayKeys { get; } = [];
    public List<HookKeys> Draft => DisplayKeys.Select(item => item.Key).ToList();
    public bool IsValid => _columns == 0 || (!Draft.Contains(HookKeys.None) && Draft.Distinct().Count() == _columns);
    [ObservableProperty] public partial string Message { get; set; }

    public void SetRecording(bool active)
    {
        if (_disposed || active == (_capture != null)) return;
        var generation = ++_generation;
        if (!active)
        {
            _keyboardHook.KeyPressed -= _capture;
            _capture = null;
            return;
        }

        _capture = (_, key, action) =>
        {
            if (action != KeyAction.KeyDown || key is HookKeys.LButton or HookKeys.None) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed && generation == _generation) Add(key);
            });
        };
        _keyboardHook.KeyPressed += _capture;
    }

    private void Add(HookKeys key)
    {
        var existing = DisplayKeys.FirstOrDefault(k => k.Key == key);
        if (existing != null) { existing.Trigger(); return; }
        var next = new KeyItemWrapper(key);
        if (_columns == 0) DisplayKeys.Add(next);
        else
        {
            int index = Draft.IndexOf(HookKeys.None);
            if (index < 0) return;
            DisplayKeys[index] = next;
        }
        next.Trigger();
    }

    [RelayCommand]
    private void BindMouseLeft() => Add(HookKeys.LButton);

    [RelayCommand]
    private void RemoveKey(KeyItemWrapper item)
    {
        var index = DisplayKeys.IndexOf(item);
        if (index < 0) return;
        if (_columns == 0) DisplayKeys.RemoveAt(index);
        else DisplayKeys[index] = new KeyItemWrapper(HookKeys.None);
    }

    public void Dispose()
    {
        SetRecording(false);
        _disposed = true;
    }
}

public partial class KeyItemWrapper : ObservableObject
{
    public KeyItemWrapper(HookKeys key)
    {
        Key = key;
    }

    public HookKeys Key { get; }

    [ObservableProperty]
    private bool _isActive;

    public void Trigger()
    {
        IsActive = true;
        Dispatcher.UIThread.Post(async () =>
        {
            await Task.Delay(20);
            IsActive = false;
        });
    }
}
