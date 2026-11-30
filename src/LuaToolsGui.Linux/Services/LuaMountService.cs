using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LuaToolsGui.Services;

/// <summary>
/// Mounts every lua on disk without being asked: licence it with SLSsteam, download its content, write the
/// appmanifest, publish the manifests Steam looks for and put the depot keys where Steam reads them.
/// </summary>
/// <remarks>
/// This is the difference between "adding a game" meaning only "a .lua appeared" and it actually showing up
/// in the library with PLAY. Every step used to be tied to one route (the store-page add, or a manual
/// install click), so the same lua could sit unlicensed or with no content depending on how it arrived.
/// Working from the directory makes all add paths equivalent, including a lua copied in by hand.
///
/// Deliberately conservative: an app whose appmanifest exists and whose folder has content is left alone, and
/// each app is attempted once per run. A failed download is logged and reported, not retried in a loop —
/// re-downloading tens of gigabytes over and over is worse than a game that stays on INSTALL.
/// </remarks>
public sealed class LuaMountService(
    SteamService steam,
    SlsSteamService sls,
    GameInstallService install,
    LuaInstaller installer,
    ToastService toast,
    ILogger<LuaMountService> log) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(20);

    // An app that is not mounted is retried, not written off. Steam removes an unowned app's appmanifest when
    // it validates the install and finds depots missing, and "uninstall" in the client deletes it too — either
    // way the content the user asked for is gone again, and a once-per-run guard left it that way until the
    // next launch. A backoff keeps a game whose download genuinely fails from looping on the network.
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(10);
    private readonly Dictionary<long, DateTime> _retryAt = [];
    private readonly HashSet<long> _installing = [];
    /// <summary>Apps whose lua has no content depots (typical DLC unlock). Licensed only — don't remount.</summary>
    private readonly HashSet<long> _licenseOnly = [];

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // Startup is busy enough without a 50 GB download fighting it for the network and the disk.
        try { await Task.Delay(TimeSpan.FromSeconds(30), ct); } catch (OperationCanceledException) { return; }

        while (!ct.IsCancellationRequested)
        {
            try { await SyncAsync(ct); }
            catch (Exception ex) { log.LogDebug(ex, "Automatic mount failed"); }

            try { await Task.Delay(Interval, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task SyncAsync(CancellationToken ct)
    {
        // With slsteam-moon the loader reads the luas itself and provides depots/appinfo/keys, so Steam sizes
        // and downloads the game normally. Downloading it here as well would just race the client.
        if (SlsSteamService.MoonLoaderInstalled) return;

        if (!sls.IsAvailable || steam.EffectivePath is not { } root) return;
        string dir = Path.Combine(root, "config", "stplug-in");
        if (!Directory.Exists(dir)) return;

        foreach (var (appId, _) in LuaInstaller.EnumerateInstalled(dir).ToList())
        {
            if (appId <= 0 || _installing.Contains(appId) || _licenseOnly.Contains(appId)) continue;

            var (licensed, licenseError) = sls.AddApp(appId);
            if (!licensed)
            {
                if (!_retryAt.ContainsKey(appId))
                    log.LogWarning("Could not license {AppId}: {Error}", appId, licenseError);
                _retryAt[appId] = DateTime.UtcNow + RetryAfterFailure;
                continue;
            }

            if (IsMounted(root, appId)) { _retryAt.Remove(appId); continue; }
            if (_retryAt.TryGetValue(appId, out var retryAt) && DateTime.UtcNow < retryAt) continue;

            _installing.Add(appId);
            _ = Task.Run(async () =>
            {
                try
                {
                    var result = await install.InstallAsync(appId, null, ct: CancellationToken.None);
                    if (result.Ok && result.DepotCount == 0)
                    {
                        // DLC unlock (or similar): lua has no content depots. Licensing was enough.
                        _licenseOnly.Add(appId);
                        _retryAt.Remove(appId);
                        log.LogInformation("Licensed {AppId} with no content depots to mount", appId);
                    }
                    else if (result.Ok)
                    {
                        log.LogInformation("Mounted {AppId} ({Bytes} bytes)", appId, result.Bytes);
                        Show($"Added {appId}: installed and mounted. Restart Steam from LuaTools if it still says INSTALL.");
                    }
                    else
                    {
                        log.LogWarning("Mount of {AppId} failed: {Error}", appId, result.Error);
                        Show($"{appId} is licensed but its content could not be downloaded: {result.Error}", error: true);
                        _retryAt[appId] = DateTime.UtcNow + RetryAfterFailure;
                    }
                }
                catch (Exception ex)
                {
                    log.LogWarning(ex, "Mount of {AppId} threw", appId);
                    Show($"{appId} is licensed but its content could not be downloaded.", error: true);
                    _retryAt[appId] = DateTime.UtcNow + RetryAfterFailure;
                }
                finally { _installing.Remove(appId); }
            }, CancellationToken.None);
        }
    }

    /// <summary>Installed for Steam's purposes: an appmanifest plus a non-empty content folder.</summary>
    private static bool IsMounted(string steamRoot, long appId)
    {
        string acf = Path.Combine(steamRoot, "steamapps", $"appmanifest_{appId}.acf");
        if (!File.Exists(acf)) return false;

        string apps = Path.Combine(steamRoot, "steamapps", "common");

        // The folder name is in the appmanifest, not derivable from the appid; a valid ACF with the folder
        // present is what Steam itself uses. ACF alone is not enough: Steam deletes it when files are missing,
        // and an unpacked empty folder would otherwise look mounted.
        foreach (string line in File.ReadLines(acf))
        {
            string trimmed = line.Trim();
            if (!trimmed.StartsWith("\"installdir\"", StringComparison.Ordinal)) continue;
            string[] parts = trimmed.Split('"');
            if (parts.Length < 4) return false;
            string folder = Path.Combine(apps, parts[3]);
            try { return Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any(); }
            catch { return false; }
        }
        return false;
    }

    private void Show(string message, bool error = false)
    {
        try { toast.Show("LuaTools", message, error); }
        catch { /* the toast service needs the UI thread; a lost message must not stop the mount */ }
    }
}
