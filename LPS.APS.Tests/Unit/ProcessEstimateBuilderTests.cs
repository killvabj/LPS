using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// A/B 估时逐 OP 装配规则（0号位 2026-11-29 §2）。核心是**不可判定就不产**，
/// 不允许用 Stage 剩余量 × 均值、不允许缺工时/跨路径冲突时补数。
/// </summary>
public class ProcessEstimateBuilderTests
{
    private static ProcessEstimateOpInput Op(
        string name, decimal? qty, decimal seconds, string? code = null,
        string? route = "MC,清洗,精修", int? path = 2, string source = ProcessEstimateOpSource.RealOp)
        => new()
        {
            OperationName = name,
            OperationCode = code,
            RemainingQty = qty,
            DurationSeconds = seconds,
            Source = source,
            RouteCode = route,
            PathId = path
        };

    [Fact(DisplayName = "三 OP 全有权威量与真实工时 ⇒ 逐 OP 保留，不折算均值")]
    public void AllOpsKnown_KeepsPerOpRows()
    {
        var r = ProcessEstimateBuilder.Build("K1", "CN_MACH", new[]
        {
            Op("MC", 10m, 223m, "J201"),
            Op("清洗", 10m, 1.33m, "J202"),
            Op("精修", 11m, 30m, "J203")
        });

        Assert.NotNull(r);
        Assert.Equal(3, r!.Ops.Count);
        Assert.Equal(10m, r.Ops.Single(o => o.OperationName == "MC").RemainingQty);
        Assert.Equal(223m, r.Ops.Single(o => o.OperationName == "MC").DurationSeconds);
        // 旧字段仅兼容展示，不能作为计算依据
        Assert.Equal(Math.Round((223m + 1.33m + 30m) / 3m, 6), r.OpAverageSeconds);
    }

    [Fact(DisplayName = "已完成 OP（剩余量 0）不计入")]
    public void CompletedOpExcluded()
    {
        var r = ProcessEstimateBuilder.Build("K1", "CN_MACH", new[]
        {
            Op("MC", 0m, 223m, "J201"),
            Op("精修", 11m, 30m, "J203")
        });

        Assert.NotNull(r);
        Assert.Single(r!.Ops);
        Assert.Equal("精修", r.Ops[0].OperationName);
    }

    [Fact(DisplayName = "多路径共同 OP 完全一致 ⇒ 去重为一条")]
    public void CommonOpAcrossPaths_Deduped()
    {
        var r = ProcessEstimateBuilder.Build("K1", "CN_MACH", new[]
        {
            Op("MC", 10m, 223m, "J201", route: "MC,清洗,精修", path: 2),
            Op("MC", 10m, 223m, "J201", route: "MC,清洗,精修", path: 2)
        });

        Assert.NotNull(r);
        Assert.Single(r!.Ops);
    }

    [Fact(DisplayName = "共同 OP 跨路径内容不一致 ⇒ 整条不可用（不猜）")]
    public void CommonOpConflict_ReturnsNull()
    {
        var r = ProcessEstimateBuilder.Build("K1", "CN_MACH", new[]
        {
            Op("MC", 10m, 223m, "J201", route: "MC,清洗,精修", path: 2),
            Op("MC", 10m, 54m, "J101", route: "MC,清洗", path: 1)
        });

        Assert.Null(r);
    }

    [Fact(DisplayName = "缺有效工时（≤0）⇒ 整条不可用（走 Stage LT）")]
    public void MissingDuration_ReturnsNull()
    {
        var r = ProcessEstimateBuilder.Build("K1", "CN_MACH", new[]
        {
            Op("MC", 10m, 223m, "J201"),
            Op("清洗", 10m, 0m, "J202")
        });

        Assert.Null(r);
    }

    [Fact(DisplayName = "全部已完成 ⇒ 无估算输入")]
    public void AllCompleted_ReturnsNull()
    {
        var r = ProcessEstimateBuilder.Build("K1", "CN_MACH", new[]
        {
            Op("MC", 0m, 223m, "J201")
        });

        Assert.Null(r);
    }

    [Fact(DisplayName = "897252 样例：清洗缺权威量 ⇒ 不产（回退 Stage LT）")]
    public void Sample897252_MissingQingxi_ReturnsNullWhenRepresentedAsZeroDuration()
    {
        // 清洗在 Run 999539 无报工行：按不可判定处理（不补剩余量、不给工时）⇒ 不产
        var r = ProcessEstimateBuilder.Build("999633_866085", "CN_MACH", new[]
        {
            Op("MC", 10m, 223m, "J201"),
            Op("清洗", null, 1.33m, "J202"),   // 无权威行 ⇒ null 表示不可判定
            Op("精修", 11m, 30m, "J203")
        });

        Assert.Null(r);
    }
}
