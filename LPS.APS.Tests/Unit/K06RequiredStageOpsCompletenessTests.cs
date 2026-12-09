using System;
using System.Collections.Generic;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v2.29 §2.2：非 fallback 路径也不得「缺整道必要 OP 仍发事件」。**
///
/// <para>原文：「L217–255 按 ExecutionBatch 合并和**观测到的 OP 取 min**，
/// **缺整道必要 OP 仍可能发事件**」。</para>
///
/// <para>旧实现：必要 Stage 有 2 道必要 OP、只落 1 道，`qtyByOp` 里只有观测到的那一道，
/// min 就是它 ⇒ 照样发一笔「该批已完成」的供给事件（父件据此假齐套）。</para>
///
/// <para>现口径：按已选真实链核该必要 Stage 的**每一道 OP**，缺任一道 ⇒ 不产事件；
/// 量取这些 OP 的瓶颈值。无图 / 图里没有该 Stage 的工序同样不产事件。</para>
///
/// <para>纯内存、不连库、不跑求解器。</para>
/// </summary>
public sealed class K06RequiredStageOpsCompletenessTests
{
    private static readonly DateTime D0 = new(2026, 12, 1, 8, 0, 0);
    private const string Child = "C2";
    private const string BatchKey = "EB|C2|001";
    private const string Stage = "S1";
    private const string Route = "NC";
    private const int PathId = 7;
    private const int MaterialId = 903;

    private static DomainSolveRequest Request() => new()
    {
        PlanVersionId = 1,
        DomainKey = "D",
        PlanningStart = D0,
        PlanningEnd = D0.AddDays(30),
        LogicalProductionDemands = new List<LogicalProductionDemand>
        {
            new()
            {
                LogicalDemandKey = Child, DemandKey = "DC", AllocationSequence = 1, MaterialId = MaterialId,
                FactoryId = 1, StartStageCode = Stage, RequiredStageCode = Stage,
                NetOutputQty = 100m, PlannedProcessQty = 100m, DemandSequence = 1,
                RouteCode = Route, PathId = PathId,
                RequiredAvailableTime = D0.AddDays(20), QuantityAuthority = QuantityAuthorityValues.None
            }
        }
    };

    private static FinalTaskDraft Task(string id, string op, decimal qty) => new()
    {
        FinalDraftId = id,
        SourceDraftId = Child,
        MaterialId = MaterialId,
        StageCode = Stage,
        OperationCode = op,
        RouteCode = Route,
        PathId = PathId,
        ExecutionBatchDraftKey = BatchKey,
        StageExecutionBatchDraftKey = BatchKey + "|" + Stage,
        PlannedStartTime = D0.AddHours(1),
        PlannedEndTime = D0.AddHours(2),
        Quantity = qty,
        PlannedProcessQty = qty
    };

    /// <summary>真实链：该必要 Stage 有 `ops` 里列出的工序（其余 Stage 无工序）。</summary>
    private static ConstraintContext Constraints(params string[] ops)
    {
        var constraints = new ConstraintContext();
        if (ops is null || ops.Length == 0) return constraints;   // 无图

        var graph = new RoutingGraph();
        foreach (var op in ops)
        {
            graph.Operations[OperationNodeKey.Of(Stage, op)] = new OperationNode
            {
                StageCode = Stage,
                OperationCode = op,
                RouteCode = Route,
                PathId = PathId
            };
        }

        var path = RoutePathKey.Of(Route, PathId);
        constraints.RoutingGraphs[MaterialId] = new Dictionary<RoutePathKey, RoutingGraph>
        {
            [path] = graph
        };
        constraints.ChosenBatchRoutePaths[BatchKey] = path;
        return constraints;
    }

    /// <summary>
    /// 反例（原文点名）：必要 Stage 有 OP1/OP2 两道，只落了 OP1 ⇒ **不得发供给事件**。
    /// 旧实现会按观测到的 OP1 发一笔 100。
    /// </summary>
    [Fact]
    public void 必要Stage缺整道OP_不产事件()
    {
        var timeline = SharedSupplyLedger.BuildTimelineForDemand(
            Request(), new[] { Task("T1", "OP1", 100m) }, Child, Constraints("OP1", "OP2"));

        Assert.DoesNotContain(timeline, e => e.SourceId.StartsWith("TASK:", StringComparison.Ordinal));
    }

    /// <summary>两道 OP 都落齐 ⇒ 发一笔，量取瓶颈（OP2 只有 60 ⇒ 事件 60，不是 100）。</summary>
    [Fact]
    public void 必要StageOP落齐_取瓶颈量()
    {
        var timeline = SharedSupplyLedger.BuildTimelineForDemand(
            Request(),
            new[] { Task("T1", "OP1", 100m), Task("T2", "OP2", 60m) },
            Child, Constraints("OP1", "OP2"));

        var taskEvents = new List<SupplyEvent>();
        foreach (var e in timeline)
        {
            if (e.SourceId.StartsWith("TASK:", StringComparison.Ordinal)) taskEvents.Add(e);
        }

        var only = Assert.Single(taskEvents);
        Assert.Equal(60m, only.Qty);
    }

    /// <summary>图里没有该必要 Stage 的任何工序 ⇒ 身份不自洽 ⇒ 不产事件（不拿观测到的 OP 冒充完整）。</summary>
    [Fact]
    public void 图里无该Stage工序_不产事件()
    {
        var graph = new RoutingGraph();
        graph.Operations[OperationNodeKey.Of("S0", "PRE1")] = new OperationNode
        {
            StageCode = "S0",
            OperationCode = "PRE1",
            RouteCode = Route,
            PathId = PathId
        };

        var path = RoutePathKey.Of(Route, PathId);
        var constraints = new ConstraintContext();
        constraints.RoutingGraphs[MaterialId] = new Dictionary<RoutePathKey, RoutingGraph> { [path] = graph };
        constraints.ChosenBatchRoutePaths[BatchKey] = path;

        var timeline = SharedSupplyLedger.BuildTimelineForDemand(
            Request(), new[] { Task("T1", "OP1", 100m) }, Child, constraints);

        Assert.DoesNotContain(timeline, e => e.SourceId.StartsWith("TASK:", StringComparison.Ordinal));
    }

    /// <summary>不传 constraints ⇒ 行为与改前逐字一致（零回归护栏）。</summary>
    [Fact]
    public void 不传约束_保持既有行为()
    {
        var timeline = SharedSupplyLedger.BuildTimelineForDemand(
            Request(), new[] { Task("T1", "OP1", 100m) }, Child);

        var only = Assert.Single(timeline);
        Assert.StartsWith("TASK:", only.SourceId, StringComparison.Ordinal);
        Assert.Equal(100m, only.Qty);
    }
}
