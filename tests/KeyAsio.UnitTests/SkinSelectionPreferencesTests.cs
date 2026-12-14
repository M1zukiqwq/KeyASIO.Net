using KeyAsio.Application.Models;
using KeyAsio.Application.Services;
using KeyAsio.Configuration;
using KeyAsio.Configuration.Models;

namespace KeyAsio.UnitTests;

public sealed class SkinSelectionPreferencesTests
{
    [Fact]
    public void OnSelectionChanged_StoresPreferencesPerClient()
    {
        var sync = new AppSettingsSync();
        var preferences = new SkinSelectionPreferences(sync);

        preferences.OnSelectionChanged(
            GameClientType.Stable,
            new SkinDescription("stable-skin", "D:\\osu!\\Skins\\stable-skin", null, null));
        preferences.OnSelectionChanged(
            GameClientType.Lazer,
            new SkinDescription("lazer-skin", "{lazer-skin:id}", null, null));

        Assert.Equal("stable-skin", preferences.Get(GameClientType.Stable));
        Assert.Equal("{lazer-skin:id}", preferences.Get(GameClientType.Lazer));
    }

    [Fact]
    public void ApplyProgrammaticSelection_DoesNotOverwriteSavedPreferenceWithFallback()
    {
        var sync = new AppSettingsSync();
        sync.Lazer.SelectedSkinId = "{lazer-skin:id}";
        var preferences = new SkinSelectionPreferences(sync);

        preferences.ApplyProgrammaticSelection(
            () => preferences.OnSelectionChanged(GameClientType.Lazer, SkinDescription.Internal));

        Assert.Equal("{lazer-skin:id}", preferences.Get(GameClientType.Lazer));
    }

    [Fact]
    public void ApplyProgrammaticSelection_RestoresPersistenceAfterFailure()
    {
        var sync = new AppSettingsSync();
        var preferences = new SkinSelectionPreferences(sync);

        Assert.Throws<InvalidOperationException>(() =>
            preferences.ApplyProgrammaticSelection(
                () => throw new InvalidOperationException("test")));

        preferences.OnSelectionChanged(
            GameClientType.Stable,
            new SkinDescription("stable-skin", "D:\\osu!\\Skins\\stable-skin", null, null));
        Assert.Equal("stable-skin", preferences.Get(GameClientType.Stable));
    }
}
