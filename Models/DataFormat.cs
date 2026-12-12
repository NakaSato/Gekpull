using System;
using System.Buffers.Binary;
using System.Globalization;

namespace Gekpull.Models;

/// <summary>
/// How register words are read as a value. Saved by name, so the order here is only the order of the lists.
/// 8-bit formats read one byte of a register; Hi is the first byte on the wire.
/// </summary>
public enum DataFormat
{
    UInt16, Int16, Hex16, Binary16,
    UInt8Hi, UInt8Lo, Int8Hi, Int8Lo,
    Bcd16, Float16,
    Int32, UInt32, Float32, Bcd32, UnixTime32,
    Int64, UInt64, Float64,
    /// <summary>ASCII text, two characters per register; its length in registers is set per row.</summary>
    String,
}

/// <summary>
/// Byte order for multi-register values. A,B are the high/low bytes of the first register.
/// ABCD = big-endian (Modbus standard), CDAB = word swap, BADC = byte swap, DCBA = little-endian.
/// 16-bit formats ignore this. Strings use only the byte swap (BADC/DCBA: low byte first in each register).
/// </summary>
public enum ByteOrder { ABCD, CDAB, BADC, DCBA }

public static class RegisterDecoder
{
    public const int DefaultStringLength = 8;
    public const int MaxStringLength = 64;

    /// <summary>Registers a value takes. <paramref name="stringLength"/> (in registers) applies to <see cref="DataFormat.String"/> only.</summary>
    public static int WordCount(DataFormat f, int stringLength = DefaultStringLength) => f switch
    {
        DataFormat.Int32 or DataFormat.UInt32 or DataFormat.Float32 or DataFormat.Bcd32 or DataFormat.UnixTime32 => 2,
        DataFormat.Int64 or DataFormat.UInt64 or DataFormat.Float64 => 4,
        DataFormat.String => Math.Clamp(stringLength, 1, MaxStringLength),
        _ => 1,
    };

    /// <summary>True for formats that are a number: they can be scaled, alarmed and charted.</summary>
    public static bool IsNumeric(DataFormat f) =>
        f is not (DataFormat.Hex16 or DataFormat.Binary16 or DataFormat.String or DataFormat.UnixTime32);

    /// <summary>True for formats that use one byte of the register, so writing them keeps the other byte.</summary>
    public static bool IsByte(DataFormat f) => f is DataFormat.UInt8Hi or DataFormat.UInt8Lo or DataFormat.Int8Hi or DataFormat.Int8Lo;

    /// <summary>Whether the byte order setting changes anything for this format and length.</summary>
    public static bool UsesByteOrder(DataFormat f, int stringLength = DefaultStringLength) =>
        f == DataFormat.String || WordCount(f, stringLength) > 1;

    /// <summary>
    /// Decodes <paramref name="words"/> (WordCount(f) registers; for a string, all of them).
    /// <paramref name="exact"/> is the lossless text of the raw value (64-bit integers don't fit a double exactly);
    /// for String and UnixTime32 it is the text to show (a string's <paramref name="value"/> is NaN).
    /// Returns false when there are too few words, or for BCD with a nibble above 9.
    /// </summary>
    public static bool TryDecode(ReadOnlySpan<ushort> words, DataFormat f, ByteOrder order,
        out double value, out string exact)
    {
        value = 0;
        exact = "";
        if (f == DataFormat.String)
        {
            if (words.Length == 0)
                return false;
            exact = DecodeString(words, order);
            value = double.NaN;
            return true;
        }

        int n = WordCount(f);
        if (words.Length < n)
            return false;

        Span<byte> b = stackalloc byte[8];
        bool wordSwap = n > 1 && order is ByteOrder.CDAB or ByteOrder.DCBA;
        bool byteSwap = n > 1 && order is ByteOrder.BADC or ByteOrder.DCBA;
        for (int i = 0; i < n; i++)
        {
            ushort w = words[wordSwap ? n - 1 - i : i];
            byte hi = (byte)(w >> 8), lo = (byte)w;
            b[2 * i] = byteSwap ? lo : hi;
            b[2 * i + 1] = byteSwap ? hi : lo;
        }
        ReadOnlySpan<byte> s = b[..(2 * n)];
        var inv = CultureInfo.InvariantCulture;

        switch (f)
        {
            case DataFormat.UInt16 or DataFormat.Hex16 or DataFormat.Binary16:
                var u16 = BinaryPrimitives.ReadUInt16BigEndian(s); value = u16; exact = u16.ToString(inv); break;
            case DataFormat.Int16:
                var i16 = BinaryPrimitives.ReadInt16BigEndian(s); value = i16; exact = i16.ToString(inv); break;
            case DataFormat.Int32:
                var i32 = BinaryPrimitives.ReadInt32BigEndian(s); value = i32; exact = i32.ToString(inv); break;
            case DataFormat.UInt32:
                var u32 = BinaryPrimitives.ReadUInt32BigEndian(s); value = u32; exact = u32.ToString(inv); break;
            case DataFormat.Float32:
                var f32 = BinaryPrimitives.ReadSingleBigEndian(s); value = f32; exact = f32.ToString("G7", inv); break;
            case DataFormat.Int64:
                var i64 = BinaryPrimitives.ReadInt64BigEndian(s); value = i64; exact = i64.ToString(inv); break;
            case DataFormat.UInt64:
                var u64 = BinaryPrimitives.ReadUInt64BigEndian(s); value = u64; exact = u64.ToString(inv); break;
            case DataFormat.Float64:
                var f64 = BinaryPrimitives.ReadDoubleBigEndian(s); value = f64; exact = f64.ToString("G15", inv); break;
            case DataFormat.UInt8Hi or DataFormat.UInt8Lo:
                var u8 = s[f == DataFormat.UInt8Hi ? 0 : 1]; value = u8; exact = u8.ToString(inv); break;
            case DataFormat.Int8Hi or DataFormat.Int8Lo:
                var i8 = (sbyte)s[f == DataFormat.Int8Hi ? 0 : 1]; value = i8; exact = i8.ToString(inv); break;
            case DataFormat.Float16:
                var f16 = (double)BinaryPrimitives.ReadHalfBigEndian(s); value = f16; exact = f16.ToString("G5", inv); break;
            case DataFormat.Bcd16 or DataFormat.Bcd32:
                if (!TryBcd(s, out long bcd))
                    return false;
                value = bcd; exact = bcd.ToString(inv); break;
            case DataFormat.UnixTime32:
                var secs = BinaryPrimitives.ReadUInt32BigEndian(s);
                value = secs;
                exact = DateTimeOffset.FromUnixTimeSeconds(secs).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", inv) + " UTC";
                break;
        }
        return true;
    }

    /// <summary>Packed BCD, two digits per byte, most significant first.</summary>
    private static bool TryBcd(ReadOnlySpan<byte> s, out long v)
    {
        v = 0;
        foreach (byte x in s)
        {
            int hi = x >> 4, lo = x & 0xF;
            if (hi > 9 || lo > 9)
                return false;
            v = v * 100 + hi * 10 + lo;
        }
        return true;
    }

    /// <summary>ASCII, two characters per register, ending at the first NUL; trailing spaces dropped, unprintable bytes as '·'.</summary>
    private static string DecodeString(ReadOnlySpan<ushort> words, ByteOrder order)
    {
        bool byteSwap = order is ByteOrder.BADC or ByteOrder.DCBA;
        var sb = new System.Text.StringBuilder(words.Length * 2);
        foreach (ushort w in words)
        {
            byte first = byteSwap ? (byte)w : (byte)(w >> 8);
            byte second = byteSwap ? (byte)(w >> 8) : (byte)w;
            foreach (byte c in (ReadOnlySpan<byte>)[first, second])
            {
                if (c == 0)
                    return sb.ToString().TrimEnd();
                sb.Append(c is >= 0x20 and < 0x7F ? (char)c : '·');
            }
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>The text a table shows for a value: hex and binary as bit patterns, everything else as <c>exact</c>.</summary>
    public static string? Text(ReadOnlySpan<ushort> words, DataFormat f, ByteOrder order)
    {
        if (!TryDecode(words, f, order, out var v, out var exact))
            return null;
        return f switch
        {
            DataFormat.Hex16 => $"0x{(ushort)v:X4}",
            DataFormat.Binary16 => Bits((ushort)v),
            _ => exact,
        };
    }

    /// <summary>16 bits in groups of 4, e.g. "0000 0000 0000 1100".</summary>
    public static string Bits(ushort v)
    {
        var b = Convert.ToString(v, 2).PadLeft(16, '0');
        return $"{b[..4]} {b[4..8]} {b[8..12]} {b[12..]}";
    }
}
