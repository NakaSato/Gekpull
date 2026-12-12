using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Gekpull.Models;
using Gekpull.Simulator;

namespace Gekpull.Services;

/// <summary>What an import did: on failure nothing was changed and <see cref="Errors"/> says why.</summary>
public sealed record MapImportResult(bool Ok, string Summary, IReadOnlyList<string> Errors);

/// <summary>A simulator map row after checking: a register's settings and words, or a bit.</summary>
public sealed record SimMapEntry(SimTable Table, ushort Address, WorkspaceSimRegister? Register, ushort[] Words, bool Bit);

/// <summary>
/// Register maps as spreadsheet rows (the first row is the header), for Excel import/export. Columns are found by
/// their header, in any order; unknown columns are ignored. Addresses are protocol addresses (0-based) whatever the
/// address mode. Import checks every row first and returns all problems; callers change nothing unless there are none.
/// </summary>
public static partial class RegisterMaps
{
    public static readonly string[] PollColumns =
        ["Address", "Name", "Unit", "Format", "ByteOrder", "Length", "Scale", "Offset", "Decimals", "AlarmLow", "AlarmHigh",
         "Group", "Comment", "Foreground", "Background"];

    public static readonly string[] SimColumns =
        ["Table", "Address", "Name", "Format", "ByteOrder", "Length", "Value", "Comment", "Foreground", "Background"];

    public const int MaxErrors = 50;

    // ---------- poll register settings ----------

    public static List<string?[]> ExportPoll(IEnumerable<WorkspaceRegister> registers)
    {
        var rows = new List<string?[]> { PollColumns };
        foreach (var r in registers)
            rows.Add(
            [
                Num(r.Address), r.Alias, r.Unit, r.Format.ToString(), r.ByteOrder.ToString(),
                r.Format == DataFormat.String ? Num(r.Length ?? RegisterDecoder.DefaultStringLength) : null,
                Num(r.Scale), Num(r.Offset), r.Decimals is { } d ? Num(d) : null,
                r.AlarmLow is { } lo ? Num(lo) : null, r.AlarmHigh is { } hi ? Num(hi) : null,
                r.Group, r.Comment, r.Foreground, r.Background,
            ]);
        return rows;
    }

    public static List<WorkspaceRegister> ImportPoll(IReadOnlyList<string[]> rows, List<string> errors)
    {
        var result = new List<WorkspaceRegister>();
        if (Header(rows, ["Address"], errors) is not { } col)
            return result;
        var seen = new HashSet<ushort>();
        for (int i = 1; i < rows.Count && errors.Count < MaxErrors; i++)
        {
            var row = new Row(rows[i], col, i + 1, errors);
            if (row.IsEmpty)
                continue;
            int before = errors.Count;
            ushort address = row.Address("Address");
            var format = row.Enum("Format", DataFormat.UInt16);
            var reg = new WorkspaceRegister(address, row.Text("Name"), row.Text("Unit"), format, row.Enum("ByteOrder", ByteOrder.ABCD),
                row.Double("Scale") ?? 1, row.Double("Offset") ?? 0, row.Int("Decimals", 0, 6),
                row.Double("AlarmLow"), row.Double("AlarmHigh"), row.Text("Comment"), row.Color("Foreground"),
                row.Color("Background"), row.Text("Group"),
                format == DataFormat.String ? row.Int("Length", 1, RegisterDecoder.MaxStringLength) : null);
            if (reg.Scale == 0)
                row.Fail("Scale", "can't be 0");
            if (errors.Count == before && !seen.Add(address))
                row.Fail("Address", $"{address} is listed twice");
            if (errors.Count == before)
                result.Add(reg);
        }
        return result;
    }

    // ---------- simulator slave ----------

    /// <summary>The rows of a slave's map. Coils and discrete inputs are listed when they are on.</summary>
    public static List<string?[]> ExportSim(IEnumerable<(SimTable Table, WorkspaceSimRegister Register, string Value)> registers,
        IEnumerable<(SimTable Table, int Address)> bitsOn)
    {
        var rows = new List<string?[]> { SimColumns };
        foreach (var (table, r, value) in registers)
            rows.Add(
            [
                TableName(table), Num(r.Address), r.Name, r.Format.ToString(), r.ByteOrder.ToString(),
                r.Format == DataFormat.String ? Num(r.Length ?? RegisterDecoder.DefaultStringLength) : null,
                value, r.Comment, r.Foreground, r.Background,
            ]);
        foreach (var (table, address) in bitsOn)
            rows.Add([TableName(table), Num(address), null, null, null, null, "1", null, null, null]);
        return rows;
    }

    /// <summary>Checks a slave's map against its register count.</summary>
    public static List<SimMapEntry> ImportSim(IReadOnlyList<string[]> rows, int registerCount, List<string> errors)
    {
        var result = new List<SimMapEntry>();
        if (Header(rows, ["Table", "Address"], errors) is not { } col)
            return result;
        var taken = new Dictionary<(SimTable, int), int>(); // word → spreadsheet row that owns it
        for (int i = 1; i < rows.Count && errors.Count < MaxErrors; i++)
        {
            var row = new Row(rows[i], col, i + 1, errors);
            if (row.IsEmpty)
                continue;
            int before = errors.Count;
            var table = ParseTable(row.Text("Table"));
            if (table is null)
            {
                row.Fail("Table", "must be Holding, Input, Coil or Discrete");
                continue;
            }
            ushort address = row.Address("Address");
            if (errors.Count == before && address >= registerCount)
                row.Fail("Address", $"{address} is outside 0..{registerCount - 1} (the slave's register count)");

            if (table is SimTable.Coils or SimTable.DiscreteInputs)
            {
                bool on = row.Bit("Value");
                if (errors.Count == before && !taken.TryAdd((table.Value, address), i + 1))
                    row.Fail("Address", $"{TableName(table.Value)} {address} is also on row {taken[(table.Value, address)]}");
                if (errors.Count == before)
                    result.Add(new SimMapEntry(table.Value, address, null, [], on));
                continue;
            }

            var format = row.Enum("Format", DataFormat.UInt16);
            var order = row.Enum("ByteOrder", ByteOrder.ABCD);
            int? length = format == DataFormat.String ? row.Int("Length", 1, RegisterDecoder.MaxStringLength) : null;
            int words = RegisterDecoder.WordCount(format, length ?? RegisterDecoder.DefaultStringLength);
            var reg = new WorkspaceSimRegister(address, 0, row.Text("Name"), format, order, null, length,
                row.Text("Comment"), row.Color("Foreground"), row.Color("Background"));
            ushort[] value = [];
            if (row.Text("Value") is { } text)
            {
                if (!RegisterEncoder.TryParse(text, format, order, out var w, length ?? RegisterDecoder.DefaultStringLength))
                    row.Fail("Value", format == DataFormat.String
                        ? $"must be ASCII text of at most {2 * words} characters"
                        : $"'{text}' is not a valid {format} value");
                else
                    value = w;
            }
            if (errors.Count == before && address + words > registerCount)
                row.Fail("Format", $"{format} at {address} needs {words} registers; the slave ends at {registerCount - 1}");
            if (errors.Count == before)
            {
                for (int k = 0; k < words; k++)
                    if (taken.TryGetValue((table.Value, address + k), out int other))
                    {
                        row.Fail("Address", $"{TableName(table.Value)} {address + k} is also used by row {other}");
                        break;
                    }
            }
            if (errors.Count == before)
            {
                for (int k = 0; k < words; k++)
                    taken[(table.Value, address + k)] = i + 1;
                result.Add(new SimMapEntry(table.Value, address, reg, value, false));
            }
        }
        return result;
    }

    public static string TableName(SimTable t) => t switch
    {
        SimTable.HoldingRegisters => "Holding",
        SimTable.InputRegisters => "Input",
        SimTable.Coils => "Coil",
        _ => "Discrete",
    };

    private static SimTable? ParseTable(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "holding" or "holding register" or "holding registers" or "4x" or "hr" => SimTable.HoldingRegisters,
        "input" or "input register" or "input registers" or "3x" or "ir" => SimTable.InputRegisters,
        "coil" or "coils" or "0x" => SimTable.Coils,
        "discrete" or "discrete input" or "discrete inputs" or "1x" or "di" => SimTable.DiscreteInputs,
        _ => null,
    };

    // ---------- helpers ----------

    private static string Num(double v) => v.ToString("R", CultureInfo.InvariantCulture);
    private static string Num(int v) => v.ToString(CultureInfo.InvariantCulture);

    /// <summary>Column index by header name (case and spaces ignored); null with an error when a required one is missing.</summary>
    private static Dictionary<string, int>? Header(IReadOnlyList<string[]> rows, string[] required, List<string> errors)
    {
        if (rows.Count == 0)
        {
            errors.Add("The sheet is empty.");
            return null;
        }
        var col = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int c = 0; c < rows[0].Length; c++)
            col.TryAdd(Key(rows[0][c]), c);
        var missing = required.Where(r => !col.ContainsKey(Key(r))).ToArray();
        if (missing.Length > 0)
        {
            errors.Add($"Row 1 must be the header; missing column(s): {string.Join(", ", missing)}.");
            return null;
        }
        return col;
    }

    private static string Key(string s) => new([.. s.Where(ch => !char.IsWhiteSpace(ch) && ch != '_')]);

    [GeneratedRegex("^#([0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})$")]
    private static partial Regex ColorPattern();

    /// <summary>One spreadsheet row; failures go to the shared error list as "Row N, Column: problem".</summary>
    private readonly struct Row(string[] cells, Dictionary<string, int> col, int number, List<string> errors)
    {
        public bool IsEmpty => cells.All(string.IsNullOrWhiteSpace);

        public string? Text(string name) =>
            col.TryGetValue(Key(name), out int c) && c < cells.Length && cells[c].Trim() is { Length: > 0 } t ? t : null;

        public void Fail(string column, string problem) => errors.Add($"Row {number}, {column}: {problem}.");

        public ushort Address(string name)
        {
            var t = Text(name);
            if (t is null)
                Fail(name, "is empty");
            else if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) || d != Math.Floor(d) || d is < 0 or > 65535)
                Fail(name, $"'{t}' is not an address 0-65535");
            else
                return (ushort)d;
            return 0;
        }

        public T Enum<T>(string name, T fallback) where T : struct, System.Enum
        {
            var t = Text(name);
            if (t is null)
                return fallback;
            if (System.Enum.TryParse<T>(t, ignoreCase: true, out var v) && System.Enum.IsDefined(v) && !int.TryParse(t, out _))
                return v;
            Fail(name, $"'{t}' is not one of {string.Join(", ", System.Enum.GetNames<T>())}");
            return fallback;
        }

        public double? Double(string name)
        {
            var t = Text(name);
            if (t is null)
                return null;
            if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d))
                return d;
            Fail(name, $"'{t}' is not a number (use a dot for decimals)");
            return null;
        }

        public int? Int(string name, int min, int max)
        {
            var d = Double(name);
            if (d is null)
                return null;
            if (d != Math.Floor(d.Value) || d < min || d > max)
            {
                Fail(name, $"must be a whole number {min}-{max}");
                return null;
            }
            return (int)d;
        }

        public string? Color(string name)
        {
            var t = Text(name);
            if (t is null || ColorPattern().IsMatch(t))
                return t;
            Fail(name, $"'{t}' is not a colour (#RRGGBB or #AARRGGBB)");
            return null;
        }

        public bool Bit(string name) => Text(name)?.ToLowerInvariant() switch
        {
            null or "1" or "true" or "on" => true, // a listed bit with no value is on
            "0" or "false" or "off" => false,
            var t => Bad(t),
        };

        private bool Bad(string t)
        {
            Fail("Value", $"'{t}' is not on/off (use 1 or 0)");
            return false;
        }
    }
}
