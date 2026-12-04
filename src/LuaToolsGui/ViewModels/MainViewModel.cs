using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LuaToolsGui.Services;

namespace LuaToolsGui.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly AuthService _auth;
    private readonly SteamService _steam;

    /// <summary>The first-run welcome overlay VM (hosted at the window root, shown via its IsOpen).</summary>
    public OnboardingViewModel Onboarding { get; }

    /// <summary>Linux nav-pane progress strip (downloads / SLS / plugin). Bound from MainWindow.</summary>
    public SidebarActivityService Activity { get; }

    /// <summary>App version shown in the nav pane footer, e.g. "v1.0.1". Read from the assembly.</summary>
    public string VersionLabel { get; } = $"v{ReadVersion()}";

    private static string ReadVersion()
    {
        // InformationalVersion carries the csproj <Version> (may have a "+commit" suffix. Trim it).
        var info = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var ver = info ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "?";
        int plus = ver.IndexOf('+');
        return plus >= 0 ? ver[..plus] : ver;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRealUser))]
    [NotifyPropertyChangedFor(nameof(FooterStatus))]
    private bool _isGuest = true;

    public bool IsRealUser => !IsGuest;

    /// <summary>Bottom-of-pane line: version plus auth state. No username shown (privacy).</summary>
    public string FooterStatus => $"{VersionLabel} · {(IsGuest ? Resources.Strings.Nav_Footer_Guest : Resources.Strings.Nav_Footer_LoggedIn)}";

    [ObservableProperty] private bool _isSigningIn;
    [ObservableProperty] private string? _signInError;

    public MainViewModel(AuthService auth, SteamService steam, OnboardingViewModel onboarding,
        SidebarActivityService activity)
    {
        _auth = auth;
        _steam = steam;
        Onboarding = onboarding;
        Activity = activity;
        _auth.AuthStateChanged += () => IsGuest = _auth.IsGuest;
    }

    public async Task InitializeAsync()
    {
        await _auth.InitializeAsync();
        IsGuest = _auth.IsGuest;
    }

    private CancellationTokenSource? _signInCts;

    [RelayCommand]
    private async Task SignInAsync()
    {
        if (IsSigningIn) return;
        IsSigningIn = true;
        SignInError = null;

        var cts = new CancellationTokenSource();
        _signInCts = cts;
        try
        {
            await _auth.SignInAsync(cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Closing the browser leaves the localhost listener waiting; Cancel is the escape hatch.
            // Just return to idle — the sign-in button reappearing is the confirmation.
        }
        catch (Exception ex)
        {
            SignInError = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_signInCts, cts)) _signInCts = null;
            cts.Dispose();
            IsSigningIn = false;
        }
    }

    /// <summary>Abort a sign-in that is still waiting for the browser callback.</summary>
    [RelayCommand]
    private void CancelSignIn()
    {
        var cts = _signInCts;
        if (cts is null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { /* already finished */ }
    }

    /// <summary>Confirm, then kill + relaunch Steam so newly added/removed luas take effect.</summary>
    [RelayCommand]
    private async Task RestartSteam()
    {
        if (!await Platform.ConfirmAsync(
                Resources.Strings.Manage_RestartSteam_Title,
                Resources.Strings.Main_RestartSteam_Ask))
            return;

        if (!_steam.RestartSteam())
            await Platform.AlertAsync(
                Resources.Strings.Manage_RestartSteam_Title,
                Resources.Strings.Manage_RestartSteam_Failed, MessageKind.Warning);
    }
}
