using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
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

    /// <summary>Persisted next to <c>SLSsteam.so</c> so auto-update can compare against GitHub tags.</summary>
    private static string InstalledReleasePath =>
        Path.Combine(SlsSteamService.LibraryDir, "installed-release.json");

    public sealed record Result(bool Ok, string? Error)
    {
        /// <summary>True when files were downloaded/replaced (not when already current / skipped).</summary>
        public bool Updated { get; init; }
    }

    public enum LoaderFlavor { Ace, Moon }

    private sealed class InstalledRelease
    {
        public string? Flavor { get; set; }
        public string? Tag { get; set; }
        /// <summary>SHA-256 (hex) of the installed <c>SLSsteam.so</c>.</summary>
        public string? SoSha256 { get; set; }
        /// <summary>SHA-256 (hex) of the GitHub archive we installed from (API <c>digest</c>).</summary>
        public string? ArchiveSha256 { get; set; }
    }

    private readonly record struct ReleaseAsset(string Tag, string Url, string? ArchiveSha256);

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
    /// Compare the on-disk release tag (+ <c>SLSsteam.so</c> hash) against GitHub latest.
    /// </summary>
    public async Task<(bool Ok, bool UpdateAvailable, string? LatestTag, string? Error)> CheckForUpdateAsync(
        LoaderFlavor flavor, CancellationToken ct = default)
    {
        if (Platform.IsWindows)
            return (false, false, null, "SLSsteam is Linux-only.");
        if (!File.Exists(SlsSteamService.SoPath))
            return (false, false, null, "Loader is not installed.");

        var latest = await FetchLatestAsync(flavor, ct);
        if (latest is null)
            return (false, false, null, "Couldn't reach GitHub releases (offline?).");

        var saved = ReadInstalledRelease(flavor);
        string? localSo = Sha256File(SlsSteamService.SoPath);

        // Same tag as GitHub: only re-download if the on-disk .so drifted from what we installed.
        if (saved?.Tag is not null
            && string.Equals(saved.Tag, latest.Value.Tag, StringComparison.OrdinalIgnoreCase))
        {
            if (saved.SoSha256 is null || localSo is null
                || string.Equals(saved.SoSha256, localSo, StringComparison.OrdinalIgnoreCase))
            {
                // Backfill hash/archive digests written by older installs that only stored the tag.
                if (saved.SoSha256 is null && localSo is not null)
                    WriteInstalledRelease(flavor, saved.Tag, localSo, latest.Value.ArchiveSha256 ?? saved.ArchiveSha256);
                return (true, false, latest.Value.Tag, null);
            }

            return (true, true, latest.Value.Tag, null);
        }

        // No marker / different tag → treat as update. Install still hash-compares the .so so an
        // identical library (missing marker only) is not rewritten.
        return (true, true, latest.Value.Tag, null);
    }

    /// <summary>
    /// If a newer AceSLS / moon release exists for the currently installed flavor, download and
    /// replace the library files. No-op when nothing is installed or GitHub is unreachable.
    /// </summary>
    public async Task<Result> AutoUpdateAsync(CancellationToken ct = default)
    {
        if (Platform.IsWindows)
            return new Result(true, null);
        if (!File.Exists(SlsSteamService.SoPath))
            return new Result(true, null);
        // Hard stop: never rewrite SLSsteam.so under a live Steam LD_AUDIT mapping.
        if (SteamService.IsSteamRunning())
            return new Result(true, null);

        LoaderFlavor flavor = SlsSteamService.MoonLoaderInstalled ? LoaderFlavor.Moon : LoaderFlavor.Ace;
        var check = await CheckForUpdateAsync(flavor, ct);
        if (!check.Ok || !check.UpdateAvailable)
            return new Result(true, null);

        // Re-check right before install — Steam may have launched during the download prep.
        if (SteamService.IsSteamRunning())
            return new Result(true, null);

        var latest = await FetchLatestAsync(flavor, ct);
        if (latest is null)
            return new Result(true, null);

        if (SteamService.IsSteamRunning())
            return new Result(true, null);

        // Preserve Updated from FinishInstall (false when .so bytes were already identical).
        // requireSteamOff: download may take a while — abort the rewrite if Steam launched mid-flight.
        return flavor == LoaderFlavor.Moon
            ? await InstallMoonInternalAsync(progress: null, ct, latest.Value.Tag, latest.Value.Url, latest.Value.ArchiveSha256, requireSteamOff: true)
            : await InstallAceAsync(progress: null, ct, latest.Value.Tag, latest.Value.Url, latest.Value.ArchiveSha256, requireSteamOff: true);
    }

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

    private async Task<Result> InstallAceAsync(
        IProgress<double?>? progress, CancellationToken ct,
        string? knownTag = null, string? knownUrl = null, string? knownArchiveSha = null,
        bool requireSteamOff = false)
    {
        if (Platform.IsWindows)
            return new Result(false, "SLSsteam is Linux-only.");

        string? sevenZip = FindSevenZip();
        if (sevenZip is null)
            return new Result(false, "Need 7z (p7zip) to unpack the SLSsteam release. Install it and try again.");

        progress?.Report(null);
        string? tag = knownTag;
        string? assetUrl = knownUrl;
        string? archiveSha = knownArchiveSha;
        if (assetUrl is null)
        {
            var latest = await FetchLatestAsync(LoaderFlavor.Ace, ct);
            if (latest is null)
                return new Result(false, "Couldn't find an SLSsteam release asset (offline?).");
            tag = latest.Value.Tag;
            assetUrl = latest.Value.Url;
            archiveSha = latest.Value.ArchiveSha256;
        }

        string work = Path.Combine(Path.GetTempPath(), $"luatools-sls-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        string archive = Path.Combine(work, "slssteam.7z");
        try
        {
            await gh.DownloadAsync(assetUrl, archive, progress, ct);
            if (!VerifyArchiveSha(archive, archiveSha, out string? shaError))
                return new Result(false, shaError);

            progress?.Report(null);
            string extracted = Path.Combine(work, "out");
            Directory.CreateDirectory(extracted);
            if (!Extract7z(sevenZip, archive, extracted, out string? extractError))
                return new Result(false, extractError);

            string? binDir = FindBinDir(extracted);
            if (binDir is null || !File.Exists(Path.Combine(binDir, "SLSsteam.so")))
                return new Result(false, "The SLSsteam archive did not contain bin/SLSsteam.so.");

            return FinishInstall(binDir, LoaderFlavor.Ace, tag, archiveSha, requireSteamOff);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return new Result(false, ex.Message); }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { /* temp cleanup */ }
        }
    }

    private async Task<Result> InstallMoonInternalAsync(
        IProgress<double?>? progress, CancellationToken ct,
        string? knownTag = null, string? knownUrl = null, string? knownArchiveSha = null,
        bool requireSteamOff = false)
    {
        if (Platform.IsWindows)
            return new Result(false, "slsteam-moon is Linux-only.");

        progress?.Report(null);
        string? tag = knownTag;
        string? assetUrl = knownUrl;
        string? archiveSha = knownArchiveSha;
        if (assetUrl is null)
        {
            var latest = await FetchLatestAsync(LoaderFlavor.Moon, ct);
            if (latest is null)
                return new Result(false, "Couldn't find an slsteam-moon release asset (offline?).");
            tag = latest.Value.Tag;
            assetUrl = latest.Value.Url;
            archiveSha = latest.Value.ArchiveSha256;
        }

        string work = Path.Combine(Path.GetTempPath(), $"luatools-moon-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        string archive = Path.Combine(work, "slsteam-moon.zip");
        try
        {
            await gh.DownloadAsync(assetUrl, archive, progress, ct);
            if (!VerifyArchiveSha(archive, archiveSha, out string? shaError))
                return new Result(false, shaError);

            progress?.Report(null);
            string extracted = Path.Combine(work, "out");
            Directory.CreateDirectory(extracted);
            ZipFile.ExtractToDirectory(archive, extracted);

            string? binDir = FindBinDir(extracted);
            if (binDir is null || !File.Exists(Path.Combine(binDir, "SLSsteam.so")))
                return new Result(false, "The slsteam-moon archive did not contain bin/SLSsteam.so.");

            return FinishInstall(binDir, LoaderFlavor.Moon, tag, archiveSha, requireSteamOff);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return new Result(false, ex.Message); }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { /* temp cleanup */ }
        }
    }

    private Result FinishInstall(
        string binDir, LoaderFlavor flavor, string? tag, string? archiveSha256,
        bool requireSteamOff = false)
    {
        if (requireSteamOff && SteamService.IsSteamRunning())
            return new Result(true, null); // defer — do not touch the live mapped .so

        bool changed = InstallFiles(binDir);
        // Prefer the archive's official config template when present; EnsureDefaultConfig then
        // upgrades stubs, turns NotifyInit off, and keeps any AdditionalApps already licensed.
        EnsureSteamWrappers();
        // Writes/upgrades ~/.config/SLSsteam/config.yaml to the full AceSLS template.
        sls.EnsureDefaultConfig();
        string? soSha = Sha256File(SlsSteamService.SoPath);
        if (!string.IsNullOrWhiteSpace(tag))
            WriteInstalledRelease(flavor, tag, soSha, archiveSha256);
        return new Result(true, null) { Updated = changed };
    }

    private async Task<ReleaseAsset?> FetchLatestAsync(LoaderFlavor flavor, CancellationToken ct)
    {
        string api = flavor == LoaderFlavor.Moon ? MoonReleasesApi : AceReleasesApi;
        using var res = await gh.SendAsync(api, ct);
        if (res is null || !res.IsSuccessStatusCode) return null;

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("tag_name", out var tagEl)) return null;
        string? tag = tagEl.GetString();
        if (string.IsNullOrWhiteSpace(tag)) return null;
        if (!doc.RootElement.TryGetProperty("assets", out var assets)) return null;

        var asset = flavor == LoaderFlavor.Moon
            ? PickMoonAsset(assets)
            : PickAceAsset(assets);
        return asset is null ? null : new ReleaseAsset(tag, asset.Value.Url, asset.Value.Sha256);
    }

    private static (string Url, string? Sha256)? PickAceAsset(JsonElement assets)
    {
        // Prefer the portable Any-release 7z; fall back to Any-debug, then any .7z.
        return PickAsset(assets, n => n.Contains("Any-release", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".7z", StringComparison.OrdinalIgnoreCase))
               ?? PickAsset(assets, n => n.Contains("Any", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".7z", StringComparison.OrdinalIgnoreCase))
               ?? PickAsset(assets, n => n.EndsWith(".7z", StringComparison.OrdinalIgnoreCase));
    }

    private static (string Url, string? Sha256)? PickMoonAsset(JsonElement assets)
    {
        // Official lumen zip (not the .sha256 sidecar). Prefer lumen, then any linux .zip.
        return PickAsset(assets, n => n.Contains("lumen", StringComparison.OrdinalIgnoreCase)
                                      && n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                                      && !n.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
               ?? PickAsset(assets, n => n.Contains("linux", StringComparison.OrdinalIgnoreCase)
                                         && n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                                         && !n.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
               ?? PickAsset(assets, n => n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                                         && !n.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase));
    }

    private static (string Url, string? Sha256)? PickAsset(JsonElement assets, Func<string, bool> pred)
    {
        foreach (var a in assets.EnumerateArray())
        {
            if (!a.TryGetProperty("browser_download_url", out var uEl)) continue;
            string? url = uEl.GetString();
            if (url is null) continue;
            string name = Path.GetFileName(url);
            if (!pred(name)) continue;
            return (url, ParseAssetDigest(a));
        }
        return null;
    }

    /// <summary>GitHub release asset <c>digest</c> looks like <c>sha256:abcdef…</c>.</summary>
    private static string? ParseAssetDigest(JsonElement asset)
    {
        if (!asset.TryGetProperty("digest", out var d)) return null;
        string? s = d.GetString();
        if (string.IsNullOrWhiteSpace(s)) return null;
        const string prefix = "sha256:";
        return s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? s[prefix.Length..]
            : s;
    }

    private static bool VerifyArchiveSha(string archivePath, string? expectedSha, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(expectedSha)) return true; // older releases / no digest
        string? got = Sha256File(archivePath);
        if (got is null)
        {
            error = "Couldn't hash the downloaded archive.";
            return false;
        }
        if (!string.Equals(got, expectedSha, StringComparison.OrdinalIgnoreCase))
        {
            error = "Downloaded archive SHA-256 did not match GitHub's digest.";
            return false;
        }
        return true;
    }

    private static InstalledRelease? ReadInstalledRelease(LoaderFlavor flavor)
    {
        try
        {
            if (!File.Exists(InstalledReleasePath)) return null;
            var saved = JsonSerializer.Deserialize<InstalledRelease>(
                File.ReadAllText(InstalledReleasePath), JsonOpts);
            if (saved?.Tag is not { Length: > 0 }) return null;
            string want = flavor == LoaderFlavor.Moon ? "moon" : "ace";
            if (!string.Equals(saved.Flavor, want, StringComparison.OrdinalIgnoreCase))
                return null; // switched flavors — treat as needing a refresh
            return saved;
        }
        catch { return null; }
    }

    private static void WriteInstalledRelease(
        LoaderFlavor flavor, string tag, string? soSha256, string? archiveSha256)
    {
        try
        {
            Directory.CreateDirectory(SlsSteamService.LibraryDir);
            var payload = new InstalledRelease
            {
                Flavor = flavor == LoaderFlavor.Moon ? "moon" : "ace",
                Tag = tag,
                SoSha256 = soSha256,
                ArchiveSha256 = archiveSha256,
            };
            string tmp = InstalledReleasePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(payload, JsonOpts));
            File.Move(tmp, InstalledReleasePath, overwrite: true);
        }
        catch { /* best effort: next launch may re-download */ }
    }

    private static string? Sha256File(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            byte[] hash = SHA256.HashData(fs);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        catch { return null; }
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

    /// <returns>True when at least one on-disk file's bytes changed.</returns>
    private static bool InstallFiles(string binDir)
    {
        string dest = SlsSteamService.LibraryDir;
        Directory.CreateDirectory(dest);
        Directory.CreateDirectory(Path.Combine(dest, "path"));
        bool changed = false;
        foreach (string file in Directory.EnumerateFiles(binDir))
        {
            string name = Path.GetFileName(file);
            string target = Path.Combine(dest, name);

            // Skip rewrite when content already matches — keeps a live Steam LD_AUDIT mapping
            // on its existing inode and avoids a pointless multi‑MB replace.
            string? incoming = Sha256File(file);
            if (incoming is not null && File.Exists(target)
                && string.Equals(incoming, Sha256File(target), StringComparison.OrdinalIgnoreCase))
                continue;

            // Atomic replace: never truncate the live path. Steam keeps SLSsteam.so mapped via
            // LD_AUDIT; File.Copy(..., overwrite:true) opens the same inode and truncates it,
            // which SIGSEGVs the client mid-session (seen 2026-12-04). Write a sibling then
            // rename over — old mapping stays valid until the next Steam start.
            string tmp = target + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.Copy(file, tmp, overwrite: true);
                File.Move(tmp, target, overwrite: true);
                changed = true;
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best-effort */ }
            }
        }
        return changed;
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
