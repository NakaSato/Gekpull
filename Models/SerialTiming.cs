using System;
using System.IO.Ports;

namespace Gekpull.Models;

/// <summary>
/// How long Modbus frames take on a serial line, to warn about response timeouts that are too short
/// (spec 14 §8, MT-1). Pure arithmetic.
/// </summary>
public static class SerialTiming
{
    /// <summary>Bits on the wire per character: start + data + parity + stop (8N1 = 10, 8E1 = 11).</summary>
    public static double BitsPerChar(int dataBits, Parity parity, StopBits stopBits) =>
        1 + dataBits + (parity == Parity.None ? 0 : 1) + stopBits switch
        {
            StopBits.OnePointFive => 1.5,
            StopBits.Two => 2,
            _ => 1,
        };

    /// <summary>Bytes of an RTU response to a read (address, function, byte count, data, CRC).</summary>
    public static int ReadResponseBytes(PollFunction f, int count) =>
        5 + (f is PollFunction.Coils or PollFunction.DiscreteInputs ? (count + 7) / 8 : 2 * count);

    /// <summary>Characters of the same frame in ASCII: ':' + two hex characters per byte (CRC replaced by LRC) + CR LF.</summary>
    public static int AsciiChars(int rtuBytes) => 2 * rtuBytes + 1;

    /// <summary>Time on the wire, in ms.</summary>
    public static double WireMs(int characters, double bitsPerChar, int baud) =>
        characters * bitsPerChar * 1000.0 / Math.Max(baud, 1);

    /// <summary>Shortest sensible response timeout: twice the response's wire time plus 20 ms for the device to answer.</summary>
    public static int MinTimeoutMs(double responseWireMs) => (int)Math.Ceiling(2 * responseWireMs + 20);
}
