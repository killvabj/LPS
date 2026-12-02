using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **I-06：缺料剔除出口也必须有真实键/量/原因**（主账 v1.27 I-06）。
///
/// <para>逐字要求：「现在修本方全部 U&gt;0 真实出口（完全/部分、**后续剔除**、合批）及原因/身份/份额；
/// 每个真实未排有可追溯原因或明确无法判定状态，不静默遗漏」。</para>
///
/// <para>本文件验证 Phase5 check#5 把缺料 Task 剔除后：</para>
/// <list type="number">
///   <item>受影响需求**出现在未排行**里（不是静默消失）；</item>
///   <item>键域 = `LogicalDemandKey`，数量 = 真实未排量 U；</item>
///   <item>原因码为 `PHASE5_MATERIAL_INSUFFICIENT`；</item>
///   <item>同需求多 Task 被剔除时**按需求去重**，不产生 N 倍 U。</item>
/// </list>
/// </summary>
public sealed class MaterialRemovalUnscheduledExitTests
{
    private static readonly DateTime T0 = new(2026, 11, 18, 8, 0, 0);

    private static LogicalProductionDemand Demand(string key, decimal qty, long alloc, int materialId)
        => new()
        {
            LogicalDemandKey = key,
            DemandKey = key,
            AllocationSequence = alloc,
            MaterialId = materialId,
            FactoryId = 1,
            NetOutputQty = qty,
            PlannedProcessQty = qty,
            StartStageCode = "S1",
        };

    private static FinalTaskDraft Task(string id, string demandKey, string op, decimal qty, DateTime start)
        => new()
        {
            FinalDraftId = id,
            SourceDraftId = demandKey,
            MaterialId = 1,
            FactoryId = 1,
            StageCode = "S1",
            OperationCode = op,
            Quantity = qty,
            PlannedProcessQty = qty,
            PlannedStartTime = start,
            PlannedEndTime = start.AddHours(1),
        };

    // ── ① 缺料剔除 ⇒ 该需求进未排行，带真实 U 与原因码 ──
    [Fact]
    public void 缺料剔除_需求进未排行_带真实量与原因()
    {
        // 需求 D1 净量 5，物料要到 T0+10d 才可用，而任务排在 T0 ⇒ 缺料，被 check#5 剔除。
        var tasks = new List<FinalTaskDraft> { Task("A", "D1", "OP10", 5m, T0) };
        var request = new DomainSolveRequest
        {
            LogicalProductionDemands = new List<LogicalProductionDemand> { Demand("D1", 5m, 1L, materialId: 1) }
        };

        var constraints = new ConstraintContext();
        constraints.MaterialAvailability[1L] = new List<MaterialAvailabilitySegment>
        {
            new() { Quantity = 5m, AvailableTime = T0.AddDays(10) }
        };

        var (valid, error, materialU) = PhaseFiveCompression.ValidateHardResultForTestWithMaterialU(
            tasks, new List<AllocationTaskShare>(), new List<FinalTaskPeggingDraft>(), request, constraints,
            new HashSet<string>(), new Dictionary<string, List<(string, decimal)>>());

        Assert.True(valid, error);
        Assert.Empty(tasks);                       // 任务被剔除

        var u = Assert.Single(materialU);
        Assert.Equal("D1", u.DraftId);             // 键域 = LogicalDemandKey
        Assert.Equal(5m, u.UnscheduledQty);        // 真实未排量
        Assert.Equal("PHASE5_MATERIAL_INSUFFICIENT", u.Reason);
    }

    // ── ② 同需求多 Task 全被剔除 ⇒ 按需求去重，U 不放大成 N 倍 ──
    [Fact]
    public void 同需求多Task被剔除_U按需求去重不放大()
    {
        // D1 净量 6，两个工序各 6 件；两条都被缺料剔除 ⇒ 只能记一条 U=6，不得 12。
        var tasks = new List<FinalTaskDraft>
        {
            Task("A1", "D1", "OP10", 6m, T0),
            Task("A2", "D1", "OP20", 6m, T0.AddHours(1))
        };
        var request = new DomainSolveRequest
        {
            LogicalProductionDemands = new List<LogicalProductionDemand> { Demand("D1", 6m, 1L, materialId: 1) }
        };

        var constraints = new ConstraintContext();
        constraints.MaterialAvailability[1L] = new List<MaterialAvailabilitySegment>
        {
            new() { Quantity = 6m, AvailableTime = T0.AddDays(10) }
        };

        var (valid, error, materialU) = PhaseFiveCompression.ValidateHardResultForTestWithMaterialU(
            tasks, new List<AllocationTaskShare>(), new List<FinalTaskPeggingDraft>(), request, constraints,
            new HashSet<string>(), new Dictionary<string, List<(string, decimal)>>());

        Assert.True(valid, error);
        var u = Assert.Single(materialU);
        Assert.Equal("D1", u.DraftId);
        Assert.Equal(6m, u.UnscheduledQty);        // 不是 12
    }

    // ── ③ 无缺料 ⇒ 不产未排行（不凭空造 U） ──
    [Fact]
    public void 无缺料_不产未排行()
    {
        var tasks = new List<FinalTaskDraft> { Task("A", "D1", "OP10", 5m, T0) };
        var request = new DomainSolveRequest
        {
            LogicalProductionDemands = new List<LogicalProductionDemand> { Demand("D1", 5m, 1L, materialId: 1) }
        };

        var constraints = new ConstraintContext();
        constraints.MaterialAvailability[1L] = new List<MaterialAvailabilitySegment>
        {
            new() { Quantity = 5m, AvailableTime = T0 }
        };

        var (valid, error, materialU) = PhaseFiveCompression.ValidateHardResultForTestWithMaterialU(
            tasks, new List<AllocationTaskShare>(), new List<FinalTaskPeggingDraft>(), request, constraints,
            new HashSet<string>(), new Dictionary<string, List<(string, decimal)>>());

        Assert.True(valid, error);
        Assert.Single(tasks);
        Assert.Empty(materialU);
    }
}
