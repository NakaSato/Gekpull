using System;
using System.Collections.Generic;
using Gekpull.Models;
using NModbus.IO;

namespace Gekpull.Services;

/// <summary>
/// Wraps any transport stream (serial, TCP, UDP) to capture raw Modbus frames. Each Write becomes one Tx entry.
/// NModbus reads a response in several small Read calls, so Rx bytes are collected and
/// emitted as one entry by Flush(): call it after each transaction, and it also runs before the next Write.
/// Entries carry the wire framing (<paramref name="protocol"/>) for the Traffic decoder.
/// </summary>
internal sealed class TrafficStreamResource(IStreamResource inner, FrameProtocol protocol, Action<TrafficEntry> sink) : IStreamResource
{
    private readonly List<byte> _rx = [];

    public IStreamResource Inner => inner;
    public int InfiniteTimeout => inner.InfiniteTimeout;
    public int ReadTimeout { get => inner.ReadTimeout; set => inner.ReadTimeout = value; }
    public int WriteTimeout { get => inner.WriteTimeout; set => inner.WriteTimeout = value; }

    public void DiscardInBuffer()
    {
        Flush();
        inner.DiscardInBuffer();
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        int n = inner.Read(buffer, offset, count);
        _rx.AddRange(new ArraySegment<byte>(buffer, offset, n));
        return n;
    }

    public void Write(byte[] buffer, int offset, int count)
    {
        Flush();
        sink(new TrafficEntry(DateTime.Now, TrafficKind.Tx, buffer[offset..(offset + count)], Protocol: protocol));
        inner.Write(buffer, offset, count);
    }

    public void Flush()
    {
        if (_rx.Count == 0)
            return;
        sink(new TrafficEntry(DateTime.Now, TrafficKind.Rx, [.. _rx], Protocol: protocol));
        _rx.Clear();
    }

    public void Dispose() => inner.Dispose();
}
