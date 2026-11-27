using Avalonia.Controls;
using Avalonia.Interactivity;
using LuaToolsGui.ViewModels;

namespace LuaToolsGui.Views;

public partial class FixesView : UserControl
{
    public FixesView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) =>
        {
            if (DataContext is FixesViewModel vm && !vm.HasItems) _ = vm.LoadAsync();
        };
    }

    private void OpenGame_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: FixGameCardVm game } && DataContext is FixesViewModel vm)
            vm.OpenGameCommand.Execute(game);
    }
}
