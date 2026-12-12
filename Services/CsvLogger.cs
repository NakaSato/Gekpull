using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Gekpull.Services;

/// <summary>
/// Appends one line per sample to a CSV file: ISO timestamp, then one column per value.
/// Writes a new header line whenever the columns change (e.g. the poll's range changed), so the file
/// stays readable as consecutive blocks. Invariant culture, comma separated, quoted where needed.
/// Not thread-safe: the poll calls it on the UI thread.
/// </summary>
public sealed class CsvLogger : IDisposable
{
    private readonly StreamWriter _writer;
    private string[]? _columns;
    private DateTime _lastFlush;

    public CsvLogger(string path)
    {
        Path = path;
        bool append = File.Exists(path) && new FileInfo(path).Length > 0;
        _writer = new StreamWriter(path, append, new UTF8Encoding(encoderShouldEmitUTF8Identifier: !append));
    }

    public string Path { get; }
    public long Rows { get; private set; }

    public void Write(DateTime timestamp, IReadOnlyList<string> columns, IReadOnlyList<string> values)
    {
        if (_columns is null || !_columns.SequenceEqual(columns))
        {
            _columns = [.. columns];
            _writer.WriteLine(string.Join(',', new[] { "Time" }.Concat(columns).Select(Quote)));
        }
        _writer.WriteLine(string.Join(',',
            new[] { timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) }.Concat(values).Select(Quote)));
        Rows++;
        // flush at most once a second: cheap at fast poll rates, and a crash loses at most ~1 s
        if (timestamp - _lastFlush > TimeSpan.FromSeconds(1))
        {
            _writer.Flush();
            _lastFlush = timestamp;
        }
    }

    private static string Quote(string s) =>
        s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{s.Replace("\"", "\"\"")}\"" : s;

    public void Dispose() => _writer.Dispose();
}
