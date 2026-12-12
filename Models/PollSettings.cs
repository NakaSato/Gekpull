using System.Linq;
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
public sealed record PollResult(Guid PollId, DateTime Timestamp, ushort StartAddress, ushort[] Values, TimeSpan Elapsed = default);

/// <summary>A failed read (timeout, CRC, exception response). PollId is null when the connection itself failed.</summary>
public sealed record PollFailure(Guid? PollId, Exception Error);

/// <summary>
/// A write to the device: <paramref name="Values"/> are register words, or 0/1 per coil. One value uses FC06/FC05
/// unless <paramref name="ForceMultiple"/>; several use FC16/FC15.
/// </summary>
public sealed record WriteRequest(byte SlaveId, bool Coils, ushort Address, ushort[] Values, bool ForceMultiple = false)
{
    public byte FunctionCode => Coils
        ? (Values.Length == 1 && !ForceMultiple ? (byte)5 : (byte)15)
        : (Values.Length == 1 && !ForceMultiple ? (byte)6 : (byte)16);

    public string Describe() =>
        $"FC{FunctionCode:D2} slave {SlaveId} @{Address} = " +
        (Coils ? string.Join(' ', Values.Select(v => v != 0 ? "ON" : "OFF")) : string.Join(' ', Values.Select(v => $"0x{v:X4}")));
}

public enum ProbeOutcome
{
    /// <summary>A normal response: a device answered.</summary>
    Response,
    /// <summary>A Modbus exception response: a device is there but refused this function/address.</summary>
    Exception,
    /// <summary>Bytes came back but not a valid frame (CRC error, collision, wrong framing): something may be there.</summary>
    Garbled,
    /// <summary>Nothing came back within the scan timeout.</summary>
    Timeout,
}

/// <summary>Result of probing one slave ID during a bus scan.</summary>
public sealed record ProbeResult(byte SlaveId, ProbeOutcome Outcome, string Detail, TimeSpan Elapsed, ushort[]? Values = null,
    string? Identity = null)
{
    public bool Found => Outcome is ProbeOutcome.Response or ProbeOutcome.Exception;

    /// <summary>What a screen reader says for this item (tabs, list rows, combo boxes).</summary>
    public override string ToString() => $"Slave {SlaveId}, {Outcome}, {Detail}{(Identity is null ? "" : ", " + Identity)}";
}
