using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Gekpull.Simulator;
using Gekpull.ViewModels;
using Gekpull.Views;

namespace Gekpull.Tests;

/// <summary>
/// Every control a keyboard or screen-reader user can reach has a name: inputs carry their visible label
/// (AutomationProperties.Name), icon buttons their tooltip, list rows and tabs a readable ToString().
/// Opens the main window with every document plus the dialogs and walks their controls.
/// </summary>
public sealed class AccessibilityTests : IAsyncDisposable
{
    private readonly MainViewModel _vm = new();

    public async ValueTask DisposeAsync() => await _vm.DisposeAsync();

    private static void Settle()
    {
        for (int i = 0; i < 5; i++)
            Dispatcher.UIThread.RunJobs();
    }

    private static readonly Type[] Interactive =
    [
        typeof(Button), typeof(ToggleButton), typeof(ComboBox), typeof(TextBox), typeof(NumericUpDown), typeof(Slider),
        typeof(ListBoxItem), typeof(TreeViewItem), typeof(TabItem), typeof(ComboBoxItem), typeof(ToggleSwitch),
    ];

    /// <summary>The unnamed controls under root, and every name read for rows and tabs (to catch type names).</summary>
    private static void Audit(Visual root, string where, ICollection<string> missing, ICollection<string> names)
    {
        foreach (var c in root.GetVisualDescendants().OfType<Control>())
        {
            if (!c.IsEffectivelyVisible || !Interactive.Any(t => t.IsInstanceOfType(c)))
                continue;
            if (c.TemplatedParent is TreeViewItem or NumericUpDown or ComboBox or ButtonSpinner or Expander or TextBox
                || c.FindAncestorOfType<ScrollBar>() is not null)
                continue; // parts of a composite control, reached through the control itself
            string? name = ControlAutomationPeer.CreatePeerForElement(c).GetName();
            if (c is ListBoxItem or TreeViewItem or TabItem or ComboBoxItem)
                names.Add($"{where}: {c.GetType().Name} '{name}'");
            if (string.IsNullOrWhiteSpace(name))
                missing.Add($"{where}: {c.GetType().Name} {c.Name} tip='{ToolTip.GetTip(c)}' content='{(c as ContentControl)?.Content}'");
        }
    }

    [AvaloniaFact]
    public void Every_reachable_control_has_an_accessible_name()
    {
        var missing = new SortedSet<string>();
        var names = new SortedSet<string>();
        var window = new MainWindow { DataContext = _vm, Width = 1400, Height = 800 };
        window.Show();
        try
        {
            var poll = _vm.Connections[0].Polls[0];
            poll.Count = 3;
            Settle();
            Audit(window, "Poll", missing, names);
            foreach (var open in new (string, Action)[]
            {
                ("Graph", () => _vm.OpenGraphCommand.Execute(null)),
                ("Traffic", () => _vm.OpenTrafficCommand.Execute(null)),
                ("Simulator", () => _vm.OpenSimulatorCommand.Execute(null)),
                ("Scanner", () => _vm.OpenScannerCommand.Execute(null)),
                ("Scripts", () => _vm.OpenScriptsCommand.Execute(null)),
                ("Converter", () => _vm.OpenConverterCommand.Execute(null)),
                ("Device Functions", () => _vm.OpenDeviceFunctionsCommand.Execute(null)),
                ("Bus Monitor", () => _vm.OpenBusMonitorCommand.Execute(null)),
                ("TCP Pass-through", () => _vm.OpenPassThroughCommand.Execute(null)),
                ("Serial Pass-through", () => _vm.OpenSerialPassThroughCommand.Execute(null)),
            })
            {
                open.Item2();
                Settle();
                Audit(window, open.Item1, missing, names);
            }
            _vm.Chart.Plot(poll, 0);
            _vm.OpenGraphCommand.Execute(null);
            Settle();
            Audit(window, "Graph with a series", missing, names);

            foreach (var dialog in new Window[]
            {
                new ConnectionDialog { DataContext = _vm.Connections[0] },
                new WriteValueDialog { DataContext = new WriteValueViewModel(poll, poll.Registers[0]) },
                new SendPacketWindow { DataContext = new PacketBuilderViewModel(_vm.Connections[0], poll) },
                new GeneratorDialog(new GeneratorDialogViewModel(GeneratorSettings.None with { Kind = GeneratorKind.Ramp }, "Reg 0")),
            })
            {
                dialog.Show();
                Settle();
                Audit(dialog, dialog.GetType().Name, missing, names);
                dialog.Close();
            }
        }
        finally
        {
            window.Close();
        }

        Assert.Empty(missing);
        // rows and tabs fall back to ToString(): a type name means a view model lost its override
        Assert.DoesNotContain(names, n => n.Contains("Gekpull."));
        Assert.Contains(names, n => n.Contains("TreeViewItem 'Conn 1,"));
        Assert.Contains(names, n => n.Contains("TabItem 'Poll 1, poll on Conn 1"));
        Assert.Contains(names, n => n.Contains("ListBoxItem 'Reg 0,"));
    }

    [AvaloniaFact]
    public void Tabs_can_be_cycled_and_closed_from_the_keyboard_commands()
    {
        var poll = _vm.Connections[0].Polls[0];
        _vm.OpenTrafficCommand.Execute(null);
        _vm.OpenConverterCommand.Execute(null);
        int count = _vm.Documents.Count;
        Assert.True(count >= 3);
        var last = _vm.ActiveDocument;
        _vm.NextDocumentCommand.Execute(null);
        Assert.Same(_vm.Documents[0], _vm.ActiveDocument); // wraps around
        _vm.PreviousDocumentCommand.Execute(null);
        Assert.Same(last, _vm.ActiveDocument);
        _vm.CloseActiveDocumentCommand.Execute(null);
        Assert.Equal(count - 1, _vm.Documents.Count);
        Assert.DoesNotContain(last!, _vm.Documents);
        Assert.Contains(poll, _vm.Documents);
    }
}
