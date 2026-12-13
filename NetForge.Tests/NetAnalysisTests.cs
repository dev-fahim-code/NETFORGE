using Xunit;

namespace NetForge.Tests;

public class NetAnalysisTests
{
    private static NETFORGE.DiagStep Step(string key, NETFORGE.StepState state) =>
        new(key, key, state, "test detail");

    [Fact]
    public void Normalize_DowngradesFailedGatewayPing_WhenInternetWorks()
    {
        var steps = new[]
        {
            Step("adapter", NETFORGE.StepState.Ok),
            Step("gateway", NETFORGE.StepState.Fail),
            Step("internet", NETFORGE.StepState.Ok),
            Step("dns", NETFORGE.StepState.Ok),
            Step("web", NETFORGE.StepState.Ok)
        };

        var normalized = NETFORGE.NetAnalysis.Normalize(steps);

        Assert.Equal(NETFORGE.StepState.Warn, normalized[1].State);
        Assert.Contains("internet works", normalized[1].Detail);
        Assert.Null(NETFORGE.NetAnalysis.Evaluate(normalized).BrokenKey);
    }

    [Fact]
    public void Evaluate_ReportsFirstFailedStep()
    {
        var steps = new[]
        {
            Step("adapter", NETFORGE.StepState.Ok),
            Step("gateway", NETFORGE.StepState.Ok),
            Step("internet", NETFORGE.StepState.Fail),
            Step("dns", NETFORGE.StepState.Skipped),
            Step("web", NETFORGE.StepState.Skipped)
        };

        var verdict = NETFORGE.NetAnalysis.Evaluate(steps);

        Assert.Equal("internet", verdict.BrokenKey);
        Assert.True(verdict.Headline.Contains("no internet", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task FindPathMtuAsync_FindsLargestPassingPayload()
    {
        var result = await NETFORGE.NetAnalysis.FindPathMtuAsync(
            size => Task.FromResult(size <= 1400));

        Assert.Equal<int?>(1428, result);
    }

    [Fact]
    public async Task FindPathMtuAsync_ReturnsNull_WhenMinimumProbeFails()
    {
        var result = await NETFORGE.NetAnalysis.FindPathMtuAsync(
            _ => Task.FromResult(false));

        Assert.Null(result);
    }

    [Fact]
    public void MtuWarning_OnlyWarnsAboveMeasuredPathLimit()
    {
        Assert.Null(NETFORGE.NetAnalysis.MtuWarning(1400, 1450));
        Assert.Contains("1450", NETFORGE.NetAnalysis.MtuWarning(1500, 1450)!);
        Assert.Null(NETFORGE.NetAnalysis.MtuWarning(1500, null));
    }

    [Fact]
    public void BiggestJump_IgnoresTemporarySlowRouter()
    {
        var hops = new[]
        {
            new NETFORGE.TraceHop(1, "192.168.1.1", 2, 3, 3),
            new NETFORGE.TraceHop(2, "10.0.0.1", 100, 3, 3),
            new NETFORGE.TraceHop(3, "203.0.113.1", 8, 3, 3),
            new NETFORGE.TraceHop(4, "203.0.113.2", 12, 3, 3)
        };

        Assert.Null(NETFORGE.NetAnalysis.BiggestJump(hops));
    }

    [Fact]
    public void BiggestJump_FindsPersistentLatencyIncrease()
    {
        var hops = new[]
        {
            new NETFORGE.TraceHop(1, "192.168.1.1", 2, 3, 3),
            new NETFORGE.TraceHop(2, "10.0.0.1", 80, 3, 3),
            new NETFORGE.TraceHop(3, "203.0.113.1", 95, 3, 3)
        };

        var jump = NETFORGE.NetAnalysis.BiggestJump(hops);\n        Assert.NotNull(jump);\n        Assert.Equal(2, jump!.Value.Ttl);\n        Assert.Equal(78d, jump.Value.JumpMs);
    }

    [Fact]
    public void BitsPerSecond_HandlesCounterResetAndInvalidInterval()
    {
        Assert.Equal(8000d, NETFORGE.NetAnalysis.BitsPerSecond(100, 1100, 1));
        Assert.Equal(0d, NETFORGE.NetAnalysis.BitsPerSecond(1100, 100, 1));
        Assert.Equal(0d, NETFORGE.NetAnalysis.BitsPerSecond(0, 100, 0));
    }

    [Fact]
    public void FormatBits_UsesInvariantUnits()
    {
        Assert.Equal("1.5 Mbps", NETFORGE.NetAnalysis.FormatBits(1_500_000));
        Assert.Equal("800 bps", NETFORGE.NetAnalysis.FormatBits(800));
    }

    [Fact]
    public void HealthReport_EncodesUserSuppliedText()
    {
        var html = NETFORGE.NetAnalysis.BuildHealthReportHtml(
            "1.3.0", "<machine>", DateTime.UnixEpoch,
            new NETFORGE.DiagVerdict("<bad>", "safe & sound", null),
            new[] { Step("adapter", NETFORGE.StepState.Ok) },
            new[] { new NETFORGE.ReportSection("Details", new[] { "<script>alert(1)</script>" }) });

        Assert.Contains("&lt;machine&gt;", html);
        Assert.Contains("&lt;bad&gt;", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.DoesNotContain("<script>", html);
    }
}
