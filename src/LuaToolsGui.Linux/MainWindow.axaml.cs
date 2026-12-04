using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using LuaToolsGui.Services;
using Res = LuaToolsGui.Resources.Strings;
using LuaToolsGui.Models;
using LuaToolsGui.ViewModels;
using LuaToolsGui.Views;
using Microsoft.Extensions.DependencyInjection;

namespace LuaToolsGui;

public partial class MainWindow : Window
{
    private readonly IServiceProvider _services;
    private readonly SettingsService _settings;
    private readonly ToastService _toasts;
    private readonly MainViewModel _vm;
    private readonly Dictionary<string, Button> _nav = [];
    private readonly Dictionary<string, Control> _views = [];

    private TrayIcon? _tray;

    /// <summary>Ghostline quits on a middle click of the tray icon. Avalonia's TrayIcon cannot report which
    /// button was used, so the desktop's StatusNotifier <c>SecondaryActivate</c> signal (what a middle click
    /// sends) is watched directly over D-Bus. Optional: no dbus-monitor, no middle-click quit.</summary>
    private TrayMiddleClickWatch? _trayMiddle;
    private bool _reallyExiting;
    private bool _shutdownRequested;
    private string _current = "home";
    private bool _exitAfterSilentInstall;

    public MainWindow(MainViewModel viewModel, IServiceProvider services, SettingsService settings,
        ToastService toasts)
    {
        _vm = viewModel;
        _services = services;
        _settings = settings;
        _toasts = toasts;

        InitializeComponent();
        DataContext = viewModel;
        ToastHost.ItemsSource = toasts.Items;

        TrySetIcon();
        BuildNav();
        Closing += OnWindowClosing;
        // Square window surface + opaque Background was bleeding pane color past the rounded chrome.
        // Keep the window transparent and square-off the chrome when maximized (Win11 does the same).
        PropertyChanged += (_, e) =>
        {
            if (e.Property.Name != nameof(WindowState)) return;
            if (this.FindControl<Border>("WindowChrome") is { } chrome)
                chrome.CornerRadius = WindowState == WindowState.Maximized ? default : new CornerRadius(8);
        };

        // Avalonia's FreeDesktop tray create can NRE inside D-Bus EmitNewTitle on some sessions; that
        // fault is posted to the UI thread asynchronously and would kill the whole app if unhandled.
        Dispatcher.UIThread.UnhandledException += OnUiUnhandledException;

        // Creating the tray talks to the desktop's status-notifier over D-Bus, which can stall for
        // seconds (or until a timeout) when the session is still warming up. It is not needed for the
        // first frame, so it runs once the dispatcher is idle instead of inside the constructor.
        Dispatcher.UIThread.Post(InitializeTray, DispatcherPriority.Background);

        Navigate("home");
    }

    private void OnUiUnhandledException(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (!IsTrayDbusFault(e.Exception)) return;

        StartupLog.Write($"tray dbus fault (ignored): {e.Exception.GetType().Name}: {e.Exception.Message}");
        e.Handled = true;
        DiscardTray();
    }

    private static bool IsTrayDbusFault(Exception ex) =>
        ex is NullReferenceException
        && (ex.StackTrace?.Contains("StatusNotifier", StringComparison.Ordinal) == true
            || ex.StackTrace?.Contains("DBusTrayIcon", StringComparison.Ordinal) == true);

    private void TrySetIcon()
    {
        if (TryLoadWindowIcon("avares://LuaTools/Assets/logo.png") is { } png)
            Icon = png;
        else if (TryLoadWindowIcon("avares://LuaTools/Assets/icon.ico") is { } ico)
            Icon = ico;
    }

    /// <summary>
    /// Load via <see cref="Bitmap"/> then <see cref="WindowIcon"/>. A raw stream into WindowIcon is fine
    /// for window chrome, but FreeDesktop's tray IconConverter often yields an empty pixmap from .ico /
    /// stream-only loads — which is exactly the desktop's "missing icon" tile.
    /// </summary>
    private static WindowIcon? TryLoadWindowIcon(string avares)
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri(avares));
            return new WindowIcon(new Bitmap(stream));
        }
        catch { return null; }
    }

    // ── Window chrome ───────────────────────────────────────────────
    private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
            return;
        }

        BeginMoveDrag(e);
    }

    // The window is frameless (SystemDecorations=None), so the WM draws no resize border: these thin
    // overlays along the edges/corners ask the platform to start the usual resize drag.
    private void ResizeGrip_Pressed(object? sender, PointerPressedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (sender is Control { Tag: string edge })
            BeginResizeDrag(Enum.Parse<WindowEdge>(edge), e);
    }

    private void Minimize_Click(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object? sender, RoutedEventArgs e) => Close();

    // ── Navigation ──────────────────────────────────────────────────
    private void BuildNav()
    {
        Control Item(string label, string iconKey)
        {
            var icon = new PathIcon
            {
                Data = Application.Current?.FindResource(iconKey) as Geometry,
                Width = 16,
                Height = 16,
                VerticalAlignment = VerticalAlignment.Center,
                UseLayoutRounding = true,
                // Match Windows Fluent nav: bright white glyphs, not muted gray.
                Foreground = Brushes.White,
            };
            RenderOptions.SetEdgeMode(icon, EdgeMode.Antialias);

            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    icon,
                    new TextBlock
                    {
                        Text = label,
                        VerticalAlignment = VerticalAlignment.Center,
                        Foreground = Brushes.White,
                    },
                },
            };

            return row;
        }

        void Add(string key, string label, string iconKey)
        {
            var button = new Button { Content = Item(label, iconKey), Classes = { "nav" } };
            button.Click += (_, _) => Navigate(key);
            _nav[key] = button;
            NavList.Children.Add(button);
        }

        void AddFooter(string key, string label, string iconKey)
        {
            var button = new Button { Content = Item(label, iconKey), Classes = { "nav" } };
            button.Click += (_, _) => Navigate(key);
            _nav[key] = button;
            FooterNav.Children.Add(button);
        }

        Add("home", Res.Nav_Home, "Home");
        Add("add", Res.Nav_Add, "Add");
        Add("manage", Res.Nav_Manage, "Manage");
        // The screenshots (and the Windows client) label this page "Tools"; Nav_Builds still reads
        // "Depots" in the shipped .resx, and the label is unlocalized there too.
        Add("builds", "Tools", "Tools");
        Add("mode", Res.Nav_Mode, "Mode");
        Add("fixes", Res.Nav_Fixes, "Fixes");
        Add("plugin", "Plugin", "Plugin");

        var restart = new Button { Content = Item(Res.Nav_RestartSteam, "Restart"), Classes = { "nav" } };
        restart.Click += (_, _) => _vm.RestartSteamCommand.Execute(null);
        FooterNav.Children.Add(restart);

        AddFooter("downloads", Res.Nav_Downloads, "Downloads");
        AddFooter("settings", Res.Nav_Settings, "Settings");
    }

    public void Navigate(string key)
    {
        if (!_views.TryGetValue(key, out var view))
        {
            view = PageFactory.Create(key, _services);
            _views[key] = view;
        }

        _current = key;
        PageHost.Content = view;

        foreach (var (k, button) in _nav)
            button.Classes.Set("active", k == key);
    }

    public void NavigateToAdd() => Navigate("add");
    public void NavigateToDownloads() => Navigate("downloads");
    public void NavigateToManage() => Navigate("manage");
    public void NavigateToBuilds() => Navigate("builds");
    public void NavigateToSettings() => Navigate("settings");
    public void NavigateToFixes() => Navigate("fixes");
    public void NavigateToPlugin() => Navigate("plugin");
    public void NavigateToMode() => Navigate("mode");

    /// <summary>Show the launch-options editor as an in-window overlay (rounded card over a dim scrim).</summary>
    public void OpenLaunchOptions(long appId, string? name) =>
        _ = ShowLaunchOptionsAsync(appId, name);

    private async Task ShowLaunchOptionsAsync(long appId, string? name)
    {
        if (DialogHost.Content is not null) return; // one modal at a time

        var dialog = new LaunchOptionsDialog(
            _services.GetRequiredService<LaunchOptionsViewModel>(), appId, name);
        DialogHost.Content = dialog;
        DialogHost.IsVisible = true;
        try { await dialog.ClosedTask; }
        finally
        {
            DialogHost.Content = null;
            DialogHost.IsVisible = false;
        }
    }

    /// <summary>In-app message card used by <see cref="Platform.ShowDialogAsync"/> on Linux.</summary>
    public async Task<MessageResult> ShowMessageAsync(
        string title, string body, MessageButtons buttons, MessageKind kind, MessageResult defaultResult)
    {
        // If another modal is up, wait it out rather than stacking two overlays.
        while (DialogHost.Content is not null)
            await Task.Delay(50);

        var dialog = new MessageDialog(title, body, buttons, kind, defaultResult);
        DialogHost.Content = dialog;
        DialogHost.IsVisible = true;
        try { return await dialog.ResultTask; }
        finally
        {
            DialogHost.Content = null;
            DialogHost.IsVisible = false;
        }
    }

    // ── Startup ─────────────────────────────────────────────────────
    public async Task StartAsync()
    {
        try { await _vm.InitializeAsync(); }
        catch { /* auth restore failed (e.g. offline). UI still loads as guest */ }

        var cache = _services.GetRequiredService<CacheService>();
        if (!cache.OnboardingComplete)
        {
            var unlocker = _services.GetRequiredService<UnlockerService>();
            var installer = _services.GetRequiredService<PluginInstallerService>();
            var sls = _services.GetRequiredService<SlsSteamService>();
            // Windows: OST/BST + plugin. Linux: SLSsteam is the unlocker that makes Steam's library work.
            bool configured = Platform.IsWindows
                ? unlocker.SelectedMode is (UnlockerMode.Ost or UnlockerMode.Bst) && installer.IsInstalledLocally()
                : sls.IsAvailable;
            if (configured) cache.OnboardingComplete = true;
            else
                _vm.Onboarding.IsOpen = true;
        }

        string? url = Program.StartupUrl ?? ProtocolService.TryReadPending();
        bool silentStartup = (url is not null && ProtocolService.Parse(url).Silent) || Program.StartMinimized;

        _exitAfterSilentInstall = silentStartup && Program.StartupUrl is not null && !_settings.MinimizeToTray;

        if (url is not null) HandleProtocolUrl(url);
    }

    public void HandleProtocolUrl(string url)
    {
        var (action, appId, silent) = ProtocolService.Parse(url);
        if (action is null || appId is null) return;

        var download = _services.GetRequiredService<DownloadViewModel>();
        var manage = _services.GetRequiredService<ManageViewModel>();
        var fixes = _services.GetRequiredService<FixesViewModel>();

        switch (action)
        {
            case "game":
                NavigateToAdd();
                download.SeedSearch(appId.Value);
                break;
            case "install":
                if (silent)
                {
                    _ = download.ProtocolInstall(appId.Value, (msg, error) =>
                    {
                        ShowInstallNotification(msg, error);
                        var queue = _services.GetRequiredService<Services.Downloads.DownloadQueue>();
                        if (_exitAfterSilentInstall && queue.ActiveCount == 0)
                            _ = Task.Delay(6000).ContinueWith(_ => Dispatcher.UIThread.Post(Close));
                    });
                }
                else
                {
                    NavigateToAdd();
                    _ = download.ProtocolInstall(appId.Value);
                }
                break;
            case "manage":
                NavigateToManage();
                _ = manage.OpenDetailForAppIdAsync(appId.Value);
                break;
            case "fix":
                NavigateToFixes();
                _ = fixes.OpenForAppIdAsync(appId.Value);
                break;
        }
    }

    // ── Tray ────────────────────────────────────────────────────────
    /// <summary>
    /// Always mounts a tray icon for the life of the process. Visibility is not tied to window
    /// close/restore — the MinimizeToTray setting only decides whether the close button hides the
    /// window or exits.
    /// </summary>
    private void InitializeTray()
    {
        try
        {
            var menu = new NativeMenu();
            var open = new NativeMenuItem(Res.Tray_Open);
            open.Click += (_, _) => RestoreFromTray();
            menu.Items.Add(open);
            menu.Items.Add(new NativeMenuItemSeparator());
            var exit = new NativeMenuItem(Res.Tray_Exit);
            exit.Click += (_, _) => ExitApp();
            menu.Items.Add(exit);

            // ToolTipText matters on Cinnamon/etc.: without it the StatusNotifier item often sticks on
            // the "missing icon" placeholder even when a pixmap was set. EmitNewTitle can still NRE on
            // some hosts; OnUiUnhandledException swallows that so the window stays up.
            var icon = TryLoadWindowIcon("avares://LuaTools/Assets/tray-icon.png")
                       ?? TryLoadWindowIcon("avares://LuaTools/Assets/logo.png")
                       ?? TryLoadWindowIcon("avares://LuaTools/Assets/icon.ico");
            _tray = new TrayIcon
            {
                Menu = menu,
                Icon = icon,
                ToolTipText = "LuaTools",
            };
            _tray.Clicked += (_, _) => ToggleFromTray();
            if (Application.Current is { } app) TrayIcon.SetIcons(app, new TrayIcons { _tray });
            _tray.IsVisible = true;
            // Re-push after the D-Bus item exists: create can race ahead of the first SetIcon.
            if (icon is not null) _tray.Icon = icon;
            _trayMiddle = new TrayMiddleClickWatch(ExitApp);
        }
        catch (Exception ex)
        {
            StartupLog.Write($"tray init failed: {ex.GetType().Name}: {ex.Message}");
            DiscardTray(); // desktop has no tray (e.g. some Wayland sessions): close means exit
        }
    }

    private void DiscardTray()
    {
        try { _trayMiddle?.Dispose(); } catch { /* best effort */ }
        _trayMiddle = null;
        try
        {
            if (_tray is not null)
            {
                _tray.IsVisible = false;
                _tray.Dispose();
            }
        }
        catch { /* dbus already gone */ }
        _tray = null;
        if (Application.Current is { } app) TrayIcon.SetIcons(app, []);
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (!_reallyExiting && _settings.MinimizeToTray && _tray is not null)
        {
            e.Cancel = true;
            ConcealToTray();
            return;
        }

        DiscardTray();

        // The lifetime is OnExplicitShutdown, so closing the last window does not end the process on
        // its own. Without this the app stayed alive with no window (and kept the single-instance
        // socket), so every later launch forwarded "show" to a window that no longer existed.
        RequestShutdown();
    }

    private void RequestShutdown()
    {
        if (_shutdownRequested) return;
        _shutdownRequested = true;

        // Free the single-instance socket immediately: a relaunch right after closing must start a
        // fresh instance instead of poking this one while it tears down.
        SingleInstance.Stop();
        _ = ShutDownAsync();
    }

    private static async Task ShutDownAsync()
    {
        // Runs while the UI loop is still pumping, so the host's UI-marshalled work can complete.
        await App.ShutDownHostAsync();

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            Dispatcher.UIThread.Post(() => desktop.Shutdown(), DispatcherPriority.Background);
    }

    private void ExitApp()
    {
        _reallyExiting = true;
        DiscardTray();
        Close();
    }

    public void RestoreFromTray()
    {
        if (_shutdownRequested) return;
        try
        {
            ShowInTaskbar = true;
            Show();
            WindowState = WindowState.Normal;
            Activate();

            // X11 refuses focus changes from a tray click unless the window is momentarily raised. The
            // short topmost pulse is Ghostline's revealWindow trick and is what makes the click feel
            // instant instead of leaving the window behind the previous one.
            Topmost = true;
            Dispatcher.UIThread.Post(() => Topmost = false, DispatcherPriority.Background);
        }
        catch { /* window already closed: the next launch starts a new instance */ }
    }

    /// <summary>Tray icon click: show the window when it is hidden, hide it when it is up.</summary>
    private void ToggleFromTray()
    {
        if (IsVisible && WindowState != WindowState.Minimized) ConcealToTray();
        else RestoreFromTray();
    }

    /// <summary>Hide the window without an entry in the taskbar or window list. Tray stays mounted.</summary>
    private void ConcealToTray()
    {
        Hide();
        ShowInTaskbar = false;
    }

    public void ShowInstallNotification(string message, bool error)
    {
        _toasts.Show("LuaTools", message, error);
    }

    private void ToastClose_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ToastItem item }) _toasts.Dismiss(item);
    }
}

/// <summary>Runs dbus-monitor and fires when the tray icon receives a middle click.</summary>
internal sealed class TrayMiddleClickWatch : IDisposable
{
    private const string Match = "type='method_call',member='SecondaryActivate'";

    private readonly System.Diagnostics.Process? _process;

    public TrayMiddleClickWatch(Action onMiddleClick)
    {
        string? monitor = File.Exists("/usr/bin/dbus-monitor") ? "/usr/bin/dbus-monitor" : null;
        if (monitor is null) return;

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(monitor)
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--session");
            psi.ArgumentList.Add(Match);

            _process = System.Diagnostics.Process.Start(psi);
            if (_process is null) return;

            _process.OutputDataReceived += (_, e) =>
            {
                if (e.Data?.Contains("SecondaryActivate", StringComparison.Ordinal) == true)
                    Platform.Post(onMiddleClick);
            };
            _process.BeginOutputReadLine();
        }
        catch
        {
            _process?.Dispose();
            _process = null;
        }
    }

    public void Dispose()
    {
        try
        {
            if (_process is { HasExited: false }) _process.Kill(entireProcessTree: true);
        }
        catch { /* already gone */ }
        finally { _process?.Dispose(); }
    }
}
