using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using LuaToolsGui.Services;

namespace LuaToolsGui.Views;

/// <summary>
/// The Avalonia stand-in for MessageBox: title, wrapped body, and the buttons the caller asked for.
/// <see cref="Result"/> is set before the window closes, so awaiting ShowDialog then reading it is safe.
/// </summary>
public partial class MessageDialog : Window
{
    public MessageResult Result { get; private set; }

    public MessageDialog() : this("", "", MessageButtons.Ok, MessageKind.Info, MessageResult.Ok) { }

    public MessageDialog(string title, string body, MessageButtons buttons, MessageKind kind,
        MessageResult defaultResult)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        BodyText.Text = body;
        Result = MessageResult.None;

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
        button.Click += (_, _) => Close(result);
        Buttons.Children.Add(button);
    }

    private void Close(MessageResult result)
    {
        Result = result;
        Close();
    }
}
