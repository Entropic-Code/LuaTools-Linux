using System.Globalization;
using System.Threading;
using Avalonia;
using Avalonia.Logging;
using Avalonia.Media;

namespace LuaToolsGui;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        UiCulture.Apply();

        // Register the luatools:// handler (a .desktop entry on Linux) so browser links can open the app.
        Services.ProtocolService.Register();

        string? protocolUrl = null;
        bool startMinimized = false;
        foreach (var arg in args)
        {
            if (arg.StartsWith("luatools://", StringComparison.OrdinalIgnoreCase)) protocolUrl = arg;
            else if (arg.Equals("--minimized", StringComparison.OrdinalIgnoreCase)) startMinimized = true;
        }

        // One instance only: two copies share ~/.config/LuaToolsGui (auth.dat, caches) and would fight over
        // the loopback API port. This used a named Mutex, which is not reliable here: separate launches kept
        // coming up as "first" and stacked windows. An exclusive file lock is advisory but enforced by the
        // kernel on Unix and released automatically when the process dies, abandoned or not. A relaunch
        // forwards its URL to the live instance and exits.
        string lockPath = Path.Combine(
            Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? Path.GetTempPath(),
            $"luatools-{Environment.UserName}.lock");
        FileStream? instanceLock = null;
        try
        {
            instanceLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException) { /* a live instance holds it */ }
        catch (UnauthorizedAccessException) { /* read-only runtime dir: behave as first, as before */ }

        if (instanceLock is null)
        {
            if (protocolUrl is not null) Services.ProtocolService.WritePending(protocolUrl);
            SingleInstance.Send(startMinimized ? "minimized" : "show");
            return 0;
        }

        if (protocolUrl is not null) Services.ProtocolService.WritePending(protocolUrl);
        StartMinimized = startMinimized;
        StartupUrl = protocolUrl;
        SingleInstance.StartListening(message =>
        {
            if (message == "show") App.RestoreMainWindow();
        });

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);

        SingleInstance.Stop();
        instanceLock.Dispose();
        return 0;
    }

    /// <summary>True when launched with --minimized (autostart entry): tray only, no window.</summary>
    internal static bool StartMinimized;

    /// <summary>Protocol URL passed on the command line; consumed by App.OnStartup.</summary>
    internal static string? StartupUrl;

    public static AppBuilder BuildAvaloniaApp()
    {
        // Binding failures are warnings that go nowhere by default: a mistyped path (or a path looked up
        // on the wrong DataContext) silently renders nothing and looks like "the button does nothing".
        // Send them to stdout so they land in the app's log, including when run from a desktop entry
        // (where stdout is the session log).
        System.Diagnostics.Trace.Listeners.Add(new System.Diagnostics.ConsoleTraceListener());

        return AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace(LogEventLevel.Warning, LogArea.Binding);
    }
}

/// <summary>UI language resolution shared by the launch path: saved setting → OS language → English.</summary>
internal static class UiCulture
{
    // Keep in sync with the Settings language dropdown (a Strings.&lt;tag&gt;.resx exists for each).
    internal static readonly string[] SupportedLanguages =
    [
        "en", "zh-Hans", "zh-Hant", "ja", "ko",
        "es", "es-419", "pt-BR", "pt-PT", "fr", "de", "it", "nl", "pl",
        "ru", "uk", "tr", "ar",
        "cs", "hu", "ro", "el", "bg", "th", "vi", "id", "da", "fi", "nb", "sv",
    ];

    internal static void Apply()
    {
        try
        {
            var culture = new CultureInfo(ResolveTag());
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            CultureInfo.DefaultThreadCurrentCulture = culture;
            Thread.CurrentThread.CurrentUICulture = culture;
            Thread.CurrentThread.CurrentCulture = culture;
        }
        catch
        {
            // Never let a culture problem stop the app from launching.
        }
    }

    private static string ResolveTag()
    {
        string? saved = ReadSavedLanguage();
        if (saved is not null && IsSupported(saved)) return saved;
        return MatchOsLanguage(CultureInfo.InstalledUICulture);
    }

    /// <summary>Map an OS culture to one of our supported tags (exact tag, regional variants, then the
    /// two-letter parent). Falls back to "en".</summary>
    internal static string MatchOsLanguage(CultureInfo os)
    {
        if (IsSupported(os.Name)) return os.Name;

        string two = os.TwoLetterISOLanguageName;

        if (two == "zh")
        {
            if (os.Name.Contains("Hant", StringComparison.OrdinalIgnoreCase)) return "zh-Hant";
            if (os.Name.Contains("Hans", StringComparison.OrdinalIgnoreCase)) return "zh-Hans";
            return os.Name is "zh-TW" or "zh-HK" or "zh-MO" ? "zh-Hant" : "zh-Hans";
        }

        if (two == "pt") return "pt-PT";

        if (two == "es")
            return os.Name.StartsWith("es-", StringComparison.OrdinalIgnoreCase)
                   && !os.Name.Equals("es-ES", StringComparison.OrdinalIgnoreCase)
                ? "es-419" : "es";

        if (two is "nb" or "nn" or "no") return "nb";

        return IsSupported(two) ? two : "en";
    }

    private static bool IsSupported(string tag) =>
        SupportedLanguages.Contains(tag, StringComparer.OrdinalIgnoreCase);

    private static string? ReadSavedLanguage()
    {
        try
        {
            string path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "LuaToolsGui", "settings.json");
            if (!File.Exists(path)) return null;

            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty("Language", out var el)
                && el.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                string? v = el.GetString();
                return string.IsNullOrWhiteSpace(v) ? null : v;
            }
        }
        catch { /* corrupt/missing → fall back to OS */ }
        return null;
    }
}
