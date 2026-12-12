using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Gekpull.Services;

/// <summary>Chart history helpers kept apart from ScottPlot so they can be tested: cursor readouts and CSV export.</summary>
public static class ChartData
{
    /// <summary>
    /// The value a series had at time <paramref name="x"/>: its last sample at or before x (a register holds its value
    /// between reads). Null before the first sample. <paramref name="points"/> must be in time order.
    /// </summary>
    public static double? ValueAt(IReadOnlyList<(double X, double Y)> points, double x)
    {
        int lo = 0, hi = points.Count - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (points[mid].X <= x)
            {
                found = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return found < 0 ? null : points[found].Y;
    }

    /// <summary>
    /// The plotted history as CSV: Time (local, ms), Seconds since the first sample, then one column per series.
    /// One row per distinct sample time; a series without a sample at that time leaves its cell empty.
    /// </summary>
    public static string ToCsv(DateTime t0, IReadOnlyList<(string Label, IReadOnlyList<(double X, double Y)> Points)> series)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append("Time,Seconds");
        foreach (var s in series)
            sb.Append(',').Append(Quote(s.Label));
        sb.Append("\r\n");

        var times = series.SelectMany(s => s.Points.Select(p => p.X)).Distinct().Order().ToArray();
        var cursors = new int[series.Count];
        foreach (double x in times)
        {
            sb.Append(t0.AddSeconds(x).ToString("yyyy-MM-dd HH:mm:ss.fff", inv)).Append(',').Append(x.ToString("0.###", inv));
            for (int i = 0; i < series.Count; i++)
            {
                sb.Append(',');
                var pts = series[i].Points;
                while (cursors[i] < pts.Count && pts[cursors[i]].X < x)
                    cursors[i]++;
                if (cursors[i] < pts.Count && pts[cursors[i]].X == x)
                    sb.Append(pts[cursors[i]].Y.ToString("R", inv));
            }
            sb.Append("\r\n");
        }
        return sb.ToString();
    }

    private static string Quote(string s) =>
        s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
}
