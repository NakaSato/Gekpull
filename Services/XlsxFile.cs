using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Gekpull.Services;

/// <summary>
/// A minimal .xlsx (Office Open XML spreadsheet) reader and writer for register maps: one sheet of text and numbers,
/// no styles or formulas. Written files open in Excel, LibreOffice and Numbers; files saved by them read back
/// (shared strings, inline strings, numbers, booleans and formula results are read; formatting is ignored).
/// </summary>
public static class XlsxFile
{
    private static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Pr = "http://schemas.openxmlformats.org/package/2006/relationships";

    /// <summary>Writes <paramref name="rows"/> (the first is the header) to one sheet. Numbers are written as numbers.</summary>
    public static void Write(string path, string sheetName, IReadOnlyList<IReadOnlyList<string?>> rows)
    {
        using var stream = File.Create(path);
        Write(stream, sheetName, rows);
    }

    public static void Write(Stream stream, string sheetName, IReadOnlyList<IReadOnlyList<string?>> rows)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
        Entry(zip, "[Content_Types].xml", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
            <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
            <Default Extension="xml" ContentType="application/xml"/>
            <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
            <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
            <Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>
            </Types>
            """);
        Entry(zip, "_rels/.rels", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
            <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
            </Relationships>
            """);
        Entry(zip, "xl/_rels/workbook.xml.rels", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
            <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
            <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>
            </Relationships>
            """);
        // style 1 = bold, for the header row
        Entry(zip, "xl/styles.xml", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
            <fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><name val="Calibri"/></font></fonts>
            <fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills>
            <borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders>
            <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
            <cellXfs count="2"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="0" fontId="1" fillId="0" borderId="0" xfId="0" applyFont="1"/></cellXfs>
            <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
            </styleSheet>
            """);
        var name = SafeSheetName(sheetName);
        Entry(zip, "xl/workbook.xml", new XDocument(new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(S + "workbook", new XAttribute(XNamespace.Xmlns + "r", R),
                new XElement(S + "sheets", new XElement(S + "sheet", new XAttribute("name", name),
                    new XAttribute("sheetId", 1), new XAttribute(R + "id", "rId1"))))));

        var data = new XElement(S + "sheetData");
        for (int r = 0; r < rows.Count; r++)
        {
            var row = new XElement(S + "row", new XAttribute("r", r + 1));
            for (int c = 0; c < rows[r].Count; c++)
            {
                if (rows[r][c] is not { Length: > 0 } text)
                    continue;
                var cell = new XElement(S + "c", new XAttribute("r", ColumnName(c) + (r + 1)));
                if (r == 0)
                    cell.Add(new XAttribute("s", 1));
                if (r > 0 && IsPlainNumber(text))
                {
                    cell.Add(new XElement(S + "v", text));
                }
                else
                {
                    cell.Add(new XAttribute("t", "inlineStr"));
                    cell.Add(new XElement(S + "is", new XElement(S + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), Clean(text))));
                }
                row.Add(cell);
            }
            data.Add(row);
        }
        int columns = rows.Count == 0 ? 0 : rows.Max(r => r.Count);
        var sheet = new XElement(S + "worksheet",
            new XElement(S + "sheetViews", new XElement(S + "sheetView", new XAttribute("workbookViewId", 0),
                new XElement(S + "pane", new XAttribute("ySplit", 1), new XAttribute("topLeftCell", "A2"),
                    new XAttribute("activePane", "bottomLeft"), new XAttribute("state", "frozen")))));
        if (columns > 0)
            sheet.Add(new XElement(S + "cols", Enumerable.Range(1, columns).Select(i => new XElement(S + "col",
                new XAttribute("min", i), new XAttribute("max", i), new XAttribute("width", 14), new XAttribute("customWidth", 1)))));
        sheet.Add(data);
        Entry(zip, "xl/worksheets/sheet1.xml", new XDocument(new XDeclaration("1.0", "UTF-8", "yes"), sheet));
    }

    /// <summary>
    /// Reads the first sheet as rows of cell text (empty cells are ""). Numbers are returned as Excel stores them
    /// (invariant culture, e.g. "0.1"); booleans as "TRUE"/"FALSE". Trailing empty rows are dropped.
    /// </summary>
    public static List<string[]> Read(string path)
    {
        using var stream = File.OpenRead(path);
        return Read(stream);
    }

    public static List<string[]> Read(Stream stream)
    {
        ZipArchive zip;
        try
        {
            zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (InvalidDataException)
        {
            throw new InvalidDataException("Not an .xlsx file (it isn't a zip package). Save it as Excel Workbook (.xlsx).");
        }
        using (zip)
        {
            var shared = new List<string>();
            if (zip.GetEntry("xl/sharedStrings.xml") is { } ss)
                foreach (var si in Load(ss).Root!.Elements(S + "si"))
                    shared.Add(string.Concat(si.Descendants(S + "t").Select(t => t.Value)));

            var sheetEntry = zip.GetEntry(FirstSheetPath(zip))
                ?? throw new InvalidDataException("The workbook has no worksheet.");
            var rows = new List<string[]>();
            foreach (var row in Load(sheetEntry).Root!.Element(S + "sheetData")?.Elements(S + "row") ?? [])
            {
                int r = int.TryParse((string?)row.Attribute("r"), out var rr) ? rr - 1 : rows.Count;
                while (rows.Count < r)
                    rows.Add([]);
                var cells = new List<string>();
                foreach (var c in row.Elements(S + "c"))
                {
                    int col = (string?)c.Attribute("r") is { } cr ? ColumnIndex(cr) : cells.Count;
                    while (cells.Count < col)
                        cells.Add("");
                    cells.Add(CellText(c, shared));
                }
                rows.Add([.. cells]);
            }
            while (rows.Count > 0 && rows[^1].All(string.IsNullOrWhiteSpace))
                rows.RemoveAt(rows.Count - 1);
            return rows;
        }
    }

    private static string CellText(XElement c, List<string> shared)
    {
        string? type = (string?)c.Attribute("t");
        string v = c.Element(S + "v")?.Value ?? "";
        return type switch
        {
            "s" => int.TryParse(v, out int i) && i >= 0 && i < shared.Count ? shared[i] : "",
            "inlineStr" => string.Concat(c.Element(S + "is")?.Descendants(S + "t").Select(t => t.Value) ?? []),
            "b" => v == "1" ? "TRUE" : "FALSE",
            _ => v, // n, str (formula result), e (error text)
        };
    }

    private static string FirstSheetPath(ZipArchive zip)
    {
        var wb = zip.GetEntry("xl/workbook.xml") ?? throw new InvalidDataException("Not an .xlsx workbook (xl/workbook.xml is missing).");
        var first = Load(wb).Root!.Element(S + "sheets")?.Elements(S + "sheet").FirstOrDefault()
            ?? throw new InvalidDataException("The workbook has no sheets.");
        string? id = (string?)first.Attribute(R + "id");
        if (id is not null && zip.GetEntry("xl/_rels/workbook.xml.rels") is { } rels)
        {
            var target = (string?)Load(rels).Root!.Elements(Pr + "Relationship")
                .FirstOrDefault(x => (string?)x.Attribute("Id") == id)?.Attribute("Target");
            if (target is not null)
                return target.StartsWith('/') ? target.TrimStart('/') : "xl/" + target;
        }
        return "xl/worksheets/sheet1.xml";
    }

    private static XDocument Load(ZipArchiveEntry e)
    {
        using var s = e.Open();
        return XDocument.Load(s);
    }

    private static void Entry(ZipArchive zip, string name, string xml) =>
        Entry(zip, name, XDocument.Parse(xml.Trim()));

    private static void Entry(ZipArchive zip, string name, XDocument doc)
    {
        using var s = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
        using var w = XmlWriter.Create(s, new XmlWriterSettings { Encoding = new UTF8Encoding(false) });
        doc.Save(w);
    }

    /// <summary>A1-style column letters: 0 → A, 25 → Z, 26 → AA.</summary>
    public static string ColumnName(int index)
    {
        var sb = new StringBuilder();
        for (int n = index + 1; n > 0; n = (n - 1) / 26)
            sb.Insert(0, (char)('A' + (n - 1) % 26));
        return sb.ToString();
    }

    private static int ColumnIndex(string cellRef)
    {
        int n = 0;
        foreach (char ch in cellRef)
        {
            if (ch is >= 'A' and <= 'Z')
                n = n * 26 + (ch - 'A' + 1);
            else if (ch is >= 'a' and <= 'z')
                n = n * 26 + (ch - 'a' + 1);
            else
                break;
        }
        return Math.Max(0, n - 1);
    }

    /// <summary>Plain decimal numbers are stored as numbers; hex, leading zeros and anything else stay text.</summary>
    private static bool IsPlainNumber(string s) =>
        s.Length <= 15 && double.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _)
        && !(s.Length > 1 && s[0] == '0' && s[1] != '.') && !(s.StartsWith("-0") && s.Length > 2 && s[2] != '.');

    /// <summary>XML can't carry most control characters.</summary>
    private static string Clean(string s) =>
        s.Any(ch => ch < 0x20 && ch is not ('\t' or '\n' or '\r')) ? new string(s.Where(ch => ch >= 0x20 || ch is '\t' or '\n' or '\r').ToArray()) : s;

    private static string SafeSheetName(string name)
    {
        var cleaned = new string(name.Where(ch => ch is not ('\\' or '/' or '?' or '*' or '[' or ']' or ':')).ToArray()).Trim();
        return cleaned.Length == 0 ? "Sheet1" : cleaned.Length > 31 ? cleaned[..31] : cleaned;
    }
}
