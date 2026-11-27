using System.IO;

namespace LuaToolsGui.Services;

/// <summary>
/// Appends startup phases and fatal errors to ~/.config/LuaToolsGui/startup.log. A launch from the
/// desktop menu has no terminal, so without this a stall or a crash is completely silent ("clicking
/// the icon does nothing").
/// </summary>
internal static class StartupLog
{
    private const long MaxBytes = 256 * 1024;

    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "LuaToolsGui", "startup.log");

    internal static void Write(string line)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            var info = new FileInfo(LogPath);
            if (info.Exists && info.Length > MaxBytes) File.Delete(LogPath);
            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {line}{Environment.NewLine}");
        }
        catch { /* logging must never be the reason a launch fails */ }
    }
}
