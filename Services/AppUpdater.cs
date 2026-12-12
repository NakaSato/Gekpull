using System;
using System.Reflection;
using System.Threading.Tasks;
using Velopack;
using Velopack.Sources;

namespace Gekpull.Services;

/// <summary>
/// Updates from GitHub Releases through Velopack. Each platform is its own channel (= runtime id, set by
/// scripts/publish.sh), and Velopack looks for <c>releases.&lt;channel&gt;.json</c> in the newest release, so every
/// release must carry those feed files and the <c>*-full.nupkg</c> (CI uploads them; when releasing by hand,
/// upload them too). Only a packaged app (installer or portable zip) can update; under <c>dotnet run</c>
/// <see cref="CanUpdate"/> is false. A downloaded update is applied when the user restarts, or automatically
/// at the next start (Velopack's default).
/// </summary>
public sealed class AppUpdater
{
    public const string RepoUrl = "https://github.com/NakaSato/Gekpull";

    private readonly UpdateManager? _mgr;
    private UpdateInfo? _ready;

    public AppUpdater()
    {
        try
        {
            // GEKPULL_UPDATE_SOURCE: a folder or URL with releases.<channel>.json, for testing updates without GitHub
            _mgr = Environment.GetEnvironmentVariable("GEKPULL_UPDATE_SOURCE") is { Length: > 0 } source
                ? new UpdateManager(source)
                : new UpdateManager(new GithubSource(RepoUrl, accessToken: null, prerelease: false));
        }
        catch (Exception)
        {
            _mgr = null; // not running from a Velopack install
        }
    }

    /// <summary>True when running from an installer build or the portable zip (not dotnet run).</summary>
    public bool CanUpdate => _mgr is { IsInstalled: true };

    public string CurrentVersion =>
        _mgr?.CurrentVersion?.ToString()
        ?? Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "dev";

    /// <summary>Version of a downloaded update waiting for a restart, or null.</summary>
    public string? ReadyVersion => _ready?.TargetFullRelease.Version.ToString();

    /// <summary>Checks GitHub; returns the newer version, or null when up to date.</summary>
    public async Task<UpdateInfo?> CheckAsync()
    {
        if (!CanUpdate)
            throw new InvalidOperationException("Updates work in the installed app (from the Setup installer), not here.");
        return await _mgr!.CheckForUpdatesAsync().ConfigureAwait(false);
    }

    public async Task DownloadAsync(UpdateInfo update, Action<int> progress)
    {
        await _mgr!.DownloadUpdatesAsync(update, progress).ConfigureAwait(false);
        _ready = update;
    }

    /// <summary>Exits, installs the downloaded update and starts the new version. Clean up before calling.</summary>
    public void ApplyAndRestart()
    {
        if (_ready is { } u)
            _mgr!.ApplyUpdatesAndRestart(u);
    }
}
