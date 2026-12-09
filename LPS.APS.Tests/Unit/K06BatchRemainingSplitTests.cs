using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **P4 完成判据 = 真实执行身份**（0号位 v2.24 §4.1 + v2.29 §2.2 合并口径）。
///
/// <para>两条冻结裁决把「拿一个数字去算」的两种做法都堵死了：</para>
/// <list type="bullet">
///   <item>v2.24 §4.1：「同 OP 的**合法分片必须相加，不能取最大**」——
///         合法 4+6 取 max=6 ⇒ 把做完 10 说成 6 ⇒ 重复修 4；</item>
///   <item>v2.29 §2.2：「P4 `BatchRemainingQty` 仍**裸 sum** 后封顶，重复 4+4/计划 10 会**虚报 8**……
///         统一必要完成判据」「**不得仅按 max/min/sum 或时段判断**」「**缺证据诚实不可判，不猜**」。</item>
/// </list>
///
/// <para>⇒ 同 OP 多笔且**没有独立生产身份证据**时，唯一诚实出口是 <c>Undecidable</c>：
/// 不取 max（重复生产）、不取 sum（少生产），保留既有 Task、不生成修复单元。
/// 判据与供给时间线**同一份实现**：<see cref="SharedSupplyLedger.TrySumIndependentPieces"/>。</para>
///
/// <para>⚠ 为什么不测「状态之外只看有没有修复单元」：`Complete` 与 `Undecidable` **都不产单元**，
/// 只看单元数会假通过 ⇒ 本组用 `BatchRemainingQtyForTest` 直接断言状态。</para>
///
/// <para>纯内存、不连库、不跑求解器。</para>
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

    /// <summary>
    /// 同批同 OP 的一片。默认**不带** Stage 执行批键 —— 这正是生产里 Phase2 的常见形态
    /// （`SEB|{EB}|{StageCode}` 由 (物理批, Stage) 决定，同 Stage 的两片**必然同键**）。
    /// </summary>
    private static FinalTaskDraft Task(
        string id,
        decimal qty,
        string? executionBatchKey = null,
        string? stageExecutionBatchKey = null) => new()
    {
        FinalDraftId = id,
        SourceDraftId = DemandKey,
        MaterialId = 900,
        StageCode = "S1",
        OperationCode = "OP1",
        RouteCode = "R",
        PathId = 1,
        ExecutionBatchDraftKey = executionBatchKey ?? BatchKey,
        StageExecutionBatchDraftKey = stageExecutionBatchKey,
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

    /// <summary>
    /// 在 <see cref="Constraints"/> 基础上补**可解析的路由图**（含唯一必要 OP `S1/OP1`）。
    ///
    /// <para>0号位 v1.47 §4.1（2026-12-09）：图缺失一律判「不可判」、不产生修复单元；
    /// 要验证「同 OP 分片怎么判」，必须先让图为可解析 —— 否则断言会被「无图 ⇒ 不可判」掩盖。</para>
    /// </summary>
    private static ConstraintContext ConstraintsWithGraph()
    {
        var constraints = Constraints();

        var graph = new RoutingGraph();
        graph.Operations[OperationNodeKey.Of("S1", "OP1")] = new OperationNode
        {
            StageCode = "S1",
            OperationCode = "OP1"
        };

        var path = RoutePathKey.Of("R", 1);
        constraints.RoutingGraphs[900] = new Dictionary<RoutePathKey, RoutingGraph>
        {
            [path] = graph
        };
        constraints.ChosenBatchRoutePaths[BatchKey] = path;
        return constraints;
    }

    private static (PhaseFourLocalRepair.BatchCompletion State, decimal Remaining) Judge(
        params FinalTaskDraft[] tasks)
        => PhaseFourLocalRepair.BatchRemainingQtyForTest(
            Demand(), ConstraintsWithGraph(), BatchKey, 10m, tasks);

    /// <summary>
    /// 合法分片 4+6（v2.24 §4.1 的正例）：**无身份证据 ⇒ 不可判**，不得取 max 当成「只做了 6」去重复修 4。
    /// </summary>
    [Fact]
    public void 同OP合法分片4加6_无身份证据_判不可判不修()
    {
        var (state, _) = Judge(Task("T1", 4m), Task("T2", 6m));
        Assert.Equal(PhaseFourLocalRepair.BatchCompletion.Undecidable, state);

        var units = PhaseFourLocalRepair.ExpandRepairUnitsForTest(
            Demand(), Schedule(Task("T1", 4m), Task("T2", 6m)), ConstraintsWithGraph());
        Assert.Empty(units);   // 保留合法事实，不重复生产
    }

    /// <summary>
    /// 重复登记 4+4（v2.29 §2.2 的反例）：**不得裸 sum 虚报 8**（会判「还差 2」去少修 4），
    /// 也不得取 max 冒充「只做了 4」。⇒ 不可判、不修。
    /// </summary>
    [Fact]
    public void 同OP重复登记4加4_不得虚报8_判不可判不修()
    {
        var (state, _) = Judge(Task("T1", 4m), Task("T2", 4m));
        Assert.Equal(PhaseFourLocalRepair.BatchCompletion.Undecidable, state);

        var units = PhaseFourLocalRepair.ExpandRepairUnitsForTest(
            Demand(), Schedule(Task("T1", 4m), Task("T2", 4m)), ConstraintsWithGraph());
        Assert.Empty(units);
    }

    /// <summary>分片之和超过计划量（8+8/计划 10）：同样不可证 ⇒ 不可判，不能靠「封顶到 10」假判完成。</summary>
    [Fact]
    public void 同OP分片8加8_不得按sum封顶假判完成()
    {
        var (state, _) = Judge(Task("T1", 8m), Task("T2", 8m));
        Assert.Equal(PhaseFourLocalRepair.BatchCompletion.Undecidable, state);

        Assert.Empty(PhaseFourLocalRepair.ExpandRepairUnitsForTest(
            Demand(), Schedule(Task("T1", 8m), Task("T2", 8m)), ConstraintsWithGraph()));
    }

    /// <summary>
    /// 单条 4：**没有歧义**（一条记录不可能是自己的重复）⇒ 可证剩余 6，修 6（不是整批 10）。
    /// 这是唯一还能给出确定剩余量的多义边界之外的情形。
    /// </summary>
    [Fact]
    public void 同OP只落单条4_剩余量必须是6()
    {
        var (state, remaining) = Judge(Task("T1", 4m));
        Assert.Equal(PhaseFourLocalRepair.BatchCompletion.Remaining, state);
        Assert.Equal(6m, remaining);

        var unit = Assert.Single(PhaseFourLocalRepair.ExpandRepairUnitsForTest(
            Demand(), Schedule(Task("T1", 4m)), ConstraintsWithGraph()));

        Assert.Equal(BatchKey, unit.BatchKey);
        Assert.Equal(6m, unit.Demand.NetOutputQty);
    }

    /// <summary>单条满量 10 ⇒ 判完整（证明本判据没有把一切都判成不可判）。</summary>
    [Fact]
    public void 同OP单条满量_判完整()
    {
        var (state, remaining) = Judge(Task("T1", 10m));
        Assert.Equal(PhaseFourLocalRepair.BatchCompletion.Complete, state);
        Assert.Equal(0m, remaining);
    }

    /// <summary>
    /// **共享判据本身**：不同物理批 ⇒ 可证独立、累加；同批但 Stage 执行批互不相同且非空 ⇒ 可证独立、累加；
    /// 同批且 Stage 批键缺失/重复 ⇒ 不可证。
    /// </summary>
    [Fact]
    public void 共享判据_按真实执行身份判独立()
    {
        // ① 不同物理批 = 独立生产。
        Assert.True(SharedSupplyLedger.TrySumIndependentPieces(
            new[] { Task("A", 4m, executionBatchKey: "EB|D1|001"), Task("B", 6m, executionBatchKey: "EB|D1|002") },
            out var acrossBatches));
        Assert.Equal(10m, acrossBatches);

        // ② 同物理批 + 不同且非空的 Stage 执行批 = 独立 MES 执行批。
        Assert.True(SharedSupplyLedger.TrySumIndependentPieces(
            new[]
            {
                Task("A", 4m, stageExecutionBatchKey: "SEB|EB|S1#a"),
                Task("B", 6m, stageExecutionBatchKey: "SEB|EB|S1#b")
            },
            out var acrossStageBatches));
        Assert.Equal(10m, acrossStageBatches);

        // ③ 同物理批 + Stage 批键缺失/重复 ⇒ 不可证。
        Assert.False(SharedSupplyLedger.TrySumIndependentPieces(
            new[] { Task("A", 4m), Task("B", 6m) }, out _));
        Assert.False(SharedSupplyLedger.TrySumIndependentPieces(
            new[]
            {
                Task("A", 4m, stageExecutionBatchKey: "SEB|EB|S1"),
                Task("B", 6m, stageExecutionBatchKey: "SEB|EB|S1")
            },
            out _));
    }

    /// <summary>
    /// **0号位 v1.47 §4.1（2026-12-09）：路由图缺失 ⇒ 不可判，不得盲目修整批。**
    ///
    /// <para>原文：「无图仅已出现 OP 分组取最小，**无法知道未出现的必要 OP，仍可能直接判 complete**」
    /// 「图缺失不可证明完整也不能盲修整批造成重复；**局部不可判、保留合法事实**」。</para>
    /// </summary>
    [Fact]
    public void 无路由图_不盲目修整批()
    {
        var units = PhaseFourLocalRepair.ExpandRepairUnitsForTest(
            Demand(), Schedule(Task("T1", 4m)), Constraints());   // 无 RoutingGraphs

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
        var constraints = ConstraintsWithGraph();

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
