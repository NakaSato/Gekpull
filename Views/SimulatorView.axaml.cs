using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Gekpull.Simulator;
using Gekpull.ViewModels;

namespace Gekpull.Views;

public partial class SimulatorView : UserControl
{
    public SimulatorView()
    {
        InitializeComponent();
    }

    private SimulatorViewModel? Vm => DataContext as SimulatorViewModel;

    /// <summary>Value cells commit on lost focus; Enter commits too, Escape puts the stored value back.</summary>
    private void OnValueKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox tb)
            return;
        if (e.Key == Key.Enter)
        {
            BindingOperations.GetBindingExpressionBase(tb, TextBox.TextProperty)?.UpdateSource();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && tb.DataContext is SimRegisterViewModel row)
        {
            Vm?.SelectedSlave?.Relayout(row.Table);
            e.Handled = true;
        }
    }

    /// <summary>Clicking into a value cell selects its row, so the editor panel follows.</summary>
    private void OnCellGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (sender is Control { DataContext: SimRegisterViewModel row } && Vm?.SelectedSlave is { } slave)
            slave.SelectedRow = row;
    }

    private void OnRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Control c && c.FindAncestorOfType<TextBox>(includeSelf: true) is not null)
            return; // double-click in a value cell selects text
        _ = EditGeneratorAsync();
    }

    private async void OnExportMap(object? sender, RoutedEventArgs e)
    {
        if (Vm?.SelectedSlave is { } slave)
            await MapFiles.ExportAsync(this, $"Unit {slave.UnitId} map", slave.ExportMap);
    }

    private async void OnImportMap(object? sender, RoutedEventArgs e)
    {
        if (Vm?.SelectedSlave is { } slave)
            await MapFiles.ImportAsync(this, slave.ImportMap);
    }

    private void OnEditGenerator(object? sender, RoutedEventArgs e) => _ = EditGeneratorAsync();

    private void OnClearGenerator(object? sender, RoutedEventArgs e)
    {
        if (Vm?.SelectedSlave is { SelectedRow: { } row } slave)
            slave.SetGenerator(row, GeneratorSettings.None);
    }

    private async System.Threading.Tasks.Task EditGeneratorAsync()
    {
        if (Vm?.SelectedSlave is not { SelectedRow: { IsContinuation: false } row } slave)
            return;
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;

        var target = $"Unit {slave.UnitId} · {(row.Table == SimTable.InputRegisters ? "Input" : "Holding")} register {row.Address} · {row.DisplayName} · {row.Format}";
        var dialog = new GeneratorDialog(new GeneratorDialogViewModel(row.Generator, target, slave.UnitId, row.Address));
        var result = await dialog.ShowDialog<GeneratorSettings?>(owner);
        if (result is not null)
            slave.SetGenerator(row, result);
    }
}
