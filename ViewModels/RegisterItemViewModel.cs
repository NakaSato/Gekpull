using System;
using System.Globalization;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Gekpull.Models;

namespace Gekpull.ViewModels;

/// <summary>
/// One row of the register table: the raw value plus how to display it
/// (name, unit, format, byte order, scale, offset, decimals, alarm limits).
/// A 32/64-bit format also uses the next 1 or 3 rows; those show as "continuation".
/// Also carries what the user notes about it: group, comment, text and background colour.
/// </summary>
public partial class RegisterItemViewModel : ViewModelBase
{
    private static readonly string[] DecimalsChoices = ["Auto", "0", "1", "2", "3", "4", "5", "6"];

    /// <summary>PLC prefix digit of the table this row is in (4 = holding registers); set by the poll.</summary>
    private int _prefix = 4;

    public RegisterItemViewModel(ushort address)
    {
        Address = address;
        WeakReferenceMessenger.Default.Register<RegisterItemViewModel, AddressModeChangedMessage>(this,
            static (r, _) => r.AddressChanged());
    }

    public ushort Address { get; }

    /// <summary>The address as shown: protocol (0-based) or PLC (40001) per <see cref="AddressDisplay.Mode"/>.</summary>
    public string AddressText => AddressDisplay.Format(_prefix, Address);

    /// <summary>Called by the poll when its function (and so the PLC prefix) changes.</summary>
    public void SetTablePrefix(int prefix)
    {
        if (_prefix == prefix)
            return;
        _prefix = prefix;
        AddressChanged();
    }

    private void AddressChanged()
    {
        OnPropertyChanged(nameof(AddressText));
        OnPropertyChanged(nameof(DisplayName));
    }

    /// <summary>Swatches for the row colours ("" = default; an item can't be null or the list skips it).</summary>
    public static string[] TextColors { get; } = ["", "#E5484D", "#EA580C", "#CA8A04", "#16A34A", "#0D9488", "#2563EB", "#7C3AED", "#808080"];
    public static string[] BackgroundColors { get; } = ["", "#55E5484D", "#55F59E0B", "#55EAB308", "#5516A34A", "#5514B8A6", "#553B82F6", "#558B5CF6", "#40808080"];

    // Choice lists for the row editor
    public DataFormat[] Formats { get; } = Enum.GetValues<DataFormat>();
    public ByteOrder[] ByteOrders { get; } = Enum.GetValues<ByteOrder>();
    public string[] Decimals => DecimalsChoices;

    /// <summary>Raised when a display setting changes, so the table re-decodes the last values.</summary>
    public event EventHandler? SettingsChanged;

    /// <summary>Raised when <see cref="Group"/> or <see cref="Format"/> changes, so a grouped table re-sorts.</summary>
    public event EventHandler? LayoutChanged;

    [RelayCommand] private void SetForeground(string? color) => Foreground = string.IsNullOrEmpty(color) ? null : color;
    [RelayCommand] private void SetBackground(string? color) => Background = string.IsNullOrEmpty(color) ? null : color;

    // ---- settings ----
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    public partial string? Alias { get; set; }

    [ObservableProperty] public partial string? Unit { get; set; }

    /// <summary>Business group, e.g. "Energy" or "Alarms"; the table can show rows grouped by it.</summary>
    [ObservableProperty] public partial string? Group { get; set; }
    [ObservableProperty] public partial string? Comment { get; set; }
    /// <summary>Text colour as "#RRGGBB" or "#AARRGGBB"; null = theme default.</summary>
    [ObservableProperty] public partial string? Foreground { get; set; }
    /// <summary>Row background as "#RRGGBB" or "#AARRGGBB"; null = none.</summary>
    [ObservableProperty] public partial string? Background { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMultiWord), nameof(SupportsScaling), nameof(WordCount), nameof(IsString), nameof(UsesByteOrder))]
    public partial DataFormat Format { get; set; } = DataFormat.UInt16;

    /// <summary>Length in registers when <see cref="Format"/> is String (2 characters each).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMultiWord), nameof(WordCount), nameof(UsesByteOrder))]
    public partial int StringLength { get; set; } = RegisterDecoder.DefaultStringLength;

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

    public string DisplayName => string.IsNullOrWhiteSpace(Alias) ? $"Reg {AddressText}" : Alias;

    /// <summary>What a screen reader says for this item (tabs, list rows, combo boxes).</summary>
    public override string ToString() => IsContinuation ? $"Register {AddressText}, part of the value before it" : $"{DisplayName}, {(Display.Length == 0 ? "no value yet" : Display)}";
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
    /// <summary>Registers this row's value takes (it owns the next WordCount-1 rows).</summary>
    public int WordCount => RegisterDecoder.WordCount(Format, StringLength);
    public bool IsMultiWord => WordCount > 1;
    public bool IsString => Format == DataFormat.String;
    public bool UsesByteOrder => RegisterDecoder.UsesByteOrder(Format, StringLength);
    public bool SupportsScaling => RegisterDecoder.IsNumeric(Format);

    partial void OnUnitChanged(string? value) => Changed();
    partial void OnGroupChanged(string? value) => LayoutChanged?.Invoke(this, EventArgs.Empty);
    partial void OnFormatChanged(DataFormat value)
    {
        Changed();
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }
    partial void OnByteOrderChanged(ByteOrder value) => Changed();
    partial void OnStringLengthChanged(int value)
    {
        int clamped = Math.Clamp(value, 1, RegisterDecoder.MaxStringLength);
        if (clamped != value)
        {
            StringLength = clamped;
            return;
        }
        Changed();
        if (IsString)
            LayoutChanged?.Invoke(this, EventArgs.Empty);
    }
    partial void OnScaleChanged(double value) => Changed();
    partial void OnOffsetChanged(double value) => Changed();
    partial void OnDecimalsIndexChanged(int value) => Changed();
    partial void OnAlarmLowChanged(double? value) => Changed();
    partial void OnAlarmHighChanged(double? value) => Changed();
    private void Changed() => SettingsChanged?.Invoke(this, EventArgs.Empty);

    public void CopySettingsFrom(RegisterItemViewModel other)
    {
        StringLength = other.StringLength;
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
            DecimalsIndex > 0 ? DecimalsIndex - 1 : null, AlarmLow, AlarmHigh,
            NullIfBlank(Comment), NullIfBlank(Foreground), NullIfBlank(Background), NullIfBlank(Group),
            IsString ? StringLength : null);
        return m == new WorkspaceRegister(Address) ? null : m;
    }

    public void Apply(WorkspaceRegister m)
    {
        Alias = m.Alias;
        Unit = m.Unit;
        StringLength = m.Length ?? RegisterDecoder.DefaultStringLength;
        Format = m.Format;
        ByteOrder = m.ByteOrder;
        Scale = m.Scale;
        Offset = m.Offset;
        DecimalsIndex = m.Decimals is { } d ? Math.Clamp(d, 0, 6) + 1 : 0;
        AlarmLow = m.AlarmLow;
        AlarmHigh = m.AlarmHigh;
        Comment = m.Comment;
        Foreground = m.Foreground;
        Background = m.Background;
        Group = m.Group;
    }

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>CSV cell for the last sample: the engineering value, else the display text (hex, binary).</summary>
    /// Uses the row's fixed decimals if set, else 15 significant digits (so 539 × 0.1 is 53.9, not 53.900000000000006).
    public string CsvValue => Value is not { } v ? Display
        : DecimalsIndex > 0 ? v.ToString("F" + (DecimalsIndex - 1), CultureInfo.InvariantCulture)
        : v.ToString("G15", CultureInfo.InvariantCulture);

    /// <summary>CSV column title, e.g. "Voltage L1 [V] (0)".</summary>
    public string CsvColumn => string.IsNullOrWhiteSpace(Unit) ? $"{DisplayName} ({Address})" : $"{DisplayName} [{Unit}] ({Address})";

    /// <summary>Engineering value (scaled) or null if <paramref name="words"/> can't be decoded.</summary>
    /// Bit patterns and Unix times give the raw number; strings give null.
    public double? Engineering(ReadOnlySpan<ushort> words) =>
        RegisterDecoder.TryDecode(words, Format, ByteOrder, out var v, out _) && !double.IsNaN(v)
            ? (SupportsScaling ? v * Scale + Offset : v)
            : null;

    /// <summary>Update this row as the owner of <paramref name="words"/> (WordCount(Format) registers, or fewer at the end of the range).</summary>
    public void ShowDecoded(ReadOnlySpan<ushort> words)
    {
        IsContinuation = false;
        Value = null;
        if (words.Length < WordCount && !IsString)
        {
            Display = $"(needs {WordCount} registers)";
            IsAlarm = false;
            return;
        }
        if (!RegisterDecoder.TryDecode(words, Format, ByteOrder, out var raw, out var exact))
        {
            Display = $"(not {Format}: 0x{string.Join(" 0x", words.ToArray().Select(w => w.ToString("X4")))})";
            IsAlarm = false;
            return;
        }

        var inv = CultureInfo.InvariantCulture;
        if (!SupportsScaling)
        {
            Display = RegisterDecoder.Text(words, Format, ByteOrder) ?? exact;
            if (IsString && words.Length < WordCount)
                Display += $"  (only {words.Length} of {WordCount} registers read)";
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
        Display = $"↳ part of {owner.AddressText} ({owner.Format})";
    }
}
