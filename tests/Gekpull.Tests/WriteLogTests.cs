using Gekpull.Services;

namespace Gekpull.Tests;

public class WriteLogTests
{
    private static readonly DateTimeOffset T = new(2026, 12, 13, 9, 30, 0, 125, TimeSpan.FromHours(7));

    [Fact]
    public void A_line_is_csv_with_quotes_and_no_formulas()
    {
        var a = new WriteAttempt(T, "TCP 10.0.0.5:502", "=cmd()", 3, "FC16", "100: 1 2", "Slave exception 02, \"Illegal\"", false);
        Assert.Equal("2026-12-13T09:30:00.125+07:00,\"Line 1, west\",TCP 10.0.0.5:502,'=cmd(),3,FC16,100: 1 2,\"Slave exception 02, \"\"Illegal\"\"\"",
            WriteAuditLog.Line("Line 1, west", a));
        Assert.EndsWith(",,raw frame,01,OK", WriteAuditLog.Line("c", a with { Slave = null, Function = "raw frame", Request = "01", Result = "OK" }));
    }

    [Fact]
    public void Values_and_bytes_are_shortened()
    {
        Assert.Equal("3: OFF", WriteAuditLog.DescribeValues(true, 3, [0]));
        Assert.Equal("3: 1 0 1", WriteAuditLog.DescribeValues(true, 3, [1, 0, 1]));
        var many = Enumerable.Range(0, 20).Select(i => (ushort)i).ToArray();
        Assert.Equal("0: 0 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 … (20 values)", WriteAuditLog.DescribeValues(false, 0, many));
        Assert.Equal("01 0A FF", WriteAuditLog.Hex([1, 10, 255]));
        Assert.Equal("00 01 … (3 bytes)", WriteAuditLog.Hex([0, 1, 2], 2));
    }
}
