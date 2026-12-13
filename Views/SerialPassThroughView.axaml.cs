using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Gekpull.Services;
using Gekpull.ViewModels;

namespace Gekpull.Views;

public partial class SerialPassThroughView : UserControl
{
    private SerialPassThroughViewModel? _vm;

    public SerialPassThroughView() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
            _vm.LinesAdded -= OnLinesAdded;
        _vm = DataContext as SerialPassThroughViewModel;
        if (_vm is not null)
            _vm.LinesAdded += OnLinesAdded;
    }

    private void OnLinesAdded(object? sender, EventArgs e)
    {
        if (_vm is { AutoScroll: true, Lines.Count: > 0 })
            List.ScrollIntoView(_vm.Lines.Count - 1);
    }

    private async void OnCopyPath(object? sender, RoutedEventArgs e)
    {
        if (_vm?.ApplicationPath is { } path && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            await clipboard.SetTextAsync(path);
    }

    private static readonly FilePickerFileType CaptureFiles = new("Gekpull serial capture") { Patterns = ["*" + SerialPassCaptureFile.Extension] };

    private async void OnSaveCapture(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || TopLevel.GetTopLevel(this) is not Window owner)
            return;
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save capture",
            SuggestedFileName = $"serial pass-through {DateTime.Now:yyyy-MM-dd HHmm}{SerialPassCaptureFile.Extension}",
            DefaultExtension = SerialPassCaptureFile.Extension.TrimStart('.'),
            FileTypeChoices = [CaptureFiles],
        });
        if (file?.TryGetLocalPath() is { } path)
            await Try(owner, "Save capture", () => _vm.SaveCaptureAsync(path));
    }

    private async void OnOpenCapture(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || TopLevel.GetTopLevel(this) is not Window owner)
            return;
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open capture",
            AllowMultiple = false,
            FileTypeFilter = [CaptureFiles],
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path)
            await Try(owner, "Open capture", () => _vm.OpenCaptureAsync(path));
    }

    private async void OnExportCsv(object? sender, RoutedEventArgs e) => await ExportAsync("CSV", "csv", p => _vm!.ExportCsv(p));

    private async void OnExportPcap(object? sender, RoutedEventArgs e) => await ExportAsync("PCAP", "pcap", p => _vm!.ExportPcap(p));

    private async Task ExportAsync(string kind, string ext, Action<string> export)
    {
        if (_vm is null || TopLevel.GetTopLevel(this) is not Window owner)
            return;
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = $"Export frames as {kind}",
            SuggestedFileName = $"serial pass-through {DateTime.Now:yyyy-MM-dd HHmm}.{ext}",
            DefaultExtension = ext,
            FileTypeChoices = [new FilePickerFileType(kind) { Patterns = [$"*.{ext}"] }],
        });
        if (file?.TryGetLocalPath() is { } path)
            await Try(owner, $"Export {kind}", () => { export(path); return Task.CompletedTask; });
    }

    private static async Task Try(Window owner, string title, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException or System.Text.Json.JsonException or FormatException)
        {
            await MessageDialog.ShowAsync(owner, title, ex.Message, []);
        }
    }
}
