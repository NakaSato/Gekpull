using System;
using System.Buffers.Binary;
using System.Globalization;
using System.Linq;

namespace Gekpull.Models;

/// <summary>
/// The inverse of <see cref="RegisterDecoder"/>: turns a value into WordCount(format) registers
/// with the same byte-order rules (ABCD = big-endian; 16-bit formats ignore the byte order).
/// Integer formats round to the nearest integer and saturate at the type's range.
/// </summary>
public static class RegisterEncoder
{
    /// <summary>
    /// Encodes a numeric value. NaN encodes as 0 for integer formats. 8-bit formats put the byte in its half and
    /// 0 in the other (see <see cref="MergeByte"/>). A string can't come from a number: it encodes as NULs.
    /// </summary>
    public static ushort[] Encode(double value, DataFormat f, ByteOrder order, int stringLength = RegisterDecoder.DefaultStringLength)
    {
        Span<byte> b = stackalloc byte[8];
        int n = RegisterDecoder.WordCount(f, stringLength);
        switch (f)
        {
            case DataFormat.String:
                return new ushort[n];
            case DataFormat.UInt8Hi:
                return [(ushort)((byte)Clamp(value, 0, 255) << 8)];
            case DataFormat.UInt8Lo:
                return [(byte)Clamp(value, 0, 255)];
            case DataFormat.Int8Hi:
                return [(ushort)((byte)(sbyte)Clamp(value, -128, 127) << 8)];
            case DataFormat.Int8Lo:
                return [(byte)(sbyte)Clamp(value, -128, 127)];
            case DataFormat.Float16:
                BinaryPrimitives.WriteHalfBigEndian(b, (Half)value); break;
            case DataFormat.Bcd16:
                WriteBcd(b[..2], (long)Clamp(value, 0, 9999)); break;
            case DataFormat.Bcd32:
                WriteBcd(b[..4], (long)Clamp(value, 0, 99_999_999)); break;
            case DataFormat.UnixTime32:
                BinaryPrimitives.WriteUInt32BigEndian(b, (uint)Clamp(value, uint.MinValue, uint.MaxValue)); break;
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
    /// For an 8-bit format: <paramref name="encoded"/>'s byte with the other byte of <paramref name="current"/>, so a write
    /// changes only its own half of the register. Other formats return <paramref name="encoded"/>.
    /// </summary>
    public static ushort MergeByte(DataFormat f, ushort encoded, ushort current) => f switch
    {
        DataFormat.UInt8Hi or DataFormat.Int8Hi => (ushort)(encoded & 0xFF00 | current & 0x00FF),
        DataFormat.UInt8Lo or DataFormat.Int8Lo => (ushort)(current & 0xFF00 | encoded & 0x00FF),
        _ => encoded,
    };

    private static void WriteBcd(Span<byte> b, long v)
    {
        for (int i = b.Length - 1; i >= 0; i--, v /= 100)
            b[i] = (byte)((v % 100 / 10) << 4 | v % 10);
    }

    /// <summary>ASCII text into <paramref name="n"/> registers, NUL-padded. False if it is too long or not ASCII.</summary>
    private static bool TryEncodeString(string text, int n, ByteOrder order, out ushort[] words)
    {
        words = [];
        if (text.Length > 2 * n || text.Any(c => c > 0x7E))
            return false;
        bool byteSwap = order is ByteOrder.BADC or ByteOrder.DCBA;
        words = new ushort[n];
        for (int i = 0; i < n; i++)
        {
            byte first = 2 * i < text.Length ? (byte)text[2 * i] : (byte)0;
            byte second = 2 * i + 1 < text.Length ? (byte)text[2 * i + 1] : (byte)0;
            words[i] = byteSwap ? (ushort)(second << 8 | first) : (ushort)(first << 8 | second);
        }
        return true;
    }

    /// <summary>
    /// Parses text typed by the user and encodes it. 64-bit integers are parsed exactly (they don't fit a double);
    /// Hex16 accepts "0x1A2B" or "1A2B", Binary16 accepts "0101 ..." (spaces/underscores ignored).
    /// Any format also accepts a decimal number.
    /// </summary>
    /// Strings take the text as is (ASCII, up to 2 characters per register); UnixTime32 takes seconds or a UTC date
    /// such as "2026-01-02 03:04:05"; 8-bit formats take 0x00-0xFF as the byte.
    public static bool TryParse(string? text, DataFormat f, ByteOrder order, out ushort[] words,
        int stringLength = RegisterDecoder.DefaultStringLength)
    {
        words = [];
        if (f == DataFormat.String)
            return TryEncodeString(text ?? "", RegisterDecoder.WordCount(f, stringLength), order, out words);
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var s = text.Trim();
        var inv = CultureInfo.InvariantCulture;
        int n = RegisterDecoder.WordCount(f);
        Span<byte> b = stackalloc byte[8];

        if (RegisterDecoder.IsByte(f) && s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (!byte.TryParse(s[2..], NumberStyles.AllowHexSpecifier, inv, out var by))
                return false;
            words = f is DataFormat.UInt8Hi or DataFormat.Int8Hi ? [(ushort)(by << 8)] : [by];
            return true;
        }
        if (f == DataFormat.UnixTime32 && !s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && !uint.TryParse(s, NumberStyles.None, inv, out _))
        {
            var date = s.EndsWith("UTC", StringComparison.OrdinalIgnoreCase) ? s[..^3].Trim() : s;
            if (!DateTime.TryParse(date, inv, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt))
                return false;
            long secs = new DateTimeOffset(dt, TimeSpan.Zero).ToUnixTimeSeconds();
            if (secs is < 0 or > uint.MaxValue)
                return false;
            words = Encode(secs, f, order);
            return true;
        }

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
