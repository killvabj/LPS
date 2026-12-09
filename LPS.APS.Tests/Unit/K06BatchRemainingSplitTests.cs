using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v2.24 §4.1：同 OP 的合法分片必须相加，不能取最大。**
///
/// <para>反例（0号位 原话）：一个合法执行批 10，同 OP 分两资源/跨窗落成 **4+6**。</para>
/// <list type="bullet">
///   <item>旧实现 `max = 6` ⇒ 判「已完成 6、还剩 4」⇒ **重复修 4 件**（虚增生产）；</item>
///   <item>现实现 同 (Stage, OP) 求和并封顶到本批计划量 ⇒ 已完成 10 ⇒ 判完整、不修。</item>
/// </list>
///
/// <para>用无路由图的夹具，命中的是回落分支（按 (Stage, OP) 分组）。
/// 纯内存、不连库、不跑求解器。</para>
/// </summary>
public sealed class K06BatchRemainingSplitTests
{
    private const string DemandKey = "D1";
    private const string BatchKey = "EB|D1|001";

    private static LogicalProductionDemand Demand() => new()
    {
        LogicalDemandKey = DemandKey,
        DemandKey = DemandKey,
        AllocationSequence = 1,
        MaterialId = 900,
        FactoryId = 1,
        StartStageCode = "S1",
        NetOutputQty = 10m,
        PlannedProcessQty = 10m,
        DemandSequence = 1,
        RequiredAvailableTime = new DateTime(2026, 12, 30),
        QuantityAuthority = QuantityAuthorityValues.None
    };

    private static FinalTaskDraft Task(string id, decimal qty) => new()
    {
        FinalDraftId = id,
        SourceDraftId = DemandKey,
        MaterialId = 900,
        StageCode = "S1",
        OperationCode = "OP1",
        RouteCode = "R",
        PathId = 1,
        ExecutionBatchDraftKey = BatchKey,
        Quantity = qty,
        PlannedStartTime = new DateTime(2026, 12, 20, 8, 0, 0),
        PlannedEndTime = new DateTime(2026, 12, 20, 9, 0, 0)
    };

    private static InitialScheduleResult Schedule(params FinalTaskDraft[] tasks)
        => new() { ScheduledTasks = tasks.ToList() };

    /// <summary>本需求有**批方案**（`ExecutionBatchPlans`）⇒ 走「按批方案算剩余量」那条分支。</summary>
    private static ConstraintContext Constraints()
    {
        var constraints = new ConstraintContext();
        constraints.ExecutionBatchPlans[DemandKey] = new List<ExecutionBatchPlanEntry>
        {
            new(BatchKey, 10m, 10m)
        };
        return constraints;
    }

    /// <summary>同 OP 落成 4+6 = 10 ⇒ 该批**已完整**，不得再生成修复单元。</summary>
    [Fact]
    public void 同OP合法分片4加6_判完整不再修()
    {
        var units = PhaseFourLocalRepair.ExpandRepairUnitsForTest(
            Demand(), Schedule(Task("T1", 4m), Task("T2", 6m)), Constraints());

        Assert.Empty(units);
    }

    /// <summary>对照：同 OP 只落了 4 ⇒ 真实剩余 6，修复单元的量必须是 6（不是整批 10）。</summary>
    [Fact]
    public void 同OP只落4_剩余量必须是6()
    {
        var units = PhaseFourLocalRepair.ExpandRepairUnitsForTest(
            Demand(), Schedule(Task("T1", 4m)), Constraints());

        var unit = Assert.Single(units);
        Assert.Equal(BatchKey, unit.BatchKey);
        Assert.Equal(6m, unit.Demand.NetOutputQty);
    }

    /// <summary>分片总量超出本批计划量时封顶到计划量（防重复登记把「已完成」算超）。</summary>
    [Fact]
    public void 分片求和超出计划量_封顶到计划量()
    {
        var units = PhaseFourLocalRepair.ExpandRepairUnitsForTest(
            Demand(), Schedule(Task("T1", 8m), Task("T2", 8m)), Constraints());

        Assert.Empty(units);
    }

    /// <summary>
    /// **0号位 v1.47 §4.1**：生产用的「按需求 × 批的**复用索引**」路径
    /// （`DemandBatchIndex`），必须与旧的「本需求原地扫全域」路径**逐字一致**。
    ///
    /// <para>夹具：只落 4（剩余 6）⇒ 产生 1 个修复单元，比「都为空」有区分力。</para>
    /// </summary>
    [Fact]
    public void 共享索引路径与旧路径_结果一致()
    {
        var schedule = Schedule(Task("T1", 4m));
        var constraints = Constraints();

        var legacy = PhaseFourLocalRepair.ExpandRepairUnitsForTest(
            Demand(), schedule, constraints, useSharedIndex: false);
        var indexed = PhaseFourLocalRepair.ExpandRepairUnitsForTest(
            Demand(), schedule, constraints, useSharedIndex: true);

        Assert.Equal(legacy.Count, indexed.Count);
        Assert.NotEmpty(indexed);   // 防止两条路径都返回空而「假一致」
        for (var i = 0; i < legacy.Count; i++)
        {
            Assert.Equal(legacy[i].BatchKey, indexed[i].BatchKey);
            Assert.Equal(legacy[i].Demand.NetOutputQty, indexed[i].Demand.NetOutputQty);
        }
    }
}
