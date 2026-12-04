using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace LuaToolsGui.Services;

/// <summary>
/// SLSsteam is the Linux equivalent of the Windows loader: an <c>LD_AUDIT</c> shim in front of
/// <c>steamclient.so</c> that injects the licenses its config lists. That is what makes Steam treat an app
/// as owned — showing PLAY (when the files are installed) or INSTALL (when they aren't) instead of
/// PURCHASE. LuaTools on Windows gets the same effect from its lua being read by the loader; on Linux the
/// lua is inert, so the appid is registered with SLSsteam instead.
/// </summary>
public sealed partial class SlsSteamService
{
    /// <summary>Where <c>setup.sh</c> drops <c>SLSsteam.so</c> (<c>~/.local/share/SLSsteam</c>).</summary>
    public static string LibraryDir
    {
        get
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string data = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } d
                ? d
                : Path.Combine(home, ".local", "share");
            return Path.Combine(data, "SLSsteam");
        }
    }

    public static string SoPath => Path.Combine(LibraryDir, "SLSsteam.so");

    /// <summary>True when the shared library is on disk (installed), even if config is missing.</summary>
    public bool IsLibraryInstalled => File.Exists(SoPath);

    /// <summary>SLSsteam's user config, or null when it isn't present (then there is no loader config and
    /// Steam will keep showing PURCHASE no matter what we do).</summary>
    public static string? ConfigPath
    {
        get
        {
            string path = ConfigFilePath;
            return File.Exists(path) ? path : null;
        }
    }

    private static string ConfigDir
    {
        get
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } c
                ? c
                : Path.Combine(home, ".config");
            return Path.Combine(xdg, "SLSsteam");
        }
    }

    private static string ConfigFilePath => Path.Combine(ConfigDir, "config.yaml");

    /// <summary>
    /// slsteam-moon's managed app list. Unlike <c>config.yaml</c>'s <c>AdditionalApps</c> (which moon
    /// keeps only for backward compatibility), entries here join the stplug-in union that
    /// <c>HotReload::publish</c> watches, so adding a game takes effect while Steam is running.
    /// </summary>
    public static string LuaAppIdsPath => Path.Combine(ConfigDir, "luaappids.yaml");

    /// <summary>Ready to license apps: shared library + config both present.</summary>
    public bool IsAvailable => IsLibraryInstalled && ConfigPath is not null;

    /// <summary>
    /// True when a running Steam client has our <c>LD_AUDIT</c> shim in its environment (or mapped).
    /// False when Steam is up without the shim — config writes do nothing until Steam is restarted
    /// with <c>LD_AUDIT</c> (LuaTools → Restart Steam). False also when Steam isn't running.
    /// </summary>
    public static bool IsLoadedInRunningSteam()
    {
        if (Platform.IsWindows) return false;
        if (!File.Exists(SoPath)) return false;

        var procs = Process.GetProcessesByName("steam");
        try
        {
            foreach (var proc in procs)
            {
                try
                {
                    string environPath = $"/proc/{proc.Id}/environ";
                    if (File.Exists(environPath))
                    {
                        // /proc/*/environ is NUL-separated KEY=VALUE entries.
                        string environ = File.ReadAllText(environPath, Encoding.UTF8);
                        foreach (string entry in environ.Split('\0'))
                        {
                            if (!entry.StartsWith("LD_AUDIT=", StringComparison.Ordinal)) continue;
                            string value = entry["LD_AUDIT=".Length..];
                            if (value.Split(':').Any(p =>
                                    p.Contains("SLSsteam", StringComparison.OrdinalIgnoreCase)
                                    || p.Contains("slsteam", StringComparison.OrdinalIgnoreCase)))
                                return true;
                        }
                    }

                    // Fallback: the .so may still be mapped even if environ is unreadable.
                    string mapsPath = $"/proc/{proc.Id}/maps";
                    if (File.Exists(mapsPath))
                    {
                        foreach (string line in File.ReadLines(mapsPath))
                        {
                            if (line.Contains("SLSsteam", StringComparison.OrdinalIgnoreCase)
                                || line.Contains("slsteam", StringComparison.OrdinalIgnoreCase))
                                return true;
                        }
                    }
                }
                catch { /* access denied / race: try the next steam pid */ }
            }

            return false;
        }
        finally
        {
            foreach (var p in procs) p.Dispose();
        }
    }

    /// <summary>
    /// Steam is running but the license shim is not loaded — games stay unowned until a restart
    /// that injects <c>LD_AUDIT</c>.
    /// </summary>
    public static bool NeedsSteamRestartForLicenses =>
        !Platform.IsWindows
        && File.Exists(SoPath)
        && SteamService.IsSteamRunning()
        && !IsLoadedInRunningSteam();

    /// <summary>
    /// Ensure <c>config.yaml</c> is the full AceSLS template (not our old stub). Preserves any
    /// <c>AdditionalApps</c> already licensed. Sets <c>NotifyInit: no</c> so Steam start isn't noisy.
    /// </summary>
    public void EnsureDefaultConfig()
    {
        string path = ConfigFilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        string? existing = File.Exists(path) ? File.ReadAllText(path) : null;
        bool needsFull = existing is null
            || existing.Contains("Written by LuaTools", StringComparison.Ordinal)
            || !existing.Contains("DisableFamilyShareLock:", StringComparison.Ordinal)
            || !existing.Contains("MaxSchemaTries:", StringComparison.Ordinal);
        if (!needsFull) return;

        var apps = existing is null
            ? []
            : AppIdEntry().Matches(existing)
                .Select(m => m.Groups[1].Value)
                .Distinct()
                .ToList();

        string appsBlock = apps.Count == 0
            ? ""
            : string.Concat(apps.Select(id => $"\n  - {id}"));

        // Official AceSLS res/config.yaml, with NotifyInit off and AdditionalApps preserved.
        File.WriteAllText(path,
            $$"""
            # AceSLS/SLSsteam config (managed by LuaTools). AceSLS licenses AdditionalApps; slsteam-moon
            # also hot-reloads stplug-in and luaappids.yaml while Steam runs.

            DisableFamilyShareLock: no
            UseWhitelist: no
            AppIds:
            AdditionalApps:{{appsBlock}}
            DlcData:
            AppTokens:
            CDKeys:
            FakeOffline:
            FakeAppIds:
            ManifestIds:
            DepotBlacklist:
            IdleStatus:
              AppId: 0
              Title: ""
            GameTitles:
            SubscriptionTimestamps:
            DenuvoGames:
            SteamIdOverride:
            MaxSchemaTries: 10
            LaunchOptions:
            SafeMode: no
            WarnHashMissmatch: no
            NotifyInit: no
            API: no
            Plugins: no
            DisableCloud: yes
            DisableUpdates: yes
            FakeName: ""
            FakeEmail: ""
            FakeWalletBalance: 0
            LogLevels: 0xff
            DumpClientInterfaces: no
            ExtendedLogging: no
            """);
    }

    /// <summary>
    /// True when the loaded shim is <c>slsteam-moon</c> rather than vanilla SLSsteam. Moon reads
    /// <c>config/stplug-in/*.lua</c> itself and adds the missing half of the stack (depots/PICS appinfo,
    /// package-0 surfacing, manifest pins, depot keys), so Steam can size and download an unowned app on its
    /// own. Vanilla SLSsteam only injects ownership, which is why Steam plans a 0 byte install and later trims
    /// the install down to whatever single depot it happens to know.
    /// </summary>
    public static bool MoonLoaderInstalled
    {
        get
        {
            // Detection streams the whole ~24 MB shim, and AddApp now asks on every license sync.
            // Cache the answer against the installed binary's length/mtime so a normal run pays for
            // it once; Reinstall replaces the file and naturally invalidates the cache.
            try
            {
                var info = new FileInfo(SoPath);
                if (info.Exists)
                {
                    lock (MoonCacheGate)
                    {
                        if (_moonCacheValid
                            && _moonCacheLength == info.Length
                            && _moonCacheWriteUtc == info.LastWriteTimeUtc)
                            return _moonCacheValue;
                    }
                }

                bool value = DetectMoon();
                if (info.Exists)
                {
                    lock (MoonCacheGate)
                    {
                        _moonCacheValid = true;
                        _moonCacheValue = value;
                        _moonCacheLength = info.Length;
                        _moonCacheWriteUtc = info.LastWriteTimeUtc;
                    }
                }
                return value;
            }
            catch { /* detection is a nicety, never a startup risk */ }
            return false;
        }
    }

    private static readonly object MoonCacheGate = new();
    private static bool _moonCacheValid;
    private static bool _moonCacheValue;
    private static long _moonCacheLength;
    private static DateTime _moonCacheWriteUtc;

    private static bool DetectMoon()
    {
        try
        {
            var candidates = new List<string>();
            string? audit = Environment.GetEnvironmentVariable("LD_AUDIT");
            if (!string.IsNullOrWhiteSpace(audit)) candidates.AddRange(audit.Split(':'));

            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (string dir in new[]
                     {
                         Path.Combine(home, ".local", "share", "SLSsteam"),
                         Path.Combine(home, ".local", "share", "slsteam-moon"),
                         "/usr/lib/slsteam", "/usr/local/lib/slsteam",
                     })
            {
                if (Directory.Exists(dir)) candidates.AddRange(Directory.EnumerateFiles(dir, "*.so*"));
            }

            foreach (string path in candidates)
            {
                string name = Path.GetFileName(path);
                if (name.Contains("moon", StringComparison.OrdinalIgnoreCase)) return true;
                try
                {
                    if (FileContains(path, "slsteam-moon")) return true;
                }
                catch { /* unreadable binary: just not evidence of moon */ }
            }
        }
        catch { /* detection is a nicety, never a startup risk */ }
        return false;
    }

    /// <summary>
    /// Streams <paramref name="path"/> looking for an ASCII marker. Moon's build embeds
    /// <c>slsteam-moon</c> well past the first few megabytes (v3.0 has it at ~12 MB), so reading a
    /// fixed-size head misses it and the loader looks like vanilla AceSLS.
    /// </summary>
    private static bool FileContains(string path, string marker)
    {
        const int chunkSize = 1 << 20;
        byte[] buffer = new byte[chunkSize + marker.Length - 1];
        using var fs = File.OpenRead(path);

        int carry = 0;
        while (true)
        {
            int read = fs.Read(buffer, carry, chunkSize);
            if (read == 0) return false;

            int total = carry + read;
            if (Encoding.ASCII.GetString(buffer, 0, total)
                .Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;

            // Keep the tail so a marker split across two chunks is still found.
            carry = Math.Min(marker.Length - 1, total);
            Buffer.BlockCopy(buffer, total - carry, buffer, 0, carry);
        }
    }

    /// <summary>Pristine copy of the user's config, taken before LuaTools' first write. Reversible by hand:
    /// copy it back over <c>config.yaml</c>. Only created once, so later edits can't overwrite the original
    /// state with an already-modified file.</summary>
    public static string BackupPath => (ConfigPath ?? "") + ".luatools.bak";

    private static void EnsureBackup(string configPath)
    {
        string backup = configPath + ".luatools.bak";
        if (!File.Exists(backup)) File.Copy(configPath, backup);
    }

    /// <summary>Restores the config from the backup taken before the first edit (no-op without one).</summary>
    public (bool Ok, string? Error) RestoreBackup()
    {
        if (ConfigPath is not { } path) return (false, "SLSsteam is not installed");
        string backup = path + ".luatools.bak";
        if (!File.Exists(backup)) return (false, "No backup to restore");
        try
        {
            File.Copy(backup, path, overwrite: true);
            // The pristine config has no LuaTools entries; mirror that in moon's managed list too.
            PruneManagedApps([]);
            return (true, null);
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    // The real key sits at column 0; the file also contains commented examples ("#AppIds:") higher up, which
    // an unanchored replace would hit first and silently break the YAML.
    //
    // It is AdditionalApps, not AppIds: AppIds only filters which of the account's existing licences are
    // honoured, while AdditionalApps is the list SLSsteam actually INJECTS licences for. Writing an app to
    // AppIds alone leaves Steam saying PURCHASE — measured live against app 70.
    [GeneratedRegex(@"(?m)^AdditionalApps:[ \t]*$")]
    private static partial Regex AppIdsKey();

    [GeneratedRegex(@"(?m)^[ \t]*-[ \t]*(\d+)[ \t]*$")]
    private static partial Regex AppIdEntry();

    /// <summary>
    /// Licenses an app for both loaders. AceSLS reads <c>config.yaml</c>'s <c>AdditionalApps</c>;
    /// slsteam-moon reads <c>luaappids.yaml</c> as a managed source and hot-reloads it (plus stplug-in)
    /// while Steam is running. Idempotent.
    /// </summary>
    public (bool Ok, string? Error) AddApp(long appId)
    {
        if (ConfigPath is not { } path) return (false, "SLSsteam is not installed");
        try
        {
            string text = File.ReadAllText(path);
            if (!ContainsAppId(text, appId))
            {
                var key = AppIdsKey().Match(text);
                if (!key.Success) return (false, "AppIds is not a plain key in SLSsteam's config");

                EnsureBackup(path);
                text = text.Insert(key.Index + key.Length, $"\n  - {appId}");
                File.WriteAllText(path, text);
            }

            // AceSLS ignores luaappids.yaml, while moon hot-reloads it. Always keep it in sync so a
            // moon-detection miss cannot silently disable live licensing updates.
            AddManagedAppId(appId);
            return (true, null);
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    /// <summary>Removes the app's entry from both lists (used when its lua/installation goes away).</summary>
    public (bool Ok, string? Error) RemoveApp(long appId)
    {
        if (ConfigPath is not { } path) return (false, "SLSsteam is not installed");
        try
        {
            RemoveAppIdFrom(path, appId);
            RemoveAppIdFrom(LuaAppIdsPath, appId);
            var managed = ReadManagedState();
            if (managed.Remove(appId)) WriteManagedState(managed);
            ForgetDlcAndMaybeParent(appId);
            return (true, null);
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    /// <summary>
    /// License a DLC unlock for moon's live DLC hooks. A bare <c>&lt;dlcId&gt;.lua</c> alone is not
    /// enough: moon only marks DLC available via <c>isAddedAppDlcId</c>, which is fed by
    /// <c>DlcData</c> entries whose <b>map key is itself a managed source</b>.
    /// </summary>
    /// <remarks>
    /// Do <b>not</b> list the real base game in <c>AdditionalApps</c>/<c>luaappids.yaml</c> just to
    /// authorize DLC. For an already-owned game (Forts, etc.) that makes moon treat the base as an
    /// AddedApp, which has rewritten installs down to only the DLC depot. Instead key
    /// <c>DlcData</c> under the DLC app id (which is already managed via its stplug-in lua) so
    /// <c>selectConfiguredDlcIds</c> accepts it, and leave the real parent untouched.
    /// </remarks>
    public (bool Ok, string? Error) AddManagedDlc(long parentAppId, long dlcAppId, string? dlcName)
    {
        if (parentAppId <= 0 || dlcAppId <= 0)
            return (false, "Invalid DLC parent/app id");
        if (ConfigPath is null) return (false, "SLSsteam is not installed");

        var (ok, error) = AddApp(dlcAppId);
        if (!ok) return (ok, error);

        try
        {
            // Self-keyed DlcData: the DLC lua makes dlcAppId managed, which satisfies moon's
            // "DlcData parent must be managed" filter without owning/managing the real base game.
            UpsertDlcData(dlcAppId, dlcAppId,
                string.IsNullOrWhiteSpace(dlcName) ? dlcAppId.ToString() : dlcName!);
            RememberDlcParent(dlcAppId, parentAppId);
            // Drop any earlier mistaken listing of the real parent (pre-fix path).
            UnlistMistakenDlcParent(parentAppId);
            return (true, null);
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    /// <summary>
    /// True when <paramref name="appId"/> is already under the file's <c>AdditionalApps:</c> block.
    /// Scoping matters: an unanchored match would also hit ids under FakeAppIds/DepotBlacklist/etc.
    /// </summary>
    private static bool ContainsAppId(string text, long appId)
    {
        var key = AppIdsKey().Match(text);
        if (!key.Success) return false;

        string rest = text[(key.Index + key.Length)..];
        var next = Regex.Match(rest, @"(?m)^[^\s#].*$");
        string block = next.Success ? rest[..next.Index] : rest;
        return AppIdEntry().Matches(block).Any(m => m.Groups[1].Value == appId.ToString());
    }

    /// <summary>Append to <c>luaappids.yaml</c> (and track in .luatools) — moon hot-reloads live.</summary>
    private void AddManagedAppId(long appId) =>
        EnsureListedAppId(appId, trackAsLuaToolsManaged: true);

    /// <summary>
    /// Put <paramref name="appId"/> in AceSLS <c>AdditionalApps</c> and moon's <c>luaappids.yaml</c>.
    /// When <paramref name="trackAsLuaToolsManaged"/> is false, skip <c>.luatools</c> so prune will not
    /// remove a DLC parent that has no stplug-in lua of its own.
    /// </summary>
    private void EnsureListedAppId(long appId, bool trackAsLuaToolsManaged)
    {
        if (ConfigPath is { } path)
        {
            string text = File.ReadAllText(path);
            if (!ContainsAppId(text, appId))
            {
                var key = AppIdsKey().Match(text);
                if (key.Success)
                {
                    EnsureBackup(path);
                    WriteAtomic(path, text.Insert(key.Index + key.Length, $"\n  - {appId}"));
                }
            }
        }

        string luaPath = LuaAppIdsPath;
        string luaText = File.Exists(luaPath) ? File.ReadAllText(luaPath) : "";
        if (!ContainsAppId(luaText, appId))
        {
            if (string.IsNullOrWhiteSpace(luaText))
                luaText = "AdditionalApps:\n";

            var key = AppIdsKey().Match(luaText);
            if (key.Success)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(luaPath)!);
                WriteAtomic(luaPath, luaText.Insert(key.Index + key.Length, $"\n  - {appId}"));
            }
        }

        if (trackAsLuaToolsManaged) AddManagedState(appId);
    }

    /// <summary>
    /// Ids LuaTools itself put in <c>luaappids.yaml</c>. Kept separately so pruning a removed lua never
    /// deletes an entry the user or the store-page plugin authored by hand.
    /// </summary>
    private static string ManagedStatePath => LuaAppIdsPath + ".luatools";

    /// <summary>DLC appid → parent appid, so prune can drop <c>DlcData</c> and orphan parents.</summary>
    private static string DlcParentsPath => LuaAppIdsPath + ".dlcparents";

    private static void AddManagedState(long appId)
    {
        var ids = ReadManagedState();
        if (!ids.Add(appId)) return;
        WriteManagedState(ids);
    }

    private static HashSet<long> ReadManagedState()
    {
        try
        {
            if (!File.Exists(ManagedStatePath)) return [];
            return File.ReadAllLines(ManagedStatePath)
                .Select(line => long.TryParse(line.Trim(), out long id) ? id : 0)
                .Where(id => id > 0)
                .ToHashSet();
        }
        catch { return []; }
    }

    private static void WriteManagedState(HashSet<long> ids)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ManagedStatePath)!);
        WriteAtomic(ManagedStatePath,
            ids.Count == 0 ? "" : string.Join('\n', ids.Order()) + "\n");
    }

    private static Dictionary<long, long> ReadDlcParents()
    {
        try
        {
            if (!File.Exists(DlcParentsPath)) return [];
            var map = new Dictionary<long, long>();
            foreach (string line in File.ReadAllLines(DlcParentsPath))
            {
                string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length >= 2
                    && long.TryParse(parts[0], out long dlc)
                    && long.TryParse(parts[1], out long parent)
                    && dlc > 0 && parent > 0)
                    map[dlc] = parent;
            }
            return map;
        }
        catch { return []; }
    }

    private static void WriteDlcParents(Dictionary<long, long> map)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DlcParentsPath)!);
        WriteAtomic(DlcParentsPath,
            map.Count == 0 ? "" :
            string.Join('\n', map.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key} {kv.Value}")) + "\n");
    }

    private static void RememberDlcParent(long dlcAppId, long parentAppId)
    {
        var map = ReadDlcParents();
        if (map.TryGetValue(dlcAppId, out long existing) && existing == parentAppId) return;
        map[dlcAppId] = parentAppId;
        WriteDlcParents(map);
    }

    private void ForgetDlcAndMaybeParent(long dlcAppId)
    {
        var map = ReadDlcParents();
        if (!map.Remove(dlcAppId, out long realParent))
        {
            // Still clear a self-keyed DlcData row if one was left behind.
            RemoveDlcDataEntry(dlcAppId, dlcAppId);
            return;
        }
        // DlcData is self-keyed under the DLC id (see AddManagedDlc). Also clear any legacy
        // entry that was written under the real parent before that fix.
        RemoveDlcDataEntry(dlcAppId, dlcAppId);
        if (realParent > 0) RemoveDlcDataEntry(realParent, dlcAppId);
        WriteDlcParents(map);
        if (realParent > 0 && !map.Values.Contains(realParent))
            UnlistMistakenDlcParent(realParent);
    }

    /// <summary>
    /// Remove a real base game we may have listed only to authorize DLC. Never touches ids that
    /// still have a stplug-in lua (.luatools-tracked).
    /// </summary>
    private void UnlistMistakenDlcParent(long parentAppId)
    {
        if (parentAppId <= 0) return;
        if (ReadManagedState().Contains(parentAppId)) return;
        if (ReadDlcParents().Values.Contains(parentAppId)) return;
        if (ConfigPath is { } path) RemoveAppIdFrom(path, parentAppId);
        RemoveAppIdFrom(LuaAppIdsPath, parentAppId);
        // Legacy DlcData block under the real parent (entire parent key).
        RemoveDlcDataParentBlock(parentAppId);
    }

    private void RemoveDlcDataParentBlock(long parentAppId)
    {
        if (ConfigPath is not { } path || !File.Exists(path)) return;
        string text = File.ReadAllText(path);
        var key = DlcDataKey().Match(text);
        if (!key.Success) return;

        int blockStart = key.Index + key.Length;
        string rest = text[blockStart..];
        var nextTop = Regex.Match(rest, @"(?m)^[^\s#].*$");
        int blockEnd = blockStart + (nextTop.Success ? nextTop.Index : rest.Length);
        string block = text[blockStart..blockEnd];

        var parentMatch = Regex.Match(block, $@"(?m)^[ \t]*{parentAppId}:[ \t]*\r?\n(?:[ \t]+[^\r\n]*\r?\n)*");
        if (!parentMatch.Success) return;

        block = block.Remove(parentMatch.Index, parentMatch.Length);
        if (!block.EndsWith('\n') && block.Length > 0) block += "\n";
        EnsureBackup(path);
        WriteAtomic(path, text[..blockStart] + block + text[blockEnd..]);
    }

    [GeneratedRegex(@"(?m)^DlcData:[ \t]*$")]
    private static partial Regex DlcDataKey();

    /// <summary>
    /// Insert/update <c>DlcData:&lt;parent&gt;:&lt;dlc&gt;: "name"</c> in config.yaml. Moon reloads this
    /// on the config FileWatcher and feeds it into <c>setConfiguredAppDlcIds</c>.
    /// </summary>
    private void UpsertDlcData(long parentAppId, long dlcAppId, string dlcName)
    {
        if (ConfigPath is not { } path) return;
        string text = File.ReadAllText(path);
        var key = DlcDataKey().Match(text);
        if (!key.Success) return;

        string safeName = dlcName.Replace("\"", "'", StringComparison.Ordinal);
        string entryLine = $"    {dlcAppId}: \"{safeName}\"";
        string parentHeader = $"  {parentAppId}:";

        int blockStart = key.Index + key.Length;
        string rest = text[blockStart..];
        var nextTop = Regex.Match(rest, @"(?m)^[^\s#].*$");
        int blockEnd = blockStart + (nextTop.Success ? nextTop.Index : rest.Length);
        string block = text[blockStart..blockEnd];

        var parentMatch = Regex.Match(block, $@"(?m)^[ \t]*{parentAppId}:[ \t]*$");
        if (!parentMatch.Success)
        {
            string insert = $"\n{parentHeader}\n{entryLine}";
            block += insert;
        }
        else
        {
            int parentBodyStart = parentMatch.Index + parentMatch.Length;
            string afterParent = block[parentBodyStart..];
            var nextParent = Regex.Match(afterParent, @"(?m)^[ \t]*\d+:[ \t]*$");
            int parentBodyEnd = parentBodyStart + (nextParent.Success ? nextParent.Index : afterParent.Length);
            string parentBody = block[parentBodyStart..parentBodyEnd];

            if (Regex.IsMatch(parentBody, $@"(?m)^[ \t]*{dlcAppId}:[ \t]*"))
            {
                parentBody = Regex.Replace(parentBody,
                    $@"(?m)^[ \t]*{dlcAppId}:[ \t]*.*$",
                    entryLine);
            }
            else
            {
                parentBody = "\n" + entryLine + parentBody;
            }
            block = block[..parentBodyStart] + parentBody + block[parentBodyEnd..];
        }

        if (!block.EndsWith('\n')) block += "\n";

        EnsureBackup(path);
        WriteAtomic(path, text[..blockStart] + block + text[blockEnd..]);
    }

    private void RemoveDlcDataEntry(long parentAppId, long dlcAppId)
    {
        if (ConfigPath is not { } path || !File.Exists(path)) return;
        string text = File.ReadAllText(path);
        var key = DlcDataKey().Match(text);
        if (!key.Success) return;

        int blockStart = key.Index + key.Length;
        string rest = text[blockStart..];
        var nextTop = Regex.Match(rest, @"(?m)^[^\s#].*$");
        int blockEnd = blockStart + (nextTop.Success ? nextTop.Index : rest.Length);
        string block = text[blockStart..blockEnd];

        var parentMatch = Regex.Match(block, $@"(?m)^[ \t]*{parentAppId}:[ \t]*$");
        if (!parentMatch.Success) return;

        int parentBodyStart = parentMatch.Index + parentMatch.Length;
        string afterParent = block[parentBodyStart..];
        var nextParent = Regex.Match(afterParent, @"(?m)^[ \t]*\d+:[ \t]*$");
        int parentBodyEnd = parentBodyStart + (nextParent.Success ? nextParent.Index : afterParent.Length);
        string parentBody = block[parentBodyStart..parentBodyEnd];
        string updatedBody = Regex.Replace(parentBody, $@"(?m)^[ \t]*{dlcAppId}:[ \t]*.*(?:\r?\n|$)", "");
        if (updatedBody == parentBody) return;

        bool parentEmpty = string.IsNullOrWhiteSpace(updatedBody);
        if (parentEmpty)
            block = block[..parentMatch.Index] + block[parentBodyEnd..];
        else
            block = block[..parentBodyStart] + updatedBody + block[parentBodyEnd..];

        EnsureBackup(path);
        WriteAtomic(path, text[..blockStart] + block + text[blockEnd..]);
    }

    /// <summary>
    /// Drop LuaTools-added ids whose lua has disappeared from stplug-in. Without this, writing to the
    /// managed list would keep removed games licensed (moon would keep hot-adding them from the file).
    /// </summary>
    public void PruneManagedApps(IEnumerable<long> liveAppIds)
    {
        try
        {
            var live = liveAppIds.ToHashSet();
            var managed = ReadManagedState();
            var stale = managed.Where(id => !live.Contains(id)).ToList();
            foreach (long id in stale)
            {
                RemoveAppIdFrom(LuaAppIdsPath, id);
                if (ConfigPath is { } path) RemoveAppIdFrom(path, id);
                managed.Remove(id);
                ForgetDlcAndMaybeParent(id);
            }
            if (stale.Count > 0) WriteManagedState(managed);

            // Drop DlcData / mistaken real-parent listings once the DLC lua is gone.
            var beforeParents = ReadDlcParents();
            var realParentsBefore = beforeParents.Values.ToHashSet();
            foreach (long dlc in beforeParents.Keys.Where(id => !live.Contains(id)).ToList())
                ForgetDlcAndMaybeParent(dlc);

            foreach (long parent in realParentsBefore)
                UnlistMistakenDlcParent(parent);
        }
        catch { /* best effort: a stale licence is better than a failed sync */ }
    }

    private static void RemoveAppIdFrom(string path, long appId)
    {
        if (!File.Exists(path)) return;
        string text = File.ReadAllText(path);

        var key = AppIdsKey().Match(text);
        if (!key.Success) return;

        int start = key.Index + key.Length;
        string rest = text[start..];
        var next = Regex.Match(rest, @"(?m)^[^\s#].*$");
        int end = start + (next.Success ? next.Index : rest.Length);
        string block = text[start..end];

        // Scoped to the AdditionalApps block: the same id may legitimately live under FakeAppIds etc.
        string updatedBlock = Regex.Replace(block, $@"(?m)^[ \t]*-[ \t]*{appId}[ \t]*(?:\r?\n|$)", "");
        if (updatedBlock == block) return;

        EnsureBackup(path);
        WriteAtomic(path, text[..start] + updatedBlock + text[end..]);
    }

    /// <summary>Write via rename so a watcher never sees a half-written YAML document.</summary>
    private static void WriteAtomic(string path, string text)
    {
        string tmp = path + ".luatools.tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }
}
