using System.Collections.Generic;

namespace Gekpull.Simulator;

/// <summary>
/// Faults a simulated slave injects, to test how a master copes. Applied by <see cref="ModbusSimulatorService"/> to
/// unicast requests only (a broadcast gets no answer anyway). Replace as a whole; read by the network threads.
/// </summary>
/// <param name="DelayMs">Wait this long before answering (0-10000).</param>
/// <param name="DropEvery">Ignore every Nth request (0 = never, 1 = all).</param>
/// <param name="ExceptionCode">Answer with this exception instead of serving (0 = off).</param>
/// <param name="ExceptionFrom">With <paramref name="ExceptionTo"/>: only requests that touch these addresses get the
/// exception. Both empty = every request.</param>
/// <param name="CorruptChecksum">Send answers with a wrong CRC/LRC (on MBAP framing: a wrong length field).</param>
public sealed record SlaveFaults(
    int DelayMs = 0, int DropEvery = 0, byte ExceptionCode = 0, ushort? ExceptionFrom = null, ushort? ExceptionTo = null,
    bool CorruptChecksum = false)
{
    public const int MaxDelayMs = 10000;

    public bool IsActive => DelayMs > 0 || DropEvery > 0 || ExceptionCode != 0 || CorruptChecksum;

    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (DelayMs > 0)
                parts.Add($"delay {DelayMs} ms");
            if (DropEvery == 1)
                parts.Add("drop every request");
            else if (DropEvery > 1)
                parts.Add($"drop 1 in {DropEvery}");
            if (ExceptionCode != 0)
                parts.Add($"exception {ExceptionCode:X2}" + (HasRange ? $" at {ExceptionFrom ?? 0}-{ExceptionTo ?? ushort.MaxValue}" : ""));
            if (CorruptChecksum)
                parts.Add("corrupt checksum");
            return parts.Count == 0 ? "no faults" : string.Join(", ", parts);
        }
    }

    private bool HasRange => ExceptionFrom is not null || ExceptionTo is not null;

    /// <summary>Whether <paramref name="pdu"/> gets the forced exception.</summary>
    public bool ForcesException(byte[] pdu)
    {
        if (ExceptionCode == 0 || pdu.Length == 0)
            return false;
        if (!HasRange)
            return true;
        int from = ExceptionFrom ?? 0, to = ExceptionTo ?? ushort.MaxValue;
        foreach (var (start, count) in Ranges(pdu))
            if (start <= to && start + count - 1 >= from)
                return true;
        return false; // functions without addresses only get the exception when no range is set
    }

    /// <summary>The address ranges a request touches (data-access functions only).</summary>
    private static IEnumerable<(int Start, int Count)> Ranges(byte[] p)
    {
        int U16(int i) => p.Length > i + 1 ? p[i] << 8 | p[i + 1] : 0;
        switch (p[0])
        {
            case 5 or 6 or 22:
                yield return (U16(1), 1);
                break;
            case 1 or 2 or 3 or 4 or 15 or 16:
                yield return (U16(1), System.Math.Max(1, U16(3)));
                break;
            case 23:
                yield return (U16(1), System.Math.Max(1, U16(3)));
                yield return (U16(5), System.Math.Max(1, U16(7)));
                break;
        }
    }
}
