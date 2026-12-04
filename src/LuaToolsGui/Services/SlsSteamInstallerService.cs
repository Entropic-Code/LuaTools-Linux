using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LuaToolsGui.Services;

/// <summary>
/// Downloads a Linux Steam license shim from GitHub and installs it the same way AceSLS
/// <c>setup.sh install</c> does: copy <c>SLSsteam.so</c> into <c>~/.local/share/SLSsteam</c>, wrap the
/// Steam launchers so they start with <c>LD_AUDIT</c>, and drop a default
/// <c>~/.config/SLSsteam/config.yaml</c> if one is missing.
/// </summary>
/// <remarks>
/// Vanilla AceSLS and <c>slsteam-moon</c> both install to the same <c>SLSsteam.so</c> path — switching
/// modes overwrites that library. Moon is detected later by scanning the .so for
/// <c>slsteam-moon</c> (see <see cref="SlsSteamService.MoonLoaderInstalled"/>).
/// </remarks>
public sealed class SlsSteamInstallerService(GithubProxy gh, SlsSteamService sls)
{
    private const string AceReleasesApi =
        "https://api.github.com/repos/AceSLS/SLSsteam/releases/latest";

    private const string MoonReleasesApi =
        "https://api.github.com/repos/swwayps/slsteam-moon/releases/latest";

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public sealed record Result(bool Ok, string? Error);

    /// <summary>Download the latest AceSLS Any-release archive, extract it, and install the shim + config.</summary>
    public Task<Result> InstallAsync(IProgress<double?>? progress = null, CancellationToken ct = default)
        => InstallAceAsync(progress, ct);

    /// <summary>
    /// Download the latest <c>slsteam-moon</c> Linux zip, extract <c>bin/SLSsteam.so</c>, and install over
    /// the shared library path so Steam can size/download unowned apps (moon reads stplug-in luas).
    /// </summary>
    public Task<Result> InstallMoonAsync(IProgress<double?>? progress = null, CancellationToken ct = default)
        => InstallMoonInternalAsync(progress, ct);

    /// <summary>
    /// Removes the shared <c>SLSsteam.so</c> and the launch wrappers that inject <c>LD_AUDIT</c>, so neither
    /// AceSLS nor moon is active. Leaves <c>config.yaml</c> alone so a later reinstall keeps AdditionalApps.
    /// </summary>
    public Result Uninstall()
    {
        if (Platform.IsWindows)
            return new Result(false, "SLSsteam is Linux-only.");

        try
        {
            RemoveSteamWrappers();
            // Drop the shim and any sibling binaries from the last install (e.g. pattern-refresh).
            string dir = SlsSteamService.LibraryDir;
            if (Directory.Exists(dir))
            {
                foreach (string file in Directory.EnumerateFiles(dir))
                {
                    try { File.Delete(file); } catch { /* best effort */ }
                }
            }

            return File.Exists(SlsSteamService.SoPath)
                ? new Result(false, "Could not remove SLSsteam.so (file still present).")
                : new Result(true, null);
        }
        catch (Exception ex) { return new Result(false, ex.Message); }
    }

    /// <summary>Undo <see cref="EnsureSteamWrappers"/>: drop PATH shims and restore/remove patched .desktop files.</summary>
    public static void RemoveSteamWrappers()
    {
        string wrapDir = Path.Combine(SlsSteamService.LibraryDir, "path");
        string localBin = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin");

        foreach (string exe in new[] { "steam", "steam-runtime", "steam-native" })
        {
            TryDeleteIfOurs(Path.Combine(wrapDir, exe));
            TryDeleteIfOurs(Path.Combine(localBin, exe));
        }

        string apps = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "applications");
        foreach (string name in new[] { "steam.desktop", "steam-native.desktop" })
        {
            string dest = Path.Combine(apps, name);
            if (!File.Exists(dest) && !IsSymlink(dest)) continue;
            try
            {
                // Read may follow a symlink into Steam's deb-installer tree; only remove if we patched it.
                string text = File.ReadAllText(dest);
                if (!text.Contains("LD_AUDIT=", StringComparison.Ordinal)
                    && !text.Contains(".local/bin/steam", StringComparison.Ordinal)) continue;
                // Delete our real file (or a stale link) — never write through into deb-installer.
                // Leaving the path missing lets Debian's /usr/games/steam recreate its normal symlink
                // on the next launch; replacing it with the distro "Install Steam" stub would block that.
                File.Delete(dest);
            }
            catch { /* best effort */ }
        }
    }

    /// <summary>Delete a wrapper only if it looks like one we wrote (mentions LD_AUDIT / SLSsteam).</summary>
    private static void TryDeleteIfOurs(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            string text = File.ReadAllText(path);
            if (text.Contains("LD_AUDIT", StringComparison.OrdinalIgnoreCase)
                || text.Contains("SLSsteam", StringComparison.OrdinalIgnoreCase))
                File.Delete(path);
        }
        catch { /* best effort */ }
    }

    private async Task<Result> InstallAceAsync(IProgress<double?>? progress, CancellationToken ct)
    {
        if (Platform.IsWindows)
            return new Result(false, "SLSsteam is Linux-only.");

        string? sevenZip = FindSevenZip();
        if (sevenZip is null)
            return new Result(false, "Need 7z (p7zip) to unpack the SLSsteam release. Install it and try again.");

        progress?.Report(null);
        string? assetUrl = await ResolveAceAssetUrlAsync(ct);
        if (assetUrl is null)
            return new Result(false, "Couldn't find an SLSsteam release asset (offline?).");

        string work = Path.Combine(Path.GetTempPath(), $"luatools-sls-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        string archive = Path.Combine(work, "slssteam.7z");
        try
        {
            await gh.DownloadAsync(assetUrl, archive, progress, ct);

            progress?.Report(null);
            string extracted = Path.Combine(work, "out");
            Directory.CreateDirectory(extracted);
            if (!Extract7z(sevenZip, archive, extracted, out string? extractError))
                return new Result(false, extractError);

            string? binDir = FindBinDir(extracted);
            if (binDir is null || !File.Exists(Path.Combine(binDir, "SLSsteam.so")))
                return new Result(false, "The SLSsteam archive did not contain bin/SLSsteam.so.");

            return FinishInstall(binDir);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return new Result(false, ex.Message); }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { /* temp cleanup */ }
        }
    }

    private async Task<Result> InstallMoonInternalAsync(IProgress<double?>? progress, CancellationToken ct)
    {
        if (Platform.IsWindows)
            return new Result(false, "slsteam-moon is Linux-only.");

        progress?.Report(null);
        string? assetUrl = await ResolveMoonAssetUrlAsync(ct);
        if (assetUrl is null)
            return new Result(false, "Couldn't find an slsteam-moon release asset (offline?).");

        string work = Path.Combine(Path.GetTempPath(), $"luatools-moon-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        string archive = Path.Combine(work, "slsteam-moon.zip");
        try
        {
            await gh.DownloadAsync(assetUrl, archive, progress, ct);

            progress?.Report(null);
            string extracted = Path.Combine(work, "out");
            Directory.CreateDirectory(extracted);
            ZipFile.ExtractToDirectory(archive, extracted);

            string? binDir = FindBinDir(extracted);
            if (binDir is null || !File.Exists(Path.Combine(binDir, "SLSsteam.so")))
                return new Result(false, "The slsteam-moon archive did not contain bin/SLSsteam.so.");

            return FinishInstall(binDir);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return new Result(false, ex.Message); }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { /* temp cleanup */ }
        }
    }

    private Result FinishInstall(string binDir)
    {
        InstallFiles(binDir);
        // Prefer the archive's official config template when present; EnsureDefaultConfig then
        // upgrades stubs, turns NotifyInit off, and keeps any AdditionalApps already licensed.
        EnsureSteamWrappers();
        // Writes/upgrades ~/.config/SLSsteam/config.yaml to the full AceSLS template.
        sls.EnsureDefaultConfig();
        return new Result(true, null);
    }

    private async Task<string?> ResolveAceAssetUrlAsync(CancellationToken ct)
    {
        using var res = await gh.SendAsync(AceReleasesApi, ct);
        if (res is null || !res.IsSuccessStatusCode) return null;

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("assets", out var assets)) return null;

        // Prefer the portable Any-release 7z; fall back to Any-debug, then any .7z.
        string? Pick(Func<string, bool> pred) =>
            assets.EnumerateArray()
                .Select(a => a.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null)
                .FirstOrDefault(u => u is not null && pred(Path.GetFileName(u)));

        return Pick(n => n.Contains("Any-release", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".7z", StringComparison.OrdinalIgnoreCase))
               ?? Pick(n => n.Contains("Any", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".7z", StringComparison.OrdinalIgnoreCase))
               ?? Pick(n => n.EndsWith(".7z", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<string?> ResolveMoonAssetUrlAsync(CancellationToken ct)
    {
        using var res = await gh.SendAsync(MoonReleasesApi, ct);
        if (res is null || !res.IsSuccessStatusCode) return null;

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("assets", out var assets)) return null;

        string? Pick(Func<string, bool> pred) =>
            assets.EnumerateArray()
                .Select(a => a.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null)
                .FirstOrDefault(u => u is not null && pred(Path.GetFileName(u)));

        // Official lumen zip (not the .sha256 sidecar). Prefer lumen, then any linux .zip.
        return Pick(n => n.Contains("lumen", StringComparison.OrdinalIgnoreCase)
                         && n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                         && !n.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
               ?? Pick(n => n.Contains("linux", StringComparison.OrdinalIgnoreCase)
                            && n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                            && !n.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
               ?? Pick(n => n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                            && !n.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase));
    }

    private static string? FindSevenZip()
    {
        foreach (string name in new[] { "7z", "7za", "7zr" })
        {
            string? path = Which(name);
            if (path is not null) return path;
        }
        return null;
    }

    private static string? Which(string name)
    {
        try
        {
            var psi = new ProcessStartInfo("which")
            {
                ArgumentList = { name },
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return null;
            string output = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(3000);
            return p.ExitCode == 0 && File.Exists(output) ? output : null;
        }
        catch { return null; }
    }

    private static bool Extract7z(string sevenZip, string archive, string dest, out string? error)
    {
        try
        {
            var psi = new ProcessStartInfo(sevenZip)
            {
                ArgumentList = { "x", archive, $"-o{dest}", "-y" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p is null) { error = "Couldn't start 7z."; return false; }
            string stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(120_000);
            if (p.ExitCode != 0)
            {
                error = string.IsNullOrWhiteSpace(stderr) ? $"7z exited {p.ExitCode}." : stderr.Trim();
                return false;
            }
            error = null;
            return true;
        }
        catch (Exception ex) { error = ex.Message; return false; }
    }

    private static string? FindBinDir(string root)
    {
        string direct = Path.Combine(root, "bin");
        if (Directory.Exists(direct)) return direct;
        return Directory.EnumerateDirectories(root, "bin", SearchOption.AllDirectories).FirstOrDefault();
    }

    private static void InstallFiles(string binDir)
    {
        string dest = SlsSteamService.LibraryDir;
        Directory.CreateDirectory(dest);
        Directory.CreateDirectory(Path.Combine(dest, "path"));
        foreach (string file in Directory.EnumerateFiles(binDir))
        {
            string name = Path.GetFileName(file);
            File.Copy(file, Path.Combine(dest, name), overwrite: true);
        }
    }

    /// <summary>
    /// Mirror setup.sh's steam wrappers, but force the 64-bit SteamRT client. Modern SLSsteam is
    /// 64-bit only; letting steam.sh fall into ubuntu12_32 helpers with LD_AUDIT set produces the
    /// "wrong ELF class: ELFCLASS64" spam.
    /// </summary>
    /// <remarks>
    /// Safe to call repeatedly (e.g. on Home load) so an existing install picks up fixed wrappers.
    /// Debian's steam.desktop uses <c>Exec=sh -c '… steam %U'</c>, not an absolute path — the old
    /// <c>Exec=/</c> rewrite never matched, so menu launches never got <c>LD_AUDIT</c>. We now
    /// drop <c>~/.local/bin/steam*</c> wrappers and point desktop Exec lines at them; only odd
    /// templates that cannot be rewritten cleanly fall back to an inline <c>env …</c> prefix.
    /// <para>
    /// Critical on Debian/Ubuntu: <c>/usr/games/steam</c> regenerates
    /// <c>~/.steam/.../deb-installer/steam.desktop</c> from the proprietary launcher and then runs
    /// <c>ln -fns</c> onto <c>~/.local/share/applications/steam.desktop</c> whenever that path is a
    /// symlink or missing — which wipes any <c>LD_AUDIT</c> written through the link. A real file at
    /// the destination is left alone, so we replace symlinks before writing.
    /// </para>
    /// </remarks>
    public static void EnsureSteamWrappers()
    {
        string so = SlsSteamService.SoPath;
        if (!File.Exists(so)) return;

        string envPrefix = $"STEAM_FORCE_CLIENT=steamrt64 LD_AUDIT=\"{so}\"";
        string localBin = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin");
        Directory.CreateDirectory(localBin);
        string wrapDir = Path.Combine(SlsSteamService.LibraryDir, "path");
        Directory.CreateDirectory(wrapDir);

        // Build/refresh wrappers first so desktop entries can point to known-good absolute paths.
        foreach (string exe in new[] { "steam", "steam-runtime", "steam-native" })
        {
            string? real = ResolveRealSteam(exe, wrapDir, localBin);
            if (real is null) continue;

            // Guard LD_AUDIT at runtime: if the shim disappears, fall back to a normal Steam launch
            // instead of crashing from a stale desktop/path wrapper.
            string script =
                $"#!/bin/sh\nexport STEAM_FORCE_CLIENT=steamrt64\nif [ -f \"{so}\" ]; then\n  export LD_AUDIT=\"{so}\"\nelse\n  unset LD_AUDIT\nfi\nexec \"{real}\" \"$@\"\n";

            WriteWrapper(Path.Combine(wrapDir, exe), script);
            WriteWrapper(Path.Combine(localBin, exe), script);
        }

        string apps = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "applications");
        Directory.CreateDirectory(apps);

        foreach (string name in new[] { "steam.desktop", "steam-native.desktop" })
        {
            string? text = ReadDesktopTemplate(name);
            if (text is null) continue;
            string dest = Path.Combine(apps, name);
            string launcher = Path.Combine(localBin, name == "steam-native.desktop" ? "steam-native" : "steam");

            // Replace a Debian/Steam-managed symlink so WriteAllText cannot mutate the
            // deb-installer copy (and so the next /usr/games/steam run won't clobber us).
            try
            {
                if (IsSymlink(dest))
                    File.Delete(dest);
            }
            catch { /* best effort */ }

            // Strip a prior LuaTools/AceSLS env prefix so re-runs stay idempotent.
            text = Regex.Replace(text,
                @"(?m)^Exec=(?:env\s+(?:STEAM_FORCE_CLIENT=\S+\s+)?LD_AUDIT=\S+\s+)+",
                "Exec=");
            // Prefer wrapper launchers in ~/.local/bin to keep .desktop lines simple and avoid
            // injecting LD_AUDIT into unrelated shell fragments.
            text = Regex.Replace(text, @"(?m)^Exec=(?:steam|/usr/games/steam|/usr/bin/steam)(\s.*)?$",
                $"Exec=\"{launcher}\"$1");
            // Fallback for unusual templates that don't expose a steam binary token.
            if (!Regex.IsMatch(text, @"(?m)^Exec=""?.*\.local/bin/steam"))
                text = Regex.Replace(text, @"(?m)^Exec=", $"Exec=env {envPrefix} ");
            File.WriteAllText(dest, text);
            try
            {
                // KDE treats non-executable .desktop files in some paths as untrusted.
                var mode = File.GetUnixFileMode(dest);
                File.SetUnixFileMode(dest,
                    mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }
            catch { /* chmod best effort */ }
        }

    }

    /// <summary>
    /// Prefer Valve's proprietary launcher desktop (Name=Steam, absolute Exec) when present; fall
    /// back to the distro <c>/usr/share/applications</c> entry ("Install Steam" on Debian).
    /// </summary>
    private static string? ReadDesktopTemplate(string name)
    {
        if (name == "steam.desktop")
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (string rel in new[]
                     {
                         Path.Combine(".steam", "steam", "deb-installer", "steam-launcher", "steam.desktop"),
                         Path.Combine(".steam", "debian-installation", "deb-installer", "steam-launcher", "steam.desktop"),
                     })
            {
                string launcher = Path.Combine(home, rel);
                if (!File.Exists(launcher)) continue;
                string text = File.ReadAllText(launcher);
                // Same path rewrites Debian's /usr/games/steam applies before installing the link.
                text = text.Replace("/usr/bin/steam", "/usr/games/steam", StringComparison.Ordinal);
                text = Regex.Replace(text, @"(?m)^Exec=steam ", "Exec=/usr/games/steam ");
                return text;
            }
        }

        string system = Path.Combine("/usr/share/applications", name);
        return File.Exists(system) ? File.ReadAllText(system) : null;
    }

    private static bool IsSymlink(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget is not null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Locate the real Steam binary, skipping our own wrapper directories so we don't recurse.</summary>
    private static string? ResolveRealSteam(string exe, params string[] skipDirs)
    {
        // Prefer well-known absolute locations so Which() can't return a wrapper we just wrote.
        foreach (string candidate in new[]
                 {
                     $"/usr/games/{exe}",
                     $"/usr/bin/{exe}",
                     $"/usr/local/bin/{exe}",
                 })
        {
            if (File.Exists(candidate) && !IsUnder(candidate, skipDirs)) return candidate;
        }

        string? which = Which(exe);
        if (which is null || IsUnder(which, skipDirs)) return null;
        return which;
    }

    private static bool IsUnder(string path, string[] dirs)
    {
        string full = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(full);
        if (dir is null) return false;
        return dirs.Any(d => string.Equals(
            Path.GetFullPath(d).TrimEnd(Path.DirectorySeparatorChar),
            dir.TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.Ordinal));
    }

    private static void WriteWrapper(string path, string script)
    {
        File.WriteAllText(path, script, new UTF8Encoding(false));
        try
        {
            var mode = File.GetUnixFileMode(path);
            File.SetUnixFileMode(path, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        }
        catch { /* chmod best effort */ }
    }
}
