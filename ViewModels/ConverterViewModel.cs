using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using Gekpull.Models;
using Gekpull.Services;

namespace Gekpull.ViewModels;

/// <summary>One decoding of the converter's register words, e.g. ("Float32", "230.5").</summary>
public sealed record DecodedValue(string Format, string Value);

/// <summary>
/// The Converter document: value ⇄ registers (with the same encoder/decoder and byte orders the poll table uses)
/// and a checksum calculator (Modbus CRC16, LRC, 8-bit sum and XOR). Pure computation, no I/O.
/// </summary>
public partial class ConverterViewModel : ViewModelBase, IDocument
{
    public string DocTitle => "Converter";

    /// <summary>What a screen reader says for this item (tabs, list rows, combo boxes).</summary>
    public override string ToString() => DocTitle;

    public DataFormat[] Formats { get; } = Enum.GetValues<DataFormat>();
    public ByteOrder[] ByteOrders { get; } = Enum.GetValues<ByteOrder>();

    public ConverterViewModel()
    {
        Encode();
        Decode();
        ComputeChecksums();
    }

    // ---------- value → registers ----------

    [ObservableProperty] public partial string ValueText { get; set; } = "230.5";
    [ObservableProperty] public partial DataFormat Format { get; set; } = DataFormat.Float32;
    [ObservableProperty] public partial ByteOrder ByteOrder { get; set; } = ByteOrder.ABCD;

    /// <summary>The registers in hex, e.g. "0x4366 0x8000".</summary>
    [ObservableProperty] public partial string RegistersHex { get; set; } = "";
    /// <summary>The registers as unsigned decimals, e.g. "17254 32768".</summary>
    [ObservableProperty] public partial string RegistersDecimal { get; set; } = "";
    /// <summary>The data bytes as they go on the wire (each register high byte first), e.g. "43 66 80 00".</summary>
    [ObservableProperty] public partial string WireBytes { get; set; } = "";
    [ObservableProperty] public partial string? EncodeError { get; set; }

    partial void OnValueTextChanged(string value) => Encode();
    partial void OnFormatChanged(DataFormat value) => Encode();
    partial void OnByteOrderChanged(ByteOrder value) => Encode();

    private void Encode()
    {
        int stringLength = Math.Max(1, ((ValueText?.Length ?? 0) + 1) / 2); // a string takes as many registers as its text needs
        if (!RegisterEncoder.TryParse(ValueText, Format, ByteOrder, out var words, stringLength))
        {
            RegistersHex = RegistersDecimal = WireBytes = "";
            EncodeError = string.IsNullOrWhiteSpace(ValueText) ? null : $"'{ValueText.Trim()}' is not a valid {Format} value";
            return;
        }
        EncodeError = null;
        RegistersHex = string.Join(" ", words.Select(w => $"0x{w:X4}"));
        RegistersDecimal = string.Join(" ", words.Select(w => w.ToString(CultureInfo.InvariantCulture)));
        WireBytes = string.Join(" ", words.Select(w => $"{w >> 8:X2} {w & 0xFF:X2}"));
    }

    // ---------- registers → value ----------

    /// <summary>Register words in hex, separated by spaces or commas ("4366 8000", "0x4366,0x8000").</summary>
    [ObservableProperty] public partial string WordsText { get; set; } = "4366 8000";
    [ObservableProperty] public partial ByteOrder DecodeOrder { get; set; } = ByteOrder.ABCD;
    [ObservableProperty] public partial IReadOnlyList<DecodedValue> Decoded { get; set; } = [];
    [ObservableProperty] public partial string? DecodeError { get; set; }

    partial void OnWordsTextChanged(string value) => Decode();
    partial void OnDecodeOrderChanged(ByteOrder value) => Decode();

    /// <summary>Parses hex words; each token is one register (1-4 hex digits, optional 0x).</summary>
    public static bool TryParseWords(string text, out ushort[] words, out string? error)
    {
        var list = new List<ushort>();
        foreach (var t in text.Split([' ', ',', ';', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var s = t.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? t[2..] : t;
            if (s.Length is 0 or > 4 || !ushort.TryParse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var w))
            {
                words = [];
                error = $"'{t}' is not a 16-bit hex register";
                return false;
            }
            list.Add(w);
        }
        words = [.. list];
        error = null;
        return true;
    }

    private void Decode()
    {
        if (!TryParseWords(WordsText, out var words, out var error))
        {
            Decoded = [];
            DecodeError = error;
            return;
        }
        DecodeError = words.Length == 0 ? null : words.Length > 4 ? "Only the first 4 registers are used" : null;
        var result = new List<DecodedValue>();
        foreach (var f in Formats)
        {
            int n = RegisterDecoder.WordCount(f);
            if (words.Length < n)
                continue;
            if (!RegisterDecoder.TryDecode(words.AsSpan(0, n), f, DecodeOrder, out var v, out var exact))
                continue;
            string text = f switch
            {
                DataFormat.Hex16 => $"0x{(ushort)v:X4}",
                DataFormat.Binary16 => Convert.ToString((ushort)v, 2).PadLeft(16, '0'),
                _ => exact,
            };
            result.Add(new DecodedValue(f.ToString(), text));
        }
        Decoded = result;
    }

    // ---------- checksums ----------

    /// <summary>Hex bytes ("01 03 00 00 00 0A"), or text when <see cref="ChecksumIsText"/> is set.</summary>
    [ObservableProperty] public partial string ChecksumInput { get; set; } = "01 03 00 00 00 0A";
    /// <summary>Treat the input as ASCII text (its bytes are checksummed) instead of hex.</summary>
    [ObservableProperty] public partial bool ChecksumIsText { get; set; }

    [ObservableProperty] public partial string Crc16Text { get; set; } = "";
    [ObservableProperty] public partial string LrcText { get; set; } = "";
    [ObservableProperty] public partial string Sum8Text { get; set; } = "";
    [ObservableProperty] public partial string Xor8Text { get; set; } = "";
    /// <summary>What the input already ends with: a valid/invalid CRC or LRC, or null when it can't tell.</summary>
    [ObservableProperty] public partial string? FrameCheck { get; set; }
    [ObservableProperty] public partial string? ChecksumError { get; set; }
    [ObservableProperty] public partial int ByteCount { get; set; }

    partial void OnChecksumInputChanged(string value) => ComputeChecksums();
    partial void OnChecksumIsTextChanged(bool value) => ComputeChecksums();

    public static byte Sum8(ReadOnlySpan<byte> data)
    {
        byte s = 0;
        foreach (var b in data) s += b;
        return s;
    }

    public static byte Xor8(ReadOnlySpan<byte> data)
    {
        byte x = 0;
        foreach (var b in data) x ^= b;
        return x;
    }

    /// <summary>
    /// Says whether <paramref name="data"/> already ends with its own checksum: a Modbus ASCII frame
    /// (":" + hex + LRC, CR LF optional) or binary bytes ending with a CRC16 (low byte first). Null if neither applies.
    /// </summary>
    public static string? CheckTrailingChecksum(string input, bool isText, ReadOnlySpan<byte> data)
    {
        var trimmed = input.Trim();
        if (trimmed.StartsWith(':'))
        {
            if (!ModbusFrameDecoder.TryParseHex(trimmed[1..], out var bin, out _) || bin.Length < 2)
                return null;
            byte lrc = ModbusFrameDecoder.Lrc(bin.AsSpan(0, bin.Length - 1));
            return bin[^1] == lrc
                ? $"ASCII frame: LRC {lrc:X2} is correct"
                : $"ASCII frame: LRC is {bin[^1]:X2}, expected {lrc:X2}";
        }
        if (isText || data.Length < 3)
            return null;
        ushort crc = ModbusFrameDecoder.Crc16(data[..^2]);
        ushort tail = (ushort)(data[^2] | data[^1] << 8);
        return tail == crc
            ? $"Ends with a correct CRC16 ({data[^2]:X2} {data[^1]:X2})"
            : $"No valid CRC16 at the end (if the last 2 bytes are meant as one, they should be {crc & 0xFF:X2} {crc >> 8:X2})";
    }

    private void ComputeChecksums()
    {
        byte[] data;
        if (ChecksumIsText)
        {
            data = Encoding.ASCII.GetBytes(ChecksumInput ?? "");
        }
        else
        {
            var hex = (ChecksumInput ?? "").Trim().TrimStart(':');
            if (!ModbusFrameDecoder.TryParseHex(hex, out data, out var error))
            {
                ChecksumError = $"Not hex: {error}";
                Crc16Text = LrcText = Sum8Text = Xor8Text = "";
                FrameCheck = null;
                ByteCount = 0;
                return;
            }
        }
        ChecksumError = null;
        ByteCount = data.Length;
        ushort crc = ModbusFrameDecoder.Crc16(data);
        byte lrc = ModbusFrameDecoder.Lrc(data);
        Crc16Text = $"0x{crc:X4}  ·  append {crc & 0xFF:X2} {crc >> 8:X2} (low byte first)";
        LrcText = $"0x{lrc:X2}  ·  append \"{lrc:X2}\" before CR LF";
        Sum8Text = $"0x{Sum8(data):X2}";
        Xor8Text = $"0x{Xor8(data):X2}";
        FrameCheck = CheckTrailingChecksum(ChecksumInput ?? "", ChecksumIsText, data);
    }
}
