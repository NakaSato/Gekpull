using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gekpull.Models;
using Gekpull.Services;

namespace Gekpull.ViewModels;

/// <summary>
/// Bus Scanner tab: asks every slave ID in a range for one value (FC01-04, read only) on one of the connections and
/// lists who answered. Each probe is a single read with a short timeout, queued on the connection's polling loop,
/// so the port is never opened twice. The connection's polls are paused while scanning (so the bus is quiet and
/// fast) and resumed afterwards.
/// </summary>
public partial class ScannerViewModel : ViewModelBase, IDocument
{
    private readonly MainViewModel _main;
    private CancellationTokenSource? _cts;

    public ScannerViewModel(MainViewModel main)
    {
        _main = main;
        Connection = main.Connections.FirstOrDefault();
    }

    public string DocTitle => "Bus Scanner";

    /// <summary>What a screen reader says for this item (tabs, list rows, combo boxes).</summary>
    public override string ToString() => DocTitle;

    public ObservableCollection<ConnectionViewModel> Connections => _main.Connections;
    public PollFunction[] Functions { get; } = Enum.GetValues<PollFunction>();

    /// <summary>Devices that answered (normal or exception response) and IDs that returned garbled bytes.</summary>
    public ObservableCollection<ProbeResult> Found { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    public partial ConnectionViewModel? Connection { get; set; }

    [ObservableProperty] public partial PollFunction Function { get; set; } = PollFunction.HoldingRegisters;
    [ObservableProperty] public partial ushort Address { get; set; }
    [ObservableProperty] public partial int FromId { get; set; } = 1;
    [ObservableProperty] public partial int ToId { get; set; } = 247;
    [ObservableProperty] public partial int TimeoutMs { get; set; } = 150;

    /// <summary>After a device answers, ask who it is: FC43/14 basic identification, else FC17 Report Server ID.</summary>
    [ObservableProperty] public partial bool Identify { get; set; } = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand))]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    public partial bool IsScanning { get; set; }

    public bool IsIdle => !IsScanning;

    [ObservableProperty] public partial double Progress { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = "Pick a connection and press Scan.";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddPollCommand))]
    public partial ProbeResult? SelectedResult { get; set; }

    private bool CanStart() => !IsScanning && Connection is not null;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private Task Start() => ScanAsync();

    /// <summary>
    /// Scans <see cref="FromId"/>..<see cref="ToId"/> on <see cref="Connection"/>, connecting it first if needed.
    /// Returns the results (also in <see cref="Found"/>), or throws InvalidOperationException for bad settings.
    /// </summary>
    public async Task<ProbeResult[]> ScanAsync(CancellationToken outer = default)
    {
        if (Connection is not { } conn)
            throw new InvalidOperationException("Pick a connection.");
        int maxId = conn.ConnectionKind is ConnectionKind.Tcp or ConnectionKind.Udp ? 255 : 247;
        if (FromId < 0 || ToId > maxId || FromId > ToId)
        {
            Status = $"Slave IDs must be 0-{maxId}, From ≤ To.";
            throw new InvalidOperationException(Status);
        }
        if (!conn.IsOpen)
        {
            conn.ConnectCommand.Execute(null);
            if (!conn.IsOpen)
            {
                Status = $"Could not connect: {conn.Status}";
                throw new InvalidOperationException(Status);
            }
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
        var ct = _cts.Token;
        IsScanning = true;
        Found.Clear();
        Progress = 0;
        conn.IsScanning = true; // pauses this connection's polls
        int total = ToId - FromId + 1, done = 0, garbled = 0;
        var started = DateTime.Now;
        _main.Traffic.Note($"Bus scan on {conn.Name}: IDs {FromId}-{ToId}, FC{(int)Function:D2} @{Address}, {TimeoutMs} ms");
        try
        {
            for (int id = FromId; id <= ToId && !ct.IsCancellationRequested; id++)
            {
                Status = $"Probing ID {id}…  ({Found.Count(r => r.Found)} found)";
                var r = await conn.Service.ProbeAsync((byte)id, Function, Address, TimeoutMs);
                // null: the connection dropped (e.g. a TCP gateway restarted). The loop reconnects; try this ID again.
                for (int retry = 0; r is null && retry < 2 && conn.IsOpen && !ct.IsCancellationRequested; retry++)
                {
                    await Task.Delay(300, CancellationToken.None);
                    r = await conn.Service.ProbeAsync((byte)id, Function, Address, TimeoutMs);
                }
                if (r is null)
                {
                    Status = $"Stopped at ID {id}: {conn.Name} is not connected.";
                    break;
                }
                if (r.Found && Identify && !ct.IsCancellationRequested)
                {
                    Status = $"Identifying ID {id}…";
                    r = r with { Identity = await IdentifyAsync(conn, (byte)id) };
                }
                if (r.Outcome != ProbeOutcome.Timeout)
                    Found.Add(r);
                if (r.Outcome == ProbeOutcome.Garbled)
                    garbled++;
                Progress = 100.0 * ++done / total;
            }
            int found = Found.Count(r => r.Found);
            var took = DateTime.Now - started;
            if (!Status.StartsWith("Stopped at", StringComparison.Ordinal))
                Status = (ct.IsCancellationRequested ? $"Stopped after {done} of {total} IDs. " : $"Scanned {total} IDs in {took.TotalSeconds:0.0} s. ")
                         + $"{found} device(s) found" + (garbled > 0 ? $", {garbled} ID(s) gave garbled replies." : ".");
            _main.Traffic.Note($"Bus scan on {conn.Name}: {Status}");
            return [.. Found];
        }
        finally
        {
            conn.IsScanning = false; // polls resume
            IsScanning = false;
            _cts.Dispose();
            _cts = null;
        }
    }

    /// <summary>"Acme · PX-200 · 1.0" from FC43/14, or the FC17 answer, or why neither worked.</summary>
    private static async Task<string> IdentifyAsync(ConnectionViewModel conn, byte id)
    {
        var r = await conn.Service.ExchangePduAsync(id, ModbusFunctions.ReadDeviceId(1), changesDevice: false);
        if (r.Response is { } pdu)
        {
            try
            {
                var objs = ModbusFunctions.ParseReadDeviceId(pdu).Objects;
                if (objs.Length > 0)
                    return string.Join(" · ", objs.Select(o => o.Value).Where(v => v.Length > 0));
            }
            catch (FormatException)
            {
            }
        }
        var s = await conn.Service.ExchangePduAsync(id, ModbusFunctions.ReportServerId(), changesDevice: false);
        if (s.Response is { } spdu)
        {
            try
            {
                var sid = ModbusFunctions.ParseReportServerId(spdu);
                return $"Server ID 0x{sid.ServerId:X2}" + (sid.Additional.Length > 0 ? $" · {sid.Additional}" : "");
            }
            catch (FormatException)
            {
            }
        }
        return "no identification (FC43/14 and FC17 not answered)";
    }

    [RelayCommand(CanExecute = nameof(IsScanning))]
    private void Stop() => _cts?.Cancel();

    /// <summary>Adds a poll for the selected device on the scanned connection and opens it.</summary>
    [RelayCommand(CanExecute = nameof(CanAddPoll))]
    private void AddPoll()
    {
        if (SelectedResult is not { } r || Connection is not { } conn)
            return;
        var poll = conn.AddPoll($"ID {r.SlaveId}");
        poll.SlaveId = r.SlaveId;
        poll.Function = Function;
        poll.StartAddress = Address;
        conn.IsExpanded = true;
        _main.Open(poll);
        _main.SelectedTreeItem = poll;
    }

    private bool CanAddPoll() => SelectedResult is { Found: true } && Connection is not null;
}
