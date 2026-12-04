using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace LuaToolsGui.Services;

/// <summary>Avalonia/Linux implementation of <see cref="Platform"/>.</summary>
public static partial class Platform
{
    private static Window? Owner =>
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    public static partial async Task<MessageResult> ShowDialogAsync(
        string title, string body, MessageButtons buttons, MessageKind kind, MessageResult defaultResult)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            // Prefer the in-window overlay on MainWindow (rounded card, no second OS surface).
            if (Owner is MainWindow main)
                return await main.ShowMessageAsync(title, body, buttons, kind, defaultResult);

            // Pre-window / no host: nothing to show against — treat as the safe default.
            return defaultResult;
        });
    }

    public static partial bool IsUiReady() => Application.Current is not null && Owner is not null;

    public static partial void Post(Action action) => Dispatcher.UIThread.Post(action);

    public static partial void Invoke(Action action) => Dispatcher.UIThread.Invoke(action);

    public static partial T Invoke<T>(Func<T> func) => Dispatcher.UIThread.Invoke(func);

    public static partial Task InvokeAsync(Action action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(() =>
        {
            try { action(); tcs.SetResult(); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task;
    }

    public static partial Task<T> InvokeAsync<T>(Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(() =>
        {
            try { tcs.SetResult(func()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task;
    }

    public static partial Task InvokeTaskAsync(Func<Task> action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            try { await action(); tcs.SetResult(); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task;
    }

    public static partial async Task<string?> PickFolderAsync(string title, string? initial) =>
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (Owner is not { StorageProvider: { } sp }) return null;

            IStorageFolder? start = null;
            if (!string.IsNullOrWhiteSpace(initial))
            {
                try { start = await sp.TryGetFolderFromPathAsync(initial); }
                catch { /* stale/missing folder: picker opens at the default location */ }
            }

            var picked = await sp.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
                SuggestedStartLocation = start,
            });
            return picked.Count > 0 ? picked[0].TryGetLocalPath() : null;
        });

    public static partial object? LoadImage(string path, int decodeWidth)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return decodeWidth > 0 ? Bitmap.DecodeToWidth(stream, decodeWidth) : new Bitmap(stream);
        }
        catch
        {
            return null; // unreadable file → leave blank
        }
    }

    public static partial bool CopyText(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var clipboard = Owner is { } owner ? TopLevel.GetTopLevel(owner)?.Clipboard : null;
        if (clipboard is null) return false;

        _ = Dispatcher.UIThread.InvokeAsync(async () =>
        {
            try { await clipboard.SetTextAsync(text); } catch { /* another app owns the selection */ }
        });
        return true;
    }

    public static partial bool OpenPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            // A file is revealed by opening its folder; a folder/URL is opened directly.
            string target = File.Exists(path) ? Path.GetDirectoryName(path) ?? path : path;
            if (!File.Exists(target) && !Directory.Exists(target)
                && !Uri.TryCreate(target, UriKind.Absolute, out _))
                return false;

            var psi = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
            psi.ArgumentList.Add(target);
            Process.Start(psi);
            return true;
        }
        catch { return false; } // no xdg-open / no handler
    }

    public static partial void SetAutostart(bool enabled)
    {
        try
        {
            string dir = Path.Combine(RoamingAppData(), "autostart");
            string file = Path.Combine(dir, "luatools.desktop");
            if (!enabled)
            {
                if (File.Exists(file)) File.Delete(file);
                return;
            }

            string exe = Environment.ProcessPath ?? "";
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return;

            // Same Exec rules as the menu entry: a framework-dependent build (./run.sh Debug) needs
            // DOTNET_ROOT baked into Exec, because autostart inherits no shell environment. Without it
            // the session launch exits immediately with "You must install .NET…".
            string exec = DesktopEntryService.RuntimeEnvironmentPrefix() + $"\"{exe}\"";
            if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                && typeof(Platform).Assembly.Location is { Length: > 0 } assembly)
                exec += $" \"{assembly}\"";
            exec += " --minimized";

            Directory.CreateDirectory(dir);
            File.WriteAllText(file,
                $"""
                [Desktop Entry]
                Type=Application
                Version=1.0
                Name=LuaTools
                Comment=Steam lua/manifest manager
                Exec={exec}
                TryExec={exe}
                Terminal=false
                StartupNotify=false
                StartupWMClass=LuaTools
                X-GNOME-Autostart-enabled=true
                """ + "\n");
        }
        catch { /* autostart dir not writable: the setting is still saved */ }
    }

    public static partial string RoamingAppData() =>
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    public static partial string DownloadsFolder()
    {
        try
        {
            string userDirs = Path.Combine(RoamingAppData(), "user-dirs.dirs");
            if (File.Exists(userDirs))
            {
                foreach (var line in File.ReadLines(userDirs))
                {
                    if (!line.StartsWith("XDG_DOWNLOAD_DIR=", StringComparison.Ordinal)) continue;
                    string value = line["XDG_DOWNLOAD_DIR=".Length..].Trim().Trim('"')
                        .Replace("$HOME", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
                    if (Directory.Exists(value)) return value;
                }
            }
        }
        catch { /* malformed user-dirs.dirs: fall through */ }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string guess = Path.Combine(home, "Downloads");
        return Directory.Exists(guess) ? guess : home;
    }

    /// <summary>
    /// Steam roots, in priority order: the native client (through its stable symlink and the real data
    /// dir), the snap and the Flatpak. A root counts only if it has steamapps.
    /// </summary>
    public static partial string? DetectSteamPath()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] candidates =
        [
            Path.Combine(home, ".steam", "steam"),
            Path.Combine(home, ".local", "share", "Steam"),
            Path.Combine(home, ".steam", "root"),
            Path.Combine(home, "snap", "steam", "common", ".local", "share", "Steam"),
            Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", "data", "Steam"),
            "/usr/share/steam",
        ];

        foreach (var candidate in candidates)
        {
            try
            {
                if (Directory.Exists(Path.Combine(candidate, "steamapps")))
                    return Path.GetFullPath(candidate);
            }
            catch { /* symlink loop / unreadable: try the next */ }
        }
        return null;
    }

    public static partial string? DetectSteamLanguage()
    {
        // Steam keeps its own settings in registry.vdf (a sibling of the install root) and, since the
        // new client, also in config/config.vdf. Steam's vocabulary is the depot language one.
        foreach (var file in new[]
                 {
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".steam", "registry.vdf"),
                     DetectSteamPath() is { } root ? Path.Combine(root, "config", "config.vdf") : null,
                 })
        {
            try
            {
                if (file is null || !File.Exists(file)) continue;
                var m = Regex.Match(File.ReadAllText(file), "\"Language\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase);
                if (m.Success) return m.Groups[1].Value;
            }
            catch { /* unreadable: try the next source */ }
        }
        return null;
    }

    public static partial void RegisterProtocol(string scheme, string exePath)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local", "share", "applications");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, $"luatools-url.desktop");
            // Same runtime bootstrap as the menu entry: a browser launch inherits no DOTNET_ROOT.
            string prefix = DesktopEntryService.RuntimeEnvironmentPrefix();
            File.WriteAllText(file, $"""
                [Desktop Entry]
                Type=Application
                Name=LuaTools URL handler
                Exec={prefix}"{exePath}" %u
                Terminal=false
                NoDisplay=true
                MimeType=x-scheme-handler/{scheme};
                """);

            Run("xdg-mime", "default", "luatools-url.desktop", $"x-scheme-handler/{scheme}");
            Run("update-desktop-database", dir);
        }
        catch { /* no xdg tools: links from browsers simply won't open the app */ }
    }

    private static void Run(string exe, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            p?.WaitForExit(3000);
        }
        catch { /* tool not installed */ }
    }

    // ── Session storage ─────────────────────────────────────────────
    // Windows uses DPAPI. Linux has no per-user key service by default, so the token file is sealed
    // with AES-GCM under a random key kept beside it, both 0600. This protects the token from other
    // users and from accidental sync/backup pickup, not from a compromised same-user process.

    private static readonly string KeyFile = Path.Combine(RoamingAppData(), "LuaToolsGui", "session.key");

    public static partial byte[] Protect(byte[] plain)
    {
        byte[] key = GetKey();
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] cipher = new byte[plain.Length];
        byte[] tag = new byte[16];
        using (var aes = new AesGcm(key, 16)) aes.Encrypt(nonce, plain, cipher, tag);
        return [.. nonce, .. tag, .. cipher];
    }

    public static partial byte[] Unprotect(byte[] cipher)
    {
        if (cipher.Length < 28) throw new CryptographicException("Truncated session file");
        byte[] key = GetKey();
        byte[] plain = new byte[cipher.Length - 28];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(cipher.AsSpan(0, 12), cipher.AsSpan(28), cipher.AsSpan(12, 16), plain);
        return plain;
    }

    private static byte[] GetKey()
    {
        if (File.Exists(KeyFile)) return File.ReadAllBytes(KeyFile);

        Directory.CreateDirectory(Path.GetDirectoryName(KeyFile)!);
        byte[] key = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(KeyFile, key);
        try
        {
            File.SetUnixFileMode(KeyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.SetUnixFileMode(Path.GetDirectoryName(KeyFile)!, UnixFileMode.UserRead
                | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch { /* non-POSIX filesystem (e.g. a mounted share): keep the file, accept wider modes */ }
        return key;
    }
}
