using System.IO;
using System.Threading.Tasks;

namespace LuaToolsGui.Services;

public enum MessageButtons { Ok, OkCancel, YesNo, YesNoCancel }

public enum MessageKind { Info, Warning, Question, Error }

public enum MessageResult { None, Ok, Cancel, Yes, No }

/// <summary>
/// The OS-facing surface the shared (toolkit-neutral) code depends on: modal dialogs, UI-thread
/// marshalling, image decoding, clipboard, shell gestures, autostart, Steam discovery and secret
/// storage. Each target front end implements the partials in its own Platform.&lt;Target&gt;.cs; the
/// Windows implementation reproduces exactly what the WPF-only code used to do inline.
/// </summary>
public static partial class Platform
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    /// <summary>Show a modal message box and report which button was pressed.</summary>
    public static partial Task<MessageResult> ShowDialogAsync(
        string title, string body, MessageButtons buttons, MessageKind kind, MessageResult defaultResult);

    /// <summary>True once a UI toolkit and a top-level window exist (marshalling would be safe).</summary>
    public static partial bool IsUiReady();

    /// <summary>Fire-and-forget marshal onto the UI thread.</summary>
    public static partial void Post(Action action);

    /// <summary>Run on the UI thread, blocking the caller until it has completed.</summary>
    public static partial void Invoke(Action action);

    public static partial T Invoke<T>(Func<T> func);

    public static partial Task InvokeAsync(Action action);

    public static partial Task<T> InvokeAsync<T>(Func<T> func);

    public static partial Task InvokeTaskAsync(Func<Task> action);

    /// <summary>Native folder picker. Null when the user cancels or the platform has no picker.</summary>
    public static partial Task<string?> PickFolderAsync(string title, string? initial);

    /// <summary>Decode a local image (optionally scaled to <paramref name="decodeWidth"/> px).</summary>
    public static partial object? LoadImage(string path, int decodeWidth);

    public static partial bool CopyText(string text);

    /// <summary>Open a path in the file manager (a folder opens; a file is revealed), or a URL in the browser.</summary>
    public static partial bool OpenPath(string? path);

    public static partial void SetAutostart(bool enabled);

    public static partial string RoamingAppData();

    public static partial string DownloadsFolder();

    /// <summary>Steam install root found on this machine, or null.</summary>
    public static partial string? DetectSteamPath();

    /// <summary>Steam's UI language in Steam's own vocabulary ("english", "schinese", ...), or null.</summary>
    public static partial string? DetectSteamLanguage();

    /// <summary>Register a URL scheme handler for this executable.</summary>
    public static partial void RegisterProtocol(string scheme, string exePath);

    public static partial byte[] Protect(byte[] plain);

    public static partial byte[] Unprotect(byte[] cipher);

    /// <summary>Canonicalize a user-supplied path for this OS (quotes, ~, forward/back slashes).</summary>
    public static string NormalizePath(string path)
    {
        string p = path.Trim().Trim('"');
        if (p == "~" || p.StartsWith("~/", StringComparison.Ordinal))
            p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                p.Length <= 2 ? "" : p[2..]);
        try { return Path.GetFullPath(p); } catch { return p; }
    }

    /// <summary>OK/Cancel confirmation; false unless the user chose OK.</summary>
    public static async Task<bool> ConfirmAsync(string title, string body, MessageKind kind = MessageKind.Question) =>
        await ShowDialogAsync(title, body, MessageButtons.OkCancel, kind, MessageResult.Cancel) == MessageResult.Ok;

    public static async Task AlertAsync(string title, string body, MessageKind kind = MessageKind.Info) =>
        await ShowDialogAsync(title, body, MessageButtons.Ok, kind, MessageResult.Ok);
}
