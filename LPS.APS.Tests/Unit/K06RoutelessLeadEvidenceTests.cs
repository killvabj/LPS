using System;
using System.Collections.Generic;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v2.28 §一（甲）**：必要 Stage 无工序时，「缺真实 LT」与「LT = 0」必须分开。
///
/// <list type="bullet">
///   <item>`LT = 0` 是**合法命中值**：时间确定，不需要任何 WORK 窗口 ⇒ 可作完成证据；</item>
///   <item>LT **未解析** ⇒ `STAGE_LEADTIME_MISSING` ⇒ **不得**当作零提前期，不得作可消费时间；</item>
///   <item>区间内**没有任何登记** ⇒ 无从证明，同样不得当零。</item>
/// </list>
///
/// <para>`Advance` 对这几种情况都返回原值，调用方分不开 —— 本组用例钉住新增的
/// `TryAdvance(..., out end, out resolved)` 能把它们分开。纯内存、不连库。</para>
/// </summary>
public sealed class K06RoutelessLeadEvidenceTests
{
    private const string DemandKey = "D1";

    private static LogicalProductionDemand Demand() => new()
    {
        LogicalDemandKey = DemandKey,
        DemandKey = DemandKey,
        AllocationSequence = 1,
        MaterialId = 900,
        FactoryId = 1,
        StartStageCode = "BJ_MACH",
        NetOutputQty = 10m,
        PlannedProcessQty = 10m,
        DemandSequence = 1,
        RequiredAvailableTime = new DateTime(2026, 12, 30),
        QuantityAuthority = QuantityAuthorityValues.None
    };

    private static readonly DateTime Cursor = new(2026, 11, 24, 8, 0, 0);

    /// <summary>LT = 0 且已解析 ⇒ 可作完成证据，游标不后移（不需要 WORK 窗口）。</summary>
    [Fact]
    public void LT为零且已解析_可作完成证据()
    {
        var constraints = new ConstraintContext();
        constraints.RoutelessLeadStepsByDemand[DemandKey] = new List<ConstraintContext.RoutelessLeadStep>
        {
            new("BJ_MACH", "CN_SURF", new List<ConstraintContext.RoutelessLeadLeg>
            {
                new("CN_SURF", 0m, true)
            })
        };

        var advanced = RoutelessLeadTimePolicy.TryAdvance(
            new DomainSolveRequest(), constraints, Demand(), "BJ_MACH", "CN_SURF", Cursor,
            out var end, out var resolved);

        Assert.False(advanced);          // 没有推进（0 小时）
        Assert.True(resolved);           // 但**可证明**
        Assert.Equal(Cursor, end);
    }

    /// <summary>LT 未解析 ⇒ **不得**当作零提前期（`STAGE_LEADTIME_MISSING`）。</summary>
    [Fact]
    public void LT未解析_不得当作零提前期()
    {
        var constraints = new ConstraintContext();
        constraints.RoutelessLeadStepsByDemand[DemandKey] = new List<ConstraintContext.RoutelessLeadStep>
        {
            new("BJ_MACH", "CN_SURF", new List<ConstraintContext.RoutelessLeadLeg>
            {
                new("CN_SURF", 5m, false)
            })
        };

        RoutelessLeadTimePolicy.TryAdvance(
            new DomainSolveRequest(), constraints, Demand(),
            "BJ_MACH", "CN_SURF", Cursor, out var end, out var resolved);

        Assert.False(resolved);
        Assert.Equal(Cursor, end);
    }

    /// <summary>区间内没有登记 ⇒ 无从证明，同样不得当零。</summary>
    [Fact]
    public void 无登记_不得当零()
    {
        RoutelessLeadTimePolicy.TryAdvance(
            new DomainSolveRequest(), new ConstraintContext(), Demand(),
            "BJ_MACH", "CN_SURF", Cursor, out var end, out var resolved);

        Assert.False(resolved);
        Assert.Equal(Cursor, end);
    }

    /// <summary>起止同一 Stage ⇒ 不存在中间段（与 `Advance` 同判）。</summary>
    [Fact]
    public void 同一Stage_不存在中间段()
    {
        var constraints = new ConstraintContext();
        constraints.RoutelessLeadStepsByDemand[DemandKey] = new List<ConstraintContext.RoutelessLeadStep>
        {
            new("BJ_MACH", "CN_SURF", new List<ConstraintContext.RoutelessLeadLeg>
            {
                new("CN_SURF", 0m, true)
            })
        };

        RoutelessLeadTimePolicy.TryAdvance(
            new DomainSolveRequest(), constraints, Demand(),
            "CN_SURF", "CN_SURF", Cursor, out _, out var resolved);

        Assert.False(resolved);
    }
}
