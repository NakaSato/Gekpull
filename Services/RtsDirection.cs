using System;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Threading;
using Gekpull.Models;
using NModbus.IO;
using NModbus.Serial;

namespace Gekpull.Services;

/// <summary>The serial port as RTS direction control needs it; a fake in tests.</summary>
public interface ISerialLine
{
    bool RtsEnable { get; set; }
    int BytesToWrite { get; }
    void Write(byte[] buffer, int offset, int count);
}

/// <summary>
/// RS-485 direction control by RTS (spec 14 §8, MT-4), for adapters that don't switch direction on their own:
/// RTS goes to "transmit" before a frame is written and back to "receive" once its last character has left the line,
/// so the device's answer isn't lost. The OS gives no event for "last bit sent", so the release waits until the driver
/// buffer is empty and the frame's wire time (plus one character) has passed since the write began. Timing is the
/// OS's: a device that answers within a millisecond or two of the request may still lose its first byte.
/// </summary>
public static class RtsDirection
{
    /// <summary>The RtsEnable value that means "receive" (the line's idle state).</summary>
    public static bool IdleLevel(RtsControl mode) => mode == RtsControl.LowWhileSending;

    /// <summary>
    /// Puts RTS in "receive" right after the port opens. Ports that have no RTS line (virtual and Bluetooth ports,
    /// pseudo-terminals) refuse it; that becomes an error that says so.
    /// </summary>
    public static void SetIdle(SerialPort port, RtsControl mode)
    {
        if (mode == RtsControl.Off)
            return;
        try
        {
            port.RtsEnable = IdleLevel(mode);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            throw new IOException($"{port.PortName} can't drive RTS ({ex.Message}). Set RS-485 RTS to Off for this port.", ex);
        }
    }

    /// <summary>How long after the write starts RTS must stay in transmit: the frame's wire time plus one character, in ms.</summary>
    public static double HoldMs(int bytes, double bitsPerChar, int baud) =>
        SerialTiming.WireMs(bytes + 1, bitsPerChar, baud);

    /// <summary>Writes one frame with RTS in transmit around it. With <see cref="RtsControl.Off"/> it is a plain write.</summary>
    public static void Send(ISerialLine line, RtsControl mode, byte[] buffer, int offset, int count, double bitsPerChar, int baud,
        int timeoutMs = 2000)
    {
        if (mode == RtsControl.Off)
        {
            line.Write(buffer, offset, count);
            return;
        }
        bool idle = IdleLevel(mode);
        line.RtsEnable = !idle;
        try
        {
            var sw = Stopwatch.StartNew();
            line.Write(buffer, offset, count);
            double hold = HoldMs(count, bitsPerChar, baud);
            while (line.BytesToWrite > 0 && sw.ElapsedMilliseconds < timeoutMs)
                Thread.Sleep(1);
            WaitUntil(sw, hold);
        }
        finally
        {
            line.RtsEnable = idle;
        }
    }

    /// <summary>Sleeps until a few ms before the deadline, then spins: Thread.Sleep alone can overshoot by 15 ms on Windows.</summary>
    private static void WaitUntil(Stopwatch sw, double ms)
    {
        double left;
        while ((left = ms - sw.Elapsed.TotalMilliseconds) > 3)
            Thread.Sleep(1);
        while (sw.Elapsed.TotalMilliseconds < ms)
            Thread.SpinWait(50);
    }
}

/// <summary>A <see cref="SerialPort"/> as an <see cref="ISerialLine"/>.</summary>
public sealed class SerialLine(SerialPort port) : ISerialLine
{
    public bool RtsEnable { get => port.RtsEnable; set => port.RtsEnable = value; }
    public int BytesToWrite => port.BytesToWrite;
    public void Write(byte[] buffer, int offset, int count) => port.Write(buffer, offset, count);
}

/// <summary>NModbus's serial adapter, with every write sent under RTS direction control.</summary>
public sealed class RtsSerialResource : IStreamResource
{
    private readonly SerialPortAdapter _inner;
    private readonly SerialLine _line;
    private readonly RtsControl _mode;
    private readonly double _bitsPerChar;
    private readonly int _baud;

    public RtsSerialResource(SerialPort port, RtsControl mode)
    {
        _inner = new SerialPortAdapter(port);
        _line = new SerialLine(port);
        _mode = mode;
        _bitsPerChar = SerialTiming.BitsPerChar(port.DataBits, port.Parity, port.StopBits);
        _baud = port.BaudRate;
        RtsDirection.SetIdle(port, mode); // listen until we send
    }

    public int InfiniteTimeout => _inner.InfiniteTimeout;
    public int ReadTimeout { get => _inner.ReadTimeout; set => _inner.ReadTimeout = value; }
    public int WriteTimeout { get => _inner.WriteTimeout; set => _inner.WriteTimeout = value; }
    public void DiscardInBuffer() => _inner.DiscardInBuffer();
    public int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
    public void Write(byte[] buffer, int offset, int count) => RtsDirection.Send(_line, _mode, buffer, offset, count, _bitsPerChar, _baud);
    public void Dispose() => _inner.Dispose();
}
