using System;
using System.Collections.Generic;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **入口级**（0号位 v2.28 §二：「最小正反例……**走实际 P2/P4/P5 入口，不只测辅助函数**」）：
/// 必要 Stage 无工序时按链尾真实 LT 产出的**完成证据**，必须真正进入 **P5 台账齐套时点**，
/// 并改变 **P5 TaskDependency 硬校验**的结论 —— 不是只在辅助函数里「事件存在」。
///
/// <para>复现 PV999726 的形态：子件 `BJ_MACH` 于 11-24 完工；必要 Stage `CN_SURF` **无任何 Task**；
/// AllocationLineage 里唯一一笔是 `NEW_REQUIREMENT`（虚拟供给）@ **12-10**；父件 12-09 16:22 开工。</para>
///
/// <para>改前：`BuildTimeline` 按 `RequiredStageCode` 过滤后无 Task ⇒ 时间线只剩 12-10
/// ⇒ 齐套 12-10 ⇒ 12-09 &lt; 12-10 ⇒ 判 DEPORD 失败。</para>
///
/// <para>改后（LT = 0 且 `MatchLevel` 合法）：多出一笔 11-24 的完成证据 ⇒ 齐套 11-24 ⇒ 通过。</para>
///
/// <para>⚠ 用 LT=0 是**刻意的**：LT&gt;0 需按 WORK 窗口推进，要铺 `DepartmentWorkWindows` 日历夹具；
/// 那一步属 v2.28 §五「小域运行」范畴，本组只用零时长合法命中即可证明**机制贯通**。
/// 缺 LT（MISSING=72h）不产事件的形态由 `K06RequiredStageTimelineGapTests` 覆盖。</para>
///
/// <para>纯内存、不连库、不跑 Solve。</para>
/// </summary>
public sealed class K06ChainTailLeadTimeEntryTests
{
    private static readonly DateTime D0 = new(2026, 11, 1, 8, 0, 0);
    private static readonly DateTime ChildDone = new(2026, 11, 24, 8, 24, 0);
    private static readonly DateTime Virtual12_10 = new(2026, 12, 10, 0, 0, 0);
    private static readonly DateTime ParentStart = new(2026, 12, 9, 16, 22, 0);
    private const string Child = "C";
    private const string Parent = "P";
    private const string ChildBatch = "EB|C|001";

    private static DomainSolveRequest Request(
        string tailMatchLevel = "GLOBAL_STAGE_DEFAULT",
        decimal tailHours = 0m,
        IReadOnlyList<DepartmentWorkWindow>? workWindows = null) => new()
    {
        PlanVersionId = 1,
        DomainKey = "D",
        PlanningStart = D0,
        PlanningEnd = D0.AddDays(60),
        LogicalProductionDemands = new List<LogicalProductionDemand>
        {
            new()
            {
                LogicalDemandKey = Child, DemandKey = "DC", AllocationSequence = 7, MaterialId = 901,
                FactoryId = 1, StartStageCode = "BJ_MACH", RequiredStageCode = "CN_SURF",
                NetOutputQty = 100m, PlannedProcessQty = 100m, DemandSequence = 1,
                RequiredAvailableTime = D0.AddDays(40), QuantityAuthority = QuantityAuthorityValues.None
            },
            new()
            {
                LogicalDemandKey = Parent, DemandKey = "DP", AllocationSequence = 1, MaterialId = 902,
                FactoryId = 1, StartStageCode = "CN_ASSY", NetOutputQty = 50m,
                PlannedProcessQty = 50m, DemandSequence = 2,
                RequiredAvailableTime = D0.AddDays(40), QuantityAuthority = QuantityAuthorityValues.None
            }
        },
        AllocationLineage = new List<AllocationLineage>
        {
            // PV999726 里子件唯一一笔：需求自身生产的虚拟供给，时间 = 需求需用时间。
            new()
            {
                AllocationSequence = 7, DemandKey = "DC", MaterialId = 901,
                SupplyType = "NEW_REQUIREMENT", SupplyKey = "NR", Quantity = 100m, AvailableTime = Virtual12_10
            }
        },
        StageLeadTimes = new List<StageLeadTimeFact>
        {
            new()
            {
                MaterialId = 901, StageCode = "CN_SURF",
                LeadTimeHours = tailHours, MatchLevel = tailMatchLevel,
                // 链尾无工序段是典型 time-only 段（与 PV999726 附件一致）。
                IsLeadTimeOnly = true
            }
        },
        DepartmentWorkWindows = workWindows ?? Array.Empty<DepartmentWorkWindow>()
    };

    private static List<FinalTaskDraft> Tasks() => new()
    {
        new()
        {
            FinalDraftId = "UP", SourceDraftId = Child, MaterialId = 901,
            StageCode = "BJ_MACH", OperationCode = "J703", RouteCode = "NC", PathId = 7,
            ExecutionBatchDraftKey = ChildBatch,
            PlannedStartTime = ChildDone.AddHours(-2), PlannedEndTime = ChildDone,
            Quantity = 100m, PlannedProcessQty = 100m
        },
        new()
        {
            FinalDraftId = "DOWN", SourceDraftId = Parent, MaterialId = 902,
            StageCode = "CN_ASSY", OperationCode = "A100", RouteCode = "NC", PathId = 8,
            ExecutionBatchDraftKey = "EB|P|001",
            PlannedStartTime = ParentStart, PlannedEndTime = ParentStart.AddHours(8),
            Quantity = 50m, PlannedProcessQty = 50m
        }
    };

    private static List<FinalTaskPeggingDraft> Dependencies() => new()
    {
        new() { UpstreamFinalDraftId = "UP", DownstreamFinalDraftId = "DOWN", LagTime = 0 }
    };

    private static ConstraintContext Constraints()
    {
        var constraints = new ConstraintContext();
        constraints.CrossMaterialEdges[(Parent, Child)] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = Parent, ChildKey = Child, RequiredQty = 50m, LagMinutes = 0m }
        };

        // ── 0号位 v2.29 §2.2：纯 LT 段必须按**已选真实链**逐条可证才发事件 ──
        //   夹具给出子件的真实路径（`NC`/7，与 Task 的 RouteCode/PathId 一致）：
        //   链上只有 BJ_MACH/J703，必要 Stage `CN_SURF` **在链上无工序**（= 真 time-only 段）。
        //   缺这张图 ⇒ 证明不了必要 OP/DAG ⇒ 不产事件（负例见 `K06RequiredStageTimelineGapTests`）。
        var graph = new RoutingGraph();
        graph.Operations[OperationNodeKey.Of("BJ_MACH", "J703")] = new OperationNode
        {
            StageCode = "BJ_MACH",
            OperationCode = "J703",
            RouteCode = "NC",
            PathId = 7
        };

        var path = RoutePathKey.Of("NC", 7);
        constraints.RoutingGraphs[901] = new Dictionary<RoutePathKey, RoutingGraph>
        {
            [path] = graph
        };
        constraints.ChosenBatchRoutePaths[ChildBatch] = path;

        // 父件占的是**已排产出的那一批**（TASK 事件），不是 12-10 的虚拟供给。
        var source = "TASK:" + ChildBatch;
        constraints.SharedSupplyCommittedByEdge[(Parent, Child)] = 50m;
        constraints.SharedSupplyConsumedQty[Child] = 50m;
        constraints.SharedSupplyConsumedBySource[(Child, source)] = 50m;
        constraints.SharedSupplyCommittedByParentSource[(Parent, Child, source)] = 50m;
        return constraints;
    }

    /// <summary>
    /// 正例：链尾 LT 合法 ⇒ 齐套时点 = 前段完工（11-24），P5 依赖检查通过。
    /// 改前该用例会在 `ready` 处就取到 12-10，进而在依赖检查里报 `DEPORD`。
    /// </summary>
    [Fact]
    public void 入口级_链尾LT合法_齐套时点为前段完工_依赖检查通过()
    {
        var request = Request();
        var constraints = Constraints();
        var tasks = Tasks();

        var ready = PhaseFiveCompression.ComputeLedgerReadyTimesForTest(
            request, tasks, constraints, reportSupplyGaps: true);

        Assert.True(ready.ContainsKey((Parent, Child)), "未求出本边齐套时点");
        Assert.Equal(ChildDone, ready[(Parent, Child)]);          // 11-24，不是 12-10

        var violation = PhaseFiveCompression.CheckTaskDependenciesForTest(
            tasks, Dependencies(), ready, demandFloor: null, constraints, request);

        Assert.Null(violation);
    }

    /// <summary>
    /// 反例（同夹具，只把链尾 LT 换成 MISSING+72h）：**不得用 72h 臆造时长**。
    ///
    /// <para>v2.29 §2.1 之后本夹具的形态变了：唯一那笔「12-10」是 `NEW_REQUIREMENT` 自身生产占位，
    /// 已不再作为供给入账 ⇒ 该边**没有任何可用事件**。</para>
    ///
    /// <para>按主账 v1.47 `:141` ②「**供给时间未知 ⇒ 按原不可判/未闭合处理**」（并见 `:43`
    /// 「已知不足须局部拒绝/真实 U，**未知须不可判**」）：这里既不能臆造 11-24 的齐套，
    /// 也不能反过来判越序——**不可判**，依赖检查不得报 `DEPORD`。</para>
    /// </summary>
    [Fact]
    public void 入口级_链尾LT为MISSING_不得用72h_也不得据此判越序()
    {
        // 实测缺口行的值就是 72（`PeggingOrchestrator.cs:13416-13423`）。
        var request = Request(StageTimingNodeBuilder.MissingLevel, 72m);

        var constraints = Constraints();
        var tasks = Tasks();

        var ready = PhaseFiveCompression.ComputeLedgerReadyTimesForTest(
            request, tasks, constraints, reportSupplyGaps: true);

        // ① 不得出现「按 11-24 完成」这种由臆造 LT 得出的结论。
        Assert.False(ready.TryGetValue((Parent, Child), out var at) && at == ChildDone,
            "MISSING+72h 被当成真实 LT 用掉了");

        // ② 占位供给已剔除 ⇒ 无可用事件 ⇒ 不给确定齐套时点（不可判，不是 0、不是 12-10）。
        Assert.False(ready.ContainsKey((Parent, Child)),
            "无真实供给事件时不得给出确定齐套时点");

        // ③ 不可判 ≠ 不足：不得据此判越序。
        var violation = PhaseFiveCompression.CheckTaskDependenciesForTest(
            tasks, Dependencies(), ready, demandFloor: null, constraints, request);

        Assert.Null(violation);
    }

    /// <summary>
    /// **LT&gt;0 的真实版本（40h）**：必须按**厂级 WORK 窗口**推进
    /// （`IsLeadTimeOnly=true` ⇒ 不查部门，只认 `DepartmentId=null` 的厂级行），
    /// 且推进结果要真正进入齐套时点。
    ///
    /// <para>这是独立审查点出的覆盖缺口：此前只验了 LT=0（不需要窗口），
    /// 而 PV999726 的真实值是 **40h**，走的正是这条此前没被测过的路径。</para>
    ///
    /// <para>夹具窗口：11-24～11-28 每天 08:00–17:00（厂级行，FactoryId=2 = CN）。
    /// 从 11-24 08:24 起算 40 工作小时 ⇒ 11-24 计 8h36m、11-25/26/27 各 9h（累计 35h36m）
    /// ⇒ 11-28 再取 4h24m ⇒ **11-28 12:24**。</para>
    /// </summary>
    [Fact]
    public void 入口级_链尾LT40h_按厂级WORK窗口推进()
    {
        var windows = new List<DepartmentWorkWindow>();
        for (var d = 24; d <= 28; d++)
        {
            windows.Add(new DepartmentWorkWindow
            {
                FactoryId = 2,          // CN 厂
                DepartmentId = null,    // 厂级行：time-only 段只认这个
                Start = new DateTime(2026, 11, d, 8, 0, 0),
                End = new DateTime(2026, 11, d, 17, 0, 0)
            });
        }

        var request = Request("GLOBAL_STAGE_DEFAULT", 40m, windows);
        var constraints = Constraints();
        // 厂只能来自权威映射（无回退）：CN_SURF 在 CN 厂（2）。
        constraints.StageFactoryIdByDemandStage[Child] = new Dictionary<string, int>
        {
            ["CN_SURF"] = 2
        };
        var tasks = Tasks();

        var ready = PhaseFiveCompression.ComputeLedgerReadyTimesForTest(
            request, tasks, constraints, reportSupplyGaps: true);

        Assert.True(ready.ContainsKey((Parent, Child)), "LT=40h 未求出齐套时点（窗口推进失败？）");
        Assert.Equal(new DateTime(2026, 11, 28, 12, 24, 0), ready[(Parent, Child)]);
    }
}
