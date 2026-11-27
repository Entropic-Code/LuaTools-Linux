using Avalonia.Controls;
using LuaToolsGui.Services;

namespace LuaToolsGui.Views;

public partial class OnboardingView : UserControl
{
    public OnboardingView()
    {
        InitializeComponent();

        // The two choices below sign-in install Windows DLL loaders (OST/BST, the winmm plugin).
        // There is nothing on Linux for either to install, and offering them only produced two error
        // toasts plus a needless Steam restart, so the overlay keeps just the sign-in step.
        if (!Platform.IsWindows)
        {
            RecommendedCard.IsVisible = false;
            PluginCard.IsVisible = false;
        }
    }
}
