using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System;
using NModbus;

namespace Gekpull.Simulator;

public enum SimTable { Coils, DiscreteInputs, InputRegisters, HoldingRegisters }

/// <summary>A write made by a Modbus master (FC05/06/15/16/22/23). Raised on the slave network's thread.</summary>
public sealed record MasterWriteEventArgs(SimTable Table, ushort StartAddress, int Count);

/// <summary>
/// One table of a simulated slave (addresses 0..Count-1). Thread-safe: NModbus reads and writes it
/// on the slave network's thread while the UI and the generators write it on the UI thread.
/// <see cref="IPointSource{T}.WritePoints"/> is what NModbus calls for master writes, so only that
/// raises <see cref="MasterWrote"/>; local edits go through <see cref="Set"/>.
/// Out-of-range requests answer with Modbus exception 02 (illegal data address).
/// </summary>
public sealed class SimPointSource<T>(SimTable table, int count) : IPointSource<T>
{
    private readonly object _lock = new();
    private T[] _points = new T[count];

    public SimTable Table { get; } = table;

    /// <summary>Raised after a master wrote points. Raised on the slave network's thread.</summary>
    public event EventHandler<MasterWriteEventArgs>? MasterWrote;

    public int Count
    {
        get { lock (_lock) return _points.Length; }
    }

    /// <summary>Grows or shrinks the table, keeping existing values.</summary>
    public void Resize(int count)
    {
        lock (_lock)
            Array.Resize(ref _points, Math.Clamp(count, 1, 65536));
    }

    public T[] ReadPoints(ushort startAddress, ushort numberOfPoints)
    {
        lock (_lock)
        {
            Check(startAddress, numberOfPoints);
            return _points.AsSpan(startAddress, numberOfPoints).ToArray();
        }
    }

    public void WritePoints(ushort startAddress, T[] points)
    {
        lock (_lock)
        {
            Check(startAddress, points.Length);
            points.CopyTo(_points, startAddress);
        }
        MasterWrote?.Invoke(this, new MasterWriteEventArgs(Table, startAddress, points.Length));
    }

    /// <summary>A master's read-modify-write of one point (FC22), atomic against every other access. Raises <see cref="MasterWrote"/>.</summary>
    public T Modify(ushort address, Func<T, T> change)
    {
        T value;
        lock (_lock)
        {
            Check(address, 1);
            value = _points[address] = change(_points[address]);
        }
        MasterWrote?.Invoke(this, new MasterWriteEventArgs(Table, address, 1));
        return value;
    }

    /// <summary>Local write (UI, generators, MCP). Points past the end are dropped. Doesn't raise <see cref="MasterWrote"/>.</summary>
    public void Set(int startAddress, ReadOnlySpan<T> points)
    {
        lock (_lock)
        {
            if (startAddress < 0 || startAddress >= _points.Length)
                return;
            int n = Math.Min(points.Length, _points.Length - startAddress);
            points[..n].CopyTo(_points.AsSpan(startAddress, n));
        }
    }

    /// <summary>Copy of the points at [start, start+count), clipped to the table. For the UI.</summary>
    public T[] Snapshot(int startAddress, int count)
    {
        lock (_lock)
        {
            if (startAddress < 0 || startAddress >= _points.Length)
                return [];
            int n = Math.Min(count, _points.Length - startAddress);
            return _points.AsSpan(startAddress, n).ToArray();
        }
    }

    private void Check(int start, int n)
    {
        if (n < 1 || start + n > _points.Length)
            throw new InvalidModbusRequestException(
                $"{Table} {start}..{start + n - 1} is outside 0..{_points.Length - 1}", SlaveExceptionCodes.IllegalDataAddress);
    }
}

/// <summary>
/// FC20/FC21 file records: files 1-65535, each with records 0-9999 of one 16-bit word, all 0 until written.
/// A file's storage is allocated on its first write. Thread-safe. Not saved in the workspace.
/// </summary>
public sealed class FileRecordStore
{
    public const int MaxRecord = 9999;
    private readonly Dictionary<ushort, ushort[]> _files = [];
    private readonly Lock _lock = new();

    public ushort[] Read(ushort file, ushort record, int length)
    {
        Check(file, record, length);
        lock (_lock)
            return _files.TryGetValue(file, out var f) ? f.AsSpan(record, length).ToArray() : new ushort[length];
    }

    public void Write(ushort file, ushort record, ReadOnlySpan<ushort> data)
    {
        Check(file, record, data.Length);
        lock (_lock)
        {
            if (!_files.TryGetValue(file, out var f))
                _files[file] = f = new ushort[MaxRecord + 1];
            data.CopyTo(f.AsSpan(record));
        }
    }

    /// <summary>Files that have been written, in order.</summary>
    public ushort[] Files()
    {
        lock (_lock)
            return [.. _files.Keys.Order()];
    }

    private static void Check(ushort file, ushort record, int length)
    {
        if (file == 0 || length < 1 || record + length - 1 > MaxRecord)
            throw new InvalidModbusRequestException(
                $"file {file} records {record}..{record + length - 1} are outside 1-65535 / 0..{MaxRecord}", SlaveExceptionCodes.IllegalDataAddress);
    }
}

/// <summary>Data of one simulated slave: coils (0x), discrete inputs (1x), input registers (3x), holding registers (4x).</summary>
public sealed class SlaveDataStore : ISlaveDataStore
{
    public SlaveDataStore(int count = 100)
    {
        Coils = new(SimTable.Coils, count);
        DiscreteInputs = new(SimTable.DiscreteInputs, count);
        Input = new(SimTable.InputRegisters, count);
        Holding = new(SimTable.HoldingRegisters, count);
        Holding.MasterWrote += (_, e) => MasterWrote?.Invoke(this, e);
        Coils.MasterWrote += (_, e) => MasterWrote?.Invoke(this, e);
    }

    public SimPointSource<bool> Coils { get; }
    public SimPointSource<bool> DiscreteInputs { get; }
    public SimPointSource<ushort> Input { get; }
    public SimPointSource<ushort> Holding { get; }

    /// <summary>A master wrote holding registers or coils. Raised on the slave network's thread: marshal to the UI.</summary>
    public event EventHandler<MasterWriteEventArgs>? MasterWrote;

    public int Count => Holding.Count;

    /// <summary>What FC43/14 and FC17 report. Replace as a whole; read by the network threads.</summary>
    public SlaveIdentity Identity { get; set; } = new();

    /// <summary>Faults injected into this slave's answers. Replace as a whole; read by the network threads.</summary>
    public SlaveFaults Faults { get; set; } = new();

    private long _requests;

    /// <summary>Counts a unicast request and says whether the drop fault skips it.</summary>
    public bool DropThisRequest()
    {
        int every = Faults.DropEvery;
        return every > 0 && Interlocked.Increment(ref _requests) % every == 0;
    }

    /// <summary>FC08/FC11 counters and listen-only mode.</summary>
    public SlaveCounters Counters { get; } = new();

    /// <summary>FC20/FC21 file records.</summary>
    public FileRecordStore FileRecords { get; } = new();

    public void Resize(int count)
    {
        Coils.Resize(count);
        DiscreteInputs.Resize(count);
        Input.Resize(count);
        Holding.Resize(count);
    }

    public SimPointSource<ushort> Registers(SimTable table) =>
        table == SimTable.InputRegisters ? Input : Holding;

    IPointSource<bool> ISlaveDataStore.CoilDiscretes => Coils;
    IPointSource<bool> ISlaveDataStore.CoilInputs => DiscreteInputs;
    IPointSource<ushort> ISlaveDataStore.HoldingRegisters => Holding;
    IPointSource<ushort> ISlaveDataStore.InputRegisters => Input;
}
