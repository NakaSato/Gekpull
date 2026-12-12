using System;
using System.Buffers.Binary;
using System.Globalization;

namespace Gekpull.Models;

/// <summary>
/// The inverse of <see cref="RegisterDecoder"/>: turns a value into WordCount(format) registers
/// with the same byte-order rules (ABCD = big-endian; 16-bit formats ignore the byte order).
/// Integer formats round to the nearest integer and saturate at the type's range.
/// </summary>
public static class RegisterEncoder
{
    /// <summary>Encodes a numeric value. NaN encodes as 0 for integer formats.</summary>
    public static ushort[] Encode(double value, DataFormat f, ByteOrder order)
    {
        Span<byte> b = stackalloc byte[8];
        int n = RegisterDecoder.WordCount(f);
        switch (f)
        {
            case DataFormat.UInt16 or DataFormat.Hex16 or DataFormat.Binary16:
                BinaryPrimitives.WriteUInt16BigEndian(b, (ushort)Clamp(value, ushort.MinValue, ushort.MaxValue)); break;
            case DataFormat.Int16:
                BinaryPrimitives.WriteInt16BigEndian(b, (short)Clamp(value, short.MinValue, short.MaxValue)); break;
            case DataFormat.Int32:
                BinaryPrimitives.WriteInt32BigEndian(b, (int)Clamp(value, int.MinValue, int.MaxValue)); break;
            case DataFormat.UInt32:
                BinaryPrimitives.WriteUInt32BigEndian(b, (uint)Clamp(value, uint.MinValue, uint.MaxValue)); break;
            case DataFormat.Float32:
                BinaryPrimitives.WriteSingleBigEndian(b, (float)value); break;
            case DataFormat.Int64:
                BinaryPrimitives.WriteInt64BigEndian(b, SaturateInt64(value)); break;
            case DataFormat.UInt64:
                BinaryPrimitives.WriteUInt64BigEndian(b, SaturateUInt64(value)); break;
            case DataFormat.Float64:
                BinaryPrimitives.WriteDoubleBigEndian(b, value); break;
        }
        return ToWords(b[..(2 * n)], n, order);
    }

    /// <summary>
    /// Parses text typed by the user and encodes it. 64-bit integers are parsed exactly (they don't fit a double);
    /// Hex16 accepts "0x1A2B" or "1A2B", Binary16 accepts "0101 ..." (spaces/underscores ignored).
    /// Any format also accepts a decimal number.
    /// </summary>
    public static bool TryParse(string? text, DataFormat f, ByteOrder order, out ushort[] words)
    {
        words = [];
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var s = text.Trim();
        var inv = CultureInfo.InvariantCulture;
        int n = RegisterDecoder.WordCount(f);
        Span<byte> b = stackalloc byte[8];

        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || f == DataFormat.Hex16 && !s.Contains('.'))
        {
            var hex = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s[2..] : s;
            if (ulong.TryParse(hex.Replace("_", ""), NumberStyles.AllowHexSpecifier, inv, out var h) && FitsBits(h, 16 * n))
            {
                WriteRaw(b, h, n);
                words = ToWords(b[..(2 * n)], n, order);
                return true;
            }
            if (f == DataFormat.Hex16)
                return false;
        }
        if (f == DataFormat.Binary16)
        {
            var bits = s.Replace(" ", "").Replace("_", "");
            if (bits.Length is > 0 and <= 16 && bits.AsSpan().IndexOfAnyExcept('0', '1') < 0)
            {
                words = [Convert.ToUInt16(bits, 2)];
                return true;
            }
            // fall through: a decimal value is fine too
        }
        if (f == DataFormat.Int64 && long.TryParse(s, NumberStyles.Integer, inv, out var l))
        {
            BinaryPrimitives.WriteInt64BigEndian(b, l);
            words = ToWords(b, 4, order);
            return true;
        }
        if (f == DataFormat.UInt64 && ulong.TryParse(s, NumberStyles.Integer, inv, out var ul))
        {
            BinaryPrimitives.WriteUInt64BigEndian(b, ul);
            words = ToWords(b, 4, order);
            return true;
        }
        if (double.TryParse(s, NumberStyles.Float, inv, out var d))
        {
            words = Encode(d, f, order);
            return true;
        }
        return false;
    }

    /// <summary>Lays out big-endian bytes as registers: the exact inverse of the decoder's word/byte swap.</summary>
    private static ushort[] ToWords(ReadOnlySpan<byte> b, int n, ByteOrder order)
    {
        bool wordSwap = n > 1 && order is ByteOrder.CDAB or ByteOrder.DCBA;
        bool byteSwap = n > 1 && order is ByteOrder.BADC or ByteOrder.DCBA;
        var words = new ushort[n];
        for (int i = 0; i < n; i++)
        {
            byte hi = b[2 * i], lo = b[2 * i + 1];
            words[wordSwap ? n - 1 - i : i] = byteSwap ? (ushort)(lo << 8 | hi) : (ushort)(hi << 8 | lo);
        }
        return words;
    }

    private static void WriteRaw(Span<byte> b, ulong v, int n)
    {
        for (int i = 2 * n - 1; i >= 0; i--, v >>= 8)
            b[i] = (byte)v;
    }

    private static bool FitsBits(ulong v, int bits) => bits >= 64 || v >> bits == 0;

    private static double Clamp(double v, double min, double max) =>
        double.IsNaN(v) ? 0 : Math.Clamp(Math.Round(v, MidpointRounding.AwayFromZero), min, max);

    private static long SaturateInt64(double v)
    {
        if (double.IsNaN(v)) return 0;
        v = Math.Round(v, MidpointRounding.AwayFromZero);
        if (v >= 9.2233720368547758E18) return long.MaxValue; // 2^63 is not representable as long
        if (v <= long.MinValue) return long.MinValue;
        return (long)v;
    }

    private static ulong SaturateUInt64(double v)
    {
        if (double.IsNaN(v) || v <= 0) return 0;
        v = Math.Round(v, MidpointRounding.AwayFromZero);
        if (v >= 1.8446744073709552E19) return ulong.MaxValue;
        return (ulong)v;
    }
}
