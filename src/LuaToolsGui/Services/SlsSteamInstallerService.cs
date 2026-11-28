using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LuaToolsGui.Services;

/// <summary>
/// Downloads AceSLS/SLSsteam from GitHub and installs it the same way <c>setup.sh install</c> does:
/// copy <c>SLSsteam.so</c> into <c>~/.local/share/SLSsteam</c>, wrap the Steam launchers so they start
/// with <c>LD_AUDIT</c>, and drop a default <c>~/.config/SLSsteam/config.yaml</c> if one is missing.
/// </summary>
public sealed class SlsSteamInstallerService(GithubProxy gh, SlsSteamService sls)
{
    private const string ReleasesApi =
        "https://api.github.com/repos/AceSLS/SLSsteam/releases/latest";

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public sealed record Result(bool Ok, string? Error);

    /// <summary>Download the latest Any-release archive, extract it, and install the shim + config.</summary>
    public async Task<Result> InstallAsync(IProgress<double?>? progress = null, CancellationToken ct = default)
    {
        if (Platform.IsWindows)
            return new Result(false, "SLSsteam is Linux-only.");

        string? sevenZip = FindSevenZip();
        if (sevenZip is null)
            return new Result(false, "Need 7z (p7zip) to unpack the SLSsteam release. Install it and try again.");

        progress?.Report(null);
        string? assetUrl = await ResolveAssetUrlAsync(ct);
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

            InstallFiles(binDir);
            InstallSteamWrappers();
            sls.EnsureDefaultConfig();
            return new Result(true, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return new Result(false, ex.Message); }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { /* temp cleanup */ }
        }
    }

    private async Task<string?> ResolveAssetUrlAsync(CancellationToken ct)
    {
        using var res = await gh.SendAsync(ReleasesApi, ct);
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

    /// <summary>Mirror setup.sh's steam / steam-native desktop wrappers so menu launches get LD_AUDIT.</summary>
    private static void InstallSteamWrappers()
    {
        string so = SlsSteamService.SoPath;
        if (!File.Exists(so)) return;

        string audit = $"LD_AUDIT=\"{so}\"";
        string apps = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "applications");
        Directory.CreateDirectory(apps);

        foreach (string name in new[] { "steam.desktop", "steam-native.desktop" })
        {
            string system = Path.Combine("/usr/share/applications", name);
            if (!File.Exists(system)) continue;
            string dest = Path.Combine(apps, name);
            string text = File.ReadAllText(system);
            text = Regex.Replace(text, @"(?m)^Exec=/", $"Exec=env {audit} /");
            File.WriteAllText(dest, text);
        }

        // PATH wrappers (best-effort): ~/.local/share/SLSsteam/path/steam
        string wrapDir = Path.Combine(SlsSteamService.LibraryDir, "path");
        Directory.CreateDirectory(wrapDir);
        foreach (string exe in new[] { "steam", "steam-runtime", "steam-native" })
        {
            string? real = Which(exe);
            if (real is null) continue;
            if (Path.GetDirectoryName(real) == wrapDir) continue;
            string wrapper = Path.Combine(wrapDir, exe);
            File.WriteAllText(wrapper, $"#!/bin/sh\n{audit} \"{real}\" \"$@\"\n", new UTF8Encoding(false));
            try
            {
                var mode = File.GetUnixFileMode(wrapper);
                File.SetUnixFileMode(wrapper, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }
            catch { /* chmod best effort */ }
        }
    }
}
