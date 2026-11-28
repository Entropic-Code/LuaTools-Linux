using System.Diagnostics;
using System.IO;

namespace LuaToolsGui.Services;

/// <summary>
/// Resolves the Steam install location: auto-detected from the registry, or a user override.
/// Detection confirms the folder actually contains steam.exe.
/// </summary>
public class SteamService(SettingsService settings)
{
    /// <summary>Steam path detected on this OS (confirmed via the client launcher), or null.</summary>
    public string? AutoDetectedPath => Platform.DetectSteamPath();

    /// <summary>The effective path: user override if set, otherwise the auto-detected one.</summary>
    public string? EffectivePath
    {
        get
        {
            string? overridePath = settings.SteamPathOverride;
            return !string.IsNullOrWhiteSpace(overridePath) ? Normalize(overridePath) : AutoDetectedPath;
        }
    }

    public bool IsOverridden => !string.IsNullOrWhiteSpace(settings.SteamPathOverride);

    /// <summary>
    /// The Steam client's UI language ("english", "schinese", "brazilian", ...), or null if unreadable.
    /// </summary>
    /// <remarks>
    /// This is the same vocabulary a depot's <c>config.language</c> uses — verified against steamcmd's
    /// app info, where the registry's "english" matches the depot value verbatim, and against the
    /// <c>baselanguages</c> list ("english,german,french,..."). So it can be compared to depot languages
    /// directly, with no mapping table.
    ///
    /// Read fresh each time rather than cached: a user can change Steam's language without restarting
    /// this app, and the read is a single registry lookup.
    ///
    /// Lowercased on the way out — the depot values are lowercase, and relying on every future call site
    /// to remember OrdinalIgnoreCase is the kind of thing that breaks once and is never noticed.
    /// </remarks>
    public static string? SteamLanguage =>
        Platform.DetectSteamLanguage() is { Length: > 0 } s ? s.Trim().ToLowerInvariant() : null;

    /// <summary>True when the effective path exists and contains the Steam client launcher.</summary>
    public bool IsValid => EffectivePath is not null && File.Exists(SteamExePathFor(EffectivePath));

    /// <summary>The client launcher: steam.exe on Windows, steam.sh in a Linux Steam root.</summary>
    public static string SteamExePathFor(string steamPath) =>
        Path.Combine(steamPath, Platform.IsWindows ? "steam.exe" : "steam.sh");

    /// <summary>Full path to config\stplug-in, or null if Steam isn't located.</summary>
    public string? StPlugInDir =>
        EffectivePath is { } p ? Path.Combine(p, "config", "stplug-in") : null;

    /// <summary>
    /// Full path to depotcache (where .manifest files go), or null if Steam isn't located.
    /// </summary>
    /// <remarks>
    /// This is <c>&lt;Steam&gt;\depotcache</c>, a SIBLING of steamapps — NOT <c>config\depotcache</c>.
    /// Only stplug-in lives under config; that folder is SteamTools'. depotcache is Steam's own, and
    /// Steam builds the path as <c>%s/depotcache/%d_%llu.manifest</c> off the install root
    /// (the literal is in steamclient64.dll, listed beside /common, /downloading, /temp and /workshop).
    ///
    /// This was wrong until 2026-09-09 and it silently broke downloads: a manifest written to
    /// config\depotcache is invisible to Steam, so a pinned depot resolves to nothing and the download
    /// never starts, with no error anywhere. Measured on a real install — of 2,314 files in
    /// config\depotcache, 2,313 were byte-identical copies of the real depotcache with mtimes preserved
    /// (a stale one-off mirror), and the single file that was ONLY there was the manifest for the one
    /// app that would not download. Meanwhile 394 manifests Steam had fetched itself existed only in
    /// the real folder. So the read side was as wrong as the write side: cache hits on files Steam
    /// cannot see, cache misses on files it already has.
    /// </remarks>
    public string? DepotCacheDir =>
        EffectivePath is { } p ? Path.Combine(p, "depotcache") : null;

    /// <summary>
    /// The old, wrong location. Read-only fallback so manifests already sitting there still count as
    /// cached instead of every install re-fetching its whole depot list once. Never written to.
    /// </summary>
    public string? LegacyDepotCacheDir =>
        EffectivePath is { } p ? Path.Combine(p, "config", "depotcache") : null;

    /// <summary>Open a store/steam URL or file path with the shell (browser, Steam client, file manager).</summary>
    public static void OpenUrl(string url) => Platform.OpenPath(url);

    /// <summary>Open the file manager with the given file selected.</summary>
    public static void RevealInExplorer(string filePath) => Platform.OpenPath(filePath);

    /// <summary>
    /// Show a path in the file manager, picking the right gesture for what it is: a file gets selected
    /// inside its folder, a folder is opened. Returns false when the path is missing or the shell refuses.
    /// </summary>
    /// <remarks>
    /// A directory handed to a "select this file" gesture highlights it in its PARENT rather than opening
    /// it — wrong for the depot output folder and a game's install directory, which are the two most
    /// common targets. Callers hand over whichever they have and let the platform sort it out, so no call
    /// site has to probe the filesystem itself.
    /// </remarks>
    public static bool ShowInExplorer(string? path) => Platform.OpenPath(path);

    /// <summary>Put text on the clipboard. Returns false instead of throwing when it can't.</summary>
    /// <remarks>
    /// <c>Clipboard.SetText</c> throws <c>CLIPBRD_E_CANT_OPEN</c> when another process is holding the
    /// clipboard open — common with remote-desktop and clipboard-manager tools, and entirely outside our
    /// control. Copying an app id is never worth an unhandled exception, so failure is reported, not thrown.
    /// </remarks>
    public static bool CopyToClipboard(string? text) =>
        !string.IsNullOrEmpty(text) && Platform.CopyText(text);

    /// <summary>Kill any running steam.exe (and its tree) and wait for it to exit. Safe to call when
    /// Steam isn't running. Use before changing Steam's files so they aren't locked.</summary>
    /// <summary>True while a Steam client process is running. Appinfo.vdf can't be edited under it.</summary>
    public static bool IsSteamRunning()
    {
        var procs = Process.GetProcessesByName("steam");
        try { return procs.Length > 0; }
        finally { foreach (var p in procs) p.Dispose(); }
    }

    public void StopSteam()
    {
        foreach (var proc in Process.GetProcessesByName("steam"))
        {
            try { proc.Kill(entireProcessTree: true); proc.WaitForExit(8000); }
            catch { /* already gone / access denied */ }
            finally { proc.Dispose(); }
        }
    }

    /// <summary>Runs immediately before every Steam launch this app performs. Linux uses it to put the lua
    /// depot keys back into config.vdf, which Steam only reads at start.</summary>
    public static Action? StartingSteam { get; set; }

    /// <summary>Launch Steam from the effective path. Returns false if it can't be located/launched.</summary>
    public bool StartSteam()
    {
        try { StartingSteam?.Invoke(); } catch { /* never block a launch on this */ }

        string? path = EffectivePath;
        if (path is null) return false;
        string exe = SteamExePathFor(path);
        if (!File.Exists(exe)) return false;

        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = true };
            if (!Platform.IsWindows)
            {
                // Need UseShellExecute=false to pass env / args.
                psi.UseShellExecute = false;

                // Prefer the 64-bit SteamRT client. steam.sh can still fall into the old ubuntu12_32
                // bootstrap; those 32-bit helpers inherit LD_AUDIT and spam
                // "wrong ELF class: ELFCLASS64" because modern SLSsteam is 64-bit only.
                string rt64 = Path.Combine(path, "steamrt64", "steam");
                if (File.Exists(rt64))
                {
                    psi.FileName = rt64;
                    psi.WorkingDirectory = Path.GetDirectoryName(rt64);
                    // Clear the opt-out sentinel and force steamrt64 if steam.sh is used elsewhere.
                    try { File.Delete(Path.Combine(path, ".steam-disable-steamrt64-client")); } catch { }
                    psi.Environment["STEAM_FORCE_CLIENT"] = "steamrt64";
                }

                // SLSsteam: inject LD_AUDIT so Steam launched from LuaTools actually loads the shim.
                if (File.Exists(SlsSteamService.SoPath))
                    psi.Environment["LD_AUDIT"] = SlsSteamService.SoPath;

                // CDP is what the store-page plugin injects through. Added only when the plugin installed
                // its marker, so a plain Steam start stays plain (no extra localhost debug port).
                if (File.Exists(Path.Combine(path, ".cef-enable-remote-debugging")))
                    psi.ArgumentList.Add("-cef-enable-debugging");
            }

            Process.Start(psi);
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// Kill any running steam.exe and relaunch it from the effective path. lua changes only take
    /// effect after a Steam restart. Returns false if Steam can't be located/launched.
    /// </summary>
    public bool RestartSteam()
    {
        StopSteam();
        return StartSteam();
    }

    /// <summary>Override paths may carry quotes, ~ or mixed separators. Canonicalize for this OS.</summary>
    private static string Normalize(string path) => Platform.NormalizePath(path);
}
