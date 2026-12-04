using Avalonia.Controls;
using Avalonia.Layout;
using LuaToolsGui.Services;

namespace LuaToolsGui.Views;

/// <summary>
/// In-app message card (title, body, buttons). Replaces the old separate <see cref="Window"/> dialog so
/// prompts share the main window's rounded chrome instead of popping a second OS surface.
/// </summary>
public partial class MessageDialog : UserControl
{
    private readonly TaskCompletionSource<MessageResult> _tcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public MessageResult Result { get; private set; } = MessageResult.None;

    public Task<MessageResult> ResultTask => _tcs.Task;

    public MessageDialog() : this("", "", MessageButtons.Ok, MessageKind.Info, MessageResult.Ok) { }

    public MessageDialog(string title, string body, MessageButtons buttons, MessageKind kind,
        MessageResult defaultResult)
    {
        InitializeComponent();
        TitleText.Text = title;
        BodyText.Text = body;

        switch (buttons)
        {
            case MessageButtons.OkCancel:
                Add("Cancel", MessageResult.Cancel);
                Add("OK", MessageResult.Ok, primary: true);
                break;
            case MessageButtons.YesNo:
                Add("No", MessageResult.No);
                Add("Yes", MessageResult.Yes, primary: true);
                break;
            case MessageButtons.YesNoCancel:
                Add("Cancel", MessageResult.Cancel);
                Add("No", MessageResult.No);
                Add("Yes", MessageResult.Yes, primary: true);
                break;
            default:
                Add("OK", MessageResult.Ok, primary: true);
                break;
        }
    }

    private void Add(string label, MessageResult result, bool primary = false)
    {
        var button = new Button
        {
            Content = label,
            MinWidth = 84,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            IsDefault = primary,
            IsCancel = result == MessageResult.Cancel,
        };
        if (primary) button.Classes.Add("accent");
        button.Click += (_, _) => Complete(result);
        Buttons.Children.Add(button);
    }

    private void Complete(MessageResult result)
    {
        Result = result;
        _tcs.TrySetResult(result);
    }
}
