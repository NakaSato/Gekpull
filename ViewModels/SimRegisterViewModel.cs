using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Gekpull.Models;
using Gekpull.Simulator;

namespace Gekpull.ViewModels;

/// <summary>
/// One row of the simulator's register table. The value lives in the slave's <see cref="SlaveDataStore"/>;
/// this row holds how to show/edit it (name, format, byte order) and its value generator.
/// A 32/64-bit format owns the next 1 or 3 rows, shown as continuation (same rule as the Poll table).
/// </summary>
public partial class SimRegisterViewModel : ViewModelBase
{
    private bool _updating;

    public SimRegisterViewModel(SimTable table, ushort address)
    {
        Table = table;
        Address = address;
        WeakReferenceMessenger.Default.Register<SimRegisterViewModel, AddressModeChangedMessage>(this, static (r, _) =>
        {
            r.OnPropertyChanged(nameof(AddressText));
            r.OnPropertyChanged(nameof(DisplayName));
        });
    }

    public SimTable Table { get; }
    public ushort Address { get; }

    /// <summary>The address as shown: protocol (0-based) or PLC (40001), per <see cref="AddressDisplay.Mode"/>.</summary>
    public string AddressText => AddressDisplay.Format(AddressDisplay.Prefix(Table), Address);

    public DataFormat[] Formats { get; } = Enum.GetValues<DataFormat>();
    public ByteOrder[] ByteOrders { get; } = Enum.GetValues<ByteOrder>();

    /// <summary>Format or byte order changed: the slave re-lays out the continuation rows.</summary>
    public event EventHandler? LayoutChanged;

    /// <summary>The user typed a value (the new text). The slave encodes and stores it.</summary>
    public event EventHandler<string>? ValueEdited;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    public partial string? Name { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMultiWord))]
    public partial DataFormat Format { get; set; } = DataFormat.UInt16;

    [ObservableProperty] public partial ByteOrder ByteOrder { get; set; } = ByteOrder.ABCD;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RawHex))]
    public partial ushort Raw { get; set; }

    /// <summary>Decoded value; editing it writes the store (on lost focus / Enter).</summary>
    [ObservableProperty] public partial string ValueText { get; set; } = "0";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditable))]
    public partial bool IsContinuation { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GeneratorSummary), nameof(HasGenerator), nameof(IsEditable))]
    public partial GeneratorSettings Generator { get; set; } = GeneratorSettings.None;

    /// <summary>Stopwatch timestamp when the generator was set: its t = 0.</summary>
    public long GeneratorStart { get; set; }

    /// <summary>The saved form of this row, or null when it is all defaults (raw 0, no name, UInt16 ABCD, no generator).</summary>
    /// <param name="raw">The word in the store (the row's <see cref="Raw"/> can lag behind until the next relayout).</param>
    public WorkspaceSimRegister? ToModel(ushort raw)
    {
        var m = new WorkspaceSimRegister(Address, raw, string.IsNullOrWhiteSpace(Name) ? null : Name, Format, ByteOrder,
            HasGenerator ? Generator : null);
        return m == new WorkspaceSimRegister(Address) ? null : m;
    }

    public string TableText => Table == SimTable.InputRegisters ? "Input register (3x)" : "Holding register (4x)";
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? $"Reg {AddressText}" : Name;
    public string RawHex => $"0x{Raw:X4}";
    public bool IsMultiWord => RegisterDecoder.WordCount(Format) > 1;
    public bool HasGenerator => Generator.IsActive;
    public string GeneratorSummary => IsContinuation ? "" : HasGenerator ? Generator.Summary : "—";
    /// <summary>Hand edits are off for continuation rows and while a generator drives the value.</summary>
    public bool IsEditable => !IsContinuation && !HasGenerator;

    partial void OnFormatChanged(DataFormat value) => LayoutChanged?.Invoke(this, EventArgs.Empty);
    partial void OnByteOrderChanged(ByteOrder value) => LayoutChanged?.Invoke(this, EventArgs.Empty);
    partial void OnIsContinuationChanged(bool value) => OnPropertyChanged(nameof(GeneratorSummary));

    partial void OnValueTextChanged(string value)
    {
        if (!_updating)
            ValueEdited?.Invoke(this, value);
    }

    /// <summary>Show <paramref name="words"/> (this row's registers, starting at its own) as the owner row.</summary>
    public void ShowOwner(ReadOnlySpan<ushort> words)
    {
        IsContinuation = false;
        Raw = words.Length > 0 ? words[0] : (ushort)0;
        SetText(FormatValue(words, Format, ByteOrder));
    }

    public void ShowContinuation(SimRegisterViewModel owner, ushort raw)
    {
        IsContinuation = true;
        Raw = raw;
        SetText($"↳ part of {owner.AddressText} ({owner.Format})");
    }

    /// <summary>Sets the text without treating it as a user edit.</summary>
    private void SetText(string text)
    {
        _updating = true;
        try { ValueText = text; }
        finally { _updating = false; }
    }

    /// <summary>Text shown for a value; <see cref="RegisterEncoder.TryParse"/> reads it back.</summary>
    public static string FormatValue(ReadOnlySpan<ushort> words, DataFormat f, ByteOrder order)
    {
        if (!RegisterDecoder.TryDecode(words, f, order, out var v, out var exact))
            return $"(needs {RegisterDecoder.WordCount(f)} registers)";
        return f switch
        {
            DataFormat.Hex16 => $"0x{(ushort)v:X4}",
            DataFormat.Binary16 => Bits((ushort)v),
            _ => exact,
        };
    }

    private static string Bits(ushort v)
    {
        var b = Convert.ToString(v, 2).PadLeft(16, '0');
        return $"{b[..4]} {b[4..8]} {b[8..12]} {b[12..]}";
    }
}
