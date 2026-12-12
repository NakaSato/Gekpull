using System;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Gekpull.Models;

namespace Gekpull.ViewModels;

/// <summary>
/// One row of the register table: the raw value plus how to display it
/// (name, unit, format, byte order, scale, offset, decimals, alarm limits).
/// A 32/64-bit format also uses the next 1 or 3 rows; those show as "continuation".
/// </summary>
public partial class RegisterItemViewModel(ushort address) : ViewModelBase
{
    private static readonly string[] DecimalsChoices = ["Auto", "0", "1", "2", "3", "4", "5", "6"];

    public ushort Address { get; } = address;

    // Choice lists for the row editor
    public DataFormat[] Formats { get; } = Enum.GetValues<DataFormat>();
    public ByteOrder[] ByteOrders { get; } = Enum.GetValues<ByteOrder>();
    public string[] Decimals => DecimalsChoices;

    /// <summary>Raised when a display setting changes, so the table re-decodes the last values.</summary>
    public event EventHandler? SettingsChanged;

    // ---- settings ----
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    public partial string? Alias { get; set; }

    [ObservableProperty] public partial string? Unit { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMultiWord), nameof(SupportsScaling))]
    public partial DataFormat Format { get; set; } = DataFormat.UInt16;

    [ObservableProperty] public partial ByteOrder ByteOrder { get; set; } = ByteOrder.ABCD;
    [ObservableProperty] public partial double Scale { get; set; } = 1;
    [ObservableProperty] public partial double Offset { get; set; }
    /// <summary>0 = Auto, n = n-1 decimal places.</summary>
    [ObservableProperty] public partial int DecimalsIndex { get; set; }
    [ObservableProperty] public partial double? AlarmLow { get; set; }
    [ObservableProperty] public partial double? AlarmHigh { get; set; }

    // ---- live state ----
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RawHex), nameof(RawSigned), nameof(RawBinary))]
    public partial ushort Raw { get; set; }

    [ObservableProperty] public partial string Display { get; set; } = "";
    [ObservableProperty] public partial bool IsAlarm { get; set; }
    [ObservableProperty] public partial bool IsContinuation { get; set; }

    /// <summary>Last engineering value (scaled), or null for continuation/undecodable rows and bit-pattern formats.</summary>
    public double? Value { get; private set; }

    public string DisplayName => string.IsNullOrWhiteSpace(Alias) ? $"Reg {Address}" : Alias;
    public string RawHex => $"0x{Raw:X4}";
    public short RawSigned => unchecked((short)Raw);
    /// <summary>16 bits in groups of 4, e.g. "0000 0000 0000 1100".</summary>
    public string RawBinary
    {
        get
        {
            var b = Convert.ToString(Raw, 2).PadLeft(16, '0');
            return $"{b[..4]} {b[4..8]} {b[8..12]} {b[12..]}";
        }
    }
    public bool IsMultiWord => RegisterDecoder.WordCount(Format) > 1;
    public bool SupportsScaling => !RegisterDecoder.IsBitPattern(Format);

    partial void OnUnitChanged(string? value) => Changed();
    partial void OnFormatChanged(DataFormat value) => Changed();
    partial void OnByteOrderChanged(ByteOrder value) => Changed();
    partial void OnScaleChanged(double value) => Changed();
    partial void OnOffsetChanged(double value) => Changed();
    partial void OnDecimalsIndexChanged(int value) => Changed();
    partial void OnAlarmLowChanged(double? value) => Changed();
    partial void OnAlarmHighChanged(double? value) => Changed();
    private void Changed() => SettingsChanged?.Invoke(this, EventArgs.Empty);

    public void CopySettingsFrom(RegisterItemViewModel other)
    {
        Format = other.Format;
        ByteOrder = other.ByteOrder;
        Scale = other.Scale;
        Offset = other.Offset;
        DecimalsIndex = other.DecimalsIndex;
    }

    /// <summary>The saved form of this row's settings, or null when everything is at its default.</summary>
    public WorkspaceRegister? ToModel()
    {
        var m = new WorkspaceRegister(Address, string.IsNullOrWhiteSpace(Alias) ? null : Alias,
            string.IsNullOrWhiteSpace(Unit) ? null : Unit, Format, ByteOrder, Scale, Offset,
            DecimalsIndex > 0 ? DecimalsIndex - 1 : null, AlarmLow, AlarmHigh);
        return m == new WorkspaceRegister(Address) ? null : m;
    }

    public void Apply(WorkspaceRegister m)
    {
        Alias = m.Alias;
        Unit = m.Unit;
        Format = m.Format;
        ByteOrder = m.ByteOrder;
        Scale = m.Scale;
        Offset = m.Offset;
        DecimalsIndex = m.Decimals is { } d ? Math.Clamp(d, 0, 6) + 1 : 0;
        AlarmLow = m.AlarmLow;
        AlarmHigh = m.AlarmHigh;
    }

    /// <summary>CSV cell for the last sample: the engineering value, else the display text (hex, binary).</summary>
    /// Uses the row's fixed decimals if set, else 15 significant digits (so 539 × 0.1 is 53.9, not 53.900000000000006).
    public string CsvValue => Value is not { } v ? Display
        : DecimalsIndex > 0 ? v.ToString("F" + (DecimalsIndex - 1), CultureInfo.InvariantCulture)
        : v.ToString("G15", CultureInfo.InvariantCulture);

    /// <summary>CSV column title, e.g. "Voltage L1 [V] (0)".</summary>
    public string CsvColumn => string.IsNullOrWhiteSpace(Unit) ? $"{DisplayName} ({Address})" : $"{DisplayName} [{Unit}] ({Address})";

    /// <summary>Engineering value (scaled) or null if <paramref name="words"/> can't be decoded.</summary>
    public double? Engineering(ReadOnlySpan<ushort> words) =>
        RegisterDecoder.TryDecode(words, Format, ByteOrder, out var v, out _)
            ? (SupportsScaling ? v * Scale + Offset : v)
            : null;

    /// <summary>Update this row as the owner of <paramref name="words"/> (WordCount(Format) registers, or fewer at the end of the range).</summary>
    public void ShowDecoded(ReadOnlySpan<ushort> words)
    {
        IsContinuation = false;
        Value = null;
        if (!RegisterDecoder.TryDecode(words, Format, ByteOrder, out var raw, out var exact))
        {
            Display = $"(needs {RegisterDecoder.WordCount(Format)} registers)";
            IsAlarm = false;
            return;
        }

        var inv = CultureInfo.InvariantCulture;
        if (Format == DataFormat.Hex16)
        {
            Display = $"0x{(ushort)raw:X4}";
            IsAlarm = false;
            return;
        }
        if (Format == DataFormat.Binary16)
        {
            var b = Convert.ToString((ushort)raw, 2).PadLeft(16, '0');
            Display = $"{b[..4]} {b[4..8]} {b[8..12]} {b[12..]}";
            IsAlarm = false;
            return;
        }

        double eng = raw * Scale + Offset;
        Value = eng;
        string text = DecimalsIndex > 0
            ? eng.ToString("F" + (DecimalsIndex - 1), inv)
            : Scale == 1 && Offset == 0 ? exact : eng.ToString("0.####", inv);
        Display = string.IsNullOrWhiteSpace(Unit) ? text : $"{text} {Unit}";
        IsAlarm = eng < AlarmLow || eng > AlarmHigh;
    }

    public void ShowContinuation(RegisterItemViewModel owner)
    {
        IsContinuation = true;
        IsAlarm = false;
        Value = null;
        Display = $"↳ part of {owner.Address} ({owner.Format})";
    }
}
