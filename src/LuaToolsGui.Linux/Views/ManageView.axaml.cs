using Avalonia.Controls;
using Avalonia.Interactivity;
using LuaToolsGui.ViewModels;

namespace LuaToolsGui.Views;

public partial class ManageView : UserControl
{
    public ManageView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) =>
        {
            if (DataContext is ManageViewModel vm && !vm.HasItems) _ = vm.LoadAsync();
        };
    }

    private void OpenTile_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: LuaTileViewModel tile } && DataContext is ManageViewModel vm)
            vm.OpenDetailCommand.Execute(tile);
    }
}
