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
    /// <summary>SLSsteam's user config, or null when SLSsteam isn't installed (then there is no loader and
    /// Steam will keep showing PURCHASE no matter what we do).</summary>
    public static string? ConfigPath
    {
        get
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } c
                ? c
                : Path.Combine(home, ".config");
            string path = Path.Combine(xdg, "SLSsteam", "config.yaml");
            return File.Exists(path) ? path : null;
        }
    }

    public bool IsAvailable => ConfigPath is not null;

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
