using Avalonia.Controls;
using LuaToolsGui.ViewModels;

namespace LuaToolsGui.Views;

/// <summary>
/// In-app launch-option editor (Manage flyout). Entry list on the left, fields for the selected entry
/// on the right. Hosted as an overlay on <see cref="MainWindow"/> — not a separate OS window.
/// </summary>
public partial class LaunchOptionsDialog : UserControl
{
    private readonly LaunchOptionsViewModel _viewModel;
    private readonly TaskCompletionSource _closed =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task ClosedTask => _closed.Task;

    public LaunchOptionsDialog(LaunchOptionsViewModel viewModel, long appId, string? gameName)
    {
        InitializeComponent();
        DataContext = _viewModel = viewModel;

        // The VM owns the outcome; the host just dismisses the overlay when told to.
        _viewModel.CloseWith = _ => _closed.TrySetResult();

        long id = appId;
        string name = gameName ?? "";
        Loaded += async (_, _) => await _viewModel.LoadAsync(id, name);
    }
}
