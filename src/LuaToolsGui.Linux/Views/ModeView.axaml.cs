using Avalonia.Controls;
using Avalonia.Interactivity;
using LuaToolsGui.Services;
using LuaToolsGui.ViewModels;

namespace LuaToolsGui.Views;

public partial class ModeView : UserControl
{
    public ModeView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) =>
        {
            if (DataContext is ModeViewModel vm) _ = vm.LoadAsync();
        };
    }

    private void InstallCard_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ModeCardViewModel card } && DataContext is ModeViewModel vm)
            vm.InstallCommand.Execute(card);
    }
}
