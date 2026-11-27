using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using LuaToolsGui.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace LuaToolsGui.Views;

/// <summary>
/// Builds each page control with its singleton view model. Pages are created once and cached by the
/// main window, mirroring the WPF NavigationView's per-page singletons.
/// </summary>
internal static class PageFactory
{
    public static Control Create(string key, IServiceProvider services) => key switch
    {
        "home" => new HomeView { DataContext = services.GetRequiredService<HomeViewModel>() },
        "add" => new DownloadView { DataContext = services.GetRequiredService<DownloadViewModel>() },
        "downloads" => new DownloadsView { DataContext = services.GetRequiredService<DownloadsViewModel>() },
        "manage" => new ManageView { DataContext = services.GetRequiredService<ManageViewModel>() },
        "builds" => new BuildsView { DataContext = services.GetRequiredService<BuildsViewModel>() },
        "mode" => new ModeView { DataContext = services.GetRequiredService<ModeViewModel>() },
        "fixes" => new FixesView { DataContext = services.GetRequiredService<FixesViewModel>() },
        "plugin" => new PluginView { DataContext = services.GetRequiredService<PluginViewModel>() },
        "settings" => new SettingsView { DataContext = services.GetRequiredService<SettingsViewModel>() },
        _ => Missing(key),
    };

    private static Control Missing(string key) => new StackPanel
    {
        Margin = new Avalonia.Thickness(32),
        Spacing = 8,
        Children =
        {
            new TextBlock { Text = key, Classes = { "page-title" } },
            new TextBlock { Text = "This page has not been ported yet.", Classes = { "muted" } },
        },
    };
}
