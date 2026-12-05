using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LuaToolsGui.Services;

/// <summary>
/// Quietly keeps the installed AceSLS / slsteam-moon shim current when
/// <see cref="SettingsService.AutoUpdateLoader"/> is on (default).
/// </summary>
/// <remarks>
/// Never rewrites <c>SLSsteam.so</c> while Steam is running — a live <c>LD_AUDIT</c>
/// mapping of that inode is what crashed the client when we used to overwrite in place.
/// If an update is available, we wait until Steam exits, then apply it.
/// </remarks>
public sealed class SlsSteamUpdateService(
    SettingsService settings,
    SlsSteamInstallerService installer,
    ToastService toast,
    ILogger<SlsSteamUpdateService> log) : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RecheckInterval = TimeSpan.FromHours(12);
    private static readonly TimeSpan SteamBusyRetry = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (Platform.IsWindows) return;

        try { await Task.Delay(StartupDelay, ct); }
        catch (OperationCanceledException) { return; }

        while (!ct.IsCancellationRequested)
        {
            try { await CheckOnceAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { log.LogDebug(ex, "Loader auto-update check failed"); }

            try { await Task.Delay(RecheckInterval, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task CheckOnceAsync(CancellationToken ct)
    {
        if (!settings.AutoUpdateLoader) return;
        if (!File.Exists(SlsSteamService.SoPath)) return;

        bool moon = SlsSteamService.MoonLoaderInstalled;
        var flavor = moon
            ? SlsSteamInstallerService.LoaderFlavor.Moon
            : SlsSteamInstallerService.LoaderFlavor.Ace;

        // Keep trying until current, failed, or cancelled. A download can outlast a Steam-off
        // window — if Steam comes back before the rewrite, AutoUpdateAsync no-ops and we wait again
        // instead of sleeping the full 12h recheck interval.
        while (!ct.IsCancellationRequested)
        {
            if (!settings.AutoUpdateLoader) return;

            var check = await installer.CheckForUpdateAsync(flavor, ct);
            if (!check.Ok)
            {
                log.LogDebug("Loader update check failed: {Error}", check.Error);
                return;
            }
            if (!check.UpdateAvailable) return;

            while (SteamService.IsSteamRunning())
            {
                log.LogDebug("Loader update {Tag} waiting for Steam to exit", check.LatestTag);
                try { await Task.Delay(SteamBusyRetry, ct); }
                catch (OperationCanceledException) { return; }
                if (!settings.AutoUpdateLoader) return;
            }

            var result = await installer.AutoUpdateAsync(ct);
            if (!result.Ok)
            {
                log.LogWarning("Loader auto-update failed: {Error}", result.Error);
                toast.Show(Resources.Strings.Sls_Toast_Title,
                    string.Format(Resources.Strings.Sls_Toast_AutoUpdateFailed, result.Error ?? ""));
                return;
            }

            if (result.Updated)
            {
                string name = moon ? "slsteam-moon" : "AceSLS";
                toast.Show(Resources.Strings.Sls_Toast_Title,
                    string.Format(Resources.Strings.Sls_Toast_AutoUpdated, name));
                log.LogInformation("Auto-updated Steam loader ({Name})", name);
                return;
            }

            // Deferred (Steam came back) or already identical — loop; CheckForUpdate decides next.
            if (SteamService.IsSteamRunning())
            {
                log.LogDebug("Loader update deferred; Steam running again");
                continue;
            }

            // No Steam, no file change → marker/hash settled as current.
            return;
        }
    }
}
