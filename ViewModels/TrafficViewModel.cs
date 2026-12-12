using System;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Linq;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gekpull.Models;
using Gekpull.Services;

namespace Gekpull.ViewModels;

/// <summary>
/// Communication traffic page: a hex dump of every Tx/Rx frame, with Rx frames checked for
/// CRC and Modbus exception responses. Entries are queued from the polling thread and added
/// in batches every 100 ms, so the UI keeps up even at fast poll rates.
/// </summary>
public partial class TrafficViewModel : ViewModelBase
{
    private const int MaxLines = 2000;
    private readonly ConcurrentQueue<TrafficEntry> _pending = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };

    public TrafficViewModel(ModbusPollingService poller)
    {
        poller.Traffic += (_, e) => { if (!IsPaused) _pending.Enqueue(e); };
        _timer.Tick += (_, _) => Drain();
        _timer.Start();
    }

    public ObservableCollection<TrafficLine> Lines { get; } = [];

    [ObservableProperty] public partial bool IsPaused { get; set; }
    [ObservableProperty] public partial bool AutoScroll { get; set; } = true;
    [ObservableProperty] public partial long TxCount { get; set; }
    [ObservableProperty] public partial long RxCount { get; set; }
    [ObservableProperty] public partial long ErrorCount { get; set; }

    /// <summary>Raised after a batch was appended (the view scrolls to the end if AutoScroll).</summary>
    public event EventHandler? LinesAppended;

    /// <summary>Adds an info line (any thread). Used to show MCP client actions in the log.</summary>
    public void Note(string message) =>
        _pending.Enqueue(new TrafficEntry(DateTime.Now, TrafficKind.Info, Message: message));

    /// <summary>The newest <paramref name="count"/> lines (UI thread).</summary>
    public TrafficLine[] Snapshot(int count, bool problemsOnly)
    {
        Drain();
        var src = problemsOnly ? Lines.Where(l => l.IsProblem) : Lines;
        return src.TakeLast(Math.Clamp(count, 1, MaxLines)).ToArray();
    }

    [RelayCommand]
    private void Clear()
    {
        _pending.Clear();
        Lines.Clear();
        TxCount = RxCount = ErrorCount = 0;
    }

    private void Drain()
    {
        bool any = false;
        while (_pending.TryDequeue(out var e))
        {
            switch (e.Kind)
            {
                case TrafficKind.Tx: TxCount++; break;
                case TrafficKind.Rx: RxCount++; break;
                case TrafficKind.Error: ErrorCount++; break;
            }
            Lines.Add(TrafficLine.From(e));
            any = true;
        }
        if (!any)
            return;
        while (Lines.Count > MaxLines)
            Lines.RemoveAt(0);
        LinesAppended?.Invoke(this, EventArgs.Empty);
    }
}

public sealed record TrafficLine(string Time, TrafficKind Kind, string Text, string? Note, bool IsProblem)
{
    public string KindText => Kind.ToString().ToUpperInvariant();

    public static TrafficLine From(TrafficEntry e)
    {
        string time = e.Timestamp.ToString("HH:mm:ss.fff");
        if (e.Data is not { } d)
            return new(time, e.Kind, e.Message ?? "", null, e.Kind == TrafficKind.Error);

        string hex = string.Join(' ', d.Select(b => b.ToString("X2")));
        string? note = null;
        bool problem = false;
        if (e.Kind == TrafficKind.Rx)
            (note, problem) = Analyze(d);
        return new(time, e.Kind, hex, note, problem);
    }

    /// <summary>Checks an RTU response: length, CRC, and exception code.</summary>
    private static (string note, bool problem) Analyze(byte[] d)
    {
        if (d.Length < 4)
            return ($"short frame ({d.Length} bytes)", true);

        ushort crc = Crc16(d.AsSpan(0, d.Length - 2));
        ushort got = (ushort)(d[^2] | d[^1] << 8); // CRC is sent low byte first
        if (crc != got)
            return ($"CRC ERROR (expected {crc & 0xFF:X2} {crc >> 8:X2})", true);

        if ((d[1] & 0x80) != 0)
            return ($"CRC OK · EXCEPTION {d[2]:X2}: {ExceptionName(d[2])}", true);

        return ($"CRC OK · slave {d[0]} · FC{d[1]:D2} · {d.Length} bytes", false);
    }

    private static ushort Crc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (ushort)(crc >> 1 ^ 0xA001) : (ushort)(crc >> 1);
        }
        return crc;
    }

    private static string ExceptionName(byte code) => code switch
    {
        1 => "Illegal function",
        2 => "Illegal data address",
        3 => "Illegal data value",
        4 => "Slave device failure",
        5 => "Acknowledge",
        6 => "Slave device busy",
        8 => "Memory parity error",
        10 => "Gateway path unavailable",
        11 => "Gateway target failed to respond",
        _ => "Unknown",
    };
}

public static class TrafficConverters
{
    public static readonly Avalonia.Data.Converters.IValueConverter IsTx =
        new Avalonia.Data.Converters.FuncValueConverter<TrafficKind, bool>(k => k == TrafficKind.Tx);
    public static readonly Avalonia.Data.Converters.IValueConverter IsRx =
        new Avalonia.Data.Converters.FuncValueConverter<TrafficKind, bool>(k => k == TrafficKind.Rx);
}
