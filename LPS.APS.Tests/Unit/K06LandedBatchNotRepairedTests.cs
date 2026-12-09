using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v2.22 §3.2 + v2.23 §3.3：Phase4 修复入口只修「真实未完成量」。**
///
/// <para>旧判据是「任一 `ScheduledTask` 带该批键 ⇒ 整批算已落定」：既不证明该批**所有必要工序**
/// 都已排产（多 OP 只落一道也会被当成完成），也不能处理「只落了一部分」。
/// 现按每批的真实完成量算剩余：
/// <list type="bullet">
///   <item>完整落定 ⇒ 不生成修复单元（不重建、不重排）；</item>
///   <item>部分落定 ⇒ 只修 `批净量 − 已完成量`（不整批重来、不重复生产）；</item>
///   <item>完全未落定 ⇒ 修整批（零回归）。</item>
/// </list></para>
///
/// <para>完整性判据优先用路由图（每道必要工序都要有 Task，且各道最小完成量 ≥ 批净量）；
/// 路由图缺失时退回「按 (Stage, OperationCode) 分组取各组最大量、再取最小」。</para>
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public sealed class K06LandedBatchNotRepairedTests
{
    private const string Stage = "STAGE1";
    private const string Route = "DEFAULT";
    private const int PathId = 1;
    private const int MaterialId = 902;

    [Fact]
    public void 已落定批不再展开_只返回未落定批()
    {
        var constraints = Plans("P", ("EB|P|001", 5m), ("EB|P|002", 5m));
        var scheduleResult = WithLandedTask("EB|P|001", 5m);

        var units = PhaseFourLocalRepair.ExpandRepairUnitsForTest(Demand("P", 10m), scheduleResult, constraints);

        var key = Assert.Single(units).BatchKey;
        Assert.Equal("EB|P|002", key);
    }

    [Fact]
    public void 全部批都已完整落定_返回空_不重建()
    {
        var constraints = Plans("P", ("EB|P|001", 5m), ("EB|P|002", 5m));
        // 必须给图：否则「无图 ⇒ 不可判 ⇒ 空」会让本用例**假通过**（不是真的判成完整）。
        AddRoute(constraints, MaterialId, "OP10");
        var scheduleResult = WithLandedTask("EB|P|001", 5m);
        scheduleResult.ScheduledTasks.Add(Task("T2", "EB|P|002", 5m));

        var units = PhaseFourLocalRepair.ExpandRepairUnitsForTest(Demand("P", 10m), scheduleResult, constraints);

        Assert.Empty(units);
    }

    /// <summary>批净量 10、只落 5 ⇒ 不是「已落定」，只修剩余 5（不整批重来）。</summary>
    [Fact]
    public void 单批部分落定_只修剩余量()
    {
        var constraints = Plans("P", ("EB|P|001", 10m));
        // 0号位 v1.47 §4.1：图缺失一律「不可判」、不产生修复单元（2026-12-09）⇒
        //   要验证「部分落定只修剩余」，必须先给出可解析的必要 OP。
        AddRoute(constraints, MaterialId, "OP10");
        var scheduleResult = WithLandedTask("EB|P|001", 5m);

        var unit = Assert.Single(
            PhaseFourLocalRepair.ExpandRepairUnitsForTest(Demand("P", 10m), scheduleResult, constraints));

        Assert.Equal("EB|P|001", unit.BatchKey);
        Assert.Equal(5m, unit.Demand.NetOutputQty);
    }

    [Fact]
    public void 单批完整落定_返回空()
    {
        var constraints = Plans("P", ("EB|P|001", 10m));
        // 必须给图：否则「无图 ⇒ 不可判 ⇒ 空」会让本用例**假通过**（不是真的判成完整）。
        AddRoute(constraints, MaterialId, "OP10");
        var scheduleResult = WithLandedTask("EB|P|001", 10m);

        Assert.Empty(PhaseFourLocalRepair.ExpandRepairUnitsForTest(Demand("P", 10m), scheduleResult, constraints));
    }

    /// <summary>
    /// 多工序：路由图有 OP10/OP20 两道，但只有 OP10 落了 Task。
    /// 「一道工序有 Task」不等于该批完成 ⇒ 必须仍生成修复单元。
    /// </summary>
    [Fact]
    public void 多工序只落一道_不视为已落定()
    {
        var constraints = Plans("P", ("EB|P|001", 10m));
        AddRoute(constraints, MaterialId, "OP10", "OP20");
        var scheduleResult = WithLandedTask("EB|P|001", 10m, op: "OP10");

        var unit = Assert.Single(
            PhaseFourLocalRepair.ExpandRepairUnitsForTest(Demand("P", 10m), scheduleResult, constraints));

        Assert.Equal("EB|P|001", unit.BatchKey);
        Assert.Equal(10m, unit.Demand.NetOutputQty);
    }

    [Fact]
    public void 多工序都落齐_返回空()
    {
        var constraints = Plans("P", ("EB|P|001", 10m));
        AddRoute(constraints, MaterialId, "OP10", "OP20");
        var scheduleResult = WithLandedTask("EB|P|001", 10m, op: "OP10");
        scheduleResult.ScheduledTasks.Add(Task("T2", "EB|P|001", 10m, op: "OP20"));

        Assert.Empty(PhaseFourLocalRepair.ExpandRepairUnitsForTest(Demand("P", 10m), scheduleResult, constraints));
    }

    /// <summary>多工序：OP10 满量、OP20 只到 5 ⇒ 完成量取各道最小 = 5，剩余 5。</summary>
    [Fact]
    public void 多工序一道量不足_修剩余量()
    {
        var constraints = Plans("P", ("EB|P|001", 10m));
        AddRoute(constraints, MaterialId, "OP10", "OP20");
        var scheduleResult = WithLandedTask("EB|P|001", 10m, op: "OP10");
        scheduleResult.ScheduledTasks.Add(Task("T2", "EB|P|001", 5m, op: "OP20"));

        var unit = Assert.Single(
            PhaseFourLocalRepair.ExpandRepairUnitsForTest(Demand("P", 10m), scheduleResult, constraints));

        Assert.Equal(5m, unit.Demand.NetOutputQty);
    }

    [Fact]
    public void 无任何落定批_仍按全部批方案修复_零回归()
    {
        var constraints = Plans("P", ("EB|P|001", 5m), ("EB|P|002", 5m));
        var scheduleResult = new InitialScheduleResult { ScheduledTasks = new List<FinalTaskDraft>() };

        var units = PhaseFourLocalRepair.ExpandRepairUnitsForTest(Demand("P", 10m), scheduleResult, constraints);

        Assert.Equal(2, units.Count);
    }

    /// <summary>失败登记与真实落定的交集裁决：已证明完整落定的批不再生成修复单元。</summary>
    [Fact]
    public void 有失败批登记但该批已完整落定_不重复生成()
    {
        var constraints = Plans("P", ("EB|P|001", 5m), ("EB|P|002", 5m));
        var scheduleResult = WithLandedTask("EB|P|001", 5m);
        scheduleResult.FailedExecutionBatches.Add(new FailedExecutionBatch(
            "P", "EB|P|001", 1, 5m, 5m, RouteCode: null, PathId: null));
        scheduleResult.FailedExecutionBatches.Add(new FailedExecutionBatch(
            "P", "EB|P|002", 2, 5m, 5m, RouteCode: null, PathId: null));

        var units = PhaseFourLocalRepair.ExpandRepairUnitsForTest(Demand("P", 10m), scheduleResult, constraints);

        var key = Assert.Single(units).BatchKey;
        Assert.Equal("EB|P|002", key);
    }

    /// <summary>失败登记优先：登记了失败、又没有落定 ⇒ 按登记的批修。</summary>
    [Fact]
    public void 有失败批登记且未落定_只修登记的那批()
    {
        var constraints = Plans("P", ("EB|P|001", 5m), ("EB|P|002", 5m));
        var scheduleResult = WithLandedTask("EB|P|001", 5m);
        scheduleResult.FailedExecutionBatches.Add(new FailedExecutionBatch(
            "P", "EB|P|002", 2, 5m, 5m, RouteCode: null, PathId: null));

        var units = PhaseFourLocalRepair.ExpandRepairUnitsForTest(Demand("P", 10m), scheduleResult, constraints);

        var key = Assert.Single(units).BatchKey;
        Assert.Equal("EB|P|002", key);
    }

    // ── 夹具 ─────────────────────────────────────────────────────────────

    private static ConstraintContext Plans(string demandKey, params (string Key, decimal Qty)[] plans)
    {
        var constraints = new ConstraintContext();
        constraints.ExecutionBatchPlans[demandKey] = plans
            .Select(p => new ExecutionBatchPlanEntry(p.Key, p.Qty, p.Qty))
            .ToList();
        return constraints;
    }

    private static void AddRoute(ConstraintContext constraints, int materialId, params string[] ops)
    {
        var graph = new RoutingGraph();
        foreach (var op in ops)
        {
            graph.Operations[OperationNodeKey.Of(Stage, op)] = new OperationNode
            {
                OperationCode = op,
                StageCode = Stage,
                RouteCode = Route,
                PathId = PathId
            };
        }

        constraints.RoutingGraphs[materialId] = new Dictionary<RoutePathKey, RoutingGraph>
        {
            [RoutePathKey.Of(Route, PathId)] = graph
        };
    }

    private static InitialScheduleResult WithLandedTask(string batchKey, decimal qty, string op = "OP10")
        => new() { ScheduledTasks = new List<FinalTaskDraft> { Task("T1", batchKey, qty, op) } };

    private static FinalTaskDraft Task(string id, string batchKey, decimal qty, string op = "OP10")
        => new()
        {
            FinalDraftId = id,
            SourceDraftId = "P",
            MaterialId = MaterialId,
            StageCode = Stage,
            OperationCode = op,
            RouteCode = Route,
            PathId = PathId,
            ExecutionBatchDraftKey = batchKey,
            PlannedStartTime = new DateTime(2026, 12, 30, 8, 0, 0),
            PlannedEndTime = new DateTime(2026, 12, 30, 9, 0, 0),
            Quantity = qty
        };

    private static LogicalProductionDemand Demand(string key, decimal qty)
        => new()
        {
            LogicalDemandKey = key, PlanVersionId = 1, DomainKey = "DOMAIN",
            AllocationSequence = 1, DemandKey = key, MaterialId = MaterialId, FactoryId = 1,
            StartStageCode = Stage, NetOutputQty = qty, PlannedProcessQty = qty,
            DemandSequence = 1, RequiredAvailableTime = new DateTime(2027, 1, 30),
            RouteCode = Route, PathId = PathId,
            QuantityAuthority = QuantityAuthorityValues.None
        };
}
