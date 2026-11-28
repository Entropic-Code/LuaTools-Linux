using System.IO;
using System.Linq;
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

    private static string ConfigFilePath
    {
        get
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } c
                ? c
                : Path.Combine(home, ".config");
            return Path.Combine(xdg, "SLSsteam", "config.yaml");
        }
    }

    /// <summary>Ready to license apps: shared library + config both present.</summary>
    public bool IsAvailable => IsLibraryInstalled && ConfigPath is not null;

    /// <summary>Write a minimal config.yaml if one is missing, so AdditionalApps edits have somewhere to go.</summary>
    public void EnsureDefaultConfig()
    {
        string path = ConfigFilePath;
        if (File.Exists(path)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path,
            """
            # Written by LuaTools. AdditionalApps is the list SLSsteam injects licences for.
            AppIds:

            AdditionalApps:

            DisableCloud: yes
            DisableUpdates: yes
            NotifyInit: yes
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
                        using var fs = File.OpenRead(path);
                        var buffer = new byte[Math.Min(4 * 1024 * 1024, (int)Math.Min(int.MaxValue, fs.Length))];
                        int read = fs.Read(buffer, 0, buffer.Length);
                        if (System.Text.Encoding.ASCII.GetString(buffer, 0, read)
                            .Contains("slsteam-moon", StringComparison.OrdinalIgnoreCase)) return true;
                    }
                    catch { /* unreadable binary: just not evidence of moon */ }
                }
            }
            catch { /* detection is a nicety, never a startup risk */ }
            return false;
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
        try { File.Copy(backup, path, overwrite: true); return (true, null); }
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

    /// <summary>Adds the app under <c>AdditionalApps</c> so SLSsteam injects a license for it on the next
    /// Steam start. Idempotent.</summary>
    public (bool Ok, string? Error) AddApp(long appId)
    {
        if (ConfigPath is not { } path) return (false, "SLSsteam is not installed");
        try
        {
            string text = File.ReadAllText(path);
            if (AppIdEntry().Matches(text).Any(m => m.Groups[1].Value == appId.ToString()))
                return (true, null);

            var key = AppIdsKey().Match(text);
            if (!key.Success) return (false, "AppIds is not a plain key in SLSsteam's config");

            EnsureBackup(path);
            text = text.Insert(key.Index + key.Length, $"\n  - {appId}");
            File.WriteAllText(path, text);
            return (true, null);
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    /// <summary>Removes the app's entry again (used when its lua/installation goes away).</summary>
    public (bool Ok, string? Error) RemoveApp(long appId)
    {
        if (ConfigPath is not { } path) return (false, "SLSsteam is not installed");
        try
        {
            string text = File.ReadAllText(path);
            string updated = Regex.Replace(text, $@"(?m)^[ \t]*-[ \t]*{appId}[ \t]*\r?\n", "");
            if (updated == text) return (true, null);
            EnsureBackup(path);
            File.WriteAllText(path, updated);
            return (true, null);
        }
        catch (Exception ex) { return (false, ex.Message); }
    }
}
