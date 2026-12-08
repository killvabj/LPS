using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **Q11 可信可用事件的数量载体**（0号位 执行函 v2.8 §3）。
///
/// <para>Q11 逐字：只有「可信 + 供给资格 + 必要 Stage + 真实份额」的数量进入**确定可用事件**；
/// 60 确定 + 40 未知时，父需 60 可开工、父需 100 不得声称齐备。</para>
///
/// <para>本文件钉住<b>载体层</b>的两件事（不涉及排程判定）：</para>
/// <list type="number">
///   <item>可信事实 ⇒ `BuildLeadTimeOnlyCompletion` 产出条目，且 `CertainQty` = 该需求的实际加工量；</item>
///   <item>不可信事实 ⇒ 不入表（父件 fail-closed，不落默认 floor）。</item>
/// </list>
/// <para>数量闸本身（父件按逐边必要量比较、多父不重复消费）由 `EnforceCrossMaterialQuantityGate`
/// 控制，**默认关闭**；其开启路径需真实域夹具，另立件验证。</para>
/// </summary>
public class CrossMaterialQuantityGateTests
{
    private static readonly DateTime Start = new(2026, 9, 1);
    private const int FixtureDepartmentId = 9001;
    private const int FixtureFactoryId = 0;

    // ── ① 可信 LT-only 事实 ⇒ 入表且带真实数量 ──
    [Fact]
    public void 可信LT_only事实_入表且带实际加工量()
    {
        var request = Req(
            demands: new[] { Demand("c1", 2001, qty: 60m) },
            facts: new[] { Fact(2001, "CN_PRE", 4m, "DEPT_EXACT") },
            chains: new[] { Chain(2001, ("CN_PRE", 1)) });

        var map = PhaseTwoInitialScheduler.BuildLeadTimeOnlyCompletion(request, BuildConstraints(request));

        var entry = Assert.Single(map);
        Assert.Equal("c1", entry.Key);
        Assert.Equal(60m, entry.Value.CertainQty);          // 真实份额：需求实际加工量
        Assert.Equal(Start.AddHours(4), entry.Value.CompletionTime);
    }

    // ── ② 不可信事实（路径未定）⇒ 不入表，父件 fail-closed ──
    [Fact]
    public void 不可信事实_不入表()
    {
        var request = Req(
            demands: new[] { Demand("c1", 2001, qty: 60m) },
            facts: new[] { Fact(2001, "CN_PRE", 4m, "GLOBAL_STAGE_DEFAULT") },
            chains: new[] { Chain(2001, ("CN_PRE", 1), ("CN_MACH", 2)) },
            ops: new[]
            {
                Op(2001, "M01", "CN_MACH", pathId: 1),
                Op(2001, "M02", "CN_MACH", pathId: 2)
            });

        var map = PhaseTwoInitialScheduler.BuildLeadTimeOnlyCompletion(request, BuildConstraints(request));

        Assert.Empty(map);
    }

    // ── ③ 数量随需求不同而不同：同一 Stage、同一 LT，两条需求各带自己的量 ──
    [Fact]
    public void 两条可信需求_各自携带自己的数量()
    {
        var request = Req(
            demands: new[]
            {
                Demand("c1", 2001, qty: 60m),
                Demand("c2", 2002, qty: 40m)
            },
            facts: new[]
            {
                Fact(2001, "CN_PRE", 4m, "DEPT_EXACT"),
                Fact(2002, "CN_PRE", 4m, "DEPT_EXACT")
            },
            chains: new[]
            {
                Chain(2001, ("CN_PRE", 1)),
                Chain(2002, ("CN_PRE", 1))
            });

        var map = PhaseTwoInitialScheduler.BuildLeadTimeOnlyCompletion(request, BuildConstraints(request));

        Assert.Equal(2, map.Count);
        Assert.Equal(60m, map["c1"].CertainQty);
        Assert.Equal(40m, map["c2"].CertainQty);
    }

    // ── ④ 闸默认关闭：约束上下文默认不启用数量闸 ──
    [Fact]
    public void 数量闸默认关闭()
    {
        var request = Req(
            demands: new[] { Demand("c1", 2001, qty: 60m) },
            facts: new[] { Fact(2001, "CN_PRE", 4m, "DEPT_EXACT") },
            chains: new[] { Chain(2001, ("CN_PRE", 1)) });

        var constraints = BuildConstraints(request);

        Assert.False(constraints.EnforceCrossMaterialQuantityGate);
    }

    // ═════════════ 闸开启：下界判定逐条取证 ═════════════
    //   直接调 `GetDynamicMaterialFloor`（生产唯一调用方是 Schedule），
    //   绕开 Phase5 数量闭合，避免夹具不自洽掩盖闸逻辑。

    private static readonly DateTime FloorTime = Start.AddHours(4);

    private static ConstraintContext GateContext(bool gate, params (string Child, decimal Required)[] edges)
    {
        var ctx = new ConstraintContext { EnforceCrossMaterialQuantityGate = gate };
        ctx.CrossMaterialParentToChildren["p1"] = edges.Select(e => e.Child).ToList();
        foreach (var e in edges)
        {
            ctx.CrossMaterialRequiredQty[("p1", e.Child)] = e.Required;
        }
        return ctx;
    }

    private static Dictionary<string, LeadTimeOnlyAvailability> Certain60()
        => new(StringComparer.Ordinal)
        {
            ["c1"] = new LeadTimeOnlyAvailability { CompletionTime = FloorTime, CertainQty = 60m }
        };

    // ── ⑤ 父需 60、子可信 60 ⇒ 闸开启仍可排，下界取子件完成时间 ──
    [Fact]
    public void 闸开启_父需六十_子可信六十_可排()
    {
        var constraints = GateContext(true, ("c1", 60m));

        var floor = new PhaseTwoInitialScheduler().GetDynamicMaterialFloor(
            "p1", constraints, new Dictionary<string, DateTime>(),
            out var childUnavailable, missingChildren: null,
            leadTimeOnlyCompletion: Certain60(),
            demandLandedNet: new Dictionary<string, decimal>(),
            missingByQuantity: null);

        Assert.False(childUnavailable);
        Assert.Equal(FloorTime, floor);
    }

    // ── ⑥ 父需 100、子可信 60 ⇒ 闸开启判缺料，且记入 missingByQuantity ──
    [Fact]
    public void 闸开启_父需一百_子可信六十_判缺料()
    {
        var constraints = GateContext(true, ("c1", 100m));
        var missing = new List<string>();

        new PhaseTwoInitialScheduler().GetDynamicMaterialFloor(
            "p1", constraints, new Dictionary<string, DateTime>(),
            out var childUnavailable, missingChildren: null,
            leadTimeOnlyCompletion: Certain60(),
            demandLandedNet: new Dictionary<string, decimal>(),
            missingByQuantity: missing);

        Assert.True(childUnavailable);
        Assert.Equal(new[] { "c1" }, missing.ToArray());
    }

    // ── ⑦ 同一父需 100、子可信 60 ⇒ **闸关闭**时保持旧行为（不查数量） ──
    [Fact]
    public void 闸关闭_父需一百_子可信六十_保持旧行为()
    {
        var constraints = GateContext(false, ("c1", 100m));
        var missing = new List<string>();

        var floor = new PhaseTwoInitialScheduler().GetDynamicMaterialFloor(
            "p1", constraints, new Dictionary<string, DateTime>(),
            out var childUnavailable, missingChildren: null,
            leadTimeOnlyCompletion: Certain60(),
            demandLandedNet: new Dictionary<string, decimal>(),
            missingByQuantity: missing);

        Assert.False(childUnavailable);
        Assert.Empty(missing);
        Assert.Equal(FloorTime, floor);
    }

    // ── ⑧ 多父不重复消费：两个父各需 60、子可信 60 ⇒ 第二个判缺料 ──
    [Fact]
    public void 闸开启_两父各需六十_子可信六十_第二个不重复消费()
    {
        var scheduler = new PhaseTwoInitialScheduler();
        var consumed = new Dictionary<string, decimal>(StringComparer.Ordinal);

        // 父1
        var ctx1 = GateContext(true, ("c1", 60m));
        scheduler.GetDynamicMaterialFloor(
            "p1", ctx1, new Dictionary<string, DateTime>(),
            out var unavailable1, missingChildren: null,
            leadTimeOnlyCompletion: Certain60(),
            demandLandedNet: new Dictionary<string, decimal>(),
            missingByQuantity: null,
            childConsumedByParents: consumed);
        Assert.False(unavailable1);

        // 父2（同一子件、同一边需求）—— 可信量已被父1 消费完
        var ctx2 = new ConstraintContext { EnforceCrossMaterialQuantityGate = true };
        ctx2.CrossMaterialParentToChildren["p2"] = new List<string> { "c1" };
        ctx2.CrossMaterialRequiredQty[("p2", "c1")] = 60m;
        var missing2 = new List<string>();

        scheduler.GetDynamicMaterialFloor(
            "p2", ctx2, new Dictionary<string, DateTime>(),
            out var unavailable2, missingChildren: null,
            leadTimeOnlyCompletion: Certain60(),
            demandLandedNet: new Dictionary<string, decimal>(),
            missingByQuantity: missing2,
            childConsumedByParents: consumed);

        Assert.True(unavailable2);
        Assert.Equal(new[] { "c1" }, missing2.ToArray());
        Assert.Equal(60m, consumed["c1"]);   // 只承诺过一次
    }

    private static ConstraintContext BuildConstraints(DomainSolveRequest request)
        => new PhaseOneConstraintBuilder().BuildConstraints(request);

    // ── ⑨ 六十确定 + 四十未知（父需 60 可排、父需 100 不排）──
    [Fact]
    public void 六十确定四十未知_父需六十可排_父需一百不排()
    {
        var scheduler = new PhaseTwoInitialScheduler();

        // 父需 60：可信 60 ⇒ 可排
        var ctx60 = GateContext(true, ("c1", 60m));
        var floor60 = scheduler.GetDynamicMaterialFloor(
            "p1", ctx60, new Dictionary<string, DateTime>(),
            out var unavailable60, missingChildren: null,
            leadTimeOnlyCompletion: Certain60(),
            demandLandedNet: new Dictionary<string, decimal>(),
            missingByQuantity: null);

        Assert.False(unavailable60);
        Assert.Equal(FloorTime, floor60);

        // 父需 100：可信仅 60 ⇒ 判缺料（40 未知不得补足）
        var ctx100 = GateContext(true, ("c1", 100m));
        scheduler.GetDynamicMaterialFloor(
            "p1", ctx100, new Dictionary<string, DateTime>(),
            out var unavailable100, missingChildren: null,
            leadTimeOnlyCompletion: Certain60(),
            demandLandedNet: new Dictionary<string, decimal>(),
            missingByQuantity: null);

        Assert.True(unavailable100);
    }

    // ── ⑩ 失败试排不扣量：先按 100 判失败，再按 60 仍可消费 ──
    [Fact]
    public void 失败试排不扣量_后续仍可消费()
    {
        var scheduler = new PhaseTwoInitialScheduler();
        var consumed = new Dictionary<string, decimal>(StringComparer.Ordinal);

        // 第一次：父需 100 > 可信 60 ⇒ 失败，**不得**扣量
        scheduler.GetDynamicMaterialFloor(
            "p1", GateContext(true, ("c1", 100m)), new Dictionary<string, DateTime>(),
            out var failed, missingChildren: null,
            leadTimeOnlyCompletion: Certain60(),
            demandLandedNet: new Dictionary<string, decimal>(),
            missingByQuantity: null,
            childConsumedByParents: consumed);

        Assert.True(failed);
        Assert.False(consumed.ContainsKey("c1"));      // 失败不留下消耗

        // 第二次：父需 60 ⇒ 可成功消费
        scheduler.GetDynamicMaterialFloor(
            "p1", GateContext(true, ("c1", 60m)), new Dictionary<string, DateTime>(),
            out var ok, missingChildren: null,
            leadTimeOnlyCompletion: Certain60(),
            demandLandedNet: new Dictionary<string, decimal>(),
            missingByQuantity: null,
            childConsumedByParents: consumed);

        Assert.False(ok);
        Assert.Equal(60m, consumed["c1"]);
    }

    // ── ⑪ 原始需求量 60.2：不取整为 61，精确比较（v2.11 §4「Ceiling 61 vs 原 60.2」）──
    [Fact]
    public void 数量闸按原始六十点二比较_不取整为六十一()
    {
        var scheduler = new PhaseTwoInitialScheduler();

        static Dictionary<string, LeadTimeOnlyAvailability> Lt(decimal qty)
            => new(StringComparer.Ordinal)
            {
                ["c1"] = new LeadTimeOnlyAvailability { CompletionTime = FloorTime, CertainQty = qty }
            };

        // 可信 60.2、父需 60.2 ⇒ 可排。若把 required 上取整成 61 ⇒ 此处会被误判缺料。
        var floor = scheduler.GetDynamicMaterialFloor(
            "p1", GateContext(true, ("c1", 60.2m)), new Dictionary<string, DateTime>(),
            out var unavailableExact, missingChildren: null,
            leadTimeOnlyCompletion: Lt(60.2m),
            demandLandedNet: new Dictionary<string, decimal>(),
            missingByQuantity: null);
        Assert.False(unavailableExact);
        Assert.Equal(FloorTime, floor);

        // 可信 60.19、父需 60.2 ⇒ 差 0.01 也判缺料（不得四舍五入放行）。
        scheduler.GetDynamicMaterialFloor(
            "p1", GateContext(true, ("c1", 60.2m)), new Dictionary<string, DateTime>(),
            out var unavailableShort, missingChildren: null,
            leadTimeOnlyCompletion: Lt(60.19m),
            demandLandedNet: new Dictionary<string, decimal>(),
            missingByQuantity: null);
        Assert.True(unavailableShort);
    }

    // ── ⑫ 投入≠净产出：确定可用量取 NetOutputQty，不用 PlannedProcessQty（v2.11 §4）──
    [Fact]
    public void 确定可用量取净产出_不用投入量()
    {
        var request = Req(
            demands: new[] { Demand("c1", 2001, qty: 60m, plannedQty: 100m) },   // 投入 100、净产出 60
            facts: new[] { Fact(2001, "CN_PRE", 4m, "DEPT_EXACT") },
            chains: new[] { Chain(2001, ("CN_PRE", 1)) });

        var map = PhaseTwoInitialScheduler.BuildLeadTimeOnlyCompletion(request, BuildConstraints(request));

        Assert.Equal(60m, map["c1"].CertainQty);        // 不得把投入 100 当可供给量

        var scheduler = new PhaseTwoInitialScheduler();

        // 父需 100 ⇒ 缺料（投入 100 不能顶净产出 60）
        scheduler.GetDynamicMaterialFloor(
            "p1", GateContext(true, ("c1", 100m)), new Dictionary<string, DateTime>(),
            out var unavailable100, missingChildren: null,
            leadTimeOnlyCompletion: map,
            demandLandedNet: new Dictionary<string, decimal>(),
            missingByQuantity: null);
        Assert.True(unavailable100);

        // 父需 60 ⇒ 可排
        var floor = scheduler.GetDynamicMaterialFloor(
            "p1", GateContext(true, ("c1", 60m)), new Dictionary<string, DateTime>(),
            out var unavailable60, missingChildren: null,
            leadTimeOnlyCompletion: map,
            demandLandedNet: new Dictionary<string, decimal>(),
            missingByQuantity: null);
        Assert.False(unavailable60);
        Assert.Equal(FloorTime, floor);
    }

    // ── ⑬ true 但无供给资格：时间可信 ≠ 供给承诺，不入确定下界且留痕（v2.11 §4 / S-008）──
    [Fact]
    public void 时间可信但供给资格未证_不入确定下界且留痕()
    {
        var unqualified = Req(
            demands: new[] { Demand("c1", 2001, qty: 60m) },
            facts: new[] { Fact(2001, "CN_PRE", 4m, "DEPT_EXACT") },
            chains: new[] { Chain(2001, ("CN_PRE", 1)) },
            lineage: new[]
            {
                new AllocationLineage { AllocationSequence = 1, DemandKey = "c1", SupplyType = "" }
            });

        var constraints = BuildConstraints(unqualified);
        var map = PhaseTwoInitialScheduler.BuildLeadTimeOnlyCompletion(unqualified, constraints);

        Assert.Empty(map);   // 时间 true 也不得进确定通道
        Assert.Contains(constraints.TraceNotes, n =>
            n.ReasonCode == "LT_SUPPLY_IDENTITY_UNKNOWN" && n.Key == "c1");

        // 正对照：SupplyType 真实 ⇒ 入表并带净产出量
        var qualified = Req(
            demands: new[] { Demand("c1", 2001, qty: 60m) },
            facts: new[] { Fact(2001, "CN_PRE", 4m, "DEPT_EXACT") },
            chains: new[] { Chain(2001, ("CN_PRE", 1)) },
            lineage: new[]
            {
                new AllocationLineage
                {
                    AllocationSequence = 1, DemandKey = "c1", SupplyType = "PRODUCTION_INSTRUCTION"
                }
            });

        var qualifiedMap = PhaseTwoInitialScheduler.BuildLeadTimeOnlyCompletion(
            qualified, BuildConstraints(qualified));
        Assert.Equal(60m, qualifiedMap["c1"].CertainQty);
    }

    // ─────────────────────────── 夹具 ───────────────────────────

    private static DomainSolveRequest Req(
        IReadOnlyList<LogicalProductionDemand> demands,
        IReadOnlyList<StageLeadTimeFact> facts,
        IReadOnlyList<StageSequenceChain> chains,
        IReadOnlyList<RoutingOperation>? ops = null,
        IReadOnlyList<AllocationLineage>? lineage = null)
    {
        var contexts = facts
            .Select(f => new MaterialStageDepartmentContextDto
            {
                MaterialId = f.MaterialId,
                StageCode = f.StageCode,
                ProductionDepartmentId = FixtureDepartmentId
            })
            .ToList();

        return new DomainSolveRequest
        {
            PlanningStart = Start,
            PlanningEnd = Start.AddYears(100),
            LogicalProductionDemands = demands,
            StageLeadTimes = facts,
            StageSequenceChains = chains,
            RoutingOperations = ops ?? Array.Empty<RoutingOperation>(),
            MaterialStageDepartmentContexts = contexts,
            AllocationLineage = lineage ?? Array.Empty<AllocationLineage>(),
            DepartmentWorkWindows = new[]
            {
                new DepartmentWorkWindow
                {
                    FactoryId = FixtureFactoryId,
                    DepartmentId = FixtureDepartmentId,
                    Start = Start,
                    End = Start.AddYears(100)
                }
            }
        };
    }

    private static LogicalProductionDemand Demand(
        string key, int materialId, decimal qty, decimal? plannedQty = null)
        => new()
        {
            LogicalDemandKey = key,
            MaterialId = materialId,
            AllocationSequence = 1,
            NetOutputQty = qty,
            PlannedProcessQty = plannedQty ?? qty
        };

    private static StageSequenceChain Chain(int materialId, params (string Stage, int Seq)[] steps)
        => new()
        {
            MaterialId = materialId,
            // 0号位 v2.11 §2：取窗厂只认链上权威 `StageFactoryId`（部门表不再补厂）⇒ 夹具补全。
            Stages = steps
                .Select(s => new StageSequenceStep
                {
                    StageCode = s.Stage, StageSeq = s.Seq,
                    StageFactoryCode = "F0", StageFactoryId = FixtureFactoryId
                })
                .ToList()
        };

    private static StageLeadTimeFact Fact(int materialId, string stageCode, decimal hours, string level)
        => new()
        {
            MaterialId = materialId,
            StageCode = stageCode,
            LeadTimeHours = hours,
            MatchLevel = level
        };

    private static RoutingOperation Op(int materialId, string operationCode, string stageCode, int pathId)
        => new()
        {
            MaterialId = materialId,
            OperationCode = operationCode,
            StageCode = stageCode,
            RouteCode = "DEFAULT",
            PathId = pathId
        };
}
