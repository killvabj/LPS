using System;
using System.Collections.Generic;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// K06-3 必要数量阈值传播（0号位 v2.14 §3 伪算法）：
/// 60/40 各按**自己的份额序号**取阈值时刻、Lag 只加一次、多 OP 同批不加倍、
/// 无份额证据不冒充归属、多边一律不猜。
/// </summary>
public sealed class K06RequiredQuantityPropagationTests
{
    private static readonly DateTime T0 = new(2026, 12, 7, 8, 0, 0, DateTimeKind.Unspecified);
    private static readonly HashSet<(string Parent, string Child)> NoAmbiguity = new();

    private static FinalTaskDraft Task(
        string id, DateTime end, decimal qty, string? stageBatch = "SB1", string op = "OP10")
        => new()
        {
            FinalDraftId = id,
            SourceDraftId = "C",
            MaterialId = 200,
            FactoryId = 1,
            StageCode = "S1",
            OperationCode = op,
            Quantity = qty,
            PlannedProcessQty = qty,
            UOM = "PCS",
            PlannedStartTime = end.AddHours(-1),
            PlannedEndTime = end,
            Duration = 60m,
            ExecutionBatchDraftKey = "EB1",
            StageExecutionBatchDraftKey = stageBatch
        };

    private static Dictionary<string, List<FinalTaskDraft>> ChildTasks(params FinalTaskDraft[] tasks)
        => new() { ["C"] = new List<FinalTaskDraft>(tasks) };

    private static Dictionary<string, List<AllocationTaskShare>> Shares(
        params (string TaskId, long Seq, decimal Qty)[] rows)
    {
        var map = new Dictionary<string, List<AllocationTaskShare>>(StringComparer.Ordinal);
        foreach (var (taskId, seq, qty) in rows)
        {
            if (!map.TryGetValue(taskId, out var list))
            {
                map[taskId] = list = new List<AllocationTaskShare>();
            }
            list.Add(new AllocationTaskShare { FinalDraftId = taskId, AllocationSequence = seq, ComponentQty = qty });
        }
        return map;
    }

    private static K06RequiredQuantityPropagation.EdgeRequirement Edge(long seq, decimal qty, decimal lag = 0m)
        => new("C", seq, qty, lag);

    [Fact]
    public void 六十比四十_两父各按自己的份额序号取时点()
    {
        var tasks = ChildTasks(
            Task("T1", T0.AddHours(1), 60m, "SB1"),
            Task("T2", T0.AddHours(2), 40m, "SB2"));
        var shares = Shares(("T1", 101, 60m), ("T2", 102, 40m));

        Assert.True(K06RequiredQuantityPropagation.TryComputeParentFloor(
            new[] { Edge(101, 60m) }, tasks, shares, NoAmbiguity, "A", out var floorA, out var failA));
        Assert.Empty(failA);
        Assert.Equal(T0.AddHours(1), floorA);      // A 只需自己的 60，不必等 40

        Assert.True(K06RequiredQuantityPropagation.TryComputeParentFloor(
            new[] { Edge(102, 40m) }, tasks, shares, NoAmbiguity, "B", out var floorB, out var failB));
        Assert.Empty(failB);
        Assert.Equal(T0.AddHours(2), floorB);      // B 必须等自己的 40（不能被 A 的 60 顶账）
    }

    [Fact]
    public void 同序号两份批_父需一百须等第二份()
    {
        // 同一分配序号 101 被拆成两个执行批：60@T1、40@T2。
        var tasks = ChildTasks(
            Task("T1", T0.AddHours(1), 60m, "SB1"),
            Task("T2", T0.AddHours(2), 40m, "SB2"));
        var shares = Shares(("T1", 101, 60m), ("T2", 101, 40m));

        Assert.True(K06RequiredQuantityPropagation.TryComputeParentFloor(
            new[] { Edge(101, 100m) }, tasks, shares, NoAmbiguity, "A", out var floor, out _));
        Assert.Equal(T0.AddHours(2), floor);
    }

    [Fact]
    public void Lag只加一次()
    {
        var tasks = ChildTasks(Task("T1", T0.AddHours(1), 60m, "SB1"));
        var shares = Shares(("T1", 101, 60m));

        Assert.True(K06RequiredQuantityPropagation.TryComputeParentFloor(
            new[] { Edge(101, 60m, lag: 30m) }, tasks, shares, NoAmbiguity, "A", out var floor, out _));
        Assert.Equal(T0.AddHours(1).AddMinutes(30), floor);
    }

    [Fact]
    public void 子件累计不足_返回失败并给出已累计量()
    {
        var tasks = ChildTasks(Task("T1", T0.AddHours(1), 60m, "SB1"));
        var shares = Shares(("T1", 101, 60m));

        Assert.False(K06RequiredQuantityPropagation.TryComputeParentFloor(
            new[] { Edge(101, 100m) }, tasks, shares, NoAmbiguity, "A", out _, out var failures));
        Assert.Contains(failures, f => f.Contains("K06_REQUIRED_QTY_UNREACHED(60/100)"));
    }

    [Fact]
    public void 无份额证据_不冒充归属_拒绝消费()
    {
        var tasks = ChildTasks(Task("T1", T0.AddHours(1), 60m, "SB1"));

        Assert.False(K06RequiredQuantityPropagation.TryComputeParentFloor(
            new[] { Edge(101, 40m) }, tasks, sharesByTask: null, NoAmbiguity, "A", out _, out var failures));
        Assert.Contains(failures, f => f.Contains("K06_SHARE_ATTRIBUTION_UNKNOWN"));
    }

    [Fact]
    public void 同父同子两条边_不猜不消费()
    {
        var tasks = ChildTasks(Task("T1", T0.AddHours(1), 100m, "SB1"));
        var shares = Shares(("T1", 101, 100m));

        Assert.False(K06RequiredQuantityPropagation.TryComputeParentFloor(
            new[] { Edge(101, 30m), Edge(102, 20m) }, tasks, shares, NoAmbiguity, "A", out _, out var failures));
        Assert.Contains(failures, f => f.Contains("K06_EDGE_MULTI_UNRESOLVED"));
    }

    [Fact]
    public void P4下界_真实边与份额可用时抬高到阈值时点()
    {
        var t1 = Task("T1", T0.AddHours(1), 60m, "SB1");
        var t2 = Task("T2", T0.AddHours(2), 40m, "SB2");
        var scheduleResult = new InitialScheduleResult
        {
            ScheduledTasks = new List<FinalTaskDraft> { t1, t2 }
        };

        var constraints = new ConstraintContext();
        constraints.CrossMaterialEdges[("A", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "A", ChildKey = "C", RequiredQty = 100m, ProducerAllocationSequence = 101, LagMinutes = 0m }
        };

        var sharesByTask = Shares(("T1", 101, 60m), ("T2", 101, 40m));
        var floor = T0;
        var reported = new HashSet<string>(StringComparer.Ordinal);
        PhaseFourLocalRepair.TryApplyRequiredQuantityFloor(
            new DomainSolveRequest(), scheduleResult, new List<FinalTaskDraft>(), "A", constraints,
            new Dictionary<string, decimal>(StringComparer.Ordinal), reported, ref floor);

        Assert.Equal(T0.AddHours(2), floor);          // 必须等自己的 100 全部到达
        Assert.Empty(reported);
    }

    [Fact]
    public void P4下界_逐边阈值可早于等全部子件完工()
    {
        var t1 = Task("T1", T0.AddHours(1), 60m, "SB1");
        var t2 = Task("T2", T0.AddHours(2), 40m, "SB2");
        var scheduleResult = new InitialScheduleResult
        {
            ScheduledTasks = new List<FinalTaskDraft> { t1, t2 }
        };

        var constraints = new ConstraintContext();
        constraints.CrossMaterialParentToChildren["A"] = new List<string> { "C" };
        constraints.CrossMaterialEdges[("A", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "A", ChildKey = "C", RequiredQty = 60m, ProducerAllocationSequence = 101, LagMinutes = 0m }
        };

        var shares = Shares(("T1", 101, 60m), ("T2", 102, 40m));
        var floor = T0.AddHours(2);   // 旧下界 = 等全部子件完工
        var reported = new HashSet<string>(StringComparer.Ordinal);
        PhaseFourLocalRepair.TryApplyRequiredQuantityFloor(
            new DomainSolveRequest(), scheduleResult, new List<FinalTaskDraft>(), "A", constraints,
            new Dictionary<string, decimal>(StringComparer.Ordinal), reported, ref floor);

        Assert.Equal(T0.AddHours(1), floor);   // A 只需自己的 60，可早于 B 的 40
        Assert.Empty(reported);
    }

    [Fact]
    public void 数量闸预留_零落定撤销_有落定才提交()
    {
        var global = new Dictionary<string, decimal>(StringComparer.Ordinal) { ["c1"] = 50m };
        var local = new Dictionary<string, decimal>(StringComparer.Ordinal) { ["c1"] = 100m };

        // 零落定（失败）⇒ 丢弃本地，全局保持 50（后续父件仍可消费）
        PhaseTwoInitialScheduler.CommitQuantityReservations(global, local, scale: 0m);
        Assert.Equal(50m, global["c1"]);

        // 部分落定 50% ⇒ 只计本次增量的一半：50 + (100-50)*0.5 = 75
        PhaseTwoInitialScheduler.CommitQuantityReservations(global, local, scale: 0.5m);
        Assert.Equal(75m, global["c1"]);

        // 全落定 ⇒ 合并回全局
        PhaseTwoInitialScheduler.CommitQuantityReservations(global, local, scale: 1m);
        Assert.Equal(100m, global["c1"]);

        // 无本地副本 ⇒ 不动全局
        PhaseTwoInitialScheduler.CommitQuantityReservations(global, null, scale: 1m);
        Assert.Equal(100m, global["c1"]);
    }

    [Fact]
    public void P4下界_单消费子件无份额_整批归属无歧义_按整批累计()
    {
        var t1 = Task("T1", T0.AddHours(1), 60m, "SB1");
        var t2 = Task("T2", T0.AddHours(2), 40m, "SB2");
        var scheduleResult = new InitialScheduleResult
        {
            ScheduledTasks = new List<FinalTaskDraft> { t1, t2 }
        };

        var constraints = new ConstraintContext();
        constraints.CrossMaterialParentToChildren["A"] = new List<string> { "C" };
        constraints.CrossMaterialEdges[("A", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "A", ChildKey = "C", RequiredQty = 60m, ProducerAllocationSequence = 101, LagMinutes = 0m }
        };

        var floor = T0.AddHours(2);
        var reported = new HashSet<string>(StringComparer.Ordinal);
        PhaseFourLocalRepair.TryApplyRequiredQuantityFloor(
            new DomainSolveRequest(), scheduleResult, new List<FinalTaskDraft>(), "A", constraints,
            new Dictionary<string, decimal>(StringComparer.Ordinal), reported, ref floor);

        Assert.Equal(T0.AddHours(1), floor);   // 只有 A 消费 C ⇒ 60 到达即可，不必等 40
        Assert.Empty(reported);
    }

    [Fact]
    public void P4下界_多消费子件_按顺序先到先得()
    {
        var t1 = Task("T1", T0.AddHours(1), 60m, "SB1");
        var t2 = Task("T2", T0.AddHours(2), 40m, "SB2");
        var scheduleResult = new InitialScheduleResult
        {
            ScheduledTasks = new List<FinalTaskDraft> { t1, t2 }
        };

        var constraints = new ConstraintContext();
        constraints.CrossMaterialParentToChildren["A"] = new List<string> { "C" };
        constraints.CrossMaterialEdges[("A", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "A", ChildKey = "C", RequiredQty = 60m, ProducerAllocationSequence = 101, LagMinutes = 0m }
        };
        constraints.CrossMaterialEdges[("B", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "B", ChildKey = "C", RequiredQty = 40m, ProducerAllocationSequence = 102, LagMinutes = 0m }
        };

        var floor = T0.AddHours(2);
        var reported = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var request = new DomainSolveRequest
        {
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = "A", DemandSequence = 1 },
                new() { LogicalDemandKey = "B", DemandSequence = 2 }
            }
        };
        PhaseFourLocalRepair.TryApplyRequiredQuantityFloor(
            request, scheduleResult, new List<FinalTaskDraft>(), "A", constraints,
            pending, reported, ref floor);

        Assert.Equal(T0.AddHours(1), floor);   // A 排在前 ⇒ 首批 60 即齐套
        Assert.Empty(reported);
        Assert.Equal(60m, pending["C"]);
    }

    [Fact]
    public void P4下界_前一父已消费_后一父须等第二批()
    {
        var t1 = Task("T1", T0.AddHours(1), 60m, "SB1");
        var t2 = Task("T2", T0.AddHours(2), 40m, "SB2");
        var scheduleResult = new InitialScheduleResult
        {
            ScheduledTasks = new List<FinalTaskDraft> { t1, t2 }
        };

        var constraints = new ConstraintContext();
        constraints.CrossMaterialParentToChildren["B"] = new List<string> { "C" };
        constraints.CrossMaterialEdges[("B", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "B", ChildKey = "C", RequiredQty = 60m, ProducerAllocationSequence = 102, LagMinutes = 0m }
        };
        constraints.CrossMaterialEdges[("A", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "A", ChildKey = "C", RequiredQty = 40m, ProducerAllocationSequence = 101, LagMinutes = 0m }
        };
        // A 先消费了 40（真实提交账）⇒ B 的前缀 = 40 + 60 = 100，必须等 T2 的累计 100。
        constraints.SharedSupplyConsumedQty["C"] = 40m;
        constraints.SharedSupplyCommittedByEdge[("A", "C")] = 40m;
        // v2.24 §2.1-3：四账必须同源。只写总量与逐父边、不写逐来源 ⇒ 判为账本错位并明确拒绝。
        //   A 的这 40 取自第一笔产出（SB1），按生产的 SourceId 口径 `TASK:{批键}` 记。
        constraints.SharedSupplyConsumedBySource[
            ("C", "TASK:" + K06BatchLedger.StageBatchKeyOf(t1))] = 40m;

        var floor = T0;
        var reported = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var request = new DomainSolveRequest
        {
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = "A", DemandSequence = 1 },
                new() { LogicalDemandKey = "B", DemandSequence = 2 }
            }
        };
        PhaseFourLocalRepair.TryApplyRequiredQuantityFloor(
            request, scheduleResult, new List<FinalTaskDraft>(), "B", constraints,
            pending, reported, ref floor);

        Assert.Equal(T0.AddHours(2), floor);
        Assert.Empty(reported);
        Assert.Equal(60m, pending["C"]);
    }

    [Fact]
    public void 同一物理批多道OP_数量不加倍()
    {
        // 同一 SB1 三道 OP，各带同一份额 60 —— 只能算一次 60；时点取该批最晚完工。
        var tasks = ChildTasks(
            Task("O1", T0.AddHours(1), 60m, "SB1", "OP10"),
            Task("O2", T0.AddHours(1).AddMinutes(10), 60m, "SB1", "OP20"),
            Task("O3", T0.AddHours(1).AddMinutes(20), 60m, "SB1", "OP30"));
        var shares = Shares(("O1", 101, 60m), ("O2", 101, 60m), ("O3", 101, 60m));

        Assert.True(K06RequiredQuantityPropagation.TryComputeParentFloor(
            new[] { Edge(101, 60m) }, tasks, shares, NoAmbiguity, "A", out var floor, out _));
        Assert.Equal(T0.AddHours(1).AddMinutes(20), floor);
    }
}
