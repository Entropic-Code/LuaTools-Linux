using Avalonia.Controls;
using Avalonia.Input;
using LuaToolsGui.ViewModels;

namespace LuaToolsGui.Views;

public partial class SettingsView : UserControl
{
    public SettingsView() => InitializeComponent();

    private void OpenHubcap_Click(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm) vm.OpenHubcapCommand.Execute(null);
    }
}
