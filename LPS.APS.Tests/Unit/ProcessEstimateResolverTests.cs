using System.Collections.Generic;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// A/B 估时消费（`ProcessEstimateResolver`）单测。
/// 口径：逐 OP 求和 <c>Σ(剩余量 × 工时秒)</c>，**先求和后除一次 60**；
/// null / 负量 / 非正工时 ⇒ 该行不可用（走 Stage LT），不比 0。
/// **2026-12-01（0号位 v2.4 A-4）**：改为逐 (Demand, Stage) 产出，不按字符串序挑一行。
/// 纯内存，不连库、不写文件。
/// </summary>
public class ProcessEstimateResolverTests
{
    private static ProcessEstimateOpInput Op(decimal? remaining, decimal seconds, string source = ProcessEstimateOpSource.RealOp)
        => new() { OperationName = "X", RemainingQty = remaining, DurationSeconds = seconds, Source = source };

    private static DomainSolveRequest Req(params ProcessEstimateInput[] rows)
        => new() { ProcessEstimates = rows };

    private static ProcessEstimateInput Row(
        string key, string stage, params ProcessEstimateOpInput[] ops)
        => new() { LogicalDemandKey = key, StageCode = stage, Ops = ops };

    private static ProcessEstimateInput RowWithIdentity(
        string key, string stage, long allocSeq, string? sliceKey, params ProcessEstimateOpInput[] ops)
        => new()
        {
            LogicalDemandKey = key, StageCode = stage,
            AllocationSequence = allocSeq, SliceKey = sliceKey,
            Ops = ops
        };

    [Fact]
    public void 逐OP求和_先求和后除一次60()
    {
        // 10×223 + 11×30 = 2560 秒 = 42.666… 分钟（2号位 897252 反例真实数字）
        var req = Req(Row("d1", "CN_MACH", Op(10m, 223m), Op(11m, 30m)));

        var rows = ProcessEstimateResolver.ResolveForDemand(req, "d1");
        var est = Assert.Single(rows);
        Assert.Equal("CN_MACH", est.StageCode);
        Assert.Equal(2560m / 60m, est.Minutes);
        Assert.Equal(2, est.OpCount);
    }

    [Fact]
    public void 已完成OP不计()
    {
        var req = Req(Row("d1", "CN_MACH", Op(10m, 60m), Op(0m, 999m)));

        var est = Assert.Single(ProcessEstimateResolver.ResolveForDemand(req, "d1"));
        Assert.Equal(10m, est.Minutes);
        Assert.Equal(1, est.OpCount);
    }

    [Fact]
    public void 任一OP无权威剩余量_整行不可用()
    {
        // 2号位 §五 的 897252 反例：清洗无报工行 ⇒ 该行不可用 ⇒ 走 Stage LT
        var rej = new List<ProcessEstimateResolver.Rejection>();
        var req = Req(Row("d1", "CN_MACH", Op(10m, 223m), Op(null, 1.33m), Op(11m, 30m)));

        Assert.Empty(ProcessEstimateResolver.ResolveForDemand(req, "d1", rej));
        Assert.Single(rej);
        Assert.Equal("OP_REMAINING_NULL", rej[0].Reason);
    }

    [Fact]
    public void 负剩余量_不可判定不当完成()
    {
        var rej = new List<ProcessEstimateResolver.Rejection>();
        var req = Req(Row("d1", "CN_MACH", Op(-5m, 60m)));

        Assert.Empty(ProcessEstimateResolver.ResolveForDemand(req, "d1", rej));
        Assert.Equal("OP_REMAINING_NEGATIVE", rej[0].Reason);
    }

    [Fact]
    public void Ops为空_不可用()
    {
        var rej = new List<ProcessEstimateResolver.Rejection>();
        var req = Req(Row("d1", "CN_MACH"));
        Assert.Empty(ProcessEstimateResolver.ResolveForDemand(req, "d1", rej));
        Assert.Equal("OPS_EMPTY", rej[0].Reason);
    }

    [Fact]
    public void 无非零剩余量_不可用()
    {
        var rej = new List<ProcessEstimateResolver.Rejection>();
        var req = Req(Row("d1", "CN_MACH", Op(0m, 60m)));
        Assert.Empty(ProcessEstimateResolver.ResolveForDemand(req, "d1", rej));
        Assert.Equal("NO_POSITIVE_REMAINING", rej[0].Reason);
    }

    [Fact]
    public void 工时非正_不可用()
    {
        var rej = new List<ProcessEstimateResolver.Rejection>();
        var req = Req(Row("d1", "CN_MACH", Op(10m, 0m)));
        Assert.Empty(ProcessEstimateResolver.ResolveForDemand(req, "d1", rej));
        Assert.Equal("OP_DURATION_NON_POSITIVE", rej[0].Reason);
    }

    [Fact]
    public void 需求不存在_不可用()
    {
        var req = Req(Row("d1", "CN_MACH", Op(10m, 60m)));
        Assert.Empty(ProcessEstimateResolver.ResolveForDemand(req, "d2"));
    }

    [Fact]
    public void 多Stage行_逐行产出不挑一行()
    {
        // 0号位 A-4：不得「取字典序最小 StageCode」而忽略后续 Stage
        var req = Req(
            Row("d1", "TJ_MACH", Op(1m, 600m)),
            Row("d1", "CN_MACH", Op(2m, 60m)));

        var rows = ProcessEstimateResolver.ResolveForDemand(req, "d1");
        Assert.Equal(2, rows.Count);                                  // 两行都要出
        Assert.Contains(rows, r => r.StageCode == "TJ_MACH" && r.Minutes == 10m);
        Assert.Contains(rows, r => r.StageCode == "CN_MACH" && r.Minutes == 2m);
    }

    [Fact]
    public void 多Stage_其中一行不可用_不影响另一行()
    {
        var rej = new List<ProcessEstimateResolver.Rejection>();
        var req = Req(
            Row("d1", "TJ_MACH", Op(1m, 600m)),
            Row("d1", "CN_MACH", Op(null, 60m)));

        var rows = ProcessEstimateResolver.ResolveForDemand(req, "d1", rej);
        Assert.Single(rows);
        Assert.Equal("TJ_MACH", rows[0].StageCode);
        Assert.Single(rej);
        Assert.Equal("CN_MACH", rej[0].StageCode);
    }

    [Fact]
    public void 含平均工时来源_标记HasAverageSource()
    {
        var req = Req(Row("d1", "CN_MACH", Op(1m, 60m), Op(1m, 60m, ProcessEstimateOpSource.OpAverage)));

        var est = Assert.Single(ProcessEstimateResolver.ResolveForDemand(req, "d1"));
        Assert.True(est.HasAverageSource);
        Assert.Equal(2m, est.Minutes);
    }

    // ── 2026-12-03（v1.31 I-08）：多 Slice / 互斥 Path / 重复行 ──

    [Fact]
    public void 多Slice不同身份_各自产出不累加()
    {
        var req = Req(
            RowWithIdentity("d1", "CN_MACH", 1, "D1#S1", Op(1m, 600m)),
            RowWithIdentity("d1", "CN_MACH", 2, "D1#S2", Op(1m, 1200m)));

        var rows = ProcessEstimateResolver.ResolveForDemand(req, "d1");

        Assert.Equal(2, rows.Count);                                      // 两个 Slice 各一条
        Assert.Equal(10m, rows.Single(r => r.SliceKey == "D1#S1").Minutes);
        Assert.Equal(20m, rows.Single(r => r.SliceKey == "D1#S2").Minutes);
        Assert.Equal(1L, rows.Single(r => r.SliceKey == "D1#S1").AllocationSequence);
        Assert.Equal(2L, rows.Single(r => r.SliceKey == "D1#S2").AllocationSequence);
    }

    [Fact]
    public void 互斥Path_各自候选不合并()
    {
        var req = Req(
            RowWithIdentity("d1", "CN_MACH", 1, "D1#S1",
                new ProcessEstimateOpInput
                {
                    OperationName = "X", RemainingQty = 1m, DurationSeconds = 600m,
                    Source = ProcessEstimateOpSource.RealOp, RouteCode = "RT-1", PathId = 1
                }),
            RowWithIdentity("d1", "CN_MACH", 1, "D1#S1",
                new ProcessEstimateOpInput
                {
                    OperationName = "X", RemainingQty = 1m, DurationSeconds = 1200m,
                    Source = ProcessEstimateOpSource.RealOp, RouteCode = "RT-2", PathId = 2
                }));

        var rows = ProcessEstimateResolver.ResolveForDemand(req, "d1");

        Assert.Equal(2, rows.Count);                                      // 互斥 Path 各一条，不相加
        Assert.Equal(10m, rows.Single(r => r.PathId == 1).Minutes);
        Assert.Equal(20m, rows.Single(r => r.PathId == 2).Minutes);
        Assert.Equal("RT-1", rows.Single(r => r.PathId == 1).RouteCode);
        Assert.Equal("RT-2", rows.Single(r => r.PathId == 2).RouteCode);
    }

    [Fact]
    public void 同一身份重复行_拒绝不取首行也不相加()
    {
        var rej = new List<ProcessEstimateResolver.Rejection>();
        var req = Req(
            RowWithIdentity("d1", "CN_MACH", 1, "D1#S1", Op(1m, 600m)),
            RowWithIdentity("d1", "CN_MACH", 1, "D1#S1", Op(1m, 600m)));   // 同一身份重复

        var rows = ProcessEstimateResolver.ResolveForDemand(req, "d1", rej);

        var only = Assert.Single(rows);                                   // 只产一条，且不是两条相加的 20
        Assert.Equal(10m, only.Minutes);
        var duplicate = Assert.Single(rej);
        Assert.Equal("DUPLICATE_ESTIMATE_ROW", duplicate.Reason);
    }

    [Fact]
    public void 带RoutePath_回传实际路径()
    {
        var req = Req(Row("d1", "CN_MACH", new ProcessEstimateOpInput
        {
            OperationName = "X",
            RemainingQty = 1m,
            DurationSeconds = 60m,
            Source = ProcessEstimateOpSource.RealOp,
            RouteCode = "MC,清洗,精修",
            PathId = 1
        }));

        var est = Assert.Single(ProcessEstimateResolver.ResolveForDemand(req, "d1"));
        Assert.Equal("MC,清洗,精修", est.RouteCode);
        Assert.Equal(1, est.PathId);
    }
}
