using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// A/B 估时消费（`ProcessEstimateResolver`）单测 —— 2026-11-30。
/// 口径：逐 OP 求和 <c>Σ(剩余量 × 工时秒)</c>，**先求和后除一次 60**；null/非正工时 ⇒ 整条不可用。
/// 纯内存，不连库、不写文件。
/// </summary>
public class ProcessEstimateResolverTests
{
    private static ProcessEstimateOpInput Op(decimal? remaining, decimal seconds, string source = ProcessEstimateOpSource.RealOp)
        => new() { OperationName = "X", RemainingQty = remaining, DurationSeconds = seconds, Source = source };

    private static DomainSolveRequest Req(params ProcessEstimateInput[] rows)
        => new() { ProcessEstimates = rows };

    private static ProcessEstimateInput Row(string key, string stage, params ProcessEstimateOpInput[] ops)
        => new() { LogicalDemandKey = key, StageCode = stage, Ops = ops };

    [Fact]
    public void 逐OP求和_先求和后除一次60()
    {
        // 10×223 + 11×30 = 2560 秒 = 42.666… 分钟（2号位 897252 反例的真实数字）
        var req = Req(Row("d1", "CN_MACH", Op(10m, 223m), Op(11m, 30m)));

        Assert.True(ProcessEstimateResolver.TryResolve(req, "d1", out var est));
        Assert.Equal("CN_MACH", est.StageCode);
        Assert.Equal(2560m / 60m, est.Minutes);
        Assert.Equal(2, est.OpCount);
    }

    [Fact]
    public void 已完成OP不计()
    {
        var req = Req(Row("d1", "CN_MACH", Op(10m, 60m), Op(0m, 999m)));

        Assert.True(ProcessEstimateResolver.TryResolve(req, "d1", out var est));
        Assert.Equal(10m, est.Minutes);      // 10×60/60
        Assert.Equal(1, est.OpCount);
    }

    [Fact]
    public void 任一OP无权威剩余量_整条不可用()
    {
        // 2号位 §五 的 897252 反例：清洗无报工行 ⇒ 本应不出行；此处兜「出行但含 null」也判死
        var req = Req(Row("d1", "CN_MACH", Op(10m, 223m), Op(null, 1.33m), Op(11m, 30m)));

        Assert.False(ProcessEstimateResolver.TryResolve(req, "d1", out _));
    }

    [Fact]
    public void Ops为空_不可用()
    {
        var req = Req(Row("d1", "CN_MACH"));
        Assert.False(ProcessEstimateResolver.TryResolve(req, "d1", out _));
    }

    [Fact]
    public void 无非零剩余量_不可用()
    {
        var req = Req(Row("d1", "CN_MACH", Op(0m, 60m)));
        Assert.False(ProcessEstimateResolver.TryResolve(req, "d1", out _));
    }

    [Fact]
    public void 工时非正_不可用()
    {
        var req = Req(Row("d1", "CN_MACH", Op(10m, 0m)));
        Assert.False(ProcessEstimateResolver.TryResolve(req, "d1", out _));
    }

    [Fact]
    public void 需求不存在_不可用()
    {
        var req = Req(Row("d1", "CN_MACH", Op(10m, 60m)));
        Assert.False(ProcessEstimateResolver.TryResolve(req, "d2", out _));
    }

    [Fact]
    public void 多Stage行_取StageCode最小且确定性()
    {
        var req = Req(
            Row("d1", "TJ_MACH", Op(1m, 600m)),
            Row("d1", "CN_MACH", Op(2m, 60m)));

        Assert.True(ProcessEstimateResolver.TryResolve(req, "d1", out var est));
        Assert.Equal("CN_MACH", est.StageCode);   // 序数比较 CN < TJ
        Assert.Equal(2m, est.Minutes);
    }

    [Fact]
    public void 含平均工时来源_标记HasAverageSource()
    {
        var req = Req(Row("d1", "CN_MACH", Op(1m, 60m), Op(1m, 60m, ProcessEstimateOpSource.OpAverage)));

        Assert.True(ProcessEstimateResolver.TryResolve(req, "d1", out var est));
        Assert.True(est.HasAverageSource);
        Assert.Equal(2m, est.Minutes);
    }
}
