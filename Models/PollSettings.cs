using System;

namespace Gekpull.Models;

/// <summary>
/// One read request that a connection repeats every Interval. A connection runs several of these in one loop
/// (see ModbusPollingService), identified by Id.
/// </summary>
public sealed record PollRequest(
    Guid Id,
    byte SlaveId,
    PollFunction Function,
    ushort StartAddress,
    ushort Count,
    TimeSpan Interval)
{
    /// <summary>Largest Count per request for this function (Modbus spec: 2000 bits or 125 registers).</summary>
    public static int MaxCount(PollFunction f) => f is PollFunction.Coils or PollFunction.DiscreteInputs ? 2000 : 125;

    /// <summary>e.g. "slave 1 FC03 @0 x10".</summary>
    public string Describe() => $"slave {SlaveId} FC{(byte)Function:D2} @{StartAddress} x{Count}";
}

/// <summary>One successful read of poll <paramref name="PollId"/>. For coils/inputs, Values holds 0 or 1 per address.</summary>
public sealed record PollResult(Guid PollId, DateTime Timestamp, ushort StartAddress, ushort[] Values);

/// <summary>A failed read (timeout, CRC, exception response). PollId is null when the connection itself failed.</summary>
public sealed record PollFailure(Guid? PollId, Exception Error);
