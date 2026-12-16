using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **2026-12-16 RES-1 消费侧固定例（1号位 自建，不改他人测试）——直接驱动生产函数。**
///
/// <para>v1.9 §3 RES-1 点名：「显式 UNCONSTRAINED 保留加工时间、不占资源，WAIT_ONLY 保留固定等待、
/// 不乘件数，FINITE_RESOURCE 缺设备及人工槽仍 U；**模式缺失/非法不自动降为无限产能**；
/// C 试其他合法完整路径，A/B 固定路径保护」。</para>
///
/// <para>**既有覆盖（复用，不重造）**：三态语义与端到端产出由
/// `OperationPlanningModeContractTests` / `PhaseTwoOperationPlanningModeTests`（53 例）钉死；
/// 人工槽按 (部门, OperationName) 展开由 2号位 r15082 `Res1ManualSlotExpansionTests`（7 例）钉死；
/// 治理侧值域由 `RoutingOperationPlanningModeTests` 钉死。</para>
///
/// <para>**本类只补消费侧判别器 `PhaseOneConstraintBuilder.ValidateOperationPlanningModes`
/// 未被显式覆盖的缺口**：越域模式的处置级别（Error）与缺资格（Warning）**分列**、
/// 越域不得被当成「合法非资源」而放行、越域 Path 排除后不再重复登记缺项、
/// 同物料多 Path 只排除越域那条、五元组键含部门不串资格。</para>
///
/// <para>纯内存夹具，不连库、不跑批、不落盘。</para>
/// </summary>
public sealed class K06Res1PlanningModeConsumeTests
{
    private const int Mat = 753972;
    private const int Dept = 893;
    private const string Route = "DEFAULT";
    private const int Path = 1;
    private const string Stage = "BJ_SURF";
    private const string Op = "J102";

    private static OperationNode Node(string mode, int dept = Dept, string op = Op, int path = Path)
        => new()
        {
            OperationCode = op, OperationName = op, StageCode = Stage,
            OperationPlanningMode = mode, RouteCode = Route, PathId = path,
            ProductionDepartmentId = dept, StandardDuration = 60m
        };

    private static EligibilityLookupKey Key(int dept = Dept, string op = Op, int path = Path)
        => new(Mat, dept, Route, path, op);

    /// <summary>建一个只含单工序的候选 Path 图。</summary>
    private static ConstraintContext Ctx(string mode, int dept = Dept, string op = Op, int path = Path)
    {
        var c = new ConstraintContext();
        var graph = new RoutingGraph();
        graph.Operations[new OperationNodeKey(Stage, op)] = Node(mode, dept, op, path);
        c.RoutingGraphs[Mat] = new Dictionary<RoutePathKey, RoutingGraph> { [new RoutePathKey(Route, path)] = graph };
        return c;
    }

    /// <summary>
    /// ⚠ 必须带**该物料的逻辑需求**：两个登记函数都按 `request.LogicalProductionDemands`
    /// 逐需求留痕（追溯键 = LogicalDemandKey，与 Phase2/3 同键域）。
    /// 无需求 ⇒ 一条痕都不留（夹具前一版就栽在这，不是代码缺陷）。
    /// </summary>
    private static DomainSolveRequest Req() => new()
    {
        PlanningStart = new DateTime(2027, 1, 11, 8, 0, 0),
        LogicalProductionDemands = new List<LogicalProductionDemand>
        {
            new() { LogicalDemandKey = "D1", MaterialId = Mat, FactoryId = 3, NetOutputQty = 10m }
        }
    };

    private static RoutingGraph GraphOf(ConstraintContext c, int path = Path)
        => c.RoutingGraphs[Mat][new RoutePathKey(Route, path)];

    // ══════════════════════════════════════════════════════════
    // ① 模式缺失 / 非法 —— **不得自动降为无限产能**
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **RES-1 核心**：越域模式（含 null / 空 / 空白 / 小写 / 未知值）⇒ 该候选 Path **整条排除**
    /// ＋ **Error** 级输入契约 Issue。**不得**被当成「合法非资源工序」放行
    /// （那会让缺资格的工序产出 ResourceId=null 的 Task，凭空抬高成功率）。
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("unconstrained")]      // 小写：Ordinal 比较不命中
    [InlineData("FINITE")]
    [InlineData("MANUAL")]
    [InlineData("EXPEDITE")]
    [InlineData("UNKNOWN")]
    public void 越域模式_Path整条排除_登记Error级而非当成非资源放行(string? mode)
    {
        var c = Ctx(mode!);
        PhaseOneConstraintBuilder.ValidateOperationPlanningModes(Req(), c);

        Assert.True(GraphOf(c).IsOperationPlanningModeInvalid);
        Assert.Contains(c.TraceNotes, n =>
            n.ReasonCode == PhaseOneConstraintBuilder.TraceOperationPlanningModeOutOfDomain
            && n.Level == "Error");
        // 越域 ≠ 缺资格：不得降级成 Warning 的候选缺口码
        Assert.DoesNotContain(c.TraceNotes, n =>
            n.ReasonCode == PhaseOneConstraintBuilder.TraceResourceCandidateAbsent);
    }

    /// <summary>
    /// **建图侧收敛口径**：`RoutingOperation.OperationPlanningMode` 为 null 时，
    /// 节点取 `?? "FINITE_RESOURCE"`（`:1379`）⇒ **缺失按占资源处理**，绝不变成 UNCONSTRAINED。
    /// 本例钉住节点默认值与该口径一致（默认值即 FINITE_RESOURCE）。
    /// </summary>
    [Fact]
    public void 节点默认模式为FINITE_RESOURCE_缺失不降为无限产能()
    {
        Assert.Equal("FINITE_RESOURCE", new OperationNode().OperationPlanningMode);

        // 默认节点（未显式给模式）＋ 无资格 ⇒ 走**缺资格**登记，而不是「合法非资源」静默放行
        var c = new ConstraintContext();
        var g = new RoutingGraph();
        g.Operations[new OperationNodeKey(Stage, Op)] = new OperationNode
        {
            OperationCode = Op, StageCode = Stage, RouteCode = Route, PathId = Path, ProductionDepartmentId = Dept
        };
        c.RoutingGraphs[Mat] = new Dictionary<RoutePathKey, RoutingGraph> { [new RoutePathKey(Route, Path)] = g };

        PhaseOneConstraintBuilder.ValidateOperationPlanningModes(Req(), c);

        Assert.False(GraphOf(c).IsOperationPlanningModeInvalid);   // 合法模式，不排除 Path
        Assert.Contains(c.TraceNotes, n =>
            n.ReasonCode == PhaseOneConstraintBuilder.TraceResourceCandidateAbsent && n.Level == "Warning");
    }

    // ══════════════════════════════════════════════════════════
    // ② 合法非资源模式 —— 无资格属合法，不得登记缺口
    // ══════════════════════════════════════════════════════════

    [Theory]
    [InlineData("UNCONSTRAINED")]
    [InlineData("WAIT_ONLY")]
    public void 合法非资源模式_无资格属合法_不排除不登记缺口(string mode)
    {
        var c = Ctx(mode);
        PhaseOneConstraintBuilder.ValidateOperationPlanningModes(Req(), c);

        Assert.False(GraphOf(c).IsOperationPlanningModeInvalid);
        Assert.DoesNotContain(c.TraceNotes, n =>
            n.ReasonCode == PhaseOneConstraintBuilder.TraceResourceCandidateAbsent);
        Assert.DoesNotContain(c.TraceNotes, n =>
            n.ReasonCode == PhaseOneConstraintBuilder.TraceOperationPlanningModeOutOfDomain);
    }

    // ══════════════════════════════════════════════════════════
    // ③ FINITE_RESOURCE 缺项 —— Warning，且**不排除 Path**
    // ══════════════════════════════════════════════════════════

    /// <summary>缺资格行 ⇒ **Warning** 级候选缺口（业务不可行），Path 不排除、不升整域失败。</summary>
    [Fact]
    public void FINITE_RESOURCE_无资格行_Warning缺口但不排除Path()
    {
        var c = Ctx("FINITE_RESOURCE");
        PhaseOneConstraintBuilder.ValidateOperationPlanningModes(Req(), c);

        Assert.False(GraphOf(c).IsOperationPlanningModeInvalid);
        Assert.Contains(c.TraceNotes, n =>
            n.ReasonCode == PhaseOneConstraintBuilder.TraceResourceCandidateAbsent && n.Level == "Warning");
        Assert.DoesNotContain(c.TraceNotes, n =>
            n.ReasonCode == PhaseOneConstraintBuilder.TraceOperationPlanningModeOutOfDomain);
    }

    /// <summary>资格集合为空（有键无行）与无键同口径 ⇒ Warning 缺口。</summary>
    [Fact]
    public void FINITE_RESOURCE_资格集合为空_同口径登记缺口()
    {
        var c = Ctx("FINITE_RESOURCE");
        c.OperationResourceEligibility[Key()] = new List<int>();

        PhaseOneConstraintBuilder.ValidateOperationPlanningModes(Req(), c);

        Assert.Contains(c.TraceNotes, n =>
            n.ReasonCode == PhaseOneConstraintBuilder.TraceResourceCandidateAbsent);
    }

    /// <summary>
    /// **R2-F2 同 ID 交集**：有资格行、也有产能系数，但**不是同一个资源 Id** ⇒ 仍登记缺口
    /// （不得「两边各自非空」就放行）。
    /// </summary>
    [Fact]
    public void 资格与产能系数不同ID_仍登记缺口()
    {
        var c = Ctx("FINITE_RESOURCE");
        c.OperationResourceEligibility[Key()] = new List<int> { 101 };
        c.ResourceCapacityFactors[Key()] = new Dictionary<int, decimal> { [202] = 1.0m };

        PhaseOneConstraintBuilder.ValidateOperationPlanningModes(Req(), c);

        Assert.Contains(c.TraceNotes, n =>
            n.ReasonCode == PhaseOneConstraintBuilder.TraceResourceCandidateAbsent);
    }

    /// <summary>同 ID 但系数 ≤ 0 ⇒ 仍登记缺口（零/负系数不是合法产能）。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void 同ID但系数非正_仍登记缺口(int factor)
    {
        var c = Ctx("FINITE_RESOURCE");
        c.OperationResourceEligibility[Key()] = new List<int> { 101 };
        c.ResourceCapacityFactors[Key()] = new Dictionary<int, decimal> { [101] = factor };

        PhaseOneConstraintBuilder.ValidateOperationPlanningModes(Req(), c);

        Assert.Contains(c.TraceNotes, n =>
            n.ReasonCode == PhaseOneConstraintBuilder.TraceResourceCandidateAbsent);
    }

    /// <summary>**完整合法**：资格 + 同 ID 正系数 ⇒ 无任何缺口/越域登记（不得误杀合法输入）。</summary>
    [Fact]
    public void 资格与同ID正系数齐备_无任何登记()
    {
        var c = Ctx("FINITE_RESOURCE");
        c.OperationResourceEligibility[Key()] = new List<int> { 101 };
        c.ResourceCapacityFactors[Key()] = new Dictionary<int, decimal> { [101] = 1.0m };

        PhaseOneConstraintBuilder.ValidateOperationPlanningModes(Req(), c);

        Assert.False(GraphOf(c).IsOperationPlanningModeInvalid);
        Assert.DoesNotContain(c.TraceNotes, n =>
            n.ReasonCode == PhaseOneConstraintBuilder.TraceResourceCandidateAbsent);
        Assert.DoesNotContain(c.TraceNotes, n =>
            n.ReasonCode == PhaseOneConstraintBuilder.TraceOperationPlanningModeOutOfDomain);
    }

    // ══════════════════════════════════════════════════════════
    // ④ 损害面定位 —— 只排除越域那条 Path，不牵连其余
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **C 试其他合法完整路径**：同物料两条 Path，一条越域一条完整合法 ⇒
    /// 只排除越域那条，合法那条**不被标记、不登记缺口**。
    /// </summary>
    [Fact]
    public void 同物料两Path一越域一合法_只排除越域那条()
    {
        var c = Ctx("MANUAL", path: 1);
        var legal = new RoutingGraph();
        legal.Operations[new OperationNodeKey(Stage, Op)] = Node("FINITE_RESOURCE", path: 2);
        c.RoutingGraphs[Mat][new RoutePathKey(Route, 2)] = legal;
        c.OperationResourceEligibility[Key(path: 2)] = new List<int> { 101 };
        c.ResourceCapacityFactors[Key(path: 2)] = new Dictionary<int, decimal> { [101] = 1.0m };

        PhaseOneConstraintBuilder.ValidateOperationPlanningModes(Req(), c);

        Assert.True(GraphOf(c, 1).IsOperationPlanningModeInvalid);
        Assert.False(GraphOf(c, 2).IsOperationPlanningModeInvalid);
        Assert.DoesNotContain(c.TraceNotes, n =>
            n.ReasonCode == PhaseOneConstraintBuilder.TraceResourceCandidateAbsent);
    }

    /// <summary>
    /// **五元组键含部门**：同工序码、不同部门 ⇒ 资格不得串。
    /// 本部门无资格 ⇒ 登记缺口；另一部门的资格齐备**不能**替它放行。
    /// </summary>
    [Fact]
    public void 五元组含部门_别部门资格不得替本部门放行()
    {
        var c = Ctx("FINITE_RESOURCE", dept: Dept);
        c.OperationResourceEligibility[Key(dept: 999)] = new List<int> { 101 };
        c.ResourceCapacityFactors[Key(dept: 999)] = new Dictionary<int, decimal> { [101] = 1.0m };

        PhaseOneConstraintBuilder.ValidateOperationPlanningModes(Req(), c);

        Assert.Contains(c.TraceNotes, n =>
            n.ReasonCode == PhaseOneConstraintBuilder.TraceResourceCandidateAbsent);
    }

    /// <summary>本部门资格齐备 ⇒ 放行（与上一条互为正反例，证明键确实按部门区分）。</summary>
    [Fact]
    public void 本部门资格齐备_正常放行()
    {
        var c = Ctx("FINITE_RESOURCE", dept: Dept);
        c.OperationResourceEligibility[Key(dept: Dept)] = new List<int> { 101 };
        c.ResourceCapacityFactors[Key(dept: Dept)] = new Dictionary<int, decimal> { [101] = 1.0m };

        PhaseOneConstraintBuilder.ValidateOperationPlanningModes(Req(), c);

        Assert.DoesNotContain(c.TraceNotes, n =>
            n.ReasonCode == PhaseOneConstraintBuilder.TraceResourceCandidateAbsent);
    }

    /// <summary>空图 / 空工序 ⇒ 不抛、不登记（无输入不得凭空造 Issue）。</summary>
    [Fact]
    public void 空图与空工序_不抛不登记()
    {
        var c = new ConstraintContext();
        PhaseOneConstraintBuilder.ValidateOperationPlanningModes(Req(), c);

        var c2 = new ConstraintContext();
        c2.RoutingGraphs[Mat] = new Dictionary<RoutePathKey, RoutingGraph> { [new RoutePathKey(Route, Path)] = new RoutingGraph() };
        PhaseOneConstraintBuilder.ValidateOperationPlanningModes(Req(), c2);

        Assert.Empty(c.TraceNotes);
        Assert.Empty(c2.TraceNotes);
    }
}
