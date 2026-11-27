using Avalonia.Controls;
using LuaToolsGui.ViewModels;

namespace LuaToolsGui.Views;

/// <summary>
/// Modal launch-option editor, opened from the Manage flyout. Entry list on the left, fields for the
/// selected entry on the right.
/// </summary>
public partial class LaunchOptionsDialog : Window
{
    private readonly LaunchOptionsViewModel _viewModel;

    public LaunchOptionsDialog(LaunchOptionsViewModel viewModel, long appId, string? gameName)
    {
        InitializeComponent();
        DataContext = _viewModel = viewModel;

        // The VM owns the outcome; the window just closes when told to.
        _viewModel.CloseWith = _ => Close();

        Opened += async (_, _) => await _viewModel.LoadAsync(appId, gameName ?? "");
    }
}
