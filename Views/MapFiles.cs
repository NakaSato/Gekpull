using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Gekpull.Services;

namespace Gekpull.Views;

/// <summary>File pickers and result messages for register-map import/export (.xlsx), shared by the poll and simulator views.</summary>
public static class MapFiles
{
    private static readonly FilePickerFileType Xlsx = new("Excel workbook") { Patterns = ["*.xlsx"] };

    public static async Task ExportAsync(Control from, string suggestedName, Func<string, string> export)
    {
        if (TopLevel.GetTopLevel(from) is not Window owner)
            return;
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export register map",
            SuggestedFileName = suggestedName + ".xlsx",
            DefaultExtension = "xlsx",
            FileTypeChoices = [Xlsx],
        });
        if (file?.TryGetLocalPath() is not { } path)
            return;
        try
        {
            await MessageDialog.ShowAsync(owner, "Export register map", export(path), []);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            await MessageDialog.ShowAsync(owner, "Export register map", $"Can't write {System.IO.Path.GetFileName(path)}: {ex.Message}", []);
        }
    }

    public static async Task ImportAsync(Control from, Func<string, MapImportResult> import)
    {
        if (TopLevel.GetTopLevel(from) is not Window owner)
            return;
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import register map",
            AllowMultiple = false,
            FileTypeFilter = [Xlsx],
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path)
            return;
        var result = import(path);
        await MessageDialog.ShowAsync(owner, "Import register map", result.Summary, result.Errors);
    }
}
