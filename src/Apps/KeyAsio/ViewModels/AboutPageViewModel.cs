using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace KeyAsio.ViewModels;

[JsonSerializable(typeof(SupportersCache))]
[JsonSerializable(typeof(GitHubStargazer[]))]
internal partial class SupportersCacheContext : JsonSerializerContext
{
}

public partial class AboutPageViewModel : ViewModelBase
{
    private static readonly HttpClient s_httpClient = CreateHttpClient();

    [ObservableProperty]
    public partial IReadOnlyList<SupporterItem> Supporters { get; private set; } = [];

    public ObservableCollection<ProjectItem> Projects { get; } = new();

    private const string StargazersUrl = "https://api.github.com/repos/Milkitic/KeyAsio.Net/stargazers?per_page=100";
    private const string CacheFileName = "supporters_v1.cache";

    private int _supportersLoadStarted;

    public Application.Localization.LanguageManager LanguageManager { get; }
    public string AppVersion => Utils.AppVersionInfo.Current;

    public AboutPageViewModel(Application.Localization.LanguageManager language)
    {
        LanguageManager = language;
        Projects.Add(new ProjectItem("Osu-Player",
            "A multifunctional media player for osu and osuer. Modern interface with WPF.",
            "https://github.com/Milkitic/Osu-Player"));
        Projects.Add(new ProjectItem("osu! Phalanx", "Under heavy development. Not available yet.",
            "https://github.com/Milkitic/osu-phalanx"));
        Projects.Add(new ProjectItem("KeyAsio.Plugins.LegacyMusic",
            "The original music sync logic from v3. Available as a free, community-maintained plugin.",
            "https://github.com/Milkitic/KeyAsio.Plugins.LegacyMusic"));
    }

    public void EnsureSupportersLoaded()
    {
        if (Interlocked.Exchange(ref _supportersLoadStarted, 1) != 0)
        {
            return;
        }

        _ = Task.Run(InitializeSupportersAsync);
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient();
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("KeyAsio.Net", "4.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    private async Task InitializeSupportersAsync()
    {
        var cachePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KeyAsio", CacheFileName);
        SupportersCache? cache = null;
        bool isCacheValid = false;

        try
        {
            if (File.Exists(cachePath))
            {
                var base64 = await File.ReadAllTextAsync(cachePath);
                var json = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
                cache = JsonSerializer.Deserialize(json, SupportersCacheContext.Default.SupportersCache);

                if (cache != null && (DateTime.UtcNow - cache.LastUpdated).TotalHours < 12)
                {
                    isCacheValid = true;
                }
            }
        }
        catch
        {
            // Ignore cache read errors
        }

        if (isCacheValid && cache != null)
        {
            UpdateSupportersUI(cache.Items);
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var response = await s_httpClient.GetAsync(StargazersUrl, cts.Token);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
            var stargazers = await JsonSerializer.DeserializeAsync(
                stream,
                SupportersCacheContext.Default.GitHubStargazerArray,
                cts.Token);

            if (stargazers == null)
            {
                if (cache != null) UpdateSupportersUI(cache.Items);
                return;
            }

            var newItems = new List<SupporterCacheItem>(stargazers.Length);
            foreach (var user in stargazers)
            {
                if (!string.IsNullOrWhiteSpace(user.Login))
                {
                    newItems.Add(new SupporterCacheItem
                    {
                        Name = user.Login,
                        Tier = "Stargazer"
                    });
                }
            }

            var newCache = new SupportersCache
            {
                LastUpdated = DateTime.UtcNow,
                Items = newItems
            };

            var json = JsonSerializer.Serialize(newCache, SupportersCacheContext.Default.SupportersCache);
            var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            var tempPath = cachePath + ".tmp";
            await File.WriteAllTextAsync(tempPath, base64);
            File.Move(tempPath, cachePath, overwrite: true);

            UpdateSupportersUI(newItems);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Network error: {ex.Message}");

            // Network fault tolerance: use expired cache if available
            if (cache != null)
            {
                UpdateSupportersUI(cache.Items);
            }
        }
    }

    private void UpdateSupportersUI(List<SupporterCacheItem> items)
    {
        var snapshot = new SupporterItem[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            snapshot[i] = new SupporterItem(items[i].Name, items[i].Tier);
        }

        Dispatcher.UIThread.Post(() => Supporters = snapshot);
    }

    [RelayCommand]
    public void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore errors
        }
    }
}

internal sealed class GitHubStargazer
{
    [JsonPropertyName("login")]
    public string? Login { get; set; }
}

public class SupporterItem
{
    public string Name { get; }
    public string Tier { get; }

    public SupporterItem(string name, string tier)
    {
        Name = name;
        Tier = tier;
    }
}

public class ProjectItem
{
    public string Name { get; }
    public string Description { get; }
    public string Url { get; }

    public ProjectItem(string name, string description, string url)
    {
        Name = name;
        Description = description;
        Url = url;
    }
}

public class SupportersCache
{
    public DateTime LastUpdated { get; set; }
    public List<SupporterCacheItem> Items { get; set; } = new();
}

public class SupporterCacheItem
{
    public string Name { get; set; } = "";
    public string Tier { get; set; } = "";
}
