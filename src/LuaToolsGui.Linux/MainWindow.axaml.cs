using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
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
    private bool _reallyExiting;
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
        InitializeTray();
        Closing += OnWindowClosing;

        Navigate("home");
    }

    private void TrySetIcon()
    {
        try { Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://LuaTools/Assets/icon.ico"))); }
        catch { /* no icon asset: the desktop's default window icon is fine */ }
    }

    // ── Navigation ──────────────────────────────────────────────────
    private void BuildNav()
    {
        void Add(string key, string label)
        {
            var button = new Button { Content = label, Classes = { "nav" } };
            button.Click += (_, _) => Navigate(key);
            _nav[key] = button;
            NavList.Children.Add(button);
        }

        Add("home", Res.Nav_Home);
        Add("add", Res.Nav_Add);
        Add("manage", Res.Nav_Manage);
        Add("builds", Res.Nav_Builds);
        Add("mode", Res.Nav_Mode);
        Add("fixes", Res.Nav_Fixes);
        Add("plugin", "Plugin");

        NavList.Children.Add(new Border { Height = 8 });

        var restart = new Button { Content = Res.Nav_RestartSteam, Classes = { "nav" } };
        restart.Click += (_, _) => _vm.RestartSteamCommand.Execute(null);
        NavList.Children.Add(restart);

        Add("downloads", Res.Nav_Downloads);
        Add("settings", Res.Nav_Settings);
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
                IsVisible = false,
            };
            try { _tray.Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://LuaTools/Assets/icon.ico"))); }
            catch { /* icon decode unsupported: some trays still show a placeholder */ }
            _tray.Clicked += (_, _) => RestoreFromTray();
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
            Hide();
            _tray.IsVisible = true;
            return;
        }

        _tray?.Dispose();
    }

    private void ExitApp()
    {
        _reallyExiting = true;
        if (_tray is not null) _tray.IsVisible = false;
        Close();
    }

    public void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        if (_tray is not null) _tray.IsVisible = false;
        Activate();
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
