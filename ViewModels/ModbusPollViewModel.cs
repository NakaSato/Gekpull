using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Gekpull.Models;
using Gekpull.Services;

namespace Gekpull.ViewModels;

/// <summary>A group heading in a poll table shown grouped (<see cref="ModbusPollViewModel.GroupRows"/>).</summary>
public sealed record RegisterGroupHeader(string Name, int Count)
{
    public string Text => $"{Name}  ({Count})";
}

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
        WeakReferenceMessenger.Default.Register<ModbusPollViewModel, AddressModeChangedMessage>(this, static (p, _) =>
        {
            p.OnPropertyChanged(nameof(StartAddressText));
            p.OnPropertyChanged(nameof(Summary));
        });
    }

    public Guid Id { get; } = Guid.NewGuid();
    public ConnectionViewModel Connection { get; }

    public PollFunction[] Functions { get; } = Enum.GetValues<PollFunction>();
    public ObservableCollection<RegisterItemViewModel> Registers { get; } = [];

    /// <summary>
    /// What the table shows: the <see cref="Registers"/> in address order, or, with <see cref="GroupRows"/>, grouped
    /// under <see cref="RegisterGroupHeader"/>s (a multi-word value's continuation rows stay with their owner).
    /// Decoding always walks <see cref="Registers"/>, never this.
    /// </summary>
    public ObservableCollection<object> TableRows { get; } = [];

    /// <summary>Show the table grouped by each register's <see cref="RegisterItemViewModel.Group"/>.</summary>
    [ObservableProperty] public partial bool GroupRows { get; set; }

    partial void OnGroupRowsChanged(bool value) => RebuildTableRows();

    /// <summary>All selected rows (the table allows multi-select). Format toolbar buttons and inspector cards use these.</summary>
    public ObservableCollection<RegisterItemViewModel> SelectedRows { get; } = [];

    /// <summary>Raised on the UI thread after each successful read (the chart listens).</summary>
    public event EventHandler<PollResult>? Sampled;

    /// <summary>Raised when the rows were rebuilt (range or function changed).</summary>
    public event EventHandler? RowsRebuilt;

    // ---- request ----
    [ObservableProperty][NotifyPropertyChangedFor(nameof(DocTitle), nameof(AccessibleName))] public partial string Name { get; set; }
    [ObservableProperty][NotifyPropertyChangedFor(nameof(Summary), nameof(AccessibleName))] public partial byte SlaveId { get; set; } = 1;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(Summary), nameof(MaxCount), nameof(StartAddressText))] public partial PollFunction Function { get; set; } = PollFunction.HoldingRegisters;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(Summary), nameof(StartAddressText))] public partial ushort StartAddress { get; set; }
    [ObservableProperty][NotifyPropertyChangedFor(nameof(Summary))] public partial ushort Count { get; set; } = 10;
    [ObservableProperty] public partial int IntervalMs { get; set; } = 500;
    /// <summary>When off, the connection skips this poll.</summary>
    [ObservableProperty][NotifyPropertyChangedFor(nameof(AccessibleName))] public partial bool IsActive { get; set; } = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyFormatToAllCommand))]
    public partial RegisterItemViewModel? SelectedRow { get; set; }

    // ---- state ----
    [ObservableProperty] public partial string Status { get; set; } = "Not connected";
    [ObservableProperty] public partial long OkCount { get; set; }
    [ObservableProperty] public partial long ErrorCount { get; set; }
    [ObservableProperty][NotifyPropertyChangedFor(nameof(AccessibleName))] public partial Health Health { get; set; } = Health.Idle;

    public string DocTitle => Name;

    /// <summary>What a screen reader says for this item (tabs, list rows, combo boxes).</summary>
    public override string ToString() => AccessibleName;

    /// <summary>The tab's and tree item's screen-reader name.</summary>
    public string AccessibleName => $"{Name}, poll on {Connection.Name}, slave {SlaveId}{(IsActive ? "" : ", paused")}"
        + Health switch { Health.Error => ", error", Health.Warning => ", warning", _ => "" };

    /// <summary>e.g. "ID 1 · FC03 · 0-9" (or "40001-40010" with PLC addresses), shown in the tree.</summary>
    public string Summary
    {
        get
        {
            int prefix = AddressDisplay.Prefix(Function);
            ushort last = (ushort)Math.Min(ushort.MaxValue, StartAddress + Math.Max(1, (int)Count) - 1);
            return $"ID {SlaveId} · FC{(byte)Function:D2} · {AddressDisplay.Format(prefix, StartAddress)}-{AddressDisplay.Format(prefix, last)}";
        }
    }

    /// <summary>
    /// The start address as typed and shown, in the current <see cref="AddressDisplay.Mode"/>.
    /// A value that doesn't parse throws, which the text box shows as a validation error.
    /// </summary>
    public string StartAddressText
    {
        get => AddressDisplay.Format(AddressDisplay.Prefix(Function), StartAddress);
        set
        {
            if (!AddressDisplay.TryParse(value, AddressDisplay.Prefix(Function), out var a))
                throw new FormatException(AddressDisplay.Mode == AddressMode.Plc
                    ? $"Enter a PLC address such as {AddressDisplay.Plc(AddressDisplay.Prefix(Function), 0)}, or 1-65536"
                    : "Enter an address from 0 to 65535");
            StartAddress = a;
            OnPropertyChanged(); // normalise the text, e.g. "1" → "40001"
        }
    }

    /// <summary>Largest Count for the selected function: 2000 bits or 125 registers.</summary>
    public int MaxCount => PollRequest.MaxCount(Function);

    public bool IsValid => Count >= 1 && Count <= MaxCount && StartAddress + Count - 1 <= ushort.MaxValue && !IsBroadcastRead;

    /// <summary>Slave 0 on a serial framing: a broadcast, which nobody answers, so the poll isn't sent.</summary>
    public bool IsBroadcastRead => Connection.CurrentSettings.IsBroadcast(SlaveId);

    /// <summary>
    /// Warning when the connection's response timeout is shorter than this poll's response can take on a serial
    /// line (spec 14, MT-1); null when it's fine or the line isn't serial.
    /// </summary>
    public string? TimingWarning
    {
        get
        {
            var c = Connection;
            if (!c.IsSerial || !IsValid)
                return null;
            int bytes = SerialTiming.ReadResponseBytes(Function, Count);
            int chars = c.ConnectionKind == ConnectionKind.AsciiSerial ? SerialTiming.AsciiChars(bytes) : bytes;
            double wire = SerialTiming.WireMs(chars, SerialTiming.BitsPerChar(c.DataBits, c.Parity, c.StopBits), c.BaudRate);
            int min = SerialTiming.MinTimeoutMs(wire);
            return c.TimeoutMs < min
                ? $"Timeout {c.TimeoutMs} ms is short: the response takes {wire:0} ms on the wire at {c.BaudRate} baud. Use at least {min} ms."
                : null;
        }
    }

    /// <summary>Called by the connection when its timeout or serial settings change.</summary>
    public void RefreshTiming()
    {
        OnPropertyChanged(nameof(TimingWarning));
        OnPropertyChanged(nameof(IsBroadcastRead));
    }

    // ---- response times (successful reads since connecting) ----
    private double _respMin = double.MaxValue, _respMax, _respSum;

    /// <summary>e.g. "12 ms (min 10 · avg 14 · max 40)", empty before the first response.</summary>
    [ObservableProperty] public partial string ResponseTimeText { get; set; } = "";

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
        if (IsBroadcastRead)
            Status = "Slave 0 is the broadcast address on a serial line: nobody answers reads. Pick slave 1-247.";
        else if (!IsValid)
            Status = $"Count must be 1-{MaxCount} and the range must end at 65535 or below";
        OnPropertyChanged(nameof(TimingWarning));
        Connection.PushPolls();
    }

    private void RebuildRows()
    {
        var selected = SelectedRow;
        SelectedRows.Clear();
        Registers.Clear();
        int n = Math.Min((int)Count, MaxCount);
        int prefix = AddressDisplay.Prefix(Function);
        for (int i = 0; i < n && StartAddress + i <= ushort.MaxValue; i++)
        {
            ushort addr = (ushort)(StartAddress + i);
            var row = GetOrCreateRow(addr);
            row.SetTablePrefix(prefix);
            row.Display = "";
            row.IsAlarm = row.IsContinuation = false;
            Registers.Add(row);
        }
        _lastValues = null;
        RebuildTableRows();
        SelectedRow = selected is not null && Registers.Contains(selected) ? selected : null;
        RowsRebuilt?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Refills <see cref="TableRows"/>. Grouped: groups in order of their first register, then the ungrouped rows.
    /// The owner/continuation split uses the same left-to-right WordCount walk as <see cref="Redecode"/>.
    /// </summary>
    private void RebuildTableRows()
    {
        var items = new List<object>(Registers.Count + 4);
        if (!GroupRows)
        {
            items.AddRange(Registers);
        }
        else
        {
            var groups = new List<(string Name, List<RegisterItemViewModel> Rows)>();
            var ungrouped = new List<RegisterItemViewModel>();
            int i = 0;
            while (i < Registers.Count)
            {
                var owner = Registers[i];
                int w = Math.Max(1, owner.WordCount);
                var name = owner.Group?.Trim();
                List<RegisterItemViewModel> target;
                if (string.IsNullOrEmpty(name))
                {
                    target = ungrouped;
                }
                else
                {
                    int g = groups.FindIndex(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (g < 0)
                    {
                        groups.Add((name, []));
                        g = groups.Count - 1;
                    }
                    target = groups[g].Rows;
                }
                for (int k = 0; k < w && i + k < Registers.Count; k++)
                    target.Add(Registers[i + k]);
                i += w;
            }
            if (ungrouped.Count > 0 && groups.Count > 0)
                groups.Add(("Ungrouped", ungrouped));
            else if (groups.Count == 0)
                groups.Add(("Ungrouped", ungrouped));
            foreach (var (name, rows) in groups)
            {
                items.Add(new RegisterGroupHeader(name, rows.Count));
                items.AddRange(rows);
            }
        }
        if (items.SequenceEqual(TableRows))
            return; // nothing moved: keep the table (and its selection and focus) as it is

        var selected = SelectedRow;
        TableRows.Clear();
        foreach (var x in items)
            TableRows.Add(x);
        if (selected is not null && Registers.Contains(selected))
            SelectedRow = selected;
    }

    /// <summary>Distinct group names in this poll, for the row editor's suggestions.</summary>
    public IEnumerable<string> GroupNames => _rowCache.Values.Select(r => r.Group?.Trim()).OfType<string>()
        .Where(g => g.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);

    private RegisterItemViewModel GetOrCreateRow(ushort addr)
    {
        if (!_rowCache.TryGetValue(addr, out var row))
        {
            row = new RegisterItemViewModel(addr);
            row.SettingsChanged += (_, _) => Redecode();
            row.LayoutChanged += (_, _) =>
            {
                OnPropertyChanged(nameof(GroupNames));
                if (GroupRows)
                    RebuildTableRows();
            };
            _rowCache[addr] = row;
        }
        return row;
    }

    // ---- workspace ----

    /// <summary>The saved form of this poll, including settings of registers outside the current range.</summary>
    public WorkspacePoll ToModel() => new(Name, SlaveId, Function, StartAddress, Count, IntervalMs, IsActive,
        [.. _rowCache.Values.OrderBy(r => r.Address).Select(r => r.ToModel()).OfType<WorkspaceRegister>()], GroupRows);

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
        GroupRows = m.GroupRows;
    }

    // ---- register map (Excel) ----

    /// <summary>Writes the settings of the rows in range (not continuation rows) to an .xlsx file.</summary>
    public string ExportMap(string path)
    {
        var regs = new List<WorkspaceRegister>();
        for (int i = 0; i < Registers.Count; i += Math.Max(1, Registers[i].WordCount)) // owners only, as Redecode() walks
            regs.Add(Registers[i].ToModel() ?? new WorkspaceRegister(Registers[i].Address));
        XlsxFile.Write(path, Name, RegisterMaps.ExportPoll(regs));
        return $"Exported {regs.Count} register(s) of {Name} to {System.IO.Path.GetFileName(path)}.";
    }

    /// <summary>
    /// Reads register settings from an .xlsx file. Every listed register gets the file's settings (empty cells are
    /// defaults); registers not listed keep theirs. Nothing changes if any row is invalid.
    /// </summary>
    public MapImportResult ImportMap(string path)
    {
        var errors = new List<string>();
        List<WorkspaceRegister> regs;
        try
        {
            regs = RegisterMaps.ImportPoll(XlsxFile.Read(path), errors);
        }
        catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return new MapImportResult(false, $"Can't read {System.IO.Path.GetFileName(path)}: {ex.Message}", []);
        }
        if (errors.Count > 0)
            return new MapImportResult(false, $"Nothing imported: {errors.Count} problem(s) in {System.IO.Path.GetFileName(path)}.", errors);
        foreach (var r in regs)
            GetOrCreateRow(r.Address).Apply(r);
        OnPropertyChanged(nameof(GroupNames));
        if (GroupRows)
            RebuildTableRows();
        int outside = regs.Count(r => r.Address < StartAddress || r.Address >= StartAddress + Count);
        return new MapImportResult(true, $"Imported settings for {regs.Count} register(s)" +
            (outside > 0 ? $" ({outside} outside the current range: they apply when the range includes them)." : "."), []);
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
            int w = row.WordCount;
            if (i + w <= r.Values.Length)
                result[i] = row.Engineering(r.Values.AsSpan(i, w));
            i += w;
        }
        return result;
    }

    public void ResetCounters()
    {
        OkCount = ErrorCount = 0;
        (_respMin, _respMax, _respSum) = (double.MaxValue, 0, 0);
        ResponseTimeText = "";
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
        if (r.Elapsed > TimeSpan.Zero)
        {
            double ms = r.Elapsed.TotalMilliseconds;
            (_respMin, _respMax, _respSum) = (Math.Min(_respMin, ms), Math.Max(_respMax, ms), _respSum + ms);
            ResponseTimeText = $"{ms:0} ms (min {_respMin:0} · avg {_respSum / OkCount:0} · max {_respMax:0})";
        }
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
            int w = row.WordCount;
            row.ShowDecoded(values.AsSpan(i, Math.Min(w, n - i)));
            for (int k = 1; k < w && i + k < n; k++)
                Registers[i + k].ShowContinuation(row);
            i += w;
        }
    }
}
