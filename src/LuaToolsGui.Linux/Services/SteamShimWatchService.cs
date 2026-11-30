using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LuaToolsGui.Services;

/// <summary>
/// Watches for Steam being started outside LuaTools without <c>LD_AUDIT</c>/SLSsteam, and relaunches
/// it with the shim so licenses keep working.
/// </summary>
/// <remarks>
/// LuaTools only injects <c>LD_AUDIT</c> on launches it performs. If the user quits Steam from its tray
/// (or force-closes it) and opens it again via a path that bypasses our wrappers, the client comes back
/// unshimmed and every added game looks unowned — easy to mistake for "LuaTools broke". This service
/// settles briefly (Steam spawns many helper processes), confirms the shim is still missing, then
/// restarts Steam through <see cref="SteamService.RestartSteam"/> so the next process tree gets
/// <c>LD_AUDIT</c>. A cooldown stops a restart loop if something still prevents the shim from loading.
/// </remarks>
public sealed class SteamShimWatchService(
    SteamService steam,
    SlsSteamService sls,
    ToastService toast,
    ILogger<SteamShimWatchService> log) : BackgroundService
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan StartupGrace = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(2);

    private DateTime? _unshimmedSince;
    private DateTime _cooldownUntil = DateTime.MinValue;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (Platform.IsWindows) return;

        // Keep desktop/PATH wrappers current so independent launches often don't need this at all.
        try { SlsSteamInstallerService.EnsureSteamWrappers(); } catch { /* best effort */ }

        try { await Task.Delay(StartupGrace, ct); }
        catch (OperationCanceledException) { return; }

        while (!ct.IsCancellationRequested)
        {
            try { await TickAsync(ct); }
            catch (Exception ex) { log.LogDebug(ex, "Steam shim watch tick failed"); }

            try { await Task.Delay(Poll, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        if (!sls.IsAvailable)
        {
            _unshimmedSince = null;
            return;
        }

        if (DateTime.UtcNow < _cooldownUntil) return;

        if (!SteamService.IsSteamRunning())
        {
            _unshimmedSince = null;
            return;
        }

        if (SlsSteamService.IsLoadedInRunningSteam())
        {
            _unshimmedSince = null;
            return;
        }

        // Steam is up but the license shim is not in its environment/maps. Wait out the spawn storm
        // before deciding — early steam pids can exist before LD_AUDIT is visible on the main client.
        _unshimmedSince ??= DateTime.UtcNow;
        if (DateTime.UtcNow - _unshimmedSince.Value < Settle) return;

        if (!SteamService.IsSteamRunning() || SlsSteamService.IsLoadedInRunningSteam())
        {
            _unshimmedSince = null;
            return;
        }

        _cooldownUntil = DateTime.UtcNow + Cooldown;
        _unshimmedSince = null;

        log.LogInformation("Steam is running without SLSsteam; restarting so LD_AUDIT can load");
        try
        {
            toast.Show(Resources.Strings.Sls_Toast_Title, Resources.Strings.Sls_Toast_AutoRestart);
        }
        catch { /* toast needs UI; never block the restart on it */ }

        bool ok = await Task.Run(() => steam.RestartSteam(), ct);
        if (!ok)
            log.LogWarning("Could not relaunch Steam with SLSsteam after detecting a bare client");
    }
}
