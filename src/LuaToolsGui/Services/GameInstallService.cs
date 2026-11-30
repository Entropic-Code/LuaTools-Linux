using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace LuaToolsGui.Services;

/// <summary>
/// Installs an app's content the way LuaTools does on Windows, but without Steam: depots are downloaded
/// straight into the Steam library and an <c>appmanifest_&lt;appid&gt;.acf</c> is written, so Steam lists the
/// game as installed and can launch it. This is the Linux path — the Windows build hands the install to
/// Steam because its loader makes Steam treat the app as owned; on Linux Steam has no license for it and
/// answers "No licenses", and there is no license shim to change that. A hand-written appmanifest is
/// enough for Steam's library: verified against a live client (app appeared under ALL after a restart,
/// with strInstallFolder pointing at the folder).
/// </summary>
public sealed partial class GameInstallService(
    SteamService steam,
    LuaInstaller installer,
    DepotDownloaderService downloader,
    SteamAppListCache appList,
    SteamDepotInfo depotInfo,
    LuaToolsApiClient api,
    SlsSteamService sls,
    SteamConfigVdfService vdf)
{
    public sealed record Result(bool Ok, string? Error, string? InstallDir, int DepotCount, long Bytes);

    /// <summary>A depot from the installed lua: its id, its decryption key (null when the lua has none,
    /// i.e. a free/owned depot) and its pinned manifest id/size when the lua pins one.</summary>
    private sealed record LuaDepot(long Id, string? Key, string? ManifestId, long Size);

    [GeneratedRegex(@"^\s*addappid\(\s*(\d+)\s*(?:,\s*\d+\s*,\s*""([0-9a-fA-F]+)""\s*)?\)",
        RegexOptions.Multiline)]
    private static partial Regex AddAppIdRegex();

    [GeneratedRegex(@"^\s*setManifestid\(\s*(\d+)\s*,\s*""(\d+)""\s*(?:,\s*(\d+)\s*)?\)",
        RegexOptions.Multiline)]
    private static partial Regex SetManifestIdRegex();

    /// <summary>Downloads every depot the lua declares that has a manifest in Steam's depotcache, into
    /// <c>&lt;library&gt;/steamapps/common/&lt;dir&gt;</c>, then writes the appmanifest.</summary>
    /// <param name="dryRun">Resolve everything (lua, depots, manifests) but download nothing. Used to
    /// prove the pipeline works for an app before committing to tens of gigabytes.</param>
    /// <param name="registerOnly">The files are already on disk (Steam dropped the appmanifest, or it was
    /// never written) — just re-register it with Steam and SLSsteam. Cheap: no download, no manifest fetch.</param>
    public async Task<Result> InstallAsync(long appId, string? name, bool dryRun = false, bool registerOnly = false,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (steam.EffectivePath is not { } steamRoot)
            return new Result(false, Resources.Strings.Plugin_Err_SteamNotFound, null, 0, 0);

        string? luaPath = installer.ReadInstalledLua(appId);
        if (luaPath is null)
            return new Result(false, "No lua is installed for this app.", null, 0, 0);

        List<LuaDepot> depots = ParseLua(luaPath, appId);
        if (depots.Count == 0)
        {
            // DLC unlock luas often only declare addappid(appId[, …]) — the app key itself, which
            // ParseLua skips — and no content depots. Ownership via SLSsteam is the whole job; Steam
            // (or the base game) supplies the files. Treat that as success so LuaMount doesn't error-toast.
            if (sls.IsAvailable) sls.AddApp(appId);
            return new Result(true, null, null, 0, 0);
        }

        // Manifests are what make an anonymous download possible: the lua's keys decrypt the chunks and
        // the manifest says which chunks exist. Steam's depotcache holds them when a source shipped them;
        // otherwise they are pulled per depot from lua.tools' authenticated manifest endpoint (the same
        // one the Builds page uses — 120 requests/10 min, no daily quota).
        var info = await depotInfo.GetAsync(appId, ct);
        List<DepotSelection> selections = [];
        foreach (var depot in depots)
        {
            var known = info?.Depots.FirstOrDefault(d => d.Id == depot.Id);
            string? gid = depot.ManifestId ?? known?.PublicManifestId;
            string? path = FindManifest(steamRoot, appId, depot) ?? await FetchManifestAsync(appId, depot, gid, ct);
            if (path is null) continue;
            selections.Add(new DepotSelection(depot.Id, gid, path, depot.Size) { FromAppId = known?.FromAppId });
        }

        if (selections.Count == 0)
            return new Result(false,
                "No depot manifests are available for this app (neither in Steam's depotcache nor from " +
                "lua.tools). Sign in and try again, or add it from a source that ships manifests.", null, 0, 0);

        if (dryRun)
            return new Result(true, null, null, selections.Count, selections.Sum(s => s.Size));

        string displayName = name ?? appList.GetName(appId) ?? appId.ToString(CultureInfo.InvariantCulture);
        string installDirName = ExistingInstallDir(steamRoot, appId) ?? SanitizeFolderName(displayName);
        string outDir = Path.Combine(steamRoot, "steamapps", "common", installDirName);

        if (registerOnly)
        {
            if (!Directory.Exists(outDir))
                return new Result(false, "Nothing installed to register for this app.", outDir, 0, 0);
            long size = DirectorySize(outDir);
            PublishManifestsToSteam(selections);
            WriteAppManifest(steamRoot, appId, displayName, installDirName, selections, size);
            if (sls.IsAvailable) sls.AddApp(appId);
            vdf.WriteKeysForInstalledLuas();
            return new Result(true, null, outDir, selections.Count, size);
        }

        Directory.CreateDirectory(outDir);

        var keyMap = depots.Where(d => d.Key is { Length: > 0 } && selections.Any(s => s.DepotId == d.Id))
                           .ToDictionary(d => d.Id, d => d.Key!);
        string keysFile = DepotDownloaderService.WriteKeysFile(keyMap);

        // Also hand them to Steam itself, so its own install/reinstall of this app can decrypt.
        vdf.WriteDepotKeys(keyMap);
        PublishManifestsToSteam(selections);

        long bytes = 0;
        int done = 0;
        try
        {
            foreach (var sel in selections)
            {
                var relay = progress is null ? null : new Progress<double>(p =>
                    progress.Report((done + Math.Clamp(p, 0, 1)) / selections.Count));
                long owningApp = sel.FromAppId ?? appId;
                var run = await downloader.RunAsync(owningApp, sel, keysFile, outDir, validate: false, relay, ct);
                if (!run.Ok)
                    return new Result(false, $"Depot {sel.DepotId} failed: {run.Error}", outDir, done, bytes);
                done++;
            }
        }
        finally
        {
            try { File.Delete(keysFile); } catch { /* holds decryption keys; best effort is enough */ }
        }

        bytes = DirectorySize(outDir);
        WriteAppManifest(steamRoot, appId, displayName, installDirName, selections, bytes);

        // With the files installed, the only thing between the user and a PLAY button is Steam believing the
        // account owns the app. SLSsteam (the Linux loader) injects that licence from its AppIds list.
        if (sls.IsAvailable) sls.AddApp(appId);

        progress?.Report(1);
        return new Result(true, null, outDir, done, bytes);
    }

    /// <summary>Writes a fully-installed appmanifest for the app. Steam picks this up on the next start
    /// (it does not watch the folder) and lists the game as installed with no license involved.</summary>
    public static void WriteAppManifest(string steamRoot, long appId, string name, string installDir,
        IReadOnlyList<DepotSelection> depots, long sizeOnDisk)
    {
        string steamapps = Path.Combine(steamRoot, "steamapps");
        Directory.CreateDirectory(steamapps);

        // Shape copied from an appmanifest Steam itself wrote (Half-Life after a normal install): the depot
        // map is InstalledDepots with a manifest AND size per depot, and buildid is a small build number.
        // Our first version used MountedDepots and stuffed a manifest gid into buildid; Steam silently
        // deleted that file on the next scan, which is why the game kept reverting to "not installed"
        // (and a 0 B install offer).
        string now = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        sb.AppendLine("\"AppState\"");
        sb.AppendLine("{");
        void Line(string k, string v) => sb.AppendLine($"\t\"{k}\"\t\t\"{v}\"");
        Line("appid", appId.ToString(CultureInfo.InvariantCulture));
        Line("Universe", "1");
        Line("name", name);
        Line("StateFlags", "4"); // fully installed
        Line("installdir", installDir);
        Line("LastUpdated", now);
        Line("LastPlayed", "0");
        Line("SizeOnDisk", sizeOnDisk.ToString(CultureInfo.InvariantCulture));
        Line("StagingSize", "0");
        Line("buildid", "0");
        Line("LastOwner", "0");
        Line("DownloadType", "1");
        Line("UpdateResult", "0");
        Line("BytesToDownload", "0");
        Line("BytesDownloaded", "0");
        Line("BytesToStage", sizeOnDisk.ToString(CultureInfo.InvariantCulture));
        Line("BytesStaged", sizeOnDisk.ToString(CultureInfo.InvariantCulture));
        Line("TargetBuildID", "0");
        Line("AutoUpdateBehavior", "2"); // only update when launched
        Line("AllowOtherDownloadsWhileRunning", "0");
        Line("ScheduledAutoUpdate", "0");
        sb.AppendLine("\t\"InstalledDepots\"");
        sb.AppendLine("\t{");
        foreach (var d in depots)
        {
            sb.AppendLine($"\t\t\"{d.DepotId}\"");
            sb.AppendLine("\t\t{");
            sb.AppendLine($"\t\t\t\"manifest\"\t\t\"{d.ManifestId ?? "0"}\"");
            sb.AppendLine($"\t\t\t\"size\"\t\t\"{d.Size}\"");
            sb.AppendLine("\t\t}");
        }
        sb.AppendLine("\t}");
        sb.AppendLine("\t\"UserConfig\"");
        sb.AppendLine("\t{");
        sb.AppendLine("\t\t\"language\"\t\t\"english\"");
        sb.AppendLine("\t}");
        sb.AppendLine("\t\"MountedConfig\"");
        sb.AppendLine("\t{");
        sb.AppendLine("\t\t\"language\"\t\t\"english\"");
        sb.AppendLine("\t}");
        sb.AppendLine("}");

        File.WriteAllText(Path.Combine(steamapps, $"appmanifest_{appId}.acf"), sb.ToString());
    }

    private static List<LuaDepot> ParseLua(string path, long appId)
    {
        string text;
        try { text = File.ReadAllText(path); } catch { return []; }

        var pins = new Dictionary<long, (string Id, long Size)>();
        foreach (Match m in SetManifestIdRegex().Matches(text))
        {
            long id = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            long size = m.Groups[3].Success ? long.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : 0;
            pins[id] = (m.Groups[2].Value, size);
        }

        var depots = new List<LuaDepot>();
        foreach (Match m in AddAppIdRegex().Matches(text))
        {
            long id = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            // The app's own addappid is the app key, not a depot; downloading it is meaningless.
            if (id == appId) continue;
            pins.TryGetValue(id, out var pin);
            depots.Add(new LuaDepot(id, m.Groups[2].Success ? m.Groups[2].Value : null,
                pin.Id, pin.Size));
        }

        // A lua that only pins manifests (no addappid lines) still describes its depots.
        foreach (var (id, pin) in pins)
            if (depots.All(d => d.Id != id))
                depots.Add(new LuaDepot(id, null, pin.Id, pin.Size));

        return depots;
    }

    /// <summary>Fetch one depot's raw manifest from lua.tools and drop it into Steam's depotcache under
    /// the name Steam (and DepotDownloader) expect. Null when the depot has no known manifest id.</summary>
    private async Task<string?> FetchManifestAsync(long appId, LuaDepot depot, string? gid, CancellationToken ct)
    {
        if (gid is null || steam.DepotCacheDir is not { } cache) return null;
        try
        {
            var file = await api.DownloadDepotManifestAsync(depot.Id, gid, null, ct);
            Directory.CreateDirectory(cache);
            string target = Path.Combine(cache, $"{appId}_{depot.Id}_{gid}.manifest");
            File.Copy(file.FilePath, target, overwrite: true);
            try { File.Delete(file.FilePath); } catch { /* temp copy */ }
            return target;
        }
        catch { return null; }
    }

    /// <summary>Steam only recognises a manifest under its own name, <c>&lt;depot&gt;_&lt;gid&gt;.manifest</c>.
    /// LuaTools names its fetches with the owning app in front (<c>284160_284161_….manifest</c>), so Steam
    /// did not see the content manifest at all, decided every file was missing ("Files Missing" → it
    /// uninstalled the app on the next scan) and then offered a 0 byte install because it had no depot to
    /// size. Copying the same bytes to Steam's name is what lets it verify, size and repair the install.</summary>
    private void PublishManifestsToSteam(List<DepotSelection> selections)
    {
        if (steam.DepotCacheDir is not { } dir) return;
        try { Directory.CreateDirectory(dir); } catch { return; }

        foreach (var sel in selections)
        {
            if (sel.ManifestId is not { Length: > 0 } || sel.ManifestPath is not { Length: > 0 }) continue;
            string target = Path.Combine(dir, $"{sel.DepotId}_{sel.ManifestId}.manifest");
            try
            {
                if (!File.Exists(target)) File.Copy(sel.ManifestPath, target);
            }
            catch { /* read-only or locked depotcache must not fail an install that already worked */ }
        }
    }

    private string? FindManifest(string steamRoot, long appId, LuaDepot depot)
    {
        foreach (string? dir in new[] { steam.DepotCacheDir, steam.LegacyDepotCacheDir })
        {
            if (dir is null || !Directory.Exists(dir)) continue;
            if (depot.ManifestId is { Length: > 0 })
            {
                string pinned = Path.Combine(dir, $"{appId}_{depot.Id}_{depot.ManifestId}.manifest");
                if (File.Exists(pinned)) return pinned;
            }
            string pattern = $"{appId}_{depot.Id}_*.manifest";
            string? newest = Directory.GetFiles(dir, pattern)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (newest is not null) return newest;
        }
        return null;
    }

    private static string? ExistingInstallDir(string steamRoot, long appId)
    {
        string acf = Path.Combine(steamRoot, "steamapps", $"appmanifest_{appId}.acf");
        if (!File.Exists(acf)) return null;
        try
        {
            var m = Regex.Match(File.ReadAllText(acf), "\"installdir\"\\s+\"([^\"]+)\"");
            return m.Success ? m.Groups[1].Value : null;
        }
        catch { return null; }
    }

    private static string SanitizeFolderName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return cleaned.Length == 0 ? "LuaToolsGame" : cleaned;
    }

    private static long DirectorySize(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });
        }
        catch { return 0; }
    }
}
