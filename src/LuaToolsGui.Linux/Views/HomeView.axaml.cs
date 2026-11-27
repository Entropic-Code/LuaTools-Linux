using Avalonia.Controls;
using Avalonia.Interactivity;
using LuaToolsGui.ViewModels;

namespace LuaToolsGui.Views;

public partial class HomeView : UserControl
{
    public HomeView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) =>
        {
            if (DataContext is HomeViewModel vm) _ = vm.LoadAsync();
        };
    }

    private void Recent_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: LuaTileViewModel tile } && DataContext is HomeViewModel vm)
            vm.OpenGameCommand.Execute(tile);
    }
}
