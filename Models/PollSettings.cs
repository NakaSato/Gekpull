using System;
using System.IO.Ports;

namespace Gekpull.Models;

/// <summary>Settings for one polling session: a connection plus one read request repeated every Interval.</summary>
public sealed record PollSettings(
    ConnectionSettings Connection,
    byte SlaveId,
    ushort StartAddress,
    ushort Count,
    TimeSpan Interval,
    int TimeoutMs = 500,
    PollFunction Function = PollFunction.HoldingRegisters)
{
    /// <summary>Legacy shape: RTU over a serial port, FC03.</summary>
    public PollSettings(string PortName, int BaudRate, Parity Parity, int DataBits, StopBits StopBits,
        byte SlaveId, ushort StartAddress, ushort Count, TimeSpan Interval, int TimeoutMs = 500)
        : this(ConnectionSettings.Serial(PortName, BaudRate, Parity, DataBits, StopBits), SlaveId, StartAddress, Count, Interval, TimeoutMs)
    {
    }

    /// <summary>Largest Count per request for this function (Modbus spec: 2000 bits or 125 registers).</summary>
    public static int MaxCount(PollFunction f) => f is PollFunction.Coils or PollFunction.DiscreteInputs ? 2000 : 125;
}

/// <summary>One successful poll, taken at Timestamp. For coils/inputs, Values holds 0 or 1 per address.</summary>
public sealed record PollResult(DateTime Timestamp, ushort StartAddress, ushort[] Values);
