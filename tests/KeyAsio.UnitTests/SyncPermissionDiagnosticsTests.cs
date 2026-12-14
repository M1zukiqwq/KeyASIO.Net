using System.ComponentModel;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using KeyAsio.Application;
using KeyAsio.Application.Localization;
using KeyAsio.Application.Services;
using KeyAsio.Configuration;
using KeyAsio.Core.Audio;
using KeyAsio.Core.Memory;
using KeyAsio.Plugins.Contracts;
using KeyAsio.Plugins.Contracts.Sync;
using KeyAsio.Services;
using KeyAsio.Sync;
using KeyAsio.Sync.Abstractions;
using KeyAsio.ViewModels;
using KeyAsio.Views.Pages;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using SukiUI.Controls;
using SukiUI.Dialogs;

namespace KeyAsio.UnitTests;

public sealed class SyncPermissionDiagnosticsTests
{
    private sealed class FakePermissionDiagnostics : ISyncPermissionDiagnostics
    {
        public SyncPermissionSnapshot Snapshot { get; set; }

        public FakePermissionDiagnostics(SyncPermissionSnapshot snapshot)
        {
            Snapshot = snapshot;
        }

        public ProcessIntegrityReport IntegrityReport => Snapshot.Integrity;
        public SyncPermissionSnapshot GetCurrentSnapshot() => Snapshot;
        public void LogStartupStatus() { }
    }

    private sealed class UiHarness : IDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly CultureInfo _originalCulture = CultureInfo.CurrentUICulture;
        public readonly DirectoryInfo TempDirectory = Directory.CreateTempSubdirectory();
        public readonly FakePermissionDiagnostics Diagnostics;
        public ISukiDialog? ShownDialog { get; private set; }

        public UiHarness(SyncPermissionSnapshot initialSnapshot)
        {
            Diagnostics = new FakePermissionDiagnostics(initialSnapshot);
            var settings = new AppSettings();
            var devices = new Mock<IAudioDeviceManager>();
            devices.Setup(d => d.GetCachedAvailableDevicesAsync()).ReturnsAsync([]);
            var playback = new Mock<IPlaybackEngine>();
            var plugins = new Mock<IPluginManager>();
            plugins.Setup(p => p.GetAllPlugins()).Returns([]);

            var fileName = Path.Combine(TempDirectory.FullName, "appsettings.yaml");
            _provider = new ServiceCollection()
                .AddLogging()
                .AddAudioModule()
                .AddSyncModule()
                .AddApplicationModule()
                .AddGuiModule()
                .AddSingleton(settings)
                .AddSingleton<IAppSettingsPersistence>(new AppSettingsPersistence(settings, fileName))
                .AddSingleton(devices.Object)
                .AddSingleton(playback.Object)
                .AddSingleton(plugins.Object)
                .AddSingleton(Mock.Of<IGameplayAudioCache>())
                .AddSingleton<ISyncPermissionDiagnostics>(Diagnostics)
                .BuildServiceProvider();

            Get<ISukiDialogManager>().OnDialogShown += (_, args) => ShownDialog = args.Dialog;
        }

        public T Get<T>() where T : notnull => _provider.GetRequiredService<T>();

        public void ClickLastActionButton()
        {
            var button = Assert.IsAssignableFrom<Button>(ShownDialog!.ActionButtons.Last());
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        public void Dispose()
        {
            Get<ClientDialogs>().Close();
            _provider.Dispose();
            LocalizationService.Instance.ApplyCulture(_originalCulture);
            TempDirectory.Delete(true);
        }
    }

    [Theory]
    [InlineData(0x0000u, ProcessIntegrityLevel.Untrusted)]
    [InlineData(0x0FFFu, ProcessIntegrityLevel.Untrusted)]
    [InlineData(0x1000u, ProcessIntegrityLevel.Low)]
    [InlineData(0x1FFFu, ProcessIntegrityLevel.Low)]
    [InlineData(0x2000u, ProcessIntegrityLevel.Medium)]
    [InlineData(0x2100u, ProcessIntegrityLevel.Medium)]
    [InlineData(0x3000u, ProcessIntegrityLevel.High)]
    [InlineData(0x4000u, ProcessIntegrityLevel.System)]
    public void ClassifyRidMapsWindowsMandatoryIntegrityRanges(uint rid, ProcessIntegrityLevel expected)
    {
        Assert.Equal(expected, ProcessIntegrityDiagnostics.ClassifyRid(rid));
    }

    [Fact]
    public void BuildIcaclsFixCommandNormalizesPathsAndQuotesSafely()
    {
        Assert.Equal(
            "icacls \"C:\\Users\\Demo\\Desktop\\KeyASIO\" /setintegritylevel \"(OI)(CI)M\" /T",
            ProcessIntegrityDiagnostics.BuildIcaclsFixCommand(@"C:\Users\Demo\Desktop\KeyASIO\"));

        Assert.Equal(
            "icacls \"C:\\Users\\Demo\\Desktop\" /setintegritylevel \"(OI)(CI)M\"",
            ProcessIntegrityDiagnostics.BuildIcaclsFixCommand(@"C:\Users\Demo\Desktop\", recursive: false));

        Assert.Equal(
            "icacls \"C:\\.\" /setintegritylevel \"(OI)(CI)M\" /T",
            ProcessIntegrityDiagnostics.BuildIcaclsFixCommand(@"C:\"));
    }

    [Fact]
    public void IsAccessDeniedExceptionDetectsDirectAndWrappedErrors()
    {
        Assert.True(ProcessIntegrityDiagnostics.IsAccessDeniedException(new Win32Exception(5)));
        Assert.False(ProcessIntegrityDiagnostics.IsAccessDeniedException(new Win32Exception(2)));
        Assert.True(ProcessIntegrityDiagnostics.IsAccessDeniedException(new UnauthorizedAccessException()));
        Assert.True(ProcessIntegrityDiagnostics.IsAccessDeniedException(
            new InvalidOperationException("OpenProcess failed for PID 123 (Win32 error 5).", new Win32Exception(5))));
        Assert.True(ProcessIntegrityDiagnostics.IsAccessDeniedException(
            new InvalidOperationException("OpenProcess failed for PID 123 (Win32 error 5).")));
        Assert.True(ProcessIntegrityDiagnostics.IsAccessDeniedException(
            new AggregateException(new InvalidOperationException("wrapper", new UnauthorizedAccessException()))));
        Assert.False(ProcessIntegrityDiagnostics.IsAccessDeniedException(
            new InvalidOperationException("Transient bootstrap mismatch")));
    }

    [Fact]
    public void InspectCurrentProcessReturnsValidReportOnWindows()
    {
        var report = ProcessIntegrityDiagnostics.InspectCurrentProcess();
        Assert.False(string.IsNullOrWhiteSpace(report.BaseDirectory));
        Assert.False(string.IsNullOrWhiteSpace(report.ExecutablePath));

        if (OperatingSystem.IsWindows())
        {
            Assert.NotEqual(ProcessIntegrityLevel.Unknown, report.ProcessLevel);
            Assert.False(ProcessIntegrityDiagnostics.TryGetPathIntegrityLevel(
                Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), out _, out _));
        }
    }

    [AvaloniaFact]
    public void LocalizationResourcesIncludeAllSyncPermissionKeys()
    {
        string[] keys =
        [
            "SyncPermissionStatus",
            "SyncPermissionHowToFix",
            "SyncPermissionCopyCommand",
            "SyncPermissionCommandCopied",
            "SyncPermissionOpenFolder",
            "SyncPermissionCommandLabel",
            "SyncPermissionLowIntegrityTitle",
            "SyncPermissionLowIntegritySummary",
            "SyncPermissionLowIntegrityToast",
            "SyncPermissionLowIntegrityBody",
            "SyncPermissionCurrentFolder",
            "SyncPermissionInheritedRoot",
            "SyncPermissionLowIntegritySteps",
            "SyncPermissionLowIntegrityRootNote",
            "SyncPermissionLowIntegritySandboxNote",
            "SyncPermissionAccessDeniedTitle",
            "SyncPermissionAccessDeniedSummary",
            "SyncPermissionAccessDeniedBody"
        ];

        var original = CultureInfo.CurrentUICulture;
        try
        {
            foreach (var cultureName in new[] { "en-US", "zh-Hans", "ja-JP" })
            {
                LocalizationService.Instance.ApplyCulture(new CultureInfo(cultureName));
                foreach (var key in keys)
                {
                    var text = LocalizationService.Instance[key];
                    Assert.False(string.IsNullOrWhiteSpace(text), $"Missing '{key}' for {cultureName}");
                    Assert.NotEqual(key, text);
                }
            }
        }
        finally
        {
            LocalizationService.Instance.ApplyCulture(original);
        }
    }

    [AvaloniaFact]
    public async Task LowIntegrityShowsBannerStatusUpdatesOnLanguageSwitchAndOpensGuideDialog()
    {
        LocalizationService.Instance.ApplyCulture(new CultureInfo("en-US"));

        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            var appDir = Path.Combine(tempDir.FullName, "KeyASIO");
            Directory.CreateDirectory(appDir);

            var report = new ProcessIntegrityReport(
                ProcessIntegrityLevel.Low,
                ProcessIntegrityDiagnostics.LowIntegrityRid,
                ExecutableHasLowIntegrityLabel: true,
                ExecutablePath: Path.Combine(appDir, "KeyASIO.exe"),
                BaseDirectory: appDir,
                LowIntegrityRootDirectory: tempDir.FullName);

            using var harness = new UiHarness(new SyncPermissionSnapshot(
                SyncPermissionIssueKind.LowIntegrity, report, BlockedPid: 0));

            var syncDisplay = harness.Get<SyncDisplayViewModel>();
            var dashboard = harness.Get<DashboardViewModel>();

            Assert.True(syncDisplay.HasPermissionIssue);
            Assert.Equal(SyncPermissionIssueKind.LowIntegrity, syncDisplay.PermissionIssueKind);
            Assert.Equal(LocalizationService.Instance["SyncPermissionStatus"], syncDisplay.SyncedStatusText);
            Assert.Equal(LocalizationService.Instance["SyncPermissionLowIntegrityTitle"], syncDisplay.PermissionIssueTitle);

            var window = new Window
            {
                Content = new DashboardPage { DataContext = dashboard }
            };
            window.Show();
            try
            {
                var warningCard = window.GetVisualDescendants()
                    .OfType<GlassCard>()
                    .FirstOrDefault(card => card.Name == "PermissionWarningCard");
                Assert.NotNull(warningCard);
                Assert.True(warningCard.IsVisible);

                var guideTask = dashboard.ShowSyncPermissionGuideCommand.ExecuteAsync(null);
                Assert.NotNull(harness.ShownDialog);
                Assert.Equal(LocalizationService.Instance["SyncPermissionLowIntegrityTitle"], harness.ShownDialog!.Title);
                Assert.Equal(3, harness.ShownDialog.ActionButtons.Count);

                var scroll = Assert.IsType<ScrollViewer>(harness.ShownDialog.Content);
                var panel = Assert.IsType<StackPanel>(scroll.Content);
                var allText = string.Join("\n", panel.GetLogicalDescendants()
                    .OfType<TextBlock>()
                    .Select(tb => tb.Text));

                var expectedCommand = ProcessIntegrityDiagnostics.BuildIcaclsFixCommand(appDir, recursive: true);
                var expectedRootCommand = ProcessIntegrityDiagnostics.BuildIcaclsFixCommand(tempDir.FullName, recursive: false);
                Assert.Contains(expectedCommand, allText);
                Assert.Contains(expectedRootCommand, allText);
                Assert.Contains(tempDir.FullName, allText);

                harness.ClickLastActionButton();
                await guideTask;

                LocalizationService.Instance.ApplyCulture(new CultureInfo("zh-Hans"));
                syncDisplay.SetActive(true);
                Assert.Equal("权限受限", syncDisplay.SyncedStatusText);
                Assert.Contains("低完整性", syncDisplay.PermissionIssueTitle);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            tempDir.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task AccessDeniedBannerAppearsOpensGuideAndClearsOnRecovery()
    {
        LocalizationService.Instance.ApplyCulture(new CultureInfo("en-US"));

        var report = new ProcessIntegrityReport(
            ProcessIntegrityLevel.Medium,
            ProcessIntegrityDiagnostics.MediumIntegrityRid,
            ExecutableHasLowIntegrityLabel: false,
            ExecutablePath: null,
            BaseDirectory: null,
            LowIntegrityRootDirectory: null);

        using var harness = new UiHarness(new SyncPermissionSnapshot(
            SyncPermissionIssueKind.None, report, BlockedPid: 0));

        var syncDisplay = harness.Get<SyncDisplayViewModel>();
        var dashboard = harness.Get<DashboardViewModel>();

        Assert.False(syncDisplay.HasPermissionIssue);

        harness.Diagnostics.Snapshot = new SyncPermissionSnapshot(
            SyncPermissionIssueKind.AccessDenied, report, BlockedPid: 4321);
        syncDisplay.SetActive(true);

        Assert.True(syncDisplay.HasPermissionIssue);
        Assert.Equal(SyncPermissionIssueKind.AccessDenied, syncDisplay.PermissionIssueKind);
        Assert.Equal(4321, syncDisplay.ProcessId);
        Assert.Equal(LocalizationService.Instance["SyncPermissionStatus"], syncDisplay.SyncedStatusText);
        Assert.Contains("4321", syncDisplay.PermissionIssueSummary);

        var guideTask = dashboard.ShowSyncPermissionGuideCommand.ExecuteAsync(null);
        Assert.NotNull(harness.ShownDialog);
        Assert.Equal(LocalizationService.Instance["SyncPermissionAccessDeniedTitle"], harness.ShownDialog!.Title);
        Assert.Single(harness.ShownDialog.ActionButtons);

        var scroll = Assert.IsType<ScrollViewer>(harness.ShownDialog.Content);
        var panel = Assert.IsType<StackPanel>(scroll.Content);
        var allText = string.Join("\n", panel.GetLogicalDescendants()
            .OfType<TextBlock>()
            .Select(tb => tb.Text));
        Assert.Contains("4321", allText);
        Assert.Contains("ERROR_ACCESS_DENIED", allText);

        harness.ClickLastActionButton();
        await guideTask;

        // Recovering access clears the warning state automatically.
        harness.Diagnostics.Snapshot = new SyncPermissionSnapshot(
            SyncPermissionIssueKind.None, report, BlockedPid: 0);
        syncDisplay.SetActive(true);

        Assert.False(syncDisplay.HasPermissionIssue);
        Assert.Equal(SyncPermissionIssueKind.None, syncDisplay.PermissionIssueKind);
        Assert.Equal(string.Empty, syncDisplay.PermissionIssueTitle);
    }
}
