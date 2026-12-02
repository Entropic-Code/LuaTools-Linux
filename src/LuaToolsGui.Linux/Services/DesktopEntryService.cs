using System.Diagnostics;
using System.IO;
using Avalonia.Platform;

namespace LuaToolsGui.Services;

/// <summary>
/// Writes LuaTools' own XDG desktop entry (menu entry + icon) on startup, so running the client
/// straight from a checkout or a build folder still gives it an application-menu presence. The
/// installer writes the same file; this only fills it in when it is missing or stale.
/// </summary>
public static class DesktopEntryService
{
    private const string Id = "luatools";

    /// <summary>Must match the window title/class the shell sees, or the launcher groups the icon wrongly.</summary>
    private const string WmClass = "LuaTools";

    public static void EnsureRegistered()
    {
        if (!OperatingSystem.IsLinux()) return;

        try
        {
            string exe = Environment.ProcessPath ?? "";
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return;

            // Launched as `dotnet LuaTools.dll`: the host alone would open an empty terminal window.
            string exec = $"\"{exe}\"";
            if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                && typeof(DesktopEntryService).Assembly.Location is { Length: > 0 } assembly)
                exec += $" \"{assembly}\"";

            // A framework-dependent build cannot start from a desktop launch: the apphost only probes
            // the system locations, so a per-user SDK (~/.dotnet) is invisible without DOTNET_ROOT.
            // Without this the menu entry exits silently with "You must install .NET to run this
            // application". The root is baked in because a .desktop Exec inherits no environment.
            exec = RuntimeEnvironmentPrefix() + exec;

            exec += " %u";

            // ~/.local/share on Linux (Honor XDG_DATA_HOME is not needed: the folder enum already does).
            string dataHome = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string appsDir = Path.Combine(dataHome, "applications");
            Directory.CreateDirectory(appsDir);

            string icon = InstallIcon(dataHome) ?? exe;

            string entry = Path.Combine(appsDir, Id + ".desktop");
            string content =
                $"""
                [Desktop Entry]
                Type=Application
                Version=1.0
                Name=LuaTools
                GenericName=Steam lua manager
                Comment=Steam lua and manifest manager
                Exec={exec}
                TryExec={exe}
                Icon={icon}
                Terminal=false
                StartupNotify=false
                Categories=Game;Utility;
                Keywords=steam;lua;manifest;depot;
                StartupWMClass={WmClass}
                MimeType=x-scheme-handler/luatools;
                """ + "\n";

            // Rewrite only when something changed, so every launch does not touch the menu.
            if (!File.Exists(entry) || File.ReadAllText(entry) != content)
            {
                File.WriteAllText(entry, content);
                Run("update-desktop-database", appsDir);
            }
        }
        catch
        {
            // Read-only or unusual data dir: the app still runs, it just has no menu entry.
        }
    }

    /// <summary>
    /// `env DOTNET_ROOT="…" ` for a framework-dependent build, or empty when the runtime is bundled.
    /// A desktop file (menu entry, URL handler, autostart) inherits no environment, so the root must
    /// be in Exec — otherwise session autostart dies with "You must install .NET…".
    /// </summary>
    internal static string RuntimeEnvironmentPrefix() =>
        RuntimeRoot() is { } root ? $"env DOTNET_ROOT=\"{root}\" " : "";

    /// <summary>
    /// The .NET root this process is running from, or null for a self-contained build (its runtime
    /// sits next to the executable, so it starts without DOTNET_ROOT).
    /// </summary>
    private static string? RuntimeRoot()
    {
        string? frameworkDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
        if (string.IsNullOrEmpty(frameworkDir)) return null;

        // .../shared/Microsoft.NETCore.App/8.0.x inside the app folder means the runtime is bundled.
        string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        if (frameworkDir.StartsWith(baseDir, StringComparison.Ordinal)) return null;

        string? fromEnvironment = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrEmpty(fromEnvironment) && File.Exists(Path.Combine(fromEnvironment, "dotnet")))
            return fromEnvironment;

        // frameworkDir → 8.0.x → Microsoft.NETCore.App → shared → the dotnet root
        string? root = new DirectoryInfo(frameworkDir).Parent?.Parent?.Parent?.FullName;
        return root is not null && File.Exists(Path.Combine(root, "dotnet")) ? root : null;
    }

    /// <summary>Copies the bundled 256×256 icon into the hicolor theme and returns its icon name.</summary>
    private static string? InstallIcon(string dataHome)
    {
        try
        {
            string dir = Path.Combine(dataHome, "icons", "hicolor", "256x256", "apps");
            Directory.CreateDirectory(dir);
            string png = Path.Combine(dir, Id + ".png");

            using var source = AssetLoader.Open(new Uri("avares://LuaTools/Assets/logo.png"));
            using var buffer = new MemoryStream();
            source.CopyTo(buffer);
            byte[] bytes = buffer.ToArray();

            if (!File.Exists(png) || new FileInfo(png).Length != bytes.Length)
            {
                File.WriteAllBytes(png, bytes);
                Run("gtk-update-icon-cache", "-f", "-t", Path.Combine(dataHome, "icons", "hicolor"));
            }

            return Id;
        }
        catch
        {
            return null;
        }
    }

    private static void Run(string exe, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            using var p = Process.Start(psi);
            p?.WaitForExit(3000);
        }
        catch
        {
            // Optional helper (not installed on every desktop): nothing to do.
        }
    }
}
