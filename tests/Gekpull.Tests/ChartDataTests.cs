using Gekpull.Services;

namespace Gekpull.Tests;

public class ChartDataTests
{
    private static readonly (double, double)[] Points = [(0, 1), (1, 2), (2.5, 3)];

    [Theory]
    [InlineData(-0.1, null)]
    [InlineData(0, 1.0)]
    [InlineData(0.9, 1.0)]
    [InlineData(1, 2.0)]
    [InlineData(2.4, 2.0)]
    [InlineData(99, 3.0)]
    public void Value_at_a_time_is_the_last_sample_at_or_before_it(double x, double? expected) =>
        Assert.Equal(expected, ChartData.ValueAt(Points, x));

    [Fact]
    public void Value_at_with_no_samples_is_null() => Assert.Null(ChartData.ValueAt([], 5));

    [Fact]
    public void Csv_has_one_row_per_sample_time_and_blank_cells_for_missing_samples()
    {
        var t0 = new DateTime(2026, 12, 13, 10, 0, 0);
        var csv = ChartData.ToCsv(t0,
        [
            ("Poll 1 / Voltage", [(0, 230.5), (1, 231)]),
            ("Meter, \"L2\"", [(0.5, 7), (1, 8)]),
        ]);
        Assert.Equal(
            "Time,Seconds,Poll 1 / Voltage,\"Meter, \"\"L2\"\"\"\r\n" +
            "2026-12-13 10:00:00.000,0,230.5,\r\n" +
            "2026-12-13 10:00:00.500,0.5,,7\r\n" +
            "2026-12-13 10:00:01.000,1,231,8\r\n", csv);
    }
}
