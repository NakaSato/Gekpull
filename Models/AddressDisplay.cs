using System;
using System.Globalization;
using CommunityToolkit.Mvvm.Messaging;
using Gekpull.Simulator;

namespace Gekpull.Models;

/// <summary>How register addresses are shown and typed.</summary>
public enum AddressMode
{
    /// <summary>0-based protocol address, exactly what goes on the wire (0 … 65535).</summary>
    Protocol,
    /// <summary>
    /// 1-based PLC address with the table's prefix digit: coils 00001, discrete inputs 10001, input registers 30001,
    /// holding registers 40001. Above 9999 it widens to 6 digits (400001 … 465536).
    /// </summary>
    Plc,
}

/// <summary>Sent (weakly) when <see cref="AddressDisplay.Mode"/> changes, so rows re-read their address text.</summary>
public sealed record AddressModeChangedMessage(AddressMode Mode);

/// <summary>
/// App-wide address display. Only the UI uses it: polls, requests, the workspace, MCP and the Traffic decoder
/// always use protocol addresses. Set on the UI thread.
/// </summary>
public static class AddressDisplay
{
    private static AddressMode _mode;

    public static AddressMode Mode
    {
        get => _mode;
        set
        {
            if (_mode == value)
                return;
            _mode = value;
            WeakReferenceMessenger.Default.Send(new AddressModeChangedMessage(value));
        }
    }

    /// <summary>The PLC prefix digit of a table: 0 coils, 1 discrete inputs, 3 input registers, 4 holding registers.</summary>
    public static int Prefix(PollFunction f) => f switch
    {
        PollFunction.Coils => 0,
        PollFunction.DiscreteInputs => 1,
        PollFunction.InputRegisters => 3,
        _ => 4,
    };

    public static int Prefix(SimTable t) => t switch
    {
        SimTable.Coils => 0,
        SimTable.DiscreteInputs => 1,
        SimTable.InputRegisters => 3,
        _ => 4,
    };

    /// <summary>"40001" style address, regardless of <see cref="Mode"/>.</summary>
    public static string Plc(int prefix, ushort address)
    {
        int n = address + 1;
        return n <= 9999
            ? (prefix * 10000 + n).ToString("D5", CultureInfo.InvariantCulture)
            : (prefix * 100000 + n).ToString("D6", CultureInfo.InvariantCulture);
    }

    public static string Format(int prefix, ushort address, AddressMode mode) =>
        mode == AddressMode.Plc ? Plc(prefix, address) : address.ToString(CultureInfo.InvariantCulture);

    /// <summary>The address in the current <see cref="Mode"/>.</summary>
    public static string Format(int prefix, ushort address) => Format(prefix, address, Mode);

    /// <summary>
    /// Reads an address typed in <paramref name="mode"/>. Protocol: 0 … 65535. PLC: the prefixed form
    /// (40001, 400001; coils 1 or 00001), or a plain 1-based number when it doesn't carry the table's prefix.
    /// </summary>
    public static bool TryParse(string? text, int prefix, AddressMode mode, out ushort address)
    {
        address = 0;
        if (!int.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int v))
            return false;
        if (mode == AddressMode.Protocol)
        {
            if (v > ushort.MaxValue)
                return false;
            address = (ushort)v;
            return true;
        }

        int n;
        if (prefix > 0 && v >= prefix * 10000 + 1 && v <= prefix * 10000 + 9999)
            n = v - prefix * 10000;
        else if (prefix > 0 && v >= prefix * 100000 + 1 && v <= prefix * 100000 + 65536)
            n = v - prefix * 100000;
        else
            n = v;
        if (n is < 1 or > 65536)
            return false;
        address = (ushort)(n - 1);
        return true;
    }

    public static bool TryParse(string? text, int prefix, out ushort address) => TryParse(text, prefix, Mode, out address);
}
