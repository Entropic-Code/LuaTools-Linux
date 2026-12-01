using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using LuaToolsGui.Services.Downloads;

namespace LuaToolsGui.Services;

/// <summary>
/// Progress strip in the Linux nav pane footer: aggregates the download queue plus short-lived
/// installs/fetches (SLS, plugin, Add-page fetch, …) so the bar isn't tied to Discord sign-in.
/// </summary>
public sealed partial class SidebarActivityService : ObservableObject
{
    private readonly DownloadQueue _queue;
    private readonly Dictionary<string, double?> _ops = new(StringComparer.Ordinal);
    private readonly HashSet<DownloadItem> _hooked = [];

    public SidebarActivityService(DownloadQueue queue)
    {
        _queue = queue;
        _queue.StateChanged += Refresh;
        _queue.Items.CollectionChanged += OnItemsChanged;
        foreach (var item in _queue.Items)
            Hook(item);
        Refresh();
    }

    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private bool _isIndeterminate;

    /// <summary>Start (or refresh) a named background op. <paramref name="fraction01"/> null = indeterminate.</summary>
    public void Begin(string key, double? fraction01 = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        _ops[key] = fraction01;
        Refresh();
    }

    /// <summary>Update an op started with <see cref="Begin"/>. Null fraction keeps it indeterminate.</summary>
    public void Report(string key, double? fraction01)
    {
        if (!_ops.ContainsKey(key)) return;
        _ops[key] = fraction01;
        Refresh();
    }

    public void End(string key)
    {
        if (key is null) return;
        if (_ops.Remove(key)) Refresh();
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems is not null)
        {
            foreach (DownloadItem item in e.NewItems)
                Hook(item);
        }
        if (e.OldItems is not null)
        {
            foreach (DownloadItem item in e.OldItems)
                Unhook(item);
        }
        Refresh();
    }

    private void Hook(DownloadItem item)
    {
        if (!_hooked.Add(item)) return;
        item.PropertyChanged += OnItemPropertyChanged;
    }

    private void Unhook(DownloadItem item)
    {
        if (!_hooked.Remove(item)) return;
        item.PropertyChanged -= OnItemPropertyChanged;
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DownloadItem.Status)
            or nameof(DownloadItem.BytesRead)
            or nameof(DownloadItem.TotalBytes)
            or nameof(DownloadItem.Percent))
            Refresh();
    }

    private void Refresh()
    {
        // Downloads win when the queue has work — that's the main reason the strip exists.
        var item = _queue.Items.FirstOrDefault(i => i.ShowProgress)
                   ?? _queue.Items.FirstOrDefault(i => i.IsActive);
        if (item is not null)
        {
            IsActive = true;
            IsIndeterminate = item.IsIndeterminate
                              || item.Status is DownloadStatus.Queued
                                  or DownloadStatus.AwaitingConfirmation
                                  or DownloadStatus.Installing
                                  or DownloadStatus.Verifying;
            Progress = item.Percent;
            return;
        }

        if (_ops.Count > 0)
        {
            // Last writer wins when several installs overlap (rare).
            var fraction = _ops.Values.Last();
            IsActive = true;
            IsIndeterminate = fraction is null;
            Progress = fraction is { } f ? Math.Clamp(f * 100d, 0, 100) : 0;
            return;
        }

        IsActive = false;
        IsIndeterminate = false;
        Progress = 0;
    }
}
