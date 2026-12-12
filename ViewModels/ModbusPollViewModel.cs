using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gekpull.Models;
using Gekpull.Services;

namespace Gekpull.ViewModels;

/// <summary>
/// One poll: a read request (slave, function, range, interval) on its parent <see cref="ConnectionViewModel"/>,
/// shown as a document tab with its register table. The request can change while the connection is open;
/// the new request applies at the next cycle. All members run on the UI thread.
/// </summary>
public partial class ModbusPollViewModel : ViewModelBase, IDocument
{
    /// <summary>Every row ever created, by address, so names/formats survive changing the range.</summary>
    private readonly Dictionary<ushort, RegisterItemViewModel> _rowCache = [];
    private ushort[]? _lastValues;

    public ModbusPollViewModel(ConnectionViewModel connection, string name)
    {
        Connection = connection;
        Name = name;
        RebuildRows();
    }

    public Guid Id { get; } = Guid.NewGuid();
    public ConnectionViewModel Connection { get; }

    public PollFunction[] Functions { get; } = Enum.GetValues<PollFunction>();
    public ObservableCollection<RegisterItemViewModel> Registers { get; } = [];

    /// <summary>All selected rows (the table allows multi-select). Format toolbar buttons and inspector cards use these.</summary>
    public ObservableCollection<RegisterItemViewModel> SelectedRows { get; } = [];

    /// <summary>Raised on the UI thread after each successful read (the chart listens).</summary>
    public event EventHandler<PollResult>? Sampled;

    /// <summary>Raised when the rows were rebuilt (range or function changed).</summary>
    public event EventHandler? RowsRebuilt;

    // ---- request ----
    [ObservableProperty][NotifyPropertyChangedFor(nameof(DocTitle))] public partial string Name { get; set; }
    [ObservableProperty][NotifyPropertyChangedFor(nameof(Summary))] public partial byte SlaveId { get; set; } = 1;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(Summary), nameof(MaxCount))] public partial PollFunction Function { get; set; } = PollFunction.HoldingRegisters;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(Summary))] public partial ushort StartAddress { get; set; }
    [ObservableProperty][NotifyPropertyChangedFor(nameof(Summary))] public partial ushort Count { get; set; } = 10;
    [ObservableProperty] public partial int IntervalMs { get; set; } = 500;
    /// <summary>When off, the connection skips this poll.</summary>
    [ObservableProperty] public partial bool IsActive { get; set; } = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyFormatToAllCommand))]
    public partial RegisterItemViewModel? SelectedRow { get; set; }

    // ---- state ----
    [ObservableProperty] public partial string Status { get; set; } = "Not connected";
    [ObservableProperty] public partial long OkCount { get; set; }
    [ObservableProperty] public partial long ErrorCount { get; set; }
    [ObservableProperty] public partial Health Health { get; set; } = Health.Idle;

    public string DocTitle => Name;

    /// <summary>e.g. "ID 1 · FC03 · 0-9", shown in the tree.</summary>
    public string Summary => $"ID {SlaveId} · FC{(byte)Function:D2} · {StartAddress}-{StartAddress + Math.Max(1, (int)Count) - 1}";

    /// <summary>Largest Count for the selected function: 2000 bits or 125 registers.</summary>
    public int MaxCount => PollRequest.MaxCount(Function);

    public bool IsValid => Count >= 1 && Count <= MaxCount && StartAddress + Count - 1 <= ushort.MaxValue;

    public PollRequest ToRequest() =>
        new(Id, SlaveId, Function, StartAddress, Count, TimeSpan.FromMilliseconds(Math.Clamp(IntervalMs, 50, 60_000)));

    partial void OnStartAddressChanged(ushort value) => RequestChanged(rebuild: true);
    partial void OnCountChanged(ushort value) => RequestChanged(rebuild: true);
    partial void OnFunctionChanged(PollFunction value) => RequestChanged(rebuild: true);
    partial void OnSlaveIdChanged(byte value) => RequestChanged(rebuild: false);
    partial void OnIntervalMsChanged(int value) => RequestChanged(rebuild: false);
    partial void OnIsActiveChanged(bool value)
    {
        RequestChanged(rebuild: false);
        if (!value)
        {
            Health = Health.Idle;
            Status = "Paused";
        }
    }

    private void RequestChanged(bool rebuild)
    {
        if (rebuild)
            RebuildRows();
        if (!IsValid)
            Status = $"Count must be 1-{MaxCount} and the range must end at 65535 or below";
        Connection.PushPolls();
    }

    private void RebuildRows()
    {
        var selected = SelectedRow;
        SelectedRows.Clear();
        Registers.Clear();
        int n = Math.Min((int)Count, MaxCount);
        for (int i = 0; i < n && StartAddress + i <= ushort.MaxValue; i++)
        {
            ushort addr = (ushort)(StartAddress + i);
            var row = GetOrCreateRow(addr);
            row.Display = "";
            row.IsAlarm = row.IsContinuation = false;
            Registers.Add(row);
        }
        _lastValues = null;
        SelectedRow = selected is not null && Registers.Contains(selected) ? selected : null;
        RowsRebuilt?.Invoke(this, EventArgs.Empty);
    }

    private RegisterItemViewModel GetOrCreateRow(ushort addr)
    {
        if (!_rowCache.TryGetValue(addr, out var row))
        {
            row = new RegisterItemViewModel(addr);
            row.SettingsChanged += (_, _) => Redecode();
            _rowCache[addr] = row;
        }
        return row;
    }

    // ---- workspace ----

    /// <summary>The saved form of this poll, including settings of registers outside the current range.</summary>
    public WorkspacePoll ToModel() => new(Name, SlaveId, Function, StartAddress, Count, IntervalMs, IsActive,
        [.. _rowCache.Values.OrderBy(r => r.Address).Select(r => r.ToModel()).OfType<WorkspaceRegister>()]);

    public void Apply(WorkspacePoll m)
    {
        foreach (var r in m.Registers)
            GetOrCreateRow(r.Address).Apply(r);
        Name = m.Name;
        SlaveId = m.SlaveId;
        Function = m.Function;
        StartAddress = m.StartAddress;
        Count = m.Count;
        IntervalMs = m.IntervalMs;
        IsActive = m.IsActive;
    }

    // ---- CSV logging ----

    private CsvLogger? _csv;

    [ObservableProperty] public partial bool IsLogging { get; set; }
    [ObservableProperty] public partial string? LogStatus { get; set; }

    /// <summary>Starts appending every successful read to <paramref name="path"/> (one column per value).</summary>
    public void StartCsvLog(string path)
    {
        StopCsvLog();
        try
        {
            _csv = new CsvLogger(path);
        }
        catch (Exception ex)
        {
            LogStatus = $"Can't log: {ex.Message}";
            return;
        }
        IsLogging = true;
        LogStatus = $"Logging to {Path.GetFileName(path)}";
    }

    [RelayCommand]
    public void StopCsvLog()
    {
        if (_csv is null)
            return;
        var rows = _csv.Rows;
        var file = Path.GetFileName(_csv.Path);
        _csv.Dispose();
        _csv = null;
        IsLogging = false;
        LogStatus = $"Saved {rows} rows to {file}";
    }

    private void LogSample(PollResult r)
    {
        if (_csv is null)
            return;
        var rows = Registers.Where(x => !x.IsContinuation).ToList();
        try
        {
            _csv.Write(r.Timestamp, [.. rows.Select(x => x.CsvColumn)], [.. rows.Select(x => x.CsvValue)]);
            LogStatus = $"Logging to {Path.GetFileName(_csv.Path)} · {_csv.Rows} rows";
        }
        catch (Exception ex)
        {
            _csv.Dispose();
            _csv = null;
            IsLogging = false;
            LogStatus = $"Logging stopped: {ex.Message}";
        }
    }

    /// <summary>Called by the view when the table selection changes.</summary>
    public void SetSelection(IEnumerable<RegisterItemViewModel> rows)
    {
        SelectedRows.Clear();
        foreach (var r in rows.OrderBy(r => r.Address))
            SelectedRows.Add(r);
    }

    /// <summary>Rows the format toolbar acts on: the selection, or all rows when nothing is selected.</summary>
    private IEnumerable<RegisterItemViewModel> Targets => SelectedRows.Count > 0 ? SelectedRows.ToList() : Registers.ToList();

    /// <summary>Format toolbar: set the format of the selected rows (continuation rows are skipped automatically).</summary>
    public void ApplyFormat(DataFormat format)
    {
        foreach (var row in Targets)
            row.Format = format;
    }

    public void ApplyByteOrder(ByteOrder order)
    {
        foreach (var row in Targets)
            row.ByteOrder = order;
    }

    /// <summary>Copy the selected row's format, byte order, scale, offset and decimals to every row.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void ApplyFormatToAll()
    {
        if (SelectedRow is not { } src)
            return;
        foreach (var row in Registers)
            if (row != src)
                row.CopySettingsFrom(src);
    }

    private bool HasSelection() => SelectedRow is not null;

    /// <summary>
    /// Engineering value per index of <paramref name="r"/> (null for continuation registers),
    /// using the current row settings. Used by the chart.
    /// </summary>
    public double?[] ComputeEngineering(PollResult r)
    {
        var result = new double?[r.Values.Length];
        int i = 0;
        while (i < r.Values.Length)
        {
            if (!_rowCache.TryGetValue((ushort)(r.StartAddress + i), out var row))
            {
                i++;
                continue;
            }
            int w = RegisterDecoder.WordCount(row.Format);
            if (i + w <= r.Values.Length)
                result[i] = row.Engineering(r.Values.AsSpan(i, w));
            i += w;
        }
        return result;
    }

    public void ResetCounters()
    {
        OkCount = ErrorCount = 0;
        Health = IsActive ? Health.Ok : Health.Idle;
        Status = IsActive ? "Waiting for first response" : "Paused";
    }

    public void OnData(PollResult r)
    {
        if (r.StartAddress != StartAddress || r.Values.Length != Registers.Count)
            return; // stale sample from before a range change
        _lastValues = r.Values;
        Redecode();
        OkCount++;
        Health = Health.Ok;
        Status = $"OK  {r.Timestamp:HH:mm:ss.fff}";
        LogSample(r);
        Sampled?.Invoke(this, r);
    }

    public void OnError(Exception ex)
    {
        ErrorCount++;
        // one failure after successes is a warning; repeated failures with no success are an error
        Health = OkCount > 0 && Health == Health.Ok ? Health.Warning : Health.Error;
        Status = $"Error: {Gekpull.Services.ModbusFrameDecoder.ErrorText(ex)}";
    }

    public void OnConnectionClosed()
    {
        Health = Health.Idle;
        Status = Connection.Status;
    }

    /// <summary>Re-run decoding for the last values (after new data or a settings change).</summary>
    private void Redecode()
    {
        if (_lastValues is not { } values)
            return;

        int n = Math.Min(values.Length, Registers.Count);
        for (int k = 0; k < n; k++)
            Registers[k].Raw = values[k];

        int i = 0;
        while (i < n)
        {
            var row = Registers[i];
            int w = RegisterDecoder.WordCount(row.Format);
            row.ShowDecoded(values.AsSpan(i, Math.Min(w, n - i)));
            for (int k = 1; k < w && i + k < n; k++)
                Registers[i + k].ShowContinuation(row);
            i += w;
        }
    }
}
