using System.Globalization;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Platform.Storage;
using KeyAsio.Application;
using KeyAsio.Application.Localization;
using KeyAsio.Application.Services;
using KeyAsio.Configuration;
using KeyAsio.Configuration.Models;
using KeyAsio.Configuration.Serialization;
using KeyAsio.Core.Audio;
using KeyAsio.Core.Audio.SampleProviders.BalancePans;
using KeyAsio.Plugins.Contracts;
using KeyAsio.Services;
using KeyAsio.Sync;
using KeyAsio.Sync.Abstractions;
using KeyAsio.ViewModels;
using KeyAsio.Views.Pages;
using Microsoft.Extensions.DependencyInjection;
using Milki.Extensions.MouseKeyHook;
using Moq;
using YamlDotNet.RepresentationModel;

namespace KeyAsio.UnitTests;

public sealed class AppSettingsJsonExporterTests
{
    [Fact]
    public void Serialize_MatchesYamlFieldsAndValuesExactly()
    {
        var settings = CreatePopulatedSettings();

        var yaml = MyYamlConfigurationConverter.Instance.SerializeSettings(settings);
        var json = AppSettingsJsonExporter.Serialize(settings);

        Assert.Contains("中文皮肤", json, StringComparison.Ordinal);

        var yamlStream = new YamlStream();
        using (var reader = new StringReader(yaml))
        {
            yamlStream.Load(reader);
        }

        using var jsonDoc = JsonDocument.Parse(json);
        var yamlRoot = Assert.IsType<YamlMappingNode>(yamlStream.Documents[0].RootNode);

        AssertYamlAndJsonMatch(yamlRoot, jsonDoc.RootElement, "$");

        Assert.False(jsonDoc.RootElement.TryGetProperty("paths", out _));
        var sync = jsonDoc.RootElement.GetProperty("sync");
        Assert.False(sync.TryGetProperty("scanning", out _));

        var device = jsonDoc.RootElement.GetProperty("audio").GetProperty("playbackDevice");
        Assert.Equal("Dark", jsonDoc.RootElement.GetProperty("general").GetProperty("theme").GetString());
        Assert.Equal("ASIO", device.GetProperty("wavePlayerType").GetString());
        Assert.Equal("Soft", sync.GetProperty("playback").GetProperty("limiterType").GetString());
        Assert.Equal("ConstantPower", sync.GetProperty("playback").GetProperty("balanceMode").GetString());
        Assert.Equal("KeepReverse", sync.GetProperty("playback").GetProperty("tailPlaybackBehavior").GetString());
        Assert.Equal("Lazer", sync.GetProperty("keyOnlySkinSource").GetString());
        Assert.Equal("Z", jsonDoc.RootElement.GetProperty("input").GetProperty("osuKeys")[0].GetString());
        Assert.Equal("Shift", jsonDoc.RootElement.GetProperty("input").GetProperty("catchKeys")[0].GetString());
        Assert.Equal("OemSemicolon", jsonDoc.RootElement.GetProperty("input").GetProperty("maniaKeys").GetProperty("8")[7].GetString());
    }

    [Fact]
    public async Task ExportToStreamAsync_TruncatesExistingLongerContentAndWritesUtf8NoBom()
    {
        var settings = CreatePopulatedSettings();
        using var stream = new MemoryStream();
        var garbage = Encoding.UTF8.GetBytes(new string('X', 16384));
        stream.Write(garbage, 0, garbage.Length);
        stream.Position = 123;

        await AppSettingsJsonExporter.ExportToStreamAsync(settings, stream, TestContext.Current.CancellationToken);

        var bytes = stream.ToArray();
        Assert.NotEmpty(bytes);
        Assert.Equal((byte)'{', bytes[0]);

        var text = Encoding.UTF8.GetString(bytes);
        Assert.Equal(AppSettingsJsonExporter.Serialize(settings), text);
        using var parsed = JsonDocument.Parse(text);
        Assert.Equal(JsonValueKind.Object, parsed.RootElement.ValueKind);
    }

    [Fact]
    public async Task ExportToFileAsync_CreatesParentDirectoryAndWritesValidJson()
    {
        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            var settings = CreatePopulatedSettings();
            var outputPath = Path.Combine(tempDir.FullName, "nested", "appsettings.json");

            await AppSettingsJsonExporter.ExportToFileAsync(settings, outputPath, TestContext.Current.CancellationToken);

            Assert.True(File.Exists(outputPath));
            var bytes = await File.ReadAllBytesAsync(outputPath, TestContext.Current.CancellationToken);
            Assert.Equal((byte)'{', bytes[0]);
            Assert.Equal(AppSettingsJsonExporter.Serialize(settings), Encoding.UTF8.GetString(bytes));
        }
        finally
        {
            tempDir.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task SettingsPageViewModel_ExportConfigJsonAsync_WritesSelectedFileAndHandlesCancelAndFailure()
    {
        var tempDir = Directory.CreateTempSubdirectory();
        var originalCulture = CultureInfo.CurrentUICulture;
        ServiceProvider? provider = null;
        try
        {
            var settings = CreatePopulatedSettings();
            var device = settings.Audio.PlaybackDevice!;
            var playback = new PlaybackEngineHarness(device, settings.Audio.SampleRate);
            playback.Engine.SetupProperty(x => x.MainVolume);
            playback.Engine.SetupProperty(x => x.MusicVolume);
            playback.Engine.SetupProperty(x => x.EffectVolume);
            playback.Engine.SetupProperty(x => x.LimiterType);

            var devices = new Mock<IAudioDeviceManager>();
            devices.Setup(d => d.GetCachedAvailableDevicesAsync()).ReturnsAsync([device]);

            var plugins = new Mock<IPluginManager>();
            plugins.Setup(p => p.GetAllPlugins()).Returns([]);

            var yamlPath = Path.Combine(tempDir.FullName, "appsettings.yaml");
            provider = new ServiceCollection()
                .AddLogging()
                .AddAudioModule()
                .AddSyncModule()
                .AddApplicationModule()
                .AddGuiModule()
                .AddSingleton(settings)
                .AddSingleton<IAppSettingsPersistence>(new AppSettingsPersistence(settings, yamlPath))
                .AddSingleton(devices.Object)
                .AddSingleton(playback.Engine.Object)
                .AddSingleton(plugins.Object)
                .AddSingleton(Mock.Of<IWizardTestSoundService>())
                .AddSingleton(Mock.Of<IGameplayAudioCache>())
                .BuildServiceProvider();

            var vm = provider.GetRequiredService<SettingsPageViewModel>();
            var page = new SettingsPage { DataContext = vm };
            var exportButton = page.FindControl<Button>("ExportJsonButton");
            Assert.NotNull(exportButton);
            Assert.True(exportButton.IsEnabled);

            // 1. User cancels save picker
            var cancelStorage = new Mock<IStorageProvider>();
            cancelStorage
                .Setup(s => s.SaveFilePickerAsync(It.IsAny<FilePickerSaveOptions>()))
                .ReturnsAsync((IStorageFile?)null);

            Assert.False(await vm.ExportConfigJsonAsync(cancelStorage.Object, TestContext.Current.CancellationToken));
            Assert.False(vm.IsExportingConfig);

            // 2. Successful export writes valid JSON and truncates existing bytes
            FilePickerSaveOptions? capturedOptions = null;
            using var exportedStream = new NonClosingMemoryStream();
            var initialGarbage = Encoding.UTF8.GetBytes(new string('Z', 8192));
            exportedStream.Write(initialGarbage, 0, initialGarbage.Length);
            exportedStream.Position = 0;

            var exportFilePath = Path.Combine(tempDir.FullName, "exported.json");
            var mockFile = new Mock<IStorageFile>();
            mockFile.SetupGet(f => f.Name).Returns("exported.json");
            mockFile.SetupGet(f => f.Path).Returns(new Uri(exportFilePath));
            mockFile.Setup(f => f.OpenWriteAsync()).ReturnsAsync(exportedStream);

            var successStorage = new Mock<IStorageProvider>();
            successStorage
                .Setup(s => s.SaveFilePickerAsync(It.IsAny<FilePickerSaveOptions>()))
                .Callback<FilePickerSaveOptions>(opts => capturedOptions = opts)
                .ReturnsAsync(mockFile.Object);

            Assert.True(await vm.ExportConfigJsonAsync(successStorage.Object, TestContext.Current.CancellationToken));
            Assert.False(vm.IsExportingConfig);
            Assert.NotNull(capturedOptions);
            Assert.Equal("appsettings.json", capturedOptions.SuggestedFileName);
            Assert.Equal("json", capturedOptions.DefaultExtension);
            Assert.True(capturedOptions.ShowOverwritePrompt);
            Assert.Equal(AppSettingsJsonExporter.Serialize(settings), Encoding.UTF8.GetString(exportedStream.ToArray()));

            // 3. I/O failure is handled gracefully without throwing
            var failingFile = new Mock<IStorageFile>();
            failingFile.SetupGet(f => f.Name).Returns("readonly.json");
            failingFile.Setup(f => f.OpenWriteAsync()).ThrowsAsync(new IOException("Disk full"));

            var failingStorage = new Mock<IStorageProvider>();
            failingStorage
                .Setup(s => s.SaveFilePickerAsync(It.IsAny<FilePickerSaveOptions>()))
                .ReturnsAsync(failingFile.Object);

            Assert.False(await vm.ExportConfigJsonAsync(failingStorage.Object, TestContext.Current.CancellationToken));
            Assert.False(vm.IsExportingConfig);
        }
        finally
        {
            provider?.Dispose();
            LocalizationService.Instance.ApplyCulture(originalCulture);
            tempDir.Delete(true);
        }
    }

    private static AppSettings CreatePopulatedSettings()
    {
        var settings = new AppSettings
        {
            General = new AppSettingsGeneral
            {
                AllowMultipleInstance = true,
                Language = "zh-Hans",
                Theme = AppTheme.Dark,
                IsFirstRun = false
            },
            Input = new AppSettingsInput
            {
                UseRawInput = false,
                OsuKeys = [HookKeys.Z, HookKeys.X],
                TaikoKeys = [HookKeys.D, HookKeys.F, HookKeys.J, HookKeys.K],
                CatchKeys = [HookKeys.Shift, HookKeys.Left, HookKeys.Right]
            },
            Audio = new AppSettingsAudio
            {
                SampleRate = 96000,
                PlaybackDevice = new DeviceDescription
                {
                    WavePlayerType = WavePlayerType.ASIO,
                    DeviceId = "Focusrite USB ASIO",
                    FriendlyName = "Should Not Export",
                    Latency = 5,
                    ForceASIOBufferSize = 128,
                    IsExclusive = true,
                    AsioLatencyMs = 4.2,
                    AsioActualSamples = 128,
                    AsioBufferFrames = 128
                },
                MasterVolume = 120,
                MusicVolume = 85,
                EffectVolume = 95,
                EnableExtendedVolume = true
            },
            Logging = new AppSettingsLogging
            {
                EnableDebugConsole = true,
                EnableErrorReporting = false,
                PlayerBase64 = "VGVzdFBsYXllcg=="
            },
            Performance = new AppSettingsPerformance
            {
                EnableAvx512 = false,
                EnableMmcss = true
            },
            Sync = new AppSettingsSync
            {
                EnableSync = true,
                EnableMixSync = true,
                EnableRtssMonitoring = true,
                PreferredClient = GameClientType.Stable,
                KeyOnlySkinSource = KeyOnlySkinSource.Lazer,
                Playback = new AppSettingsSyncPlayback
                {
                    TailPlaybackBehavior = SliderTailPlaybackBehavior.KeepReverse,
                    NightcoreBeats = true,
                    LimiterType = LimiterType.Soft,
                    BalanceMode = BalanceMode.ConstantPower,
                    BalanceFactor = 0.35f
                },
                Filters = new AppSettingsSyncFilters
                {
                    DisableBeatmapHitsounds = true,
                    DisableStoryboardSamples = false,
                    DisableSliderTicksAndSlides = true,
                    DisableComboBreakSfx = false,
                    IgnoreLineVolumes = true
                },
                Stable = new AppSettingsSyncStable
                {
                    Enabled = true,
                    InstallDirectory = @"C:\Games\osu!",
                    AllowAutoLoadSkins = true,
                    SelectedSkinName = "中文皮肤 & Test",
                    GeneralScanInterval = 25,
                    TimingScanInterval = 1
                },
                Lazer = new AppSettingsSyncLazer
                {
                    Enabled = true,
                    DataDirectory = @"C:\Users\Test\AppData\Roaming\osu",
                    ExecutableDirectory = @"C:\Users\Test\AppData\Local\osulazer\current",
                    AllowAutoLoadSkins = true,
                    SelectedSkinId = "{lazer-argon}",
                    GeneralScanInterval = 15,
                    TimingScanInterval = 2,
                    OverrideGameplaySettings = true,
                    HasCustomGameplayValues = true,
                    EnableMixSync = false,
                    TailPlaybackBehavior = SliderTailPlaybackBehavior.Ignore,
                    NightcoreBeats = false,
                    Filters = new AppSettingsSyncFilters
                    {
                        DisableBeatmapHitsounds = false,
                        DisableStoryboardSamples = true,
                        DisableSliderTicksAndSlides = false,
                        DisableComboBreakSfx = true,
                        IgnoreLineVolumes = false
                    }
                }
            }
        };

#pragma warning disable CS0618
        settings.Paths.OsuFolderPath = @"C:\Legacy\osu!";
        settings.Sync.Scanning.GeneralScanInterval = 99;
#pragma warning restore CS0618

        return settings;
    }

    private static void AssertYamlAndJsonMatch(YamlNode yamlNode, JsonElement jsonElement, string path)
    {
        switch (yamlNode)
        {
            case YamlMappingNode yamlMap:
                Assert.True(jsonElement.ValueKind == JsonValueKind.Object, $"Expected JSON object at {path}.");
                var yamlEntries = yamlMap.Children
                    .ToDictionary(kv => ((YamlScalarNode)kv.Key).Value!, kv => kv.Value, StringComparer.Ordinal);
                var jsonEntries = jsonElement.EnumerateObject()
                    .ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);

                Assert.Equal(
                    yamlEntries.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray(),
                    jsonEntries.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray());

                foreach (var (key, childYaml) in yamlEntries)
                {
                    AssertYamlAndJsonMatch(childYaml, jsonEntries[key], $"{path}.{key}");
                }
                break;

            case YamlSequenceNode yamlSeq:
                Assert.True(jsonElement.ValueKind == JsonValueKind.Array, $"Expected JSON array at {path}.");
                Assert.Equal(yamlSeq.Children.Count, jsonElement.GetArrayLength());
                for (var i = 0; i < yamlSeq.Children.Count; i++)
                {
                    AssertYamlAndJsonMatch(yamlSeq.Children[i], jsonElement[i], $"{path}[{i}]");
                }
                break;

            case YamlScalarNode yamlScalar:
                switch (jsonElement.ValueKind)
                {
                    case JsonValueKind.Null:
                        Assert.True(yamlScalar.Value is null or "" or "null" or "~",
                            $"Expected null scalar in YAML at {path}, got '{yamlScalar.Value}'.");
                        break;
                    case JsonValueKind.True:
                        Assert.Equal("true", yamlScalar.Value);
                        break;
                    case JsonValueKind.False:
                        Assert.Equal("false", yamlScalar.Value);
                        break;
                    case JsonValueKind.Number:
                        var yamlNum = double.Parse(yamlScalar.Value!, CultureInfo.InvariantCulture);
                        var jsonNum = jsonElement.GetDouble();
                        Assert.Equal(yamlNum, jsonNum, precision: 6);
                        break;
                    case JsonValueKind.String:
                        Assert.Equal(yamlScalar.Value ?? string.Empty, jsonElement.GetString());
                        break;
                    default:
                        Assert.Fail($"Unexpected JSON kind {jsonElement.ValueKind} for YAML scalar at {path}.");
                        break;
                }
                break;

            default:
                Assert.Fail($"Unexpected YAML node type {yamlNode.GetType().Name} at {path}.");
                break;
        }
    }

    private sealed class NonClosingMemoryStream : MemoryStream
    {
        protected override void Dispose(bool disposing)
        {
            // Keep buffer readable in test assertions after ExportToStreamAsync disposes StreamWriter/stream.
        }

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
