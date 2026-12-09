using System;
using System.Collections.Generic;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v2.29 §2.1 的验收反例**（原文逐条）：
///
/// <para>「可构造同一自制 14@12-10 + 实际合法 14@T1 = 事件 28，而非 28 件真实供给……
/// 反例：无 Task/缺必要 LT 仍未闭合；**实际仅落 8/U6，不能让占位补足 14**；
/// **合法 14 完成只可承接 14，两父合计不得 28**」。</para>
///
/// <para>本组只用真实入口（`BuildTimeline` + `TryComputeReadyTimes`），不测孤立 helper。</para>
///
/// <para>纯内存、不连库、不跑求解器。</para>
/// </summary>
public sealed class K06PlaceholderNotSupplyTests
{
    private static readonly DateTime D0 = new(2026, 12, 1, 8, 0, 0);
    private static readonly DateTime T1 = new(2026, 12, 5, 8, 0, 0);
    private static readonly DateTime Due12_10 = new(2026, 12, 10, 0, 0, 0);
    private const string Child = "C";

    private static FinalTaskDraft Task(string id, DateTime end, decimal qty) => new()
    {
        FinalDraftId = id,
        SourceDraftId = Child,
        MaterialId = 901,
        StageCode = "S1",
        OperationCode = "OP1",
        RouteCode = "R",
        PathId = 1,
        ExecutionBatchDraftKey = "EB|" + Child + "|001",
        PlannedStartTime = end.AddHours(-1),
        PlannedEndTime = end,
        Quantity = qty,
        PlannedProcessQty = qty
    };

    /// <summary>自制占位 14@12-10（`NEW_REQUIREMENT`）—— 不是真实物料。</summary>
    private static (decimal, DateTime?, string?, string)[] Placeholder()
        => new (decimal, DateTime?, string?, string)[]
        {
            (14m, Due12_10, "NEW_REQUIREMENT", "NEW_REQ:C")
        };

    /// <summary>
    /// v2.29 原例：占位 14@12-10 + 真实产出 14@T1 ⇒ 供给时间线**只有一笔 14@T1**，
    /// 不是两笔 28；时点也不能被需用日 12-10 拉到后面。
    /// </summary>
    [Fact]
    public void 占位与真实产出叠加_只剩真实那一笔()
    {
        var timeline = SharedSupplyLedger.BuildTimeline(
            Placeholder(), new[] { Task("T1", T1, 14m) }, D0);

        var only = Assert.Single(timeline);
        Assert.Equal(T1, only.At);
        Assert.Equal(14m, only.Qty);
    }

    /// <summary>
    /// **实际仅落 8**：占位 14 不能让可得量变成 22，也不能把它补足到 14 ⇒ 该父件仍不可达。
    /// </summary>
    [Fact]
    public void 实落8_占位不能补足到14()
    {
        var timeline = SharedSupplyLedger.BuildTimeline(
            Placeholder(), new[] { Task("T1", T1, 8m) }, D0);

        Assert.Equal(8m, Assert.Single(timeline).Qty);

        Assert.False(SharedSupplyLedger.TryComputeReadyTimes(
            new[] { new ParentNeed("P", 14m, 0m) },
            timeline, out _, out _, out var failures));
        Assert.Contains(failures, f => f.Contains("K06_SHARED_SUPPLY_UNREACHED", StringComparison.Ordinal));
    }

    /// <summary>
    /// **合法 14 完成只可承接 14，两父合计不得 28**：
    /// 真实产出只有 14（占位另 14 不算）⇒ 第一个父件可齐套，第二个父件拿不到。
    /// </summary>
    [Fact]
    public void 两父各要14_真实只有14_第二个不可达()
    {
        var timeline = SharedSupplyLedger.BuildTimeline(
            Placeholder(), new[] { Task("T1", T1, 14m) }, D0);

        Assert.True(SharedSupplyLedger.TryComputeReadyTimes(
            new[] { new ParentNeed("A", 14m, 0m) },
            timeline, out var readyA, out _, out _));
        Assert.Equal(T1, readyA["A"]);

        Assert.False(SharedSupplyLedger.TryComputeReadyTimes(
            new[] { new ParentNeed("A", 14m, 0m), new ParentNeed("B", 14m, 0m) },
            timeline, out _, out _, out var failures));
        Assert.Contains(failures, f => f.StartsWith("B:", StringComparison.Ordinal));
    }

    /// <summary>占位**不能单独**成为可用供给：没有 Task、也没有真实库存/采购 ⇒ 时间线为空。</summary>
    [Fact]
    public void 只有占位_时间线为空()
    {
        var timeline = SharedSupplyLedger.BuildTimeline(Placeholder(), null, D0);
        Assert.Empty(timeline);
    }
}
