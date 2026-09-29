using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Tiler;

/// <summary>A newer release: its version and where its exe is.</summary>
internal sealed record Update(Version Version, string DownloadUrl);

/// <summary>
/// Looks for a newer release on GitHub once a day, and installs one when asked: the new exe takes the place
/// of the running one, which starts it and exits. Only a published single-file exe updates itself;
/// a development build runs out of bin, next to its dlls.
/// </summary>
internal sealed class Updater : IDisposable
{
    const string LatestRelease = "https://api.github.com/repos/dankudlaiy/tiler/releases/latest";
    const string AssetName = "Tiler.exe";

    static readonly HttpClient Http = CreateClient();

    readonly Settings settings;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromHours(24) };

    public Updater(Settings settings)
    {
        this.settings = settings;
        timer.Tick += async (_, _) => await Check();
    }

    public static Version Current => Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0);

    /// <summary>A single-file exe has no assembly file of its own on disk.</summary>
    public static bool CanUpdate => string.IsNullOrEmpty(typeof(Updater).Assembly.Location) && Environment.ProcessPath != null;

    /// <summary>Raised on the UI thread when a newer release turns up.</summary>
    public event Action<Update>? Found;

    public void Start()
    {
        if (!CanUpdate)
            return;
        timer.Start();
        // Not right at startup, which is often logon, when the network may not be up yet.
        var first = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        first.Tick += async (_, _) =>
        {
            first.Stop();
            await Check();
        };
        first.Start();
    }

    public void Dispose() => timer.Stop();

    async Task Check()
    {
        if (!settings.CheckUpdates)
            return;
        try
        {
            using var json = JsonDocument.Parse(await Http.GetStringAsync(LatestRelease));
            var release = json.RootElement;
            if (!Version.TryParse(release.GetProperty("tag_name").GetString()?.TrimStart('v', 'V'), out var version) || version <= Current)
                return;
            var asset = release.GetProperty("assets").EnumerateArray()
                .FirstOrDefault(a => string.Equals(a.GetProperty("name").GetString(), AssetName, StringComparison.OrdinalIgnoreCase));
            if (asset.ValueKind == JsonValueKind.Undefined || asset.GetProperty("browser_download_url").GetString() is not { } url)
                return;
            Log.Info($"Update {version} available");
            Found?.Invoke(new Update(version, url));
        }
        catch (Exception e)
        {
            // Offline, rate-limited, no release yet: try again tomorrow.
            Log.Info($"Update check failed: {e.Message}");
        }
    }

    /// <summary>
    /// Downloads the new exe next to the running one and swaps them: a running exe can be renamed, not overwritten.
    /// Then starts the new one, which waits for this process to exit before taking over. False if it failed.
    /// </summary>
    public static async Task<bool> Install(Update update)
    {
        var exe = Environment.ProcessPath!;
        var downloaded = exe + ".new";
        var old = exe + ".old";
        try
        {
            await using (var source = await Http.GetStreamAsync(update.DownloadUrl))
            await using (var target = File.Create(downloaded))
                await source.CopyToAsync(target);

            File.Delete(old);
            File.Move(exe, old);
            File.Move(downloaded, exe);
            Process.Start(new ProcessStartInfo(exe, $"--after {Environment.ProcessId}") { UseShellExecute = false });
            Log.Info($"Updated to {update.Version}");
            return true;
        }
        catch (Exception e)
        {
            Log.Error("Could not install the update", e);
            try
            {
                if (!File.Exists(exe) && File.Exists(old))
                    File.Move(old, exe);
                File.Delete(downloaded);
            }
            catch (Exception)
            {
            }
            return false;
        }
    }

    /// <summary>The exe replaced by the last update, still there because it was running then.</summary>
    public static void CleanUp()
    {
        try
        {
            if (Environment.ProcessPath is { } exe && File.Exists(exe + ".old"))
                File.Delete(exe + ".old");
        }
        catch (Exception)
        {
        }
    }

    static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        // GitHub's API turns away requests without one.
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Tiler/{Current}");
        return client;
    }
}
