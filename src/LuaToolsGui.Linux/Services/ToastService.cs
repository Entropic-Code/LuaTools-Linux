using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace LuaToolsGui.Services;

/// <summary>One toast in the bottom-right stack.</summary>
public partial class ToastItem : ObservableObject
{
    public ToastItem(string title, string message, bool error, string? actionLabel, Action? onAction)
    {
        Title = title;
        Message = message;
        Error = error;
        ActionLabel = actionLabel;
        ActionCommand = onAction is null ? null : new RelayCommand(onAction);
    }

    public string Title { get; }
    public string Message { get; }
    public bool Error { get; }
    public string? ActionLabel { get; }
    public IRelayCommand? ActionCommand { get; }
    public bool HasAction => ActionCommand is not null;

    [ObservableProperty] private bool _isVisible = true;
}

/// <summary>
/// App-wide bottom-right toast feedback (the Avalonia counterpart of the WPF Snackbar wrapper).
/// Safe to call from any thread; the window binds <see cref="Items"/> directly.
/// </summary>
public class ToastService
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(3);

    public ObservableCollection<ToastItem> Items { get; } = [];

    /// <summary>Show a transient toast (auto-dismiss).</summary>
    public void Show(string title, string message, bool error = false)
    {
        Platform.Post(() =>
        {
            var item = new ToastItem(title, message, error, null, null);
            Items.Add(item);
            _ = DismissLater(item);
        });
    }

    /// <summary>Show a PERSISTENT toast with an action button (no auto-dismiss; user-closable).</summary>
    public void ShowAction(string title, string message, string actionLabel, Action onAction, bool error = false)
    {
        Platform.Post(() => Items.Add(new ToastItem(title, message, error, actionLabel, onAction)));
    }

    public void Dismiss(ToastItem item) => Platform.Post(() => Items.Remove(item));

    private async Task DismissLater(ToastItem item)
    {
        await Task.Delay(Lifetime);
        Platform.Post(() => Items.Remove(item));
    }
}
