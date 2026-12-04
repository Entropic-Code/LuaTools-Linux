using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LuaToolsGui.Models;
using LuaToolsGui.Services;

namespace LuaToolsGui.ViewModels;

/// <summary>
/// First-run welcome overlay. Shown once (gated by <see cref="CacheService.OnboardingComplete"/>) over the
/// whole app: offers Discord sign-in, "apply recommended settings" (BetterSteamTools + FastFetch) and
/// "install the plugin" (Windows), or slsteam-moon (Linux), then applies the chosen actions on "Let's go!"
/// and dismisses.
/// </summary>
public partial class OnboardingViewModel : ObservableObject
{
    private readonly AuthService _auth;
    private readonly CacheService _cache;
    private readonly SettingsService _settings;
    private readonly UnlockerService _unlocker;
    private readonly SteamService _steam;
    private readonly PluginInstallerService _installer;
    private readonly ToastService _toast;
    private readonly SlsSteamInstallerService _slsInstaller;
    private readonly SlsSteamService _sls;
    private readonly SidebarActivityService _activity;

    public OnboardingViewModel(AuthService auth, CacheService cache, SettingsService settings,
        UnlockerService unlocker, SteamService steam, PluginInstallerService installer, ToastService toast,
        SlsSteamInstallerService slsInstaller, SlsSteamService sls, SidebarActivityService activity)
    {
        _auth = auth;
        _cache = cache;
        _settings = settings;
        _unlocker = unlocker;
        _steam = steam;
        _installer = installer;
        _toast = toast;
        _slsInstaller = slsInstaller;
        _sls = sls;
        _activity = activity;
        _auth.AuthStateChanged += () => IsSignedIn = _auth.IsSignedIn;
        IsSignedIn = _auth.IsSignedIn;
        // Linux: offer SLSsteam instead of Windows unlocker/plugin choices.
        if (!Platform.IsWindows)
        {
            ApplyRecommended = false;
            InstallPlugin = false;
            InstallSls = !_sls.IsAvailable;
        }
    }

    /// <summary>Whether the overlay is visible. Set true by App on a fresh first launch.</summary>
    [ObservableProperty] private bool _isOpen;

    /// <summary>Set by App: refresh the Home dashboard after onboarding applies its actions (so the mode
    /// and plugin status tiles reflect the fresh install).</summary>
    public Func<Task>? RefreshHome { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGuest))]
    private bool _isSignedIn;
    public bool IsGuest => !IsSignedIn;

    [ObservableProperty] private bool _isSigningIn;

    // The yes/no choices: Windows defaults both on; Linux uses InstallSls instead.
    [ObservableProperty] private bool _applyRecommended = true;
    [ObservableProperty] private bool _installPlugin = true;
    [ObservableProperty] private bool _installSls = true;

    public bool ShowWindowsChoices => Platform.IsWindows;
    public bool ShowSlsChoice => !Platform.IsWindows;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NotBusy))]
    private bool _isBusy;
    public bool NotBusy => !IsBusy;

    /// <summary>Sign-in error text (shown under the sign-in button); null when none.</summary>
    [ObservableProperty] private string? _statusLine;

    [RelayCommand]
    private void SetApplyRecommended(bool value) => ApplyRecommended = value;

    [RelayCommand]
    private void SetInstallPlugin(bool value) => InstallPlugin = value;

    [RelayCommand]
    private async Task SignIn()
    {
        if (IsSigningIn) return;
        IsSigningIn = true;
        StatusLine = null;

        var cts = new CancellationTokenSource();
        _signInCts = cts;
        try { await _auth.SignInAsync(cts.Token); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // User cancelled while waiting for the browser; return to idle silently.
        }
        catch (Exception ex) { StatusLine = ex.Message; }
        finally
        {
            if (ReferenceEquals(_signInCts, cts)) _signInCts = null;
            cts.Dispose();
            IsSigningIn = false;
        }
    }

    private CancellationTokenSource? _signInCts;

    /// <summary>Abort a sign-in that is still waiting for the browser callback.</summary>
    [RelayCommand]
    private void CancelSignIn()
    {
        var cts = _signInCts;
        if (cts is null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { /* already finished */ }
    }

    /// <summary>"Let's go!". Mark onboarding done, close the overlay immediately, then apply the chosen
    /// actions in the background. Closing first means a long-running (Steam-restarting) install can never
    /// leave the welcome dialog stuck.</summary>
    [RelayCommand]
    private void Finish()
    {
        if (IsBusy) return;
        bool applyRecommended = ApplyRecommended;
        bool installPlugin = InstallPlugin;
        bool installSls = InstallSls;

        _cache.OnboardingComplete = true; // seen, never show again
        IsOpen = false;                    // dismiss now, before any slow work

        if (applyRecommended || installPlugin || installSls)
            _ = ApplyChoicesAsync(applyRecommended, installPlugin, installSls);
    }

    /// <summary>Applies the recommended-settings / plugin / SLSsteam choices in the background
    /// (best-effort, with toasts). Runs after the overlay is already closed.</summary>
    private async Task ApplyChoicesAsync(bool applyRecommended, bool installPlugin, bool installSls)
    {
        IsBusy = true;
        _toast.Show(Resources.Strings.Onboarding_Title, Resources.Strings.Onboarding_Applying);
        _activity.Begin("onboarding");
        try
        {
            // Close Steam ONCE up front so installs run against a stopped Steam, then relaunch once.
            await Task.Run(_steam.StopSteam);

            if (applyRecommended)
            {
                _settings.FastFetch = true;
                var result = await _unlocker.InstallAsync(UnlockerMode.Bst); // the Recommended mode
                if (!result.Success)
                    _toast.Show(Resources.Strings.Onboarding_Title, result.Error ?? "", error: true);
            }

            if (installPlugin)
            {
                var prog = new Progress<double?>(p => _activity.Report("onboarding", p));
                var (ok, error) = await _installer.InstallAsync(prog);
                if (!ok)
                    _toast.Show(Resources.Strings.Onboarding_Title, error ?? "", error: true);
            }

            if (installSls)
            {
                // Default Linux loader is slsteam-moon so Steam can size/download content itself.
                var prog = new Progress<double?>(p => _activity.Report("onboarding", p));
                var (ok, error) = await _slsInstaller.InstallMoonAsync(prog);
                if (!ok)
                    _toast.Show(Resources.Strings.Moon_Toast_Title,
                        string.Format(Resources.Strings.Moon_Toast_Failed, error ?? ""), error: true);
                else
                    _toast.Show(Resources.Strings.Moon_Toast_Title, Resources.Strings.Moon_Toast_Installed);
            }

            await Task.Run(_steam.StartSteam);
        }
        catch (Exception ex)
        {
            _toast.Show(Resources.Strings.Onboarding_Title, ex.Message, error: true);
        }
        finally
        {
            _activity.End("onboarding");
            IsBusy = false;
            // Refresh the Home dashboard so the mode + plugin status tiles reflect what we just installed.
            if (RefreshHome is not null)
                try { await RefreshHome(); } catch { /* best effort */ }
        }
    }
}
