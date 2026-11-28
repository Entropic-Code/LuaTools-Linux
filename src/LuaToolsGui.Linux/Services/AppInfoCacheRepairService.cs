using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LuaToolsGui.Services;

/// <summary>
/// Moves Steam's appinfo cache onto a filesystem where the loader can actually persist it.
/// </summary>
/// <remarks>
/// slsteam-moon writes <c>appcache/appinfo.vdf</c> through an atomic swap — <c>renameat2(RENAME_EXCHANGE)</c>
/// with an <c>O_TMPFILE</c> path, both behind <c>AtomicFile</c>. eCryptfs (what an encrypted $HOME is on
/// Ubuntu and Debian) rejects those with EINVAL and ENOTSUP, so moon abandons the publish and logs
/// <c>AppInfoVdf: transaction aborted ... conditional publish unavailable: Invalid argument</c>.
///
/// That failure is cheap to mistake for noise and expensive to leave: licensing keeps working, so Steam
/// holds an ownership ticket for the app — but with no appinfo record it has no overview, no depot plan
/// and no library tile. The game is simply absent while everything Steam already knew keeps working,
/// which is exactly how it looked: five apps fine, the two added later invisible across every restart,
/// with the cache deleted and rebuilt in between. Measured on the affected machine: <c>/home</c> is
/// ecryptfs and refuses the swap, <c>/tmp</c> and <c>/var/tmp</c> accept it.
///
/// So: when moon is the loaded shim and the cache folder cannot do the swap, copy it to the first
/// location that can and leave a symlink behind — Steam follows a symlinked appcache transparently, and
/// the original folder is kept beside it. Moving it under a running client would race Steam's own writes,
/// so this waits for a launch this app performs (every restart path stops Steam first) or the next start.
/// </remarks>
public sealed class AppInfoCacheRepairService(SteamService steam, ILogger<AppInfoCacheRepairService> log)
    : BackgroundService
{
    /// <summary>Fixed name so repeated runs reuse one folder instead of scattering copies.</summary>
    private const string TargetName = "luatools-steam-appcache";

    /// <summary>Checked at startup: Steam may well be closed, and then there is no need to wait for a launch.</summary>
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.Run(TryRepair, stoppingToken);

    /// <summary>
    /// Runs the check and repairs what it can. Cheap and idempotent, so callers may invoke it before every
    /// Steam launch; it never throws and never blocks a launch on failure.
    /// </summary>
    /// <returns>True when the cache was moved this call.</returns>
    public bool TryRepair()
    {
        try
        {
            if (Platform.IsWindows) return false;

            // Vanilla SLSsteam never publishes appinfo, so the cache location cannot matter to it.
            if (!SlsSteamService.MoonLoaderInstalled) return false;
            if (steam.EffectivePath is not { } root) return false;

            string cache = Path.Combine(root, "appcache");
            if (!Directory.Exists(cache)) return false;

            if (Directory.ResolveLinkTarget(cache, returnFinalTarget: true) is not null)
            {
                // Already redirected — possibly by a previous run, possibly by hand. Report and leave it
                // alone: replacing somebody else's link is not this service's call.
                if (!SupportsAtomicSwap(cache))
                    log.LogWarning(
                        "Steam's appcache is a symlink and its target cannot do the atomic write the loader " +
                        "needs ({Target}); newly added apps will not appear in the library",
                        ResolvePath(cache));
                return false;
            }

            if (SupportsAtomicSwap(cache)) return false;

            if (SteamService.IsSteamRunning())
            {
                // Cannot move a folder Steam is writing to. The launch hook usually gets here first
                // anyway, because every restart this app performs stops the client.
                log.LogInformation(
                    "Steam's appcache cannot do the atomic write the loader needs; it will be relocated on " +
                    "the next launch this app performs");
                return false;
            }

            return MoveCache(cache);
        }
        catch (Exception ex)
        {
            log.LogDebug(ex, "appinfo cache repair skipped");
            return false;
        }
    }

    private bool MoveCache(string cache)
    {
        if (PickHost() is not { } host)
        {
            log.LogWarning(
                "Steam's appcache is on a filesystem that cannot do the atomic write the loader needs, and no " +
                "unencrypted location was usable; newly added apps will stay out of the library until it is " +
                "moved by hand");
            return false;
        }

        string target = Path.Combine(host, TargetName);

        // Never clobber an earlier copy: it is the only way back if this guess is wrong.
        string backup = cache + ".ecryptfs-backup";
        if (Directory.Exists(backup) || File.Exists(backup))
            backup += $".{DateTime.UtcNow:yyyyMMddHHmmss}";

        long bytes = CopyTree(cache, target);

        Directory.Move(cache, backup);
        Directory.CreateSymbolicLink(cache, target);

        log.LogWarning(
            "Moved Steam's appcache ({Megabytes} MB) to {Target} and left a symlink behind: the old location " +
            "cannot do the atomic write slsteam-moon needs, which keeps newly licensed apps out of the " +
            "library. The previous folder is kept at {Backup}",
            bytes / (1024 * 1024), target, backup);
        return true;
    }

    /// <summary>The first candidate that is writable and can do the swap; null when none can.</summary>
    private string? PickHost()
    {
        // /var/tmp first: surviving a reboot keeps the cache (and the art in it) instead of rebuilding.
        foreach (string candidate in new[] { "/var/tmp", "/tmp" })
        {
            try
            {
                if (!Directory.Exists(candidate)) continue;
                string probe = Path.Combine(candidate, $".{TargetName}-probe");
                Directory.CreateDirectory(probe);
                bool ok = SupportsAtomicSwap(probe);
                Directory.Delete(probe, recursive: true);
                if (ok) return candidate;
            }
            catch { /* try the next candidate */ }
        }
        return null;
    }

    /// <summary>
    /// Whether <paramref name="dir"/> allows the exchange-rename moon's cache write relies on.
    /// </summary>
    /// <remarks>
    /// Only a refusal we recognise counts as "cannot": a permissions problem, a full disk or a glibc
    /// without <c>renameat2</c> say nothing about the filesystem, and moving a user's cache on a hunch is
    /// worse than leaving it alone.
    /// </remarks>
    private static bool SupportsAtomicSwap(string dir)
    {
        const int EINVAL = 22, ENOSYS = 38, EOPNOTSUPP = 95;
        string a = Path.Combine(dir, ".luatools-swap-a");
        string b = Path.Combine(dir, ".luatools-swap-b");

        try
        {
            File.WriteAllText(a, "a");
            File.WriteAllText(b, "b");

            try
            {
                if (renameat2(AT_FDCWD, a, AT_FDCWD, b, RENAME_EXCHANGE) == 0) return true;
                int errno = Marshal.GetLastPInvokeError();
                return errno is not (EINVAL or ENOSYS or EOPNOTSUPP);
            }
            catch (EntryPointNotFoundException)
            {
                return true; // no symbol to ask with; not evidence of a broken filesystem
            }
        }
        catch
        {
            return true; // could not even create the probes — likewise not evidence
        }
        finally
        {
            try { File.Delete(a); } catch { /* best effort */ }
            try { File.Delete(b); } catch { /* best effort */ }
        }
    }

    private static string ResolvePath(string path) =>
        Directory.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;

    /// <summary>Copies the tree, returning the bytes written. Failure leaves the source untouched.</summary>
    private static long CopyTree(string source, string target)
    {
        Directory.CreateDirectory(target);
        long total = 0;
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
            total += new FileInfo(destination).Length;
        }
        return total;
    }

    private const int AT_FDCWD = -100;
    private const uint RENAME_EXCHANGE = 2;

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int renameat2(int oldDirFd, string oldPath, int newDirFd, string newPath, uint flags);
}
