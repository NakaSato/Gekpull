using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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
    }

    public ModbusPollViewModel Poll { get; }
    public ChartViewModel Chart { get; }
    public TrafficViewModel Traffic { get; }

    /// <summary>0 = Modbus Poll, 1 = Real-time Graph, 2 = Traffic.</summary>
    [ObservableProperty] public partial int SelectedTabIndex { get; set; }

    [RelayCommand]
    private void ShowTab(string index) => SelectedTabIndex = int.Parse(index);

    [RelayCommand]
    private void Exit() =>
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();

    public async ValueTask DisposeAsync() => await _poller.DisposeAsync();
}
