using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using LuaToolsGui.Services;
using LuaToolsGui.ViewModels;

namespace LuaToolsGui.Views;

/// <summary>
/// Reusable drag-and-drop install box. Set its DataContext to a <see cref="DropInstallViewModel"/>;
/// it forwards dropped file paths (and dragged Steam/SteamDB links) to the VM.
/// </summary>
public partial class DropZone : UserControl
{
    private static readonly IBrush Idle = Brush.Parse("#0dffffff");
    private static readonly IBrush Hot = Brush.Parse("#2a3340");

    public DropZone()
    {
        InitializeComponent();
        AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    private DropInstallViewModel? Vm => DataContext as DropInstallViewModel;

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        bool hasFiles = e.Data.Contains(DataFormats.Files);
        bool hasText = e.Data.Contains(DataFormats.Text);
        e.DragEffects = hasFiles || hasText ? DragDropEffects.Copy : DragDropEffects.None;
        if (Vm is not null) Vm.IsDragOver = hasFiles || hasText;
        Box.Background = hasFiles || hasText ? Hot : Idle;
        e.Handled = true;
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        if (Vm is not null) Vm.IsDragOver = false;
        Box.Background = Idle;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (Vm is not { } vm) return;
        vm.IsDragOver = false;
        Box.Background = Idle;
        e.Handled = true;

        var files = e.Data.GetFiles();
        if (files is not null)
        {
            var paths = files.Select(f => f.TryGetLocalPath())
                             .Where(p => !string.IsNullOrEmpty(p))
                             .Select(p => p!)
                             .ToList();
            if (paths.Count > 0)
            {
                await vm.HandleDropAsync(paths);
                return;
            }
        }

        // A dragged SteamDB / Steam link → install that appid, same as luatools://install/<id>.
        string? text = e.Data.Get(DataFormats.Text) as string;
        await vm.TryHandleLinkAsync(text);
    }

    private async void OnBrowseClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || TopLevel.GetTopLevel(this)?.StorageProvider is not { } sp) return;

        var files = await sp.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = LuaToolsGui.Resources.Strings.Drop_Picker_Title,
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType("Lua/zip") { Patterns = ["*.lua", "*.zip"] }],
        });

        var paths = files.Select(f => f.TryGetLocalPath())
                         .Where(p => !string.IsNullOrEmpty(p))
                         .Select(p => p!)
                         .ToList();
        if (paths.Count > 0) await vm.HandleDropAsync(paths);
    }
}
