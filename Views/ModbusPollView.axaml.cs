using System;
using System.ComponentModel;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Gekpull.ViewModels;

namespace Gekpull.Views;

public partial class ModbusPollView : UserControl
{
    private ModbusPollViewModel? _vm;
    private bool _syncing;

    public ModbusPollView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_vm is not null)
                _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm = DataContext as ModbusPollViewModel;
            if (_vm is not null)
                _vm.PropertyChanged += OnVmPropertyChanged;
            SyncSelectionFromVm();
        };
    }

    /// <summary>The table holds rows and group headers, so its selection is mirrored by hand (headers are never selected).</summary>
    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ModbusPollViewModel.SelectedRow))
            SyncSelectionFromVm();
    }

    private void SyncSelectionFromVm()
    {
        if (_syncing || _vm is null)
            return;
        var row = _vm.SelectedRow;
        if (row is null ? Table.SelectedItems?.Count > 0 : Table.SelectedItems?.Contains(row) != true)
        {
            _syncing = true;
            try { Table.SelectedItem = row; }
            finally { _syncing = false; }
        }
    }

    private void OnTableContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        bool header = e.Container.DataContext is RegisterGroupHeader;
        e.Container.Classes.Set("header", header);
        e.Container.Focusable = !header;
    }

    /// <summary>Mirrors the table's multi-selection into the view model (inspector cards, format toolbar).</summary>
    private void OnTableSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_vm is null || sender is not ListBox list)
            return;
        // group headers aren't selectable
        foreach (var h in e.AddedItems.OfType<RegisterGroupHeader>().ToList())
            list.SelectedItems?.Remove(h);
        var rows = list.SelectedItems?.OfType<RegisterItemViewModel>().ToList() ?? [];
        _vm.SetSelection(rows);
        if (_syncing)
            return;
        _syncing = true;
        try
        {
            _vm.SelectedRow = list.SelectedItem as RegisterItemViewModel ?? rows.LastOrDefault();
        }
        finally { _syncing = false; }
    }

    /// <summary>Enter applies the start address (the box otherwise applies it when it loses focus).</summary>
    private void OnStartAddressKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is TextBox box)
            BindingOperations.GetBindingExpressionBase(box, TextBox.TextProperty)?.UpdateSource();
    }

    private async void OnExportMap(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ModbusPollViewModel vm)
            await MapFiles.ExportAsync(this, $"{vm.Name} map", vm.ExportMap);
    }

    private async void OnImportMap(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ModbusPollViewModel vm)
            await MapFiles.ImportAsync(this, vm.ImportMap);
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
    /// <summary>Enter on a selected row opens the Write Value dialog, like a double-click (keyboard access).</summary>
    private void OnTableKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Return && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            OnWriteValue(sender, e);
        }
    }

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
