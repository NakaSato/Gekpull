using System;
using System.IO.Ports;

namespace Gekpull.Models;

/// <summary>Settings for a Modbus RTU polling session (Read Holding Registers, FC03).</summary>
public sealed record PollSettings(
    string PortName,
    int BaudRate,
    Parity Parity,
    int DataBits,
    StopBits StopBits,
    byte SlaveId,
    ushort StartAddress,
    ushort Count,
    TimeSpan Interval,
    int TimeoutMs = 500);

/// <summary>One successful poll, taken at Timestamp.</summary>
public sealed record PollResult(DateTime Timestamp, ushort StartAddress, ushort[] Values);
