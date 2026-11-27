using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace LuaToolsGui.Services;

/// <summary>WPF/Windows implementation of <see cref="Platform"/>. Not compiled into the Linux build.</summary>
public static partial class Platform
{
    private static Dispatcher Ui =>
        Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

    private static readonly (RegistryHive Hive, RegistryView View, string SubKey, string Value)[] SteamRegistry =
    [
        (RegistryHive.CurrentUser, RegistryView.Registry64, @"SOFTWARE\Valve\Steam", "SteamPath"),
        (RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
        (RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Valve\Steam", "InstallPath"),
    ];

    public static partial Task<MessageResult> ShowDialogAsync(
        string title, string body, MessageButtons buttons, MessageKind kind, MessageResult defaultResult) =>
        InvokeAsync(() => MapResult(MessageBox.Show(
            body, title, MapButtons(buttons), MapKind(kind), MapDefault(defaultResult))));

    public static partial bool IsUiReady() => Application.Current is not null;

    public static partial void Post(Action action) => Ui.InvokeAsync(action);

    public static partial void Invoke(Action action)
    {
        if (Ui.CheckAccess()) action();
        else Ui.Invoke(action);
    }

    public static partial T Invoke<T>(Func<T> func) => Ui.CheckAccess() ? func() : Ui.Invoke(func);

    public static partial Task InvokeAsync(Action action) => Ui.InvokeAsync(action).Task;

    public static partial Task<T> InvokeAsync<T>(Func<T> func) => Ui.InvokeAsync(func).Task;

    public static partial async Task InvokeTaskAsync(Func<Task> action) =>
        await Ui.InvokeAsync(action).Task.Unwrap();

    public static partial async Task<string?> PickFolderAsync(string title, string? initial) =>
        await InvokeAsync(() =>
        {
            var dialog = new OpenFolderDialog { Title = title, InitialDirectory = initial ?? "" };
            return dialog.ShowDialog() == true ? dialog.FolderName : null;
        });

    public static partial object? LoadImage(string path, int decodeWidth)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad; // load fully, release the file handle
            if (decodeWidth > 0) bmp.DecodePixelWidth = decodeWidth;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null; // unreadable file → leave blank
        }
    }

    public static partial bool CopyText(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        try { Clipboard.SetText(text); return true; }
        catch { return false; } // CLIPBRD_E_CANT_OPEN and friends
    }

    public static partial bool OpenPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
                return true;
            }
            if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                return true;
            }
            if (Uri.TryCreate(path, UriKind.Absolute, out _))
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                return true;
            }
            return false; // deleted since the row was created
        }
        catch { return false; } // no shell association, or Explorer is wedged
    }

    public static partial void SetAutostart(bool enabled)
    {
        const string runKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        const string valueName = "LuaTools";
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(runKey, writable: true);
            if (key is null) return;
            if (enabled)
                // --minimized: start silently in the tray on sign-in so it just serves the
                // local backend (127.0.0.1:6767) for the Steam plugin without stealing focus.
                key.SetValue(valueName, $"\"{Environment.ProcessPath}\" --minimized");
            else
                key.DeleteValue(valueName, throwOnMissingValue: false);
        }
        catch { /* registry write blocked. Setting is still saved, just not applied this run */ }
    }

    public static partial string RoamingAppData() =>
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    /// <summary>
    /// The user's Downloads folder, honouring a relocated one.
    /// </summary>
    /// <remarks>
    /// There is no %DOWNLOADS% environment variable and <c>Environment.SpecialFolder</c> has no Downloads
    /// member, so the only correct source is the Known Folder registry value. That matters here more than
    /// usual: anyone who moved Downloads onto a bigger drive is precisely the person pulling tens of GB of
    /// depot content, and a naive %USERPROFILE%\Downloads would send it to their system drive instead.
    ///
    /// "User Shell Folders" holds the unexpanded form (e.g. "%USERPROFILE%\..."), which is why it is read
    /// in preference to the expanded "Shell Folders" copy Windows keeps stale.
    /// </remarks>
    public static partial string DownloadsFolder()
    {
        const string downloadsGuid = "{374DE290-123F-4565-9164-39C4925E467B}";
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
            if (key?.GetValue(downloadsGuid) is string raw && raw.Length > 0)
            {
                string expanded = Environment.ExpandEnvironmentVariables(raw);
                if (Directory.Exists(expanded)) return expanded;
            }
        }
        catch { /* unreadable registry: fall through to the profile-relative guess */ }

        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string guess = Path.Combine(profile, "Downloads");
        return Directory.Exists(guess) ? guess : profile;
    }

    public static partial string? DetectSteamPath()
    {
        foreach (var (hive, view, subKey, value) in SteamRegistry)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var key = baseKey.OpenSubKey(subKey);
                if (key?.GetValue(value) is not string raw || string.IsNullOrWhiteSpace(raw)) continue;

                string path = Normalize(raw);
                if (File.Exists(Path.Combine(path, "steam.exe"))) return path;
            }
            catch
            {
                // Inaccessible key: try the next one
            }
        }
        return null;
    }

    public static partial string? DetectSteamLanguage()
    {
        try
        {
            using var key = RegistryKey
                .OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64)
                .OpenSubKey(@"SOFTWARE\Valve\Steam");
            return key?.GetValue("Language") is string s && s.Length > 0
                ? s.Trim().ToLowerInvariant()
                : null;
        }
        catch { return null; } // no Steam, or the value is missing/unreadable
    }

    public static partial void RegisterProtocol(string scheme, string exePath)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{scheme}\shell\open\command");
            key.SetValue("", $"\"{exePath}\" \"%1\"");

            using var protoKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{scheme}");
            protoKey.SetValue("", "URL:LuaTools Protocol");
            protoKey.SetValue("URL Protocol", "");
        }
        catch { }
    }

    public static partial byte[] Protect(byte[] plain) =>
        ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);

    public static partial byte[] Unprotect(byte[] cipher) =>
        ProtectedData.Unprotect(cipher, null, DataProtectionScope.CurrentUser);

    /// <summary>Registry values vary (forward vs back slashes, casing). Canonicalize to a Windows path.</summary>
    private static string Normalize(string path)
    {
        try { return Path.GetFullPath(path.Trim().Replace('/', '\\')); }
        catch { return path.Trim().Replace('/', '\\'); }
    }

    private static MessageBoxButton MapButtons(MessageButtons buttons) => buttons switch
    {
        MessageButtons.OkCancel => MessageBoxButton.OKCancel,
        MessageButtons.YesNo => MessageBoxButton.YesNo,
        MessageButtons.YesNoCancel => MessageBoxButton.YesNoCancel,
        _ => MessageBoxButton.OK,
    };

    private static MessageBoxImage MapKind(MessageKind kind) => kind switch
    {
        MessageKind.Warning => MessageBoxImage.Warning,
        MessageKind.Question => MessageBoxImage.Question,
        MessageKind.Error => MessageBoxImage.Error,
        _ => MessageBoxImage.Information,
    };

    private static MessageBoxResult MapDefault(MessageResult result) => result switch
    {
        MessageResult.Ok => MessageBoxResult.OK,
        MessageResult.Cancel => MessageBoxResult.Cancel,
        MessageResult.Yes => MessageBoxResult.Yes,
        MessageResult.No => MessageBoxResult.No,
        _ => MessageBoxResult.None,
    };

    private static MessageResult MapResult(MessageBoxResult result) => result switch
    {
        MessageBoxResult.OK => MessageResult.Ok,
        MessageBoxResult.Cancel => MessageResult.Cancel,
        MessageBoxResult.Yes => MessageResult.Yes,
        MessageBoxResult.No => MessageResult.No,
        _ => MessageResult.None,
    };
}
