using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LuaToolsGui.Services;

namespace LuaToolsGui.ViewModels;

/// <summary>
/// "Plugin" page: the store-page plugin MANAGER. The app no longer bundles the frontend. It installs,
/// updates, and removes the LuaTools plugin (the "Add via LuaTools" button on Steam store pages) by
/// downloading it from GitHub releases via <see cref="PluginInstallerService"/>. One install path
/// (LuaLoader); if the Millennium mod is present it just coexists (and install disables Millennium's own
/// redundant luatools plugin).
/// </summary>
public partial class PluginViewModel : ObservableObject
{
    private readonly PluginInstallerService _installer;
    private readonly ToastService _toast;
    private readonly SidebarActivityService _activity;

    private const string ActivityKey = "plugin";

    public PluginViewModel(PluginInstallerService installer, ToastService toast,
        SidebarActivityService activity)
    {
        _installer = installer;
        _toast = toast;
        _activity = activity;
    }

    [ObservableProperty] private string _installedVersion = "—";
    [ObservableProperty] private string _latestVersion = "—";
    [ObservableProperty] private string _frontendStatus = Resources.Strings.Plugin_Checking;
    [ObservableProperty] private string _dllStatus = Resources.Strings.Plugin_Checking;

    // Per-component status flags: drive the colored status icons in the view (green check / amber
    // warning / grey dismiss). The *Status strings above stay the row label text.
    [ObservableProperty] private bool _frontendInstalled;
    [ObservableProperty] private bool _dllOk;
    [ObservableProperty] private bool _dllOutOfDate;
    [ObservableProperty] private bool _dllNotInstalled = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InstallButtonText))]
    [NotifyPropertyChangedFor(nameof(InstallIsPrimary))]
    [NotifyPropertyChangedFor(nameof(ShowUpToDate))]
    [NotifyPropertyChangedFor(nameof(CanUninstall))]
    private bool _isInstalled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InstallButtonText))]
    [NotifyPropertyChangedFor(nameof(InstallIsPrimary))]
    [NotifyPropertyChangedFor(nameof(ShowUpToDate))]
    private bool _updateAvailable;

    /// <summary>True when the install button should be the loud green primary CTA. Only when there's an
    /// actionable state (fresh install or an update). A healthy up-to-date "Reinstall" stays secondary.</summary>
    public bool InstallIsPrimary => !IsInstalled || UpdateAvailable;

    /// <summary>Green "Up to date" pill on the version line. Only when installed and nothing to update.</summary>
    public bool ShowUpToDate => IsInstalled && !UpdateAvailable;

    /// <summary>True when the Millennium mod is detected. Shown as a "coexisting" info line, not a card.</summary>
    [ObservableProperty] private bool _millenniumCoexisting;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NotBusy))]
    [NotifyPropertyChangedFor(nameof(CanUninstall))]
    private bool _isBusy;
    public bool NotBusy => !IsBusy;

    /// <summary>The Loader row describes the Windows winmm.dll proxy; Linux injects over CDP and has no
    /// such file, so the row is hidden instead of permanently reading "Not installed".</summary>
    public bool ShowLoaderRow => Platform.IsWindows;
    public bool CanUninstall => IsInstalled && !IsBusy;

    [ObservableProperty] private double _progress;
    [ObservableProperty] private bool _isProgressIndeterminate;

    /// <summary>Non-null shows a small info/error line under the buttons (e.g. offline).</summary>
    [ObservableProperty] private string? _statusLine;

    public string InstallButtonText => !IsInstalled
        ? Resources.Strings.Plugin_Btn_Install
        : UpdateAvailable ? Resources.Strings.Plugin_Btn_Update : Resources.Strings.Plugin_Btn_Reinstall;

    public async Task LoadAsync() => await RefreshAsync(force: false);

    private async Task RefreshAsync(bool force)
    {
        var st = await _installer.GetStatusAsync(force);
        // Linux has no loader DLL to check: the hosted CDP injector IS the loader there, so the frontend
        // alone is a complete install. Keeping the Windows rule would leave the page permanently at
        // "Install" with no way to uninstall.
        IsInstalled = st.FrontendInstalled && (st.DllInstalled || !Platform.IsWindows);
        InstalledVersion = st.InstalledTag ?? (IsInstalled ? Resources.Strings.Plugin_Version_Unknown : "—");
        LatestVersion = st.Offline ? Resources.Strings.Plugin_Version_Offline : (st.LatestTag ?? "—");
        FrontendInstalled = st.FrontendInstalled;
        FrontendStatus = st.FrontendInstalled ? Resources.Strings.Plugin_Status_Installed : Resources.Strings.Plugin_Status_NotInstalled;
        DllOk = st.DllInstalled && st.DllMatches;
        DllOutOfDate = st.DllInstalled && !st.DllMatches;
        DllNotInstalled = !st.DllInstalled;
        DllStatus = !st.DllInstalled
            ? Resources.Strings.Plugin_Status_NotInstalled
            : st.DllMatches ? Resources.Strings.Plugin_Status_UpToDate : Resources.Strings.Plugin_Status_OutOfDate;
        UpdateAvailable = st.UpdateAvailable;
        MillenniumCoexisting = st.MillenniumPresent;
        // Offline takes priority (it's the more actionable/common case); the port warning is secondary and
        // only worth surfacing once we actually know install state, not on every offline check.
        StatusLine = st.Offline ? Resources.Strings.Plugin_Status_OfflineCheck
            : st.Port8080Busy ? Resources.Strings.Plugin_Status_Port8080Busy
            : !Platform.IsWindows && st.FrontendInstalled && !await CdpUpAsync()
                ? Resources.Strings.Plugin_Status_LinuxRestartSteam
            : null;
    }

    private static readonly HttpClient CdpProbe = AppHttp.Create(TimeSpan.FromMilliseconds(400));

    /// <summary>Is Steam's own CDP endpoint answering? On Linux that is the plugin's whole transport, so
    /// "installed but nothing on 8080" means Steam was started without the debug flag.</summary>
    private static async Task<bool> CdpUpAsync()
    {
        try
        {
            var body = await CdpProbe.GetStringAsync("http://127.0.0.1:8080/json");
            return body.TrimStart().StartsWith('[');
        }
        catch { return false; }
    }

    private static Task<bool> ConfirmSteamRestart() =>
        // Linux installs only touch the frontend folder; Steam is never stopped, so there is nothing to
        // warn about. The restart that IS needed (to get the debug flag) is offered as a status hint.
        !Platform.IsWindows ? Task.FromResult(true) : Platform.ConfirmAsync(
            Resources.Strings.Plugin_Confirm_RestartCaption,
            Resources.Strings.Plugin_Confirm_RestartBody, MessageKind.Warning);

    private IProgress<double?> MakeProgress() => new Progress<double?>(p =>
    {
        if (p is null) { IsProgressIndeterminate = true; }
        else { IsProgressIndeterminate = false; Progress = p.Value * 100; }
        _activity.Report(ActivityKey, p);
    });

    [RelayCommand]
    private async Task Install()
    {
        if (IsBusy) return;
        if (!await ConfirmSteamRestart()) return;

        IsBusy = true;
        IsProgressIndeterminate = true;
        Progress = 0;
        _activity.Begin(ActivityKey);
        try
        {
            var (ok, error) = await _installer.InstallAsync(MakeProgress());
            _toast.Show(Resources.Strings.Plugin_Toast_Title, ok
                ? (Platform.IsWindows ? Resources.Strings.Plugin_Toast_Installed : Resources.Strings.Plugin_Toast_InstalledLinux)
                : string.Format(Resources.Strings.Plugin_Toast_InstallFailed, error), error: !ok);
        }
        finally
        {
            _activity.End(ActivityKey);
            IsBusy = false;
            await RefreshAsync(force: true);
        }
    }

    [RelayCommand]
    private async Task Uninstall()
    {
        if (IsBusy || !IsInstalled) return;
        if (!await ConfirmSteamRestart()) return;

        IsBusy = true;
        IsProgressIndeterminate = true;
        _activity.Begin(ActivityKey);
        try
        {
            var (ok, error) = await _installer.UninstallAsync();
            _toast.Show(Resources.Strings.Plugin_Toast_Title, ok
                ? (Platform.IsWindows ? Resources.Strings.Plugin_Toast_Removed : Resources.Strings.Plugin_Toast_RemovedLinux)
                : string.Format(Resources.Strings.Plugin_Toast_UninstallFailed, error), error: !ok);
        }
        finally
        {
            _activity.End(ActivityKey);
            IsBusy = false;
            await RefreshAsync(force: true);
        }
    }

    [RelayCommand]
    private async Task CheckForUpdates()
    {
        if (IsBusy) return;
        IsBusy = true;
        IsProgressIndeterminate = true;
        _activity.Begin(ActivityKey);
        try
        {
            await RefreshAsync(force: true);
            if (StatusLine is null)
                _toast.Show(Resources.Strings.Plugin_Toast_Title,
                    UpdateAvailable ? Resources.Strings.Plugin_Toast_UpdateAvailable : Resources.Strings.Plugin_Toast_UpToDate);
        }
        finally
        {
            _activity.End(ActivityKey);
            IsBusy = false;
        }
    }
}
