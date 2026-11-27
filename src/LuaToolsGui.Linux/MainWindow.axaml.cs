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

        // Creating the tray talks to the desktop's status-notifier over D-Bus, which can stall for
        // seconds (or until a timeout) when the session is still warming up. It is not needed for the
        // first frame, so it runs once the dispatcher is idle instead of inside the constructor.
        Dispatcher.UIThread.Post(InitializeTray, DispatcherPriority.Background);

        Navigate("home");
    }

    private void TrySetIcon()
    {
        try { Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://LuaTools/Assets/icon.ico"))); }
        catch { /* no icon asset: the desktop's default window icon is fine */ }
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
            };

            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    icon,
                    new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center },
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

    public void OpenLaunchOptions(long appId, string? name)
    {
        var dialog = new Views.LaunchOptionsDialog(
            _services.GetRequiredService<LaunchOptionsViewModel>(), appId, name);
        _ = dialog.ShowDialog(this);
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
            // Custom deliberately doesn't count here (see the WPF App for the reasoning).
            bool configured = unlocker.SelectedMode is (UnlockerMode.Ost or UnlockerMode.Bst)
                              && installer.IsInstalledLocally();
            if (configured) cache.OnboardingComplete = true;
            else
            {
                // Both choices install Windows binaries; unchecked here so Finish cannot stop/start
                // Steam for an install that is guaranteed to fail (their tiles are hidden too).
                if (!Platform.IsWindows)
                {
                    _vm.Onboarding.ApplyRecommended = false;
                    _vm.Onboarding.InstallPlugin = false;
                }
                _vm.Onboarding.IsOpen = true;
            }
        }

        string? url = Program.StartupUrl ?? ProtocolService.TryReadPending();
        bool silentStartup = (url is not null && ProtocolService.Parse(url).Silent) || Program.StartMinimized;

        _exitAfterSilentInstall = silentStartup && Program.StartupUrl is not null && !_settings.MinimizeToTray;
        if (silentStartup && _tray is not null) _tray.IsVisible = true;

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

            _tray = new TrayIcon
            {
                ToolTipText = "LuaTools",
                Menu = menu,
                IsVisible = true,
            };
            try { _tray.Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://LuaTools/Assets/icon.ico"))); }
            catch { /* icon decode unsupported: some trays still show a placeholder */ }
            _tray.Clicked += (_, _) => ToggleFromTray();
            _trayMiddle = new TrayMiddleClickWatch(ExitApp);
            if (Application.Current is { } app) TrayIcon.SetIcons(app, new TrayIcons { _tray });
        }
        catch
        {
            _tray = null; // desktop has no tray (e.g. some Wayland sessions): close means exit
        }
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (!_reallyExiting && _settings.MinimizeToTray && _tray is not null)
        {
            e.Cancel = true;
            ConcealToTray();
            return;
        }

        _tray?.Dispose();
        _tray = null;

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
        _trayMiddle?.Dispose();
        _trayMiddle = null;
        if (_tray is not null) _tray.IsVisible = false;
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
            // The tray icon stays visible while the app runs (Ghostline keeps its icon mounted and only
            // toggles the window), so it is not hidden here.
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

    /// <summary>Hide to the tray without an entry in the taskbar or window list.</summary>
    private void ConcealToTray()
    {
        Hide();
        ShowInTaskbar = false;
        if (_tray is not null) _tray.IsVisible = true;
    }

    public void ShowInstallNotification(string message, bool error)
    {
        if (_tray is not null) _tray.IsVisible = true;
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
