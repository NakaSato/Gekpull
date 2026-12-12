using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Gekpull.Services;

/// <summary>
/// One device write as it finished (or was refused): raised by <see cref="ModbusPollingService.WriteAttempted"/>.
/// <paramref name="Slave"/> is null for raw Send Packet frames.
/// </summary>
public sealed record WriteAttempt(DateTimeOffset Time, string Endpoint, string Origin, byte? Slave, string Function,
    string Request, string Result, bool Ok);

/// <summary>
/// The write audit log (safety W-9): every device write is appended as one CSV line to a file the user chose:
/// Time, Connection, Endpoint, Origin, Slave, Function, Request, Result. Refused writes (read-only connection,
/// not connected) are logged too. Each line is flushed at once; the file is shared for reading. Thread-safe.
/// </summary>
public sealed class WriteAuditLog : IDisposable
{
    public const string Header = "Time,Connection,Endpoint,Origin,Slave,Function,Request,Result";
    private readonly object _lock = new();
    private StreamWriter? _writer;

    /// <summary>The file being written, or null when the log is off.</summary>
    public string? Path { get; private set; }

    public bool IsOn => Path is not null;

    /// <summary>Raised (on the writing thread) when a line couldn't be written; the log turns itself off.</summary>
    public event EventHandler<string>? Failed;

    /// <summary>Starts appending to <paramref name="path"/> (writes the header if the file is new or empty). Throws IOException.</summary>
    public void Start(string path)
    {
        lock (_lock)
        {
            Close();
            var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\r\n" };
            if (stream.Length == 0)
                writer.WriteLine(Header);
            _writer = writer;
            Path = path;
        }
    }

    public void Stop()
    {
        lock (_lock)
            Close();
    }

    public void Record(string connection, WriteAttempt a)
    {
        lock (_lock)
        {
            if (_writer is null)
                return;
            try
            {
                _writer.WriteLine(Line(connection, a));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                var path = Path;
                Close();
                Failed?.Invoke(this, $"Write log stopped: can't write {System.IO.Path.GetFileName(path)}: {ex.Message}");
            }
        }
    }

    public static string Line(string connection, WriteAttempt a) => string.Join(',',
        a.Time.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture),
        Cell(connection), Cell(a.Endpoint), Cell(a.Origin),
        a.Slave?.ToString(CultureInfo.InvariantCulture) ?? "", Cell(a.Function), Cell(a.Request), Cell(a.Result));

    /// <summary>A CSV cell: quoted when needed, and text a spreadsheet would run as a formula starts with '.</summary>
    private static string Cell(string s)
    {
        if (s.Length > 0 && "=+-@\t\r".Contains(s[0]))
            s = "'" + s;
        return s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }

    /// <summary>"12: 42" or "12: 42 43 44 … (100 values)" for register writes, "3: ON" for one coil.</summary>
    public static string DescribeValues(bool coils, ushort address, ushort[] values)
    {
        var inv = CultureInfo.InvariantCulture;
        if (coils && values.Length == 1)
            return $"{address}: {(values[0] != 0 ? "ON" : "OFF")}";
        var shown = values.Take(16).Select(v => coils ? (v != 0 ? "1" : "0") : v.ToString(inv));
        var more = values.Length > 16 ? $" … ({values.Length} values)" : "";
        return $"{address}: {string.Join(' ', shown)}{more}";
    }

    /// <summary>Bytes as spaced hex, cut after <paramref name="max"/> bytes.</summary>
    public static string Hex(byte[] bytes, int max = 64)
    {
        var shown = Spaced(Convert.ToHexString(bytes.AsSpan(0, Math.Min(bytes.Length, max))));
        return bytes.Length > max ? $"{shown} … ({bytes.Length} bytes)" : shown;
    }

    private static string Spaced(string hex) => string.Join(' ', Enumerable.Range(0, hex.Length / 2).Select(i => hex.Substring(2 * i, 2)));

    private void Close()
    {
        _writer?.Dispose();
        _writer = null;
        Path = null;
    }

    public void Dispose() => Stop();
}
