using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using KeyAsio.Plugins.Contracts.Sync;
using KeyAsio.ViewModels;

namespace KeyAsio.Views.Pages;

public partial class DashboardPage : UserControl
{
    private MainWindowViewModel? _viewModel;
    private readonly DispatcherTimer _timingTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    public DashboardPage()
    {
        InitializeComponent();
        _timingTimer.Tick += (_, _) => _viewModel?.AudioSettings.RefreshAsioTiming();
        Loaded += (_, _) =>
        {
            _viewModel?.AudioSettings.RefreshAsioTiming();
            _timingTimer.Start();
        };
        Unloaded += (_, _) => _timingTimer.Stop();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is MainWindowViewModel vm)
        {
            _viewModel = vm;
            UpdateSwitchColor(vm.PluginManager.IsMixModeTagPro);
            vm.PropertyChanged += (sender, args) =>
            {
                if (args.PropertyName == nameof(MainWindowViewModel.PluginManager.IsMixModeTagPro))
                {
                    UpdateSwitchColor(vm.PluginManager.IsMixModeTagPro);
                }
            };
        }
    }

    private void UpdateSwitchColor(bool isPro)
    {
        if (isPro)
        {
            MixSwitch.Resources["SukiPrimaryColor"] = Color.Parse("#FFD700");
        }
        else
        {
            MixSwitch.Resources.Remove("SukiPrimaryColor");
        }
    }

    private void CbControlStatus_OnIsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_viewModel != null && sender is CheckBox checkBox)
        {
            _viewModel.SyncSession.OsuStatus = checkBox.IsChecked == true
                ? OsuMemoryStatus.MainView
                : OsuMemoryStatus.NotRunning;
        }
    }
}
