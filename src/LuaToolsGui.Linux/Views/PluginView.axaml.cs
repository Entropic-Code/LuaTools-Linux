using Avalonia.Controls;
using LuaToolsGui.ViewModels;

namespace LuaToolsGui.Views;

public partial class PluginView : UserControl
{
    public PluginView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) =>
        {
            if (DataContext is PluginViewModel vm) _ = vm.LoadAsync();
        };
    }
}
