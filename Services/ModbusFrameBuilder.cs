using System;
using System.Collections.Generic;
using System.Text;
using Gekpull.Models;

namespace Gekpull.Services;

/// <summary>
/// Pure functions that build Modbus request frames, for the packet builder.
/// "Editable" bytes are what the user sees and edits: RTU = address + PDU + CRC, TCP = MBAP + unit + PDU,
/// ASCII = address + PDU + LRC in binary (':' , hex encoding and CRLF are added by <see cref="ToWire"/>).
/// </summary>
public static class ModbusFrameBuilder
{
    /// <summary>
    /// PDU for a request. FC01-04: address + quantity. FC05: values[0] != 0 means ON. FC06: values[0].
    /// FC15: values are bits (0/1), quantity = values.Count. FC16: values are registers, quantity = values.Count.
    /// </summary>
    public static byte[] BuildPdu(byte function, ushort address, ushort quantity, IReadOnlyList<ushort> values)
    {
        var pdu = new List<byte> { function, (byte)(address >> 8), (byte)address };
        switch (function)
        {
            case 1 or 2 or 3 or 4:
                AddU16(pdu, quantity);
                break;
            case 5:
                AddU16(pdu, values.Count > 0 && values[0] != 0 ? (ushort)0xFF00 : (ushort)0);
                break;
            case 6:
                AddU16(pdu, values.Count > 0 ? values[0] : (ushort)0);
                break;
            case 15:
            {
                AddU16(pdu, (ushort)values.Count);
                var bytes = new byte[(values.Count + 7) / 8];
                for (int i = 0; i < values.Count; i++)
                    if (values[i] != 0)
                        bytes[i / 8] |= (byte)(1 << (i % 8));
                pdu.Add((byte)bytes.Length);
                pdu.AddRange(bytes);
                break;
            }
            case 16:
                AddU16(pdu, (ushort)values.Count);
                pdu.Add((byte)(values.Count * 2));
                foreach (var v in values)
                    AddU16(pdu, v);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(function), $"FC{function} is not supported by the builder");
        }
        return [.. pdu];
    }

    /// <summary>Wraps address + PDU into editable frame bytes with checksum/header.</summary>
    public static byte[] Frame(FrameProtocol p, byte slave, ReadOnlySpan<byte> pdu, ushort transactionId = 1)
    {
        switch (p)
        {
            case FrameProtocol.Tcp:
            {
                var f = new byte[7 + pdu.Length];
                f[0] = (byte)(transactionId >> 8);
                f[1] = (byte)transactionId;
                int len = pdu.Length + 1;
                f[4] = (byte)(len >> 8);
                f[5] = (byte)len;
                f[6] = slave;
                pdu.CopyTo(f.AsSpan(7));
                return f;
            }
            case FrameProtocol.Ascii:
            {
                var f = new byte[pdu.Length + 2];
                f[0] = slave;
                pdu.CopyTo(f.AsSpan(1));
                f[^1] = ModbusFrameDecoder.Lrc(f.AsSpan(0, f.Length - 1));
                return f;
            }
            default:
            {
                var f = new byte[pdu.Length + 3];
                f[0] = slave;
                pdu.CopyTo(f.AsSpan(1));
                ushort crc = ModbusFrameDecoder.Crc16(f.AsSpan(0, f.Length - 2));
                f[^2] = (byte)crc;
                f[^1] = (byte)(crc >> 8);
                return f;
            }
        }
    }

    /// <summary>Recomputes CRC (RTU), LRC (ASCII) or the MBAP length field (TCP) of edited bytes.</summary>
    public static byte[] FixChecksum(FrameProtocol p, byte[] editable)
    {
        var f = (byte[])editable.Clone();
        switch (p)
        {
            case FrameProtocol.Tcp when f.Length >= 6:
                int len = f.Length - 6;
                f[4] = (byte)(len >> 8);
                f[5] = (byte)len;
                break;
            case FrameProtocol.Ascii when f.Length >= 2:
                f[^1] = ModbusFrameDecoder.Lrc(f.AsSpan(0, f.Length - 1));
                break;
            case FrameProtocol.Rtu when f.Length >= 3:
                ushort crc = ModbusFrameDecoder.Crc16(f.AsSpan(0, f.Length - 2));
                f[^2] = (byte)crc;
                f[^1] = (byte)(crc >> 8);
                break;
        }
        return f;
    }

    /// <summary>Error injection: flips the checksum bits (RTU/ASCII) or makes the MBAP length one too big (TCP).</summary>
    public static byte[] CorruptChecksum(FrameProtocol p, byte[] editable)
    {
        var f = (byte[])editable.Clone();
        switch (p)
        {
            case FrameProtocol.Tcp when f.Length >= 6:
                int len = (f[4] << 8 | f[5]) + 1;
                f[4] = (byte)(len >> 8);
                f[5] = (byte)len;
                break;
            case FrameProtocol.Ascii when f.Length >= 1:
                f[^1] ^= 0xFF;
                break;
            case FrameProtocol.Rtu when f.Length >= 2:
                f[^2] ^= 0xFF;
                f[^1] ^= 0xFF;
                break;
        }
        return f;
    }

    /// <summary>The bytes sent on the wire: ASCII becomes ':' + uppercase hex + CRLF, RTU/TCP are unchanged.</summary>
    public static byte[] ToWire(FrameProtocol p, byte[] editable) =>
        p == FrameProtocol.Ascii ? Encoding.ASCII.GetBytes(":" + Convert.ToHexString(editable) + "\r\n") : editable;

    private static void AddU16(List<byte> b, ushort v)
    {
        b.Add((byte)(v >> 8));
        b.Add((byte)v);
    }
}
