using Avalonia.Controls;
using Avalonia.Interactivity;
using LuaToolsGui.ViewModels;

namespace LuaToolsGui.Views;

public partial class DownloadView : UserControl
{
    public DownloadView() => InitializeComponent();

    private void Featured_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: FeaturedItem item } && DataContext is DownloadViewModel vm)
            vm.SelectFeaturedCommand.Execute(item);
    }
}
