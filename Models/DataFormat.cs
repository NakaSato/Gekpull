using System;
using System.Buffers.Binary;
using System.Globalization;

namespace Gekpull.Models;

public enum DataFormat
{
    UInt16, Int16, Hex16, Binary16,
    Int32, UInt32, Float32,
    Int64, UInt64, Float64,
}

/// <summary>
/// Byte order for multi-register values. A,B are the high/low bytes of the first register.
/// ABCD = big-endian (Modbus standard), CDAB = word swap, BADC = byte swap, DCBA = little-endian.
/// 16-bit formats ignore this.
/// </summary>
public enum ByteOrder { ABCD, CDAB, BADC, DCBA }

public static class RegisterDecoder
{
    public static int WordCount(DataFormat f) => f switch
    {
        DataFormat.Int32 or DataFormat.UInt32 or DataFormat.Float32 => 2,
        DataFormat.Int64 or DataFormat.UInt64 or DataFormat.Float64 => 4,
        _ => 1,
    };

    /// <summary>True for formats shown as a bit pattern (no scaling, no alarms).</summary>
    public static bool IsBitPattern(DataFormat f) => f is DataFormat.Hex16 or DataFormat.Binary16;

    /// <summary>
    /// Decodes <paramref name="words"/> (exactly WordCount(f) registers).
    /// <paramref name="exact"/> is the lossless text of the raw value (64-bit integers don't fit a double exactly).
    /// </summary>
    public static bool TryDecode(ReadOnlySpan<ushort> words, DataFormat f, ByteOrder order,
        out double value, out string exact)
    {
        int n = WordCount(f);
        value = 0;
        exact = "";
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
        }
        return true;
    }
}
