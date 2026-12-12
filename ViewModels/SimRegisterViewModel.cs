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
    [NotifyPropertyChangedFor(nameof(IsMultiWord), nameof(WordCount), nameof(IsString), nameof(UsesByteOrder))]
    public partial DataFormat Format { get; set; } = DataFormat.UInt16;

    /// <summary>Length in registers when <see cref="Format"/> is String.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMultiWord), nameof(WordCount), nameof(UsesByteOrder))]
    public partial int StringLength { get; set; } = RegisterDecoder.DefaultStringLength;

    [ObservableProperty] public partial ByteOrder ByteOrder { get; set; } = ByteOrder.ABCD;

    [ObservableProperty] public partial string? Comment { get; set; }

    /// <summary>Row text colour, "#RRGGBB" (null = theme default).</summary>
    [ObservableProperty] public partial string? Foreground { get; set; }

    /// <summary>Row background, "#AARRGGBB" (null = none).</summary>
    [ObservableProperty] public partial string? Background { get; set; }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void SetForeground(string? color) => Foreground = string.IsNullOrEmpty(color) ? null : color;

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void SetBackground(string? color) => Background = string.IsNullOrEmpty(color) ? null : color;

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

    /// <summary>The compiled Script generator (its own engine, so globalThis state is per register); null otherwise.</summary>
    public ScriptGenerator? Script { get; private set; }

    /// <summary>Why the Script generator didn't produce a value on the last tick (shown instead of the summary); null when fine.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GeneratorSummary))]
    public partial string? GeneratorError { get; set; }

    partial void OnGeneratorChanged(GeneratorSettings value)
    {
        GeneratorError = null;
        Script = null;
        if (value.Kind == GeneratorKind.Script)
        {
            Script = ScriptGenerator.TryCreate(value.Expression, out var error);
            if (Script is null)
                GeneratorError = error;
        }
    }

    /// <summary>The saved form of this row, or null when it is all defaults (raw 0, no name, UInt16 ABCD, no generator).</summary>
    /// <param name="raw">The word in the store (the row's <see cref="Raw"/> can lag behind until the next relayout).</param>
    public WorkspaceSimRegister? ToModel(ushort raw)
    {
        var m = new WorkspaceSimRegister(Address, raw, string.IsNullOrWhiteSpace(Name) ? null : Name, Format, ByteOrder,
            HasGenerator ? Generator : null, IsString ? StringLength : null,
            string.IsNullOrWhiteSpace(Comment) ? null : Comment, NullIfBlank(Foreground), NullIfBlank(Background));
        return m == new WorkspaceSimRegister(Address) ? null : m;
    }

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    public string TableText => Table == SimTable.InputRegisters ? "Input register (3x)" : "Holding register (4x)";
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? $"Reg {AddressText}" : Name;

    /// <summary>What a screen reader says for this item (tabs, list rows, combo boxes).</summary>
    public override string ToString() => IsContinuation ? $"Register {AddressText}, part of the value before it" : $"{DisplayName}, {ValueText}";
    public string RawHex => $"0x{Raw:X4}";
    public int WordCount => RegisterDecoder.WordCount(Format, StringLength);
    public bool IsMultiWord => WordCount > 1;
    public bool IsString => Format == DataFormat.String;
    public bool UsesByteOrder => RegisterDecoder.UsesByteOrder(Format, StringLength);
    public bool HasGenerator => Generator.IsActive;
    public string GeneratorSummary => IsContinuation ? "" : !HasGenerator ? "—"
        : GeneratorError is { } e ? $"⚠ {e}" : Generator.Summary;
    /// <summary>Hand edits are off for continuation rows and while a generator drives the value.</summary>
    public bool IsEditable => !IsContinuation && !HasGenerator;

    partial void OnFormatChanged(DataFormat value)
    {
        if (!RegisterDecoder.IsNumeric(value) && HasGenerator)
            Generator = GeneratorSettings.None; // generators make numbers
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnStringLengthChanged(int value)
    {
        int clamped = Math.Clamp(value, 1, RegisterDecoder.MaxStringLength);
        if (clamped != value)
            StringLength = clamped;
        else if (IsString)
            LayoutChanged?.Invoke(this, EventArgs.Empty);
    }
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
    public static string FormatValue(ReadOnlySpan<ushort> words, DataFormat f, ByteOrder order) =>
        RegisterDecoder.Text(words, f, order)
        ?? (f != DataFormat.String && words.Length < RegisterDecoder.WordCount(f)
            ? $"(needs {RegisterDecoder.WordCount(f)} registers)"
            : $"(not {f}: 0x{(words.Length > 0 ? words[0] : 0):X4}…)");
}
