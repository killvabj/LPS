using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **DEPORD 失败必须自带台账明细**（2026-12-08，PV999726 的教训）。
///
/// <para>现场：一条下述报文，台账明细一个字都没有 ——</para>
/// <code>
/// downStart=2026-12-09 16:22:21 … upEnd=2026-11-24 08:24:01 …
/// </code>
/// <para>排查只能靠推：供给有哪几笔？别的父件占了多少？<c>required</c> 取的是本父件的量
/// 还是整条边的量？这三件都决定结论，却都不在报文里。本组用例钉住：**失败串必须带上它们**。</para>
///
/// <para>纯内存，不连库、不跑求解器。</para>
/// </summary>
public sealed class K06DepordLedgerDiagnosticTests
{
    private static readonly DateTime UpEnd = new(2026, 11, 24, 8, 24, 1);
    private static readonly DateTime DownStart = new(2026, 12, 9, 16, 22, 21);
    private static readonly DateTime LateSupply = new(2026, 12, 10, 9, 0, 0);

    private const string ParentKey = "999726_7102";
    private const string ChildKey = "999726_7108";
    private const string TaskSource = "TASK:EB/999726_7108/001";

    /// <summary>上游 = 子件自身工序（11-24 完工），下游 = 父件装配（12-09 开工）。</summary>
    private static List<FinalTaskDraft> Tasks() => new()
    {
        new()
        {
            FinalDraftId = "UP", SourceDraftId = ChildKey, MaterialId = 1,
            StageCode = "BJ_MACH", OperationCode = "J703", RouteCode = "NC", PathId = 7,
            ExecutionBatchDraftKey = "EB|999726_7108|001",
            PlannedStartTime = UpEnd.AddHours(-2), PlannedEndTime = UpEnd, Quantity = 15m
        },
        new()
        {
            FinalDraftId = "DOWN", SourceDraftId = ParentKey, MaterialId = 2,
            StageCode = "CN_ASSY", OperationCode = "M102", RouteCode = "ASSY", PathId = 1,
            ExecutionBatchDraftKey = "EB|999726_7102|001",
            PlannedStartTime = DownStart, PlannedEndTime = DownStart.AddHours(1), Quantity = 20m
        }
    };

    /// <summary>
    /// 0号位 v2.29 §2.2：非 fallback 路径要核「必要 Stage 的每道 OP」，必须先有**已选真实链**。
    /// 夹具补子件路径图（`NC`/7，BJ_MACH/J703，与 Task 一致）；缺图 ⇒ 不产 TASK 事件 ⇒ 报文口径失真。
    /// </summary>
    private static void AddChildGraph(ConstraintContext constraints)
    {
        var graph = new RoutingGraph();
        graph.Operations[OperationNodeKey.Of("BJ_MACH", "J703")] = new OperationNode
        {
            StageCode = "BJ_MACH",
            OperationCode = "J703",
            RouteCode = "NC",
            PathId = 7
        };

        var path = RoutePathKey.Of("NC", 7);
        constraints.RoutingGraphs[1] = new Dictionary<RoutePathKey, RoutingGraph> { [path] = graph };
        constraints.ChosenBatchRoutePaths["EB|999726_7108|001"] = path;
    }

    private static List<FinalTaskPeggingDraft> Deps() => new()
    {
        new()
        {
            UpstreamFinalDraftId = "UP",
            DownstreamFinalDraftId = "DOWN",
            UpstreamMaterialId = 1,
            DownstreamMaterialId = 2,
            Quantity = 20m,
            UOM = string.Empty,
            InheritedPriority = 0,
            DependencyType = "ES",
            LagTime = 0m
        }
    };

    /// <summary>子件供给=「11-24 产出 15」+「12-10 到货 100」；父件要从两笔里凑 20。</summary>
    private static DomainSolveRequest Request() => new()
    {
        PlanningStart = new DateTime(2026, 11, 1),
        PlanningEnd = new DateTime(2027, 1, 31),
        LogicalProductionDemands = new List<LogicalProductionDemand>
        {
            // 0号位 v2.29 §2.2：非 fallback 路径要核「必要 Stage 的每道 OP」⇒ 需可解析的已选真实链
            //   （见 `AddChildGraph`）；MaterialId 必须与 RoutingGraphs 的键一致。
            new() { LogicalDemandKey = ChildKey, DemandKey = "D7108", RequiredStageCode = "BJ_MACH", MaterialId = 1 },
            new() { LogicalDemandKey = ParentKey, DemandKey = "D7102" }
        },
        AllocationLineage = new List<AllocationLineage>
        {
            new()
            {
                AllocationSequence = 1,
                DemandKey = "D7108",
                MaterialId = 1,
                SupplyType = "PURCHASE",
                Quantity = 100m,
                AvailableTime = LateSupply
            }
        }
    };

    /// <summary>
    /// 父件份额被**拆成两笔**、最后一笔落在 12-10 ⇒ 齐套时点被推到 12-10。
    /// 失败串必须把「哪两笔、各多少、别的父件占了多少、最终 reached 是多少」全部写出来。
    /// </summary>
    [Fact]
    public void 失败串必须带台账明细_事件与份额与required()
    {
        var constraints = new ConstraintContext();
        AddChildGraph(constraints);   // v2.29 §2.2：必须能解析已选真实链，否则不产 TASK 事件
        constraints.CrossMaterialEdges[(ParentKey, ChildKey)] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = ParentKey, ChildKey = ChildKey, RequiredQty = 40m, LagMinutes = 0m }
        };
        constraints.SharedSupplyCommittedByEdge[(ParentKey, ChildKey)] = 20m;
        constraints.SharedSupplyConsumedQty[ChildKey] = 20m;
        constraints.SharedSupplyCommittedByParentSource[(ParentKey, ChildKey, TaskSource)] = 15m;
        constraints.SharedSupplyCommittedByParentSource[(ParentKey, ChildKey, "LINEAGE:1")] = 5m;

        var ledger = new Dictionary<(string Parent, string Child), DateTime>
        {
            [(ParentKey, ChildKey)] = LateSupply
        };

        var msg = PhaseFiveCompression.CheckTaskDependenciesForTest(
            Tasks(), Deps(), ledger, demandFloor: null, constraints, Request());

        Assert.NotNull(msg);
        Assert.Contains("DEPORD|", msg!, StringComparison.Ordinal);

        // ① 边与身份
        Assert.Contains($"|LGR{{parent={ParentKey},child={ChildKey},edges=1", msg!, StringComparison.Ordinal);
        Assert.Contains("req=40", msg!, StringComparison.Ordinal);
        Assert.Contains("committedEdge=20", msg!, StringComparison.Ordinal);
        // v2.29 §2.4：拿不到合法已落份额时，必要量 = **整条边 40**；
        //   台账已提交量 20 不得再把它调小（旧实现正是按 20 判）。
        Assert.Contains("required=40", msg!, StringComparison.Ordinal);
        Assert.Contains("reqBasis=EDGE", msg!, StringComparison.Ordinal);
        Assert.Contains("hadPair=1", msg!, StringComparison.Ordinal);

        // ② 齐套时点：必须在报文里给出（这正是原来缺的那一句）
        Assert.Contains("reached=2026-12-10 09:00:00", msg!, StringComparison.Ordinal);

        // ③ 本父件两笔份额都在（决定「最后一笔落在哪个事件」）
        Assert.Contains(TaskSource + ":15", msg!, StringComparison.Ordinal);
        Assert.Contains("LINEAGE:1:5", msg!, StringComparison.Ordinal);

        // ④ 供给事件与可用量两段都要有
        Assert.Contains("|LGR{ev=", msg!, StringComparison.Ordinal);
        Assert.Contains("|LGR{av=", msg!, StringComparison.Ordinal);
        Assert.Contains("2026-12-10 09:00:00@LINEAGE:1:100", msg!, StringComparison.Ordinal);

        // ⑤ 分列结构不被破坏：台账段共 5 段（主段 + mine / others / ev / av）
        var lgrSegments = msg!.Split('|').Where(seg => seg.StartsWith("LGR{", StringComparison.Ordinal)).ToArray();
        Assert.Equal(5, lgrSegments.Length);
    }

    /// <summary>
    /// **审查 2026-12-09 LOW：报文必须区分「池口径」与「本父足迹」**。
    ///
    /// <para>池子 100（够 40），但本父只占 20 ⇒ **判定口径是「不可达成」**（`reachedOwn=null`），
    /// 而池口径 `reached` 仍会给出一个时点。旧报文只有 `reached`，读的人会以为「供给够、
    /// 为何还失败」，排查方向被引偏。</para>
    /// </summary>
    [Fact]
    public void 报文必须分开给出池口径与本父足迹()
    {
        var constraints = new ConstraintContext();
        AddChildGraph(constraints);   // v2.29 §2.2：必须能解析已选真实链，否则不产 TASK 事件
        constraints.CrossMaterialEdges[(ParentKey, ChildKey)] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = ParentKey, ChildKey = ChildKey, RequiredQty = 40m, LagMinutes = 0m }
        };
        constraints.SharedSupplyCommittedByEdge[(ParentKey, ChildKey)] = 40m;   // 台账记满
        constraints.SharedSupplyConsumedQty[ChildKey] = 40m;
        // 但本父件实际只占 15 + 5 = 20 ⇒ 足迹不足 40（账本漏扣）。
        // ⚠ 这里必须用**时间线真实的 SourceId**（`"TASK:" + ExecutionBatchDraftKey`，竖线），
        //   夹具常量 `TaskSource` 是斜杠形式（历史写法，与 BuildTimeline 不一致）——
        //   本用例要过「来源仍在时间线上」的校验，用斜杠会被判 UNRESOLVED 而非「足迹不足」。
        const string RealTaskSource = "TASK:EB|999726_7108|001";
        constraints.SharedSupplyCommittedByParentSource[(ParentKey, ChildKey, RealTaskSource)] = 15m;
        constraints.SharedSupplyCommittedByParentSource[(ParentKey, ChildKey, "LINEAGE:1")] = 5m;

        var ledger = new Dictionary<(string Parent, string Child), DateTime>
        {
            [(ParentKey, ChildKey)] = LateSupply
        };

        var msg = PhaseFiveCompression.CheckTaskDependenciesForTest(
            Tasks(), Deps(), ledger, demandFloor: null, constraints, Request());

        Assert.NotNull(msg);
        Assert.Contains("ownTotal=20", msg!, StringComparison.Ordinal);
        Assert.Contains("reachedOwn=null", msg!, StringComparison.Ordinal);
        // 池口径仍有值 ⇒ 两个口径必须分开呈现，不能只给一个
        Assert.Contains("reached=2026-12-10 09:00:00", msg!, StringComparison.Ordinal);
    }

    /// <summary>
    /// **已提交量为 0 ⇒ required 被放大成整条边**（`SharedSupplyLedger.RequiredQtyForEdge`）。
    /// 这条口径会直接把齐套时点推到更后面的供给事件上，所以必须在报文里一眼看得见。
    /// </summary>
    [Fact]
    public void 提交量为0时_required按整条边_报文必须如实写出()
    {
        var constraints = new ConstraintContext();
        AddChildGraph(constraints);   // v2.29 §2.2：必须能解析已选真实链，否则不产 TASK 事件
        constraints.CrossMaterialEdges[(ParentKey, ChildKey)] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = ParentKey, ChildKey = ChildKey, RequiredQty = 40m, LagMinutes = 0m }
        };
        // 一笔都没提交，但任务确实排了 —— 正是 P5 会把全边量拿去卡的情形。
        constraints.SharedSupplyConsumedQty[ChildKey] = 0m;

        var ledger = new Dictionary<(string Parent, string Child), DateTime>
        {
            [(ParentKey, ChildKey)] = LateSupply
        };

        var msg = PhaseFiveCompression.CheckTaskDependenciesForTest(
            Tasks(), Deps(), ledger, demandFloor: null, constraints, Request());

        Assert.NotNull(msg);
        Assert.Contains("committedEdge=0", msg!, StringComparison.Ordinal);
        Assert.Contains("required=40", msg!, StringComparison.Ordinal);
        Assert.Contains("mine=-", msg!, StringComparison.Ordinal);
    }

    /// <summary>不传 constraints/request ⇒ 报文与改前逐字一致（零回归，快照重放走这条）。</summary>
    [Fact]
    public void 不传台账上下文_报文里不得出现LGR段()
    {
        var ledger = new Dictionary<(string Parent, string Child), DateTime>
        {
            [(ParentKey, ChildKey)] = LateSupply
        };

        var msg = PhaseFiveCompression.CheckTaskDependenciesForTest(Tasks(), Deps(), ledger);

        Assert.NotNull(msg);
        Assert.DoesNotContain("|LGR{", msg!, StringComparison.Ordinal);
    }

    /// <summary>
    /// 本边**实际必要量**（0号位 v2.24 §2.2 / v2.29 §2.4）：
    /// 有 landed ⇒ 按它（边需求封顶）；**没有 landed ⇒ 整条边**。
    ///
    /// <para>⚠ 旧式 `edgeCommitted>0 &amp;&amp; edgeCommitted&lt;RequiredQty ? edgeCommitted : RequiredQty`
    /// 在「账上记 20、实落 50」时只按 20 判 —— 正是 v2.29 §2.4 点名要核的「未取得 landed 的回退」。
    /// 台账已提交量**不得**再调小 required。</para>
    /// </summary>
    [Theory]
    [InlineData(40, 0, 40)]     // 无 landed ⇒ 整条边（旧实现会因 committed=20 只按 20 判 → 已纠正）
    [InlineData(40, 20, 20)]    // 有 landed 20 ⇒ 只按 20 判
    [InlineData(40, 60, 40)]    // landed 超过整条边 ⇒ 封顶到整条边
    [InlineData(0, 0, 0)]       // 边需求 0 ⇒ 0
    public void 实际必要量_有landed按它_否则整条边(decimal edgeRequired, decimal landed, decimal expected)
    {
        Assert.Equal(expected, SharedSupplyLedger.RequiredQtyForEdge(edgeRequired, landed));
    }
}
