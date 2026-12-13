using Gekpull.Services;

namespace Gekpull.Tests;

/// <summary>Spec 14 TM-3: the USB latency-timer hint, from chunk arrival times.</summary>
public sealed class LatencyHintTests
{
    /// <summary>Chunks delivered on a <paramref name="gridMs"/> grid: requests every ~100 ms, answers 5-60 ms later.</summary>
    private static List<long> OnGrid(double gridMs, int exchanges, int seed = 1)
    {
        var rnd = new Random(seed);
        var us = new List<long>();
        double t = 0;
        for (int i = 0; i < exchanges; i++)
        {
            t += 90 + rnd.NextDouble() * 40; // master's poll, not on the grid
            double answer = t + 5 + rnd.NextDouble() * 55;
            foreach (var at in new[] { t, answer })
            {
                double delivered = Math.Ceiling(at / gridMs) * gridMs + (rnd.NextDouble() - 0.5) * 0.6; // timer fires, jitter
                us.Add((long)(delivered * 1000));
            }
        }
        us.Sort();
        return us;
    }

    [Theory]
    [InlineData(16.0)]
    [InlineData(10.0)]
    public void Chunks_on_a_latency_grid_raise_the_hint(double grid)
    {
        var hint = BusDiagnostics.LatencyHint(OnGrid(grid, 100));
        Assert.NotNull(hint);
        Assert.Contains($"every {grid:0} ms", hint.Title);
        Assert.Contains("Latency Timer", hint.Causes);
        Assert.Contains("latency_timer", hint.Causes);
        Assert.Matches(@"^\d+% of \d+ gaps between received chunks are multiples of", hint.Evidence);
    }

    [Fact]
    public void The_check_holds_over_many_runs()
    {
        // no false alarms on free timing, no misses on a 16 ms grid, whatever the random timing
        for (int seed = 1; seed <= 30; seed++)
        {
            Assert.NotNull(BusDiagnostics.LatencyHint(OnGrid(16, 100, seed)));
            Assert.Null(BusDiagnostics.LatencyHint(Free(seed)));
        }
    }

    private static List<long> Free(int seed)
    {
        var rnd = new Random(seed);
        var us = new List<long>();
        double t = 0;
        for (int i = 0; i < 200; i++)
            us.Add((long)((t += 3 + rnd.NextDouble() * 120) * 1000));
        return us;
    }

    [Fact]
    public void Chunks_at_free_times_raise_nothing()
    {
        var rnd = new Random(2);
        var us = new List<long>();
        double t = 0;
        for (int i = 0; i < 200; i++)
            us.Add((long)((t += 3 + rnd.NextDouble() * 120) * 1000)); // a 1 ms latency timer: arrival times are free
        Assert.Null(BusDiagnostics.LatencyHint(us));
    }

    [Fact]
    public void A_steady_rhythm_is_not_a_grid()
    {
        // a master polling every 100 ms and a device always answering after 20 ms: gaps 20 and 80, both multiples of 20
        var us = new List<long>();
        for (int i = 0; i < 100; i++)
        {
            us.Add(i * 100_000L);
            us.Add(i * 100_000L + 20_000);
        }
        Assert.Null(BusDiagnostics.LatencyHint(us));
    }

    [Fact]
    public void Too_few_chunks_raise_nothing() =>
        Assert.Null(BusDiagnostics.LatencyHint(OnGrid(16, 10)));
}
