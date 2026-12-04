using System.IO;
using System.Linq;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LuaToolsGui.Services;

/// <summary>
/// Keeps SLSsteam's <c>AdditionalApps</c> list in step with the lua files actually on disk.
/// </summary>
/// <remarks>
/// Licensing used to be bolted onto one add path (the store-page HTTP route), so any other way of getting a
/// lua in — the Add page, the download queue, a drag-dropped file, or one restored from a backup — left Steam
/// saying "no licence" and the game missing from the library, even though the lua was right there. Measuring
/// the directory instead makes every path equivalent: whatever writes a lua, the appid is licensed within a
/// few seconds. <see cref="SlsSteamService.AddApp"/> is idempotent, so the steady-state cost is one small file
/// read per cycle.
/// </remarks>
public sealed class LuaLicenseService(
    SteamService steam,
    SlsSteamService sls,
    ILogger<LuaLicenseService> log) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { Sync(); }
            catch (Exception ex) { log.LogDebug(ex, "Licence sync failed"); }

            try { await Task.Delay(Interval, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void Sync()
    {
        if (!sls.IsAvailable || steam.EffectivePath is not { } root) return;
        string dir = Path.Combine(root, "config", "stplug-in");
        if (!Directory.Exists(dir)) return;

        var installed = LuaInstaller.EnumerateInstalled(dir).ToList();
        foreach (var (appId, _) in installed)
        {
            if (appId <= 0) continue;
            var (ok, error) = sls.AddApp(appId);
            if (ok) continue;
            // A YAML the regex can't anchor on (hand-edited, tab-indented) would otherwise retry silently
            // every five seconds forever. Say it once per app.
            if (Reported.Add(appId))
                log.LogWarning("Could not license app {AppId}: {Error}", appId, error);
        }

        // Keep moon's managed list mirroring stplug-in: a lua removed from disk must not stay licensed
        // in luaappids.yaml, or moon keeps hot-adding it while Steam runs.
        sls.PruneManagedApps(installed.Select(x => x.AppId));
    }

    private readonly HashSet<long> Reported = [];
}
