using Avalonia.Controls;

namespace LuaToolsGui.Views;

/// <summary>
/// Shown before any service/window setup, so a menu launch has something on screen immediately while
/// the rest of the client is built.
/// </summary>
public partial class SplashWindow : Window
{
    public SplashWindow() => InitializeComponent();
}
