using System.IO.Compression;
using System.Text;
using Gekpull.Models;
using Gekpull.Services;
using Gekpull.Simulator;
using Gekpull.ViewModels;

namespace Gekpull.Tests;

/// <summary>The .xlsx reader/writer and register-map import/export.</summary>
public class MapTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("gekpull-map-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string File(string name) => Path.Combine(_dir, name);

    [Fact]
    public void Xlsx_round_trips_text_and_numbers()
    {
        var path = File("a.xlsx");
        XlsxFile.Write(path, "Unit 1 map", [["Address", "Name", "Value"], ["0", "Tank level", "12.5"], ["1", null, "0x00FF"],
            ["2", "007", "ünï & <x>\nline 2"]]);
        var rows = XlsxFile.Read(path);
        Assert.Equal(["Address", "Name", "Value"], rows[0]);
        Assert.Equal(["0", "Tank level", "12.5"], rows[1]);
        Assert.Equal(["1", "", "0x00FF"], rows[2]);
        Assert.Equal(["2", "007", "ünï & <x>\nline 2"], rows[3]); // leading zeros stay text
        Assert.Equal("AA", XlsxFile.ColumnName(26));
    }

    [Fact]
    public void Xlsx_reads_files_saved_by_spreadsheet_apps()
    {
        // shared strings, booleans, a gap row, skipped cells and a sheet that isn't sheet1.xml, as Excel writes them
        var path = File("excel.xlsx");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            void Put(string name, string xml)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                w.Write(xml);
            }
            const string ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            Put("xl/workbook.xml", $"""<workbook xmlns="{ns}" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Map" sheetId="1" r:id="rId7"/></sheets></workbook>""");
            Put("xl/_rels/workbook.xml.rels", """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId7" Type="worksheet" Target="worksheets/map.xml"/></Relationships>""");
            Put("xl/sharedStrings.xml", $"""<sst xmlns="{ns}"><si><t>Address</t></si><si><t>Name</t></si><si><r><t>Tank </t></r><r><t>level</t></r></si></sst>""");
            Put("xl/worksheets/map.xml", $"""
                <worksheet xmlns="{ns}"><sheetData>
                <row r="1"><c r="A1" t="s"><v>0</v></c><c r="B1" t="s"><v>1</v></c></row>
                <row r="2"><c r="A2"><v>40</v></c><c r="B2" t="s"><v>2</v></c><c r="D2" t="b"><v>1</v></c></row>
                <row r="4"><c r="C4" t="str"><f>1+1</f><v>2</v></c></row>
                </sheetData></worksheet>
                """);
        }
        var rows = XlsxFile.Read(path);
        Assert.Equal(4, rows.Count);
        Assert.Equal(["40", "Tank level", "", "TRUE"], rows[1]);
        Assert.Empty(rows[2]);
        Assert.Equal(["", "", "2"], rows[3]);
    }

    [Fact]
    public void Xlsx_refuses_other_files()
    {
        var path = File("not.xlsx");
        System.IO.File.WriteAllText(path, "Address,Name\n0,x");
        var ex = Assert.Throws<InvalidDataException>(() => XlsxFile.Read(path));
        Assert.Contains(".xlsx", ex.Message);
    }

    [Fact]
    public void Poll_map_import_reports_every_problem_and_takes_columns_in_any_order()
    {
        var errors = new List<string>();
        var regs = RegisterMaps.ImportPoll(
        [
            ["Name", "address", "Format", "Scale", "Foreground", "Decimals", "Extra"],
            ["Voltage", "0", "Float32", "0.1", "#2563EB", "2", "ignored"],
            ["", "", "", "", "", "", ""],
            ["Bad", "1", "Flot32", "x", "blue", "9", ""],
            ["Dup", "0", "", "", "", "", ""],
            ["Big", "70000", "", "0", "", "", ""],
        ], errors);
        Assert.Single(regs);
        Assert.Equal(new WorkspaceRegister(0, "Voltage", Format: DataFormat.Float32, Scale: 0.1, Decimals: 2, Foreground: "#2563EB"), regs[0]);
        Assert.Equal(
        [
            "Row 4, Format: 'Flot32' is not one of " + string.Join(", ", Enum.GetNames<DataFormat>()) + ".",
            "Row 4, Scale: 'x' is not a number (use a dot for decimals).",
            "Row 4, Decimals: must be a whole number 0-6.",
            "Row 4, Foreground: 'blue' is not a colour (#RRGGBB or #AARRGGBB).",
            "Row 5, Address: 0 is listed twice.",
            "Row 6, Address: '70000' is not an address 0-65535.",
            "Row 6, Scale: can't be 0.",
        ], errors);

        errors.Clear();
        RegisterMaps.ImportPoll([["Name"], ["x"]], errors);
        Assert.Equal(["Row 1 must be the header; missing column(s): Address."], errors);
    }

    [Fact]
    public void Sim_map_import_checks_sizes_overlaps_and_values()
    {
        var errors = new List<string>();
        var entries = RegisterMaps.ImportSim(
        [
            ["Table", "Address", "Format", "Value", "ByteOrder"],
            ["Holding", "0", "Float32", "230.5", "CDAB"],
            ["holding", "1", "", "5", ""],       // overlaps the Float32 at 0
            ["Input", "9", "Float32", "1", ""],  // needs 9-10, the slave has 0-9
            ["Coil", "3", "", "", ""],           // listed without a value: on
            ["1x", "4", "", "off", ""],
            ["Coil", "5", "", "maybe", ""],
            ["Relay", "0", "", "", ""],
            ["Input", "2", "Int16", "forty", ""],
        ], registerCount: 10, errors);
        Assert.Equal(3, entries.Count);
        Assert.Equal(new ushort[] { 0x8000, 0x4366 }, entries[0].Words); // 230.5 = 0x43668000, CDAB
        Assert.True(entries[1].Bit);
        Assert.Equal((SimTable.DiscreteInputs, false), (entries[2].Table, entries[2].Bit));
        Assert.Equal(
        [
            "Row 3, Address: Holding 1 is also used by row 2.",
            "Row 4, Format: Float32 at 9 needs 2 registers; the slave ends at 9.",
            "Row 7, Value: 'maybe' is not on/off (use 1 or 0).",
            "Row 8, Table: must be Holding, Input, Coil or Discrete.",
            "Row 9, Value: 'forty' is not a valid Int16 value.",
        ], errors);
    }

    [Fact]
    public void Simulator_slave_map_round_trips_through_excel()
    {
        var a = new SimSlaveViewModel(1, 20);
        var r0 = a.HoldingRows[0];
        r0.Format = DataFormat.Float32;
        r0.ByteOrder = ByteOrder.CDAB;
        r0.Name = "Voltage";
        r0.Comment = "L1";
        r0.Background = "#55E5484D";
        Assert.True(a.TrySetValue(r0, "230.5", out _));
        var s = a.InputRows[5];
        s.Format = DataFormat.String;
        s.StringLength = 3;
        Assert.True(a.TrySetValue(s, "ABCDE", out _));
        a.Store.Coils.Set(7, [true]);
        a.Store.DiscreteInputs.Set(19, [true]);
        var path = File("unit1.xlsx");
        a.ExportMap(path);

        var b = new SimSlaveViewModel(2, 20);
        var result = b.ImportMap(path);
        Assert.True(result.Ok, string.Join("\n", result.Errors));
        Assert.Equal("Imported 37 register(s) and 2 bit(s) into unit 2.", result.Summary); // 19 + 18 rows, continuation rows skipped
        Assert.Equal(a.Store.Holding.Snapshot(0, 20), b.Store.Holding.Snapshot(0, 20));
        Assert.Equal(a.Store.Input.Snapshot(0, 20), b.Store.Input.Snapshot(0, 20));
        Assert.Equal(("Voltage", "L1", "#55E5484D", ByteOrder.CDAB), (b.HoldingRows[0].Name, b.HoldingRows[0].Comment, b.HoldingRows[0].Background, b.HoldingRows[0].ByteOrder));
        Assert.Equal("230.5", b.HoldingRows[0].ValueText);
        Assert.Equal("ABCDE", b.InputRows[5].ValueText);
        Assert.True(b.Store.Coils.Snapshot(7, 1)[0]);
        Assert.True(b.Store.DiscreteInputs.Snapshot(19, 1)[0]);

        // a bad file changes nothing
        var small = new SimSlaveViewModel(3, 10);
        var failed = small.ImportMap(path);
        Assert.False(failed.Ok);
        Assert.Contains("outside 0..9", failed.Errors[0]);
        Assert.Equal(new ushort[10], small.Store.Holding.Snapshot(0, 10));
    }

    [Fact]
    public void Poll_map_round_trips_through_excel()
    {
        var conn = new ConnectionViewModel("C");
        var p = conn.AddPoll("Meter");
        p.Count = 6;
        p.Registers[0].Format = DataFormat.Float32;
        p.Registers[0].Alias = "Voltage";
        p.Registers[0].Unit = "V";
        p.Registers[0].Scale = 0.1;
        p.Registers[0].AlarmHigh = 250;
        p.Registers[3].Group = "Energy";
        p.Registers[3].Comment = "kWh, resets monthly";
        var path = File("meter.xlsx");
        Assert.Equal("Exported 5 register(s) of Meter to meter.xlsx.", p.ExportMap(path)); // 6 rows, one continuation

        var q = conn.AddPoll("Copy");
        q.Count = 2;
        var r = q.ImportMap(path);
        Assert.True(r.Ok, string.Join("\n", r.Errors));
        Assert.Equal("Imported settings for 5 register(s) (4 outside the current range: they apply when the range includes them).", r.Summary);
        Assert.Equal(p.Registers[0].ToModel(), q.Registers[0].ToModel());
        q.Count = 6;
        Assert.Equal(p.Registers[3].ToModel(), q.Registers[3].ToModel());
    }
}
