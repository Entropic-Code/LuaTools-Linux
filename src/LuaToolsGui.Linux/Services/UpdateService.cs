using System.Diagnostics;

namespace LuaToolsGui.Services;

/// <summary>
/// Linux builds update through the distribution's package mechanism, not an in-app updater: Velopack's
/// installer/feed plumbing is Windows-only. The surface is kept identical to the Windows service so the
/// shared callers (App, the loopback /check-updates route) compile and no-op.
/// </summary>
public class UpdateService
{
    public bool HasStagedUpdate => false;

    public Task CheckAndStageAsync() => Task.CompletedTask;

    public void ApplyAndRestart(string[]? restartArgs = null) => Relaunch(restartArgs);

    public void ApplyOnExit() { }

    /// <summary>Restart this build (used after a language change). The single-instance mutex is released
    /// when this process exits, so the successor is started detached and this one shuts down.</summary>
    public static void Relaunch(string[]? args = null)
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (exe is null) return;

            var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
            foreach (var a in args ?? []) psi.ArgumentList.Add(a);
            Process.Start(psi);
        }
        catch { /* if relaunch fails, the user can reopen manually */ }
        finally
        {
            Environment.Exit(0);
        }
    }
}
