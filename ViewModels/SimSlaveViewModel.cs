using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Gekpull.Models;
using Gekpull.Services;
using Gekpull.Simulator;

namespace Gekpull.ViewModels;

/// <summary>
/// One simulated slave: its unit ID, its <see cref="SlaveDataStore"/> and a row per register for the
/// Holding (4x) and Input (3x) tables. Rows are kept when the register count changes (settings survive).
/// All members run on the UI thread; master writes arrive through <see cref="OnMasterWrote"/> after a Post.
/// </summary>
public partial class SimSlaveViewModel : ViewModelBase
{
    public const int MaxRegisters = 10000;

    private readonly Random _rng = new();
    private readonly List<SimRegisterViewModel> _holdingCache = [];
    private readonly List<SimRegisterViewModel> _inputCache = [];

    public SimSlaveViewModel(byte unitId, int count)
    {
        UnitId = unitId;
        count = Math.Clamp(count, 1, MaxRegisters);
        Store = new SlaveDataStore(count);
        RegisterCount = count;
        SyncRows();
    }

    public SlaveDataStore Store { get; }
    public byte UnitId { get; }

    /// <summary>What a screen reader says for this item (tabs, list rows, combo boxes).</summary>
    public override string ToString() => $"Unit {UnitId}, {RegisterCount} registers";

    // ---- identity (FC43/14 objects, FC17) ----
    [ObservableProperty] public partial string VendorName { get; set; } = new SlaveIdentity().VendorName;
    [ObservableProperty] public partial string ProductCode { get; set; } = new SlaveIdentity().ProductCode;
    [ObservableProperty] public partial string Revision { get; set; } = new SlaveIdentity().Revision;
    [ObservableProperty] public partial string VendorUrl { get; set; } = "";
    [ObservableProperty] public partial string ProductName { get; set; } = new SlaveIdentity().ProductName;
    [ObservableProperty] public partial string ModelName { get; set; } = new SlaveIdentity().ModelName;
    [ObservableProperty] public partial string UserApplicationName { get; set; } = "";
    /// <summary>FC17 server ID; empty = the unit ID.</summary>
    [ObservableProperty] public partial byte? ServerId { get; set; }
    [ObservableProperty] public partial bool RunIndicator { get; set; } = true;
    /// <summary>FC07 exception status byte (eight device-specific bits).</summary>
    [ObservableProperty] public partial byte ExceptionStatus { get; set; }

    partial void OnVendorNameChanged(string value) => PushIdentity();
    partial void OnProductCodeChanged(string value) => PushIdentity();
    partial void OnRevisionChanged(string value) => PushIdentity();
    partial void OnVendorUrlChanged(string value) => PushIdentity();
    partial void OnProductNameChanged(string value) => PushIdentity();
    partial void OnModelNameChanged(string value) => PushIdentity();
    partial void OnUserApplicationNameChanged(string value) => PushIdentity();
    partial void OnServerIdChanged(byte? value) => PushIdentity();
    partial void OnRunIndicatorChanged(bool value) => PushIdentity();
    partial void OnExceptionStatusChanged(byte value) => PushIdentity();

    /// <summary>The identity as the store serves it (the store is read by the network threads).</summary>
    private SlaveIdentity CurrentIdentity => new(VendorName ?? "", ProductCode ?? "", Revision ?? "", VendorUrl ?? "",
        ProductName ?? "", ModelName ?? "", UserApplicationName ?? "", ServerId, RunIndicator, ExceptionStatus);

    private void PushIdentity()
    {
        if (Store is not null)
            Store.Identity = CurrentIdentity;
    }

    private void ApplyIdentity(SlaveIdentity id)
    {
        VendorName = id.VendorName;
        ProductCode = id.ProductCode;
        Revision = id.Revision;
        VendorUrl = id.VendorUrl;
        ProductName = id.ProductName;
        ModelName = id.ModelName;
        UserApplicationName = id.UserApplicationName;
        ServerId = id.ServerId;
        RunIndicator = id.RunIndicator;
        ExceptionStatus = id.ExceptionStatus;
    }

    // ---- fault injection ----

    public sealed record ExceptionChoice(byte Code, string Label)
    {
        public override string ToString() => Label;
    }

    public static ExceptionChoice[] ExceptionChoices { get; } =
    [
        new(0, "Off"), new(1, "01 Illegal function"), new(2, "02 Illegal data address"), new(3, "03 Illegal data value"),
        new(4, "04 Server device failure"), new(5, "05 Acknowledge"), new(6, "06 Server device busy"),
        new(8, "08 Memory parity error"), new(0x0A, "0A Gateway path unavailable"), new(0x0B, "0B Gateway target failed to respond"),
    ];

    [ObservableProperty] public partial int FaultDelayMs { get; set; }
    [ObservableProperty] public partial int FaultDropEvery { get; set; }
    [ObservableProperty] public partial ExceptionChoice FaultException { get; set; } = ExceptionChoices[0];
    [ObservableProperty] public partial decimal? FaultFrom { get; set; }
    [ObservableProperty] public partial decimal? FaultTo { get; set; }
    [ObservableProperty] public partial bool FaultCorrupt { get; set; }

    partial void OnFaultDelayMsChanged(int value) => PushFaults();
    partial void OnFaultDropEveryChanged(int value) => PushFaults();
    partial void OnFaultExceptionChanged(ExceptionChoice value) => PushFaults();
    partial void OnFaultFromChanged(decimal? value) => PushFaults();
    partial void OnFaultToChanged(decimal? value) => PushFaults();
    partial void OnFaultCorruptChanged(bool value) => PushFaults();

    public SlaveFaults CurrentFaults => new(
        Math.Clamp(FaultDelayMs, 0, SlaveFaults.MaxDelayMs), Math.Max(0, FaultDropEvery), FaultException?.Code ?? 0,
        FaultFrom is { } f ? (ushort)Math.Clamp(f, 0, 65535) : null, FaultTo is { } t ? (ushort)Math.Clamp(t, 0, 65535) : null,
        FaultCorrupt);

    public bool HasFaults => CurrentFaults.IsActive;
    public string FaultSummary => CurrentFaults.IsActive ? "Faults: " + CurrentFaults.Summary : "";

    private void PushFaults()
    {
        if (Store is null)
            return;
        Store.Faults = CurrentFaults;
        OnPropertyChanged(nameof(HasFaults));
        OnPropertyChanged(nameof(FaultSummary));
    }

    public void ApplyFaults(SlaveFaults f)
    {
        FaultDelayMs = f.DelayMs;
        FaultDropEvery = f.DropEvery;
        FaultException = ExceptionChoices.FirstOrDefault(c => c.Code == f.ExceptionCode) ?? new(f.ExceptionCode, $"{f.ExceptionCode:X2}");
        FaultFrom = f.ExceptionFrom;
        FaultTo = f.ExceptionTo;
        FaultCorrupt = f.CorruptChecksum;
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void ClearFaults() => ApplyFaults(new SlaveFaults());

    public ObservableCollection<SimRegisterViewModel> HoldingRows { get; } = [];
    public ObservableCollection<SimRegisterViewModel> InputRows { get; } = [];

    /// <summary>Raised when a value can't be parsed, with a message for the status line.</summary>
    public event EventHandler<string>? Problem;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Summary))]
    public partial int RegisterCount { get; set; }

    /// <summary>0 = Holding registers (4x), 1 = Input registers (3x), 2 = Coils (0x), 3 = Discrete inputs (1x).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Rows), nameof(Table), nameof(IsBitTable), nameof(IsRegisterTable), nameof(BitRows))]
    public partial int TableIndex { get; set; }

    public bool IsBitTable => TableIndex >= 2;
    public bool IsRegisterTable => !IsBitTable;

    /// <summary>The coil or discrete-input grid, 16 bits a row.</summary>
    public ObservableCollection<SimBitRowViewModel> BitRows => TableIndex == 3 ? DiscreteRows : CoilRows;

    public ObservableCollection<SimBitRowViewModel> CoilRows { get; } = [];
    public ObservableCollection<SimBitRowViewModel> DiscreteRows { get; } = [];

    private void SyncBits(SimPointSource<bool> store, ObservableCollection<SimBitRowViewModel> rows)
    {
        int n = RegisterCount;
        int rowCount = (n + 15) / 16;
        if (rows.Count == rowCount && rows.Count > 0 && rows[^1].Bits.Length == n - (rowCount - 1) * 16)
        {
            RefreshBits(store, rows);
            return;
        }
        rows.Clear();
        for (int start = 0; start < n; start += 16)
        {
            var bits = new SimBitViewModel[Math.Min(16, n - start)];
            for (int k = 0; k < bits.Length; k++)
                bits[k] = new SimBitViewModel(store, (ushort)(start + k));
            rows.Add(new SimBitRowViewModel((ushort)start, bits));
        }
        RefreshBits(store, rows);
    }

    private static void RefreshBits(SimPointSource<bool> store, ObservableCollection<SimBitRowViewModel> rows)
    {
        var on = store.Snapshot(0, store.Count);
        foreach (var row in rows)
            foreach (var b in row.Bits)
                b.Show(b.Address < on.Length && on[b.Address]);
    }

    /// <summary>Re-reads the coils and discrete inputs (after a master write, a workspace load or a script).</summary>
    public void RefreshBits()
    {
        RefreshBits(Store.Coils, CoilRows);
        RefreshBits(Store.DiscreteInputs, DiscreteRows);
    }

    [ObservableProperty] public partial SimRegisterViewModel? SelectedRow { get; set; }

    public SimTable Table => TableIndex == 1 ? SimTable.InputRegisters : SimTable.HoldingRegisters;
    public ObservableCollection<SimRegisterViewModel> Rows => RowsOf(Table);
    public string Title => $"Unit {UnitId}";
    public string Summary => $"{RegisterCount} registers (0–{RegisterCount - 1})";

    public ObservableCollection<SimRegisterViewModel> RowsOf(SimTable t) =>
        t == SimTable.InputRegisters ? InputRows : HoldingRows;

    partial void OnRegisterCountChanged(int value)
    {
        int n = Math.Clamp(value, 1, MaxRegisters);
        if (n != value)
        {
            RegisterCount = n; // re-enters with the clamped value
            return;
        }
        if (Store is null)
            return; // constructor: SyncRows() runs next
        Store.Resize(n);
        SyncRows();
    }

    partial void OnTableIndexChanged(int value) => SelectedRow = null;

    private void SyncRows()
    {
        Sync(SimTable.HoldingRegisters, _holdingCache, HoldingRows);
        Sync(SimTable.InputRegisters, _inputCache, InputRows);
        SyncBits(Store.Coils, CoilRows);
        SyncBits(Store.DiscreteInputs, DiscreteRows);
    }

    private void Sync(SimTable table, List<SimRegisterViewModel> cache, ObservableCollection<SimRegisterViewModel> rows)
    {
        int n = RegisterCount;
        while (cache.Count < n)
        {
            var row = new SimRegisterViewModel(table, (ushort)cache.Count);
            row.LayoutChanged += (_, _) => Relayout(table);
            row.ValueEdited += (s, text) => OnValueEdited((SimRegisterViewModel)s!, text);
            cache.Add(row);
        }
        while (rows.Count > n)
            rows.RemoveAt(rows.Count - 1);
        while (rows.Count < n)
            rows.Add(cache[rows.Count]);
        Relayout(table);
    }

    /// <summary>
    /// Walks the rows left to right: a row whose format takes N words owns the next N-1 rows (continuation).
    /// Same rule as ModbusPollViewModel.Redecode().
    /// </summary>
    public void Relayout(SimTable table)
    {
        var rows = RowsOf(table);
        var words = Store.Registers(table).Snapshot(0, rows.Count);
        for (int i = 0; i < rows.Count;)
        {
            var owner = rows[i];
            int n = owner.WordCount;
            int avail = Math.Min(n, words.Length - i);
            owner.ShowOwner(words.AsSpan(i, avail));
            for (int k = 1; k < avail; k++)
                rows[i + k].ShowContinuation(owner, words[i + k]);
            i += Math.Max(avail, 1);
        }
    }

    /// <summary>A master wrote registers (already posted to the UI thread).</summary>
    public void OnMasterWrote(MasterWriteEventArgs e)
    {
        if (e.Table is SimTable.HoldingRegisters or SimTable.InputRegisters)
            Relayout(e.Table); // a write can land in the middle of a 32/64-bit value; the walk is cheap
        else
            RefreshBits();
    }

    private void OnValueEdited(SimRegisterViewModel row, string text)
    {
        if (!row.IsEditable)
        {
            Relayout(row.Table);
            return;
        }
        if (!TrySetValue(row, text, out var error))
            Problem?.Invoke(this, error);
    }

    /// <summary>Parses <paramref name="text"/> in the row's format and writes it to the store.</summary>
    public bool TrySetValue(SimRegisterViewModel row, string text, out string error)
    {
        error = "";
        int n = row.WordCount;
        if (row.Address + n > RegisterCount)
        {
            error = $"{row.Format} at {row.Address} needs {n} registers; the table ends at {RegisterCount - 1}.";
        }
        else if (!RegisterEncoder.TryParse(text, row.Format, row.ByteOrder, out var words, row.StringLength))
        {
            error = row.IsString
                ? $"Text must be ASCII and at most {2 * n} characters."
                : $"'{text}' is not a valid {row.Format} value.";
        }
        else
        {
            var store = Store.Registers(row.Table);
            if (RegisterDecoder.IsByte(row.Format))
                words[0] = RegisterEncoder.MergeByte(row.Format, words[0], store.Snapshot(row.Address, 1)[0]);
            store.Set(row.Address, words);
        }
        Relayout(row.Table); // show the stored value (or put the old one back)
        return error.Length == 0;
    }

    // ---------- register map (Excel) ----------

    /// <summary>Writes every holding and input register (not continuation rows) and the coils/inputs that are on.</summary>
    public string ExportMap(string path)
    {
        var regs = new List<(SimTable, WorkspaceSimRegister, string)>();
        foreach (var table in new[] { SimTable.HoldingRegisters, SimTable.InputRegisters })
        {
            Relayout(table);
            var words = Store.Registers(table).Snapshot(0, RegisterCount);
            foreach (var r in RowsOf(table).Where(r => !r.IsContinuation))
                regs.Add((table, r.ToModel(words[r.Address]) ?? new WorkspaceSimRegister(r.Address), r.ValueText));
        }
        var bits = OnList(SimTable.Coils, Store.Coils).Concat(OnList(SimTable.DiscreteInputs, Store.DiscreteInputs));
        XlsxFile.Write(path, Title, RegisterMaps.ExportSim(regs, bits));
        return $"Exported unit {UnitId}'s map to {System.IO.Path.GetFileName(path)}.";
    }

    private static IEnumerable<(SimTable, int)> OnList(SimTable t, SimPointSource<bool> bits) =>
        bits.Snapshot(0, bits.Count).Select((on, i) => (on, i)).Where(x => x.on).Select(x => (t, x.i)).ToList();

    /// <summary>
    /// Reads a map from an .xlsx file: each listed register gets the file's name, format, colours and value; listed
    /// coils/inputs are switched. Registers not listed are kept, and so are generators. Nothing changes if any row is invalid.
    /// </summary>
    public MapImportResult ImportMap(string path)
    {
        var errors = new List<string>();
        List<SimMapEntry> entries;
        try
        {
            entries = RegisterMaps.ImportSim(XlsxFile.Read(path), RegisterCount, errors);
        }
        catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return new MapImportResult(false, $"Can't read {System.IO.Path.GetFileName(path)}: {ex.Message}", []);
        }
        if (errors.Count > 0)
            return new MapImportResult(false, $"Nothing imported: {errors.Count} problem(s) in {System.IO.Path.GetFileName(path)}.", errors);
        int regs = 0, bits = 0;
        foreach (var e in entries)
        {
            if (e.Register is { } r && Row(e.Table, e.Address) is { } row)
            {
                row.Name = r.Name;
                row.Comment = r.Comment;
                row.Foreground = r.Foreground;
                row.Background = r.Background;
                row.StringLength = r.Length ?? RegisterDecoder.DefaultStringLength;
                row.Format = r.Format;
                row.ByteOrder = r.ByteOrder;
                if (e.Words.Length > 0)
                    Store.Registers(e.Table).Set(e.Address, e.Words);
                regs++;
            }
            else if (e.Register is null)
            {
                (e.Table == SimTable.Coils ? Store.Coils : Store.DiscreteInputs).Set(e.Address, [e.Bit]);
                bits++;
            }
        }
        Relayout(SimTable.HoldingRegisters);
        Relayout(SimTable.InputRegisters);
        RefreshBits();
        return new MapImportResult(true, $"Imported {regs} register(s) and {bits} bit(s) into unit {UnitId}.", []);
    }

    // ---------- workspace ----------

    public WorkspaceSimSlave ToModel() => new(UnitId, RegisterCount,
        Saved(SimTable.HoldingRegisters), Saved(SimTable.InputRegisters),
        OnAddresses(Store.Coils), OnAddresses(Store.DiscreteInputs),
        CurrentIdentity == new SlaveIdentity() ? null : CurrentIdentity,
        CurrentFaults.IsActive ? CurrentFaults : null);

    private WorkspaceSimRegister[] Saved(SimTable table)
    {
        var rows = RowsOf(table);
        var words = Store.Registers(table).Snapshot(0, rows.Count);
        return [.. rows.Take(words.Length).Select(r => r.ToModel(words[r.Address])).OfType<WorkspaceSimRegister>()];
    }

    private int[]? OnAddresses(SimPointSource<bool> bits)
    {
        var on = bits.Snapshot(0, bits.Count).Select((b, i) => b ? i : -1).Where(i => i >= 0).ToArray();
        return on.Length == 0 ? null : on;
    }

    /// <summary>Restores saved registers (the slave was just created with the saved register count).</summary>
    public void Apply(WorkspaceSimSlave m)
    {
        if (m.Identity is { } id)
            ApplyIdentity(id);
        if (m.Faults is { } f)
            ApplyFaults(f);
        Apply(SimTable.HoldingRegisters, m.Holding);
        Apply(SimTable.InputRegisters, m.Input);
        foreach (var a in m.Coils ?? [])
            if (a >= 0 && a < Store.Coils.Count)
                Store.Coils.Set(a, [true]);
        foreach (var a in m.DiscreteInputs ?? [])
            if (a >= 0 && a < Store.DiscreteInputs.Count)
                Store.DiscreteInputs.Set(a, [true]);
        RefreshBits();
    }

    private void Apply(SimTable table, WorkspaceSimRegister[] saved)
    {
        var store = Store.Registers(table);
        foreach (var r in saved)
        {
            if (Row(table, r.Address) is not { } row)
                continue;
            store.Set(r.Address, [r.Raw]);
            row.Name = r.Name;
            row.StringLength = r.Length ?? RegisterDecoder.DefaultStringLength;
            row.Format = r.Format;
            row.ByteOrder = r.ByteOrder;
            row.Comment = r.Comment;
            row.Foreground = r.Foreground;
            row.Background = r.Background;
            if (r.Generator is { IsActive: true } g)
                SetGenerator(row, g);
        }
        Relayout(table);
    }

    public SimRegisterViewModel? Row(SimTable table, int address)
    {
        var rows = RowsOf(table);
        return address >= 0 && address < rows.Count ? rows[address] : null;
    }

    public void SetGenerator(SimRegisterViewModel row, GeneratorSettings settings)
    {
        row.Generator = settings;
        row.GeneratorStart = Stopwatch.GetTimestamp();
    }

    /// <summary>Evaluates every active generator and writes the encoded words. Called by the 100 ms timer.</summary>
    public void TickGenerators(long now)
    {
        TickTable(SimTable.HoldingRegisters, now);
        TickTable(SimTable.InputRegisters, now);
    }

    private void TickTable(SimTable table, long now)
    {
        var store = Store.Registers(table);
        var rows = RowsOf(table);
        foreach (var row in rows)
        {
            if (!row.HasGenerator || row.IsContinuation)
                continue;
            int n = row.WordCount;
            if (row.Address + n > rows.Count || !RegisterDecoder.IsNumeric(row.Format))
                continue;
            double t = Stopwatch.GetElapsedTime(row.GeneratorStart, now).TotalSeconds;
            double value;
            if (row.Generator.Kind == GeneratorKind.Script)
            {
                if (row.Script is null)
                    continue; // didn't compile: the row shows why
                double prev = RegisterDecoder.TryDecode(store.Snapshot(row.Address, n), row.Format, row.ByteOrder, out var p, out _) ? p : double.NaN;
                try
                {
                    value = row.Script.Evaluate(t, UnitId, row.Address, prev);
                    row.GeneratorError = null;
                }
                catch (ScriptGeneratorException ex)
                {
                    row.GeneratorError = ex.Message; // keep the last good value
                    continue;
                }
            }
            else
            {
                value = row.Generator.Evaluate(t, _rng);
            }
            var words = RegisterEncoder.Encode(value, row.Format, row.ByteOrder);
            if (RegisterDecoder.IsByte(row.Format))
                words[0] = RegisterEncoder.MergeByte(row.Format, words[0], store.Snapshot(row.Address, 1)[0]);
            store.Set(row.Address, words);
            // update only this row and its continuation rows; the layout hasn't changed
            row.ShowOwner(words);
            for (int k = 1; k < n; k++)
                rows[row.Address + k].ShowContinuation(row, words[k]);
        }
    }
}
