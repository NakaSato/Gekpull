using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gekpull.Mcp;
using Gekpull.Models;
using Gekpull.Services;

namespace Gekpull.ViewModels;

/// <summary>Shell: owns the shared polling service, the page view models and the menu commands.</summary>
public partial class MainViewModel : ViewModelBase, IAsyncDisposable
{
    private readonly ModbusPollingService _poller = new();

    public MainViewModel()
    {
        Poll = new ModbusPollViewModel(_poller);
        Chart = new ChartViewModel(_poller, Poll);
        Traffic = new TrafficViewModel(_poller);
        Simulator = new SimulatorViewModel();
        // Simulator frames go to the same Traffic log, tagged "SIM". It receives requests (Rx) and sends responses (Tx).
        Simulator.Service.Traffic += (_, e) => Traffic.Add(e with
        {
            Source = "SIM",
            IsRequest = e.Data is null ? null : e.Kind == TrafficKind.Rx,
        });
        _mcp = new McpServerHost(new GekpullTools(this), new SimulatorTools(Simulator));
    }

    private readonly McpServerHost _mcp;

    public ModbusPollViewModel Poll { get; }
    public ChartViewModel Chart { get; }
    public TrafficViewModel Traffic { get; }
    public SimulatorViewModel Simulator { get; }

    /// <summary>0 = Modbus Poll, 1 = Real-time Graph, 2 = Traffic, 3 = Slave Simulator.</summary>
    [ObservableProperty] public partial int SelectedTabIndex { get; set; }

    // ---------- MCP server ----------

    [ObservableProperty] public partial bool McpRunning { get; set; }
    [ObservableProperty] public partial string McpStatus { get; set; } = "MCP: off";

    /// <summary>Starts the MCP server on GEKPULL_MCP_PORT (default 5020). Errors such as a busy port show in the status bar.</summary>
    public async Task StartMcpAsync()
    {
        int port = McpServerHost.ConfiguredPort;
        try
        {
            await _mcp.StartAsync(port);
            McpRunning = true;
            McpStatus = $"MCP: {_mcp.Url}";
            Traffic.Note($"MCP server listening on {_mcp.Url}");
        }
        catch (Exception ex)
        {
            McpRunning = false;
            McpStatus = $"MCP: failed on port {port} ({ex.GetBaseException().Message})";
        }
    }

    [RelayCommand]
    private async Task ToggleMcp()
    {
        if (McpRunning)
        {
            await _mcp.StopAsync();
            McpRunning = false;
            McpStatus = "MCP: off";
            Traffic.Note("MCP server stopped");
        }
        else
        {
            await StartMcpAsync();
        }
    }

    [RelayCommand]
    private void ShowTab(string index) => SelectedTabIndex = int.Parse(index);

    [RelayCommand]
    private void Exit() =>
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();

    public async ValueTask DisposeAsync()
    {
        await _mcp.DisposeAsync();
        await _poller.DisposeAsync();
        await Simulator.DisposeAsync();
    }
}
