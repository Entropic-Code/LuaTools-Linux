using System.IO;
using System.Linq;
using System.Text;

namespace LuaToolsGui.Services;

/// <summary>
/// Writes depot decryption keys into Steam's own <c>config/config.vdf</c> (the
/// <c>InstallConfigStore/Software/Valve/Steam/depots</c> block), which is where a normal Steam client keeps
/// them for the games it owns. That is what makes Steam itself able to install an injected app: with the
/// key present, Steam's download decrypts chunks instead of stopping with
/// <c>Missing decryption key</c> (content_log state 0x40a), which is what happens when the key only exists
/// in a lua file that real Steam never reads.
/// </summary>
public sealed partial class SteamConfigVdfService(SteamService steam)
{
    [System.Text.RegularExpressions.GeneratedRegex(
        @"addappid\(\s*(\d+)\s*,\s*\d+\s*,\s*""([0-9a-fA-F]{64})""\s*\)")]
    private static partial System.Text.RegularExpressions.Regex LuaKeyRegex();

    /// <summary>Every keyed depot of every lua in the Steam root, written in one go. Used before starting
    /// Steam, when the config file is safe to edit (Steam rewrites it on exit).</summary>
    public int WriteKeysForInstalledLuas()
    {
        if (steam.EffectivePath is not { } root) return 0;
        string dir = Path.Combine(root, "config", "stplug-in");
        if (!Directory.Exists(dir)) return 0;

        var keys = new Dictionary<long, string>();
        foreach (string lua in Directory.EnumerateFiles(dir, "*.lua"))
        {
            try
            {
                foreach (System.Text.RegularExpressions.Match m in LuaKeyRegex().Matches(File.ReadAllText(lua)))
                    keys[long.Parse(m.Groups[1].Value)] = m.Groups[2].Value;
            }
            catch { /* one unreadable lua shouldn't block the rest */ }
        }
        return WriteDepotKeys(keys);
    }
    /// <summary>Pristine copy of config.vdf, taken before LuaTools' first write.</summary>
    public static string BackupPathFor(string steamRoot) =>
        Path.Combine(steamRoot, "config", "config.vdf.luatools.bak");

    /// <summary>Cheap structural check: braces balance, the depots key survived, and every block we added is
    /// present with its key. Not a full VDF parser — enough to catch a broken splice before Steam sees it.</summary>
    private static bool LooksValid(string text, List<string> additions)
    {
        int depth = 0;
        foreach (char c in text)
        {
            if (c == '{') depth++;
            else if (c == '}' && --depth < 0) return false;
        }
        if (depth != 0 || !text.Contains("\"depots\"")) return false;

        // additions are groups of four lines: id, {, DecryptionKey, }
        for (int i = 0; i + 3 < additions.Count; i += 4)
        {
            string id = additions[i].Trim();
            string key = additions[i + 2].Split('"').LastOrDefault(s => s.Length == 64);
            if (key is null) return false;
            int at = text.IndexOf(id, StringComparison.Ordinal);
            if (at < 0) return false;
            int window = Math.Min(200, text.Length - at);
            if (!text.Substring(at, window).Contains(key)) return false;
        }
        return true;
    }

    /// <summary>Steam rewrites config.vdf on exit, so this must run while Steam is closed (the app's
    /// restart-Steam path does that). Returns how many depots were added.</summary>
    public int WriteDepotKeys(IReadOnlyDictionary<long, string> keys)
    {
        if (steam.EffectivePath is not { } root) return 0;
        string path = Path.Combine(root, "config", "config.vdf");
        if (!File.Exists(path) || keys.Count == 0) return 0;

        string original = File.ReadAllText(path);
        var lines = new List<string>(File.ReadAllLines(path));
        int depotsLine = lines.FindIndex(l => l.Trim() == "\"depots\"");
        if (depotsLine < 0) return 0;

        int open = -1;
        for (int i = depotsLine + 1; i < lines.Count && i <= depotsLine + 3; i++)
            if (lines[i].Trim() == "{") { open = i; break; }
        if (open < 0) return 0;

        int depth = 0, close = -1;
        for (int i = open; i < lines.Count; i++)
        {
            depth += lines[i].Count(c => c == '{');
            depth -= lines[i].Count(c => c == '}');
            if (depth == 0) { close = i; break; }
        }
        if (close < 0) return 0;

        int tabs = lines[depotsLine].TakeWhile(c => c == '\t').Count();
        string entryIndent = new string('\t', tabs + 1);
        string blockText = string.Join("\n", lines.Skip(open + 1).Take(close - open - 1));

        var additions = new List<string>();
        foreach (var (depot, key) in keys)
        {
            if (blockText.Contains($"\"{depot}\"")) continue;
            additions.Add($"{entryIndent}\"{depot}\"");
            additions.Add($"{entryIndent}{{");
            additions.Add($"{entryIndent}\t\"DecryptionKey\"\t\t\"{key}\"");
            additions.Add($"{entryIndent}}}");
        }
        if (additions.Count == 0) return 0;

        string backup = BackupPathFor(root);
        if (!File.Exists(backup)) File.Copy(path, backup);

        lines.InsertRange(close, additions);
        string updated = string.Join(Environment.NewLine, lines) + Environment.NewLine;

        // A VDF that no longer balances (or lost the entries we just added) makes Steam discard the whole
        // file on start — network settings, installed-app cache, all of it. Validate before it lands and
        // roll back in memory if anything is off: the file on disk is never touched in that case.
        if (!LooksValid(updated, additions))
        {
            File.WriteAllText(path, original);
            return 0;
        }

        File.WriteAllText(path, updated, Encoding.UTF8);
        return additions.Count / 4;
    }
}
