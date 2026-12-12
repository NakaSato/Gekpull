using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Gekpull.ViewModels;

namespace Gekpull.Views;

public partial class ModbusPollView : UserControl
{
    public ModbusPollView() => InitializeComponent();

    /// <summary>Mirrors the table's multi-selection into the view model (inspector cards, format toolbar).</summary>
    private void OnTableSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is ModbusPollViewModel vm && sender is ListBox list)
            vm.SetSelection(list.SelectedItems?.OfType<RegisterItemViewModel>() ?? []);
    }

    private async void OnStartLog(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ModbusPollViewModel vm || TopLevel.GetTopLevel(this) is not { } top)
            return;
        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = $"Log {vm.Name} to CSV",
            SuggestedFileName = $"{vm.Name} {DateTime.Now:yyyy-MM-dd HHmm}.csv",
            DefaultExtension = "csv",
            FileTypeChoices = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }],
            ShowOverwritePrompt = false, // an existing file is appended to
        });
        if (file?.TryGetLocalPath() is { } path)
            vm.StartCsvLog(path);
    }

    /// <summary>Opens the write dialog for the selected row (double-click or the row editor's button).</summary>
    private async void OnWriteValue(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ModbusPollViewModel vm || vm.SelectedRow is not { } row || TopLevel.GetTopLevel(this) is not Window owner)
            return;
        if (row.IsContinuation)
        {
            int i = vm.Registers.IndexOf(row);
            while (i > 0 && vm.Registers[i].IsContinuation)
                i--;
            row = vm.Registers[i]; // write the value this word belongs to
        }
        await new WriteValueDialog { DataContext = new WriteValueViewModel(vm, row) }.ShowDialog(owner);
    }
}
