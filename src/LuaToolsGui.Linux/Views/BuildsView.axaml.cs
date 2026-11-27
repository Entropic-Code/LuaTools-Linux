using Avalonia.Controls;
using LuaToolsGui.ViewModels;

namespace LuaToolsGui.Views;

public partial class BuildsView : UserControl
{
    public BuildsView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) =>
        {
            if (DataContext is BuildsViewModel vm && !vm.HasItems) _ = vm.LoadAsync();
        };
    }
}
