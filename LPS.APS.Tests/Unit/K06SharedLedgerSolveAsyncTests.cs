using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v2.17 §2：共享供给台账的 `SolveAsync` 终态**（两张图的生产全链证据）。
///
/// <para>要证明的不是「台账算法对不对」（那在 `SharedSupplyLedgerTests`），而是
/// **P2/P4/P5/最终硬校验是否共用同一本账**：</para>
/// <list type="number">
///   <item>全 PI 两批（60@T1 + 60@T2）：A 需 60 ⇒ T1 就能开；B 需 40 ⇒ 要等 T2；</item>
///   <item>父需 100 ⇒ 必须等 T2；</item>
///   <item>库存 30 + PI 40@T1 + 40@T2：A 需 60 ⇒ T1；B 需 40 ⇒ T2，**库存不双计**；</item>
///   <item>判别点：A 的最终开工 **必须早于 T2** —— 旧 P5「按子件全量完工推回」会把 A 推到 T2。</item>
/// </list>
///
/// <para>如实说明：当前 `BuildBatchFormation` 对整数净量按「整除 + 余数逐批 +1」均分
/// （120 ⇒ 60+60、80 ⇒ 40+40），不能产出 60/40 这种不均分物理批；
/// 精确 60/40 的消费口径由 `SharedSupplyLedgerTests` 的台账级用例覆盖，本文件的消费语义与图一致。</para>
///
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public sealed class K06SharedLedgerSolveAsyncTests
{
    private static readonly DateTime Day = new(2026, 12, 11, 0, 0, 0);
    private static readonly DateTime WindowStart = Day.AddHours(6);
    private static readonly DateTime WindowEnd = Day.AddHours(20);
    private const int DeptId = 100;
    private const int ChildMaterialId = 911;
    private const int ParentAMaterialId = 912;
    private const int ParentBMaterialId = 913;
    private const int ParentP100MaterialId = 914;
    private const int ChildResourceId = 1;
    private const int ParentAResourceId = 2;
    private const int ParentBResourceId = 3;
    private const string Stage = "STAGE1";

    // ── ① 全 PI 两批：A 需 60 得 T1，B 需 40 等 T2；P5 不得把 A 推回 T2 ──
    [Fact]
    public async Task 全PI两批_A需60得T1_B需40得T2_P5不推回()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(BuildTwoParents(includeInventory: false));

        var (t1, t2) = ChildBatchTimes(result);
        var a = Assert.Single(result.FinalTasks.Where(t => t.MaterialId == ParentAMaterialId));
        var b = Assert.Single(result.FinalTasks.Where(t => t.MaterialId == ParentBMaterialId));

        // A：只需 60 ⇒ 首批齐套即可开工；**必须早于 T2**（旧 P5 全量完工口径会推到这里）。
        Assert.True(a.PlannedStartTime >= t1.AddMinutes(-1),
            $"A 早于首批齐套 {t1:O}：{a.PlannedStartTime:O}");
        Assert.True(a.PlannedStartTime < t2,
            $"P5 把 A 推回了第二批完工 {t2:O}：{a.PlannedStartTime:O}");

        // B：需累计 100（A 的 60 + 自己的 40）⇒ 等 T2。
        Assert.True(b.PlannedStartTime >= t2.AddMinutes(-1),
            $"B 早于累计齐套 {t2:O}：{b.PlannedStartTime:O}");

        // 不重复消费：两条父边都应从台账拿到下界，不得回落全量完工并留 fallback。
        Assert.DoesNotContain(result.SolveTraceNotes,
            n => n.ReasonCode == "K06_REQUIRED_QTY_FALLBACK" && (n.Key == "A" || n.Key == "B"));
    }

    // ── ② 父需 100：必须等 T2（不能按首批 60 提前放行）──
    [Fact]
    public async Task 父需100_等T2()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(BuildSingleParent100());

        var (_, t2) = ChildBatchTimes(result);
        var p = Assert.Single(result.FinalTasks.Where(t => t.MaterialId == ParentP100MaterialId));

        Assert.True(p.PlannedStartTime >= t2.AddMinutes(-1),
            $"父需 100 早于累计齐套 {t2:O}：{p.PlannedStartTime:O}");
        Assert.DoesNotContain(result.SolveTraceNotes,
            n => n.ReasonCode == "K06_REQUIRED_QTY_FALLBACK" && n.Key == "P100");
    }

    // ── ③ 库存 30 + PI 40@T1 + 40@T2：A=T1、B=T2，库存只计一次 ──
    [Fact]
    public async Task 库存30加PI40加40_A得T1_B得T2_库存不双计()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(BuildTwoParents(includeInventory: true));

        var (t1, t2) = ChildBatchTimes(result);
        var a = Assert.Single(result.FinalTasks.Where(t => t.MaterialId == ParentAMaterialId));
        var b = Assert.Single(result.FinalTasks.Where(t => t.MaterialId == ParentBMaterialId));

        // 库存 30 在计划起点可用 ⇒ A 需 60 在 T1（30 + 首批 40 = 70 ≥ 60）。
        Assert.True(a.PlannedStartTime >= t1.AddMinutes(-1),
            $"A 早于 T1 {t1:O}：{a.PlannedStartTime:O}");
        Assert.True(a.PlannedStartTime < t2,
            $"P5 把 A 推回 T2 {t2:O}：{a.PlannedStartTime:O}");

        // B 需累计 100：30 + 40 + 40 = 110 ≥ 100 ⇒ T2。
        Assert.True(b.PlannedStartTime >= t2.AddMinutes(-1),
            $"B 早于 T2 {t2:O}：{b.PlannedStartTime:O}");
        Assert.DoesNotContain(result.SolveTraceNotes,
            n => n.ReasonCode == "K06_REQUIRED_QTY_FALLBACK" && (n.Key == "A" || n.Key == "B"));
    }

    // ── ④ P4 修复路径：B 已先实际承接 T1 的 40，A 需 60 ⇒ T1 只剩 20，A 必须等 T2 ──
    //   0号位 v2.21 §3.1-1：业务前缀只解决「谁优先」，不能把已被 B 占用的份额当作仍可用；
    //   以来源/时点/实际消费断言，不能只看最终 A+B≤总量。
    [Fact]
    public async Task P4跨窗修复_后序父已占T1_A等T2()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(BuildCrossWindowRepair());

        var (t1, t2) = ChildBatchTimes(result);
        var tasksA = result.FinalTasks.Where(t => t.MaterialId == ParentAMaterialId).ToList();
        Assert.True(tasksA.Count == 1,
            "A 任务数=" + tasksA.Count + "；notes="
            + string.Join(" | ", result.SolveTraceNotes.Select(n => n.ReasonCode + ":" + n.Message)));
        var a = tasksA[0];

        Assert.True(a.PlannedStartTime >= t2.AddMinutes(-1),
            $"B 已占 T1 的 40，A 需 60 只能等 T2={t2:O}；实际 {a.PlannedStartTime:O}");
        Assert.True(a.PlannedStartTime >= t1.AddMinutes(-1),
            $"A 早于首批齐套 {t1:O}：{a.PlannedStartTime:O}");
    }

    // ── ⑤ 后序父先占 T1：优先父修复只能等 T2（v2.21 §3.1-1 时点守恒）──
    //   A（DemandSequence=2，需 60）P2 因窗口失败；B（=3，需 40）先落定并实际承接 T1 的 40。
    //   T1=60 只剩 20，A 需 60 ⇒ 至少等 T2；不得保留 B40 又让 A 在 T1 拿 60。
    [Fact]
    public async Task 后序父先占T1_优先父修复只能等T2()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(BuildLateFirstParent());

        var (t1, t2) = ChildBatchTimes(result);
        var a = Assert.Single(result.FinalTasks.Where(t => t.MaterialId == ParentAMaterialId));
        var b = Assert.Single(result.FinalTasks.Where(t => t.MaterialId == ParentBMaterialId));

        Assert.True(b.PlannedStartTime >= t1.AddMinutes(-1),
            $"B 早于首批齐套 {t1:O}：{b.PlannedStartTime:O}");

        Assert.True(a.PlannedStartTime >= t2.AddMinutes(-1),
            $"B 已占 T1，A 需 60 必须等 T2={t2:O}；实际 {a.PlannedStartTime:O}");
        // 总量守恒：A60 + B40 = 100 ≤ 120，且不得出现 A 在 T1 再拿 60。
        Assert.True(a.PlannedStartTime >= t1.AddMinutes(-1),
            $"A 早于首批齐套 {t1:O}：{a.PlannedStartTime:O}");
    }

    /// <summary>
    /// A 的合格资源只有两段 30 分钟（P2 单窗装不下 60）⇒ A 落 P4；
    /// B 的资源是整段窗口 ⇒ B 在 P2 就落定并先消费了共享供给。
    /// </summary>
    private static DomainSolveRequest BuildLateFirstParent()
    {
        var request = BuildTwoParents(includeInventory: false);
        return new DomainSolveRequest
        {
            PlanVersionId = request.PlanVersionId,
            DomainKey = request.DomainKey,
            PlanningStart = request.PlanningStart,
            PlanningEnd = request.PlanningEnd,
            LogicalProductionDemands = request.LogicalProductionDemands,
            MaterialRequirementLinks = request.MaterialRequirementLinks,
            RoutingOperations = request.RoutingOperations,
            OperationResourceEligibility = request.OperationResourceEligibility,
            MaterialStageDepartmentContexts = request.MaterialStageDepartmentContexts,
            Resources = request.Resources,
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = ChildResourceId, Start = WindowStart, End = WindowEnd, IsAvailable = true },
                // A：两段 30 分钟（单窗装不下 60，P2 失败）；T2 之后再有连续两段 30 分钟供 P4 跨窗。
                new() { ResourceId = ParentAResourceId, Start = Day.AddHours(7), End = Day.AddHours(7).AddMinutes(30), IsAvailable = true },
                new() { ResourceId = ParentAResourceId, Start = Day.AddHours(7).AddMinutes(40), End = Day.AddHours(8), IsAvailable = true },
                new() { ResourceId = ParentAResourceId, Start = Day.AddHours(8), End = Day.AddHours(8).AddMinutes(30), IsAvailable = true },
                new() { ResourceId = ParentAResourceId, Start = Day.AddHours(8).AddMinutes(30), End = Day.AddHours(9), IsAvailable = true },
                // B：整段窗口（P2 直接落定）
                new() { ResourceId = ParentBResourceId, Start = WindowStart, End = WindowEnd, IsAvailable = true }
            },
            AllocationLineage = request.AllocationLineage,
            ExecutionConstraints = request.ExecutionConstraints,
            StrategySnapshot = request.StrategySnapshot
        };
    }

    /// <summary>子件两批完工时点（按时间排序）。</summary>
    private static (DateTime T1, DateTime T2) ChildBatchTimes(DomainSolveResult result)
    {
        var childTasks = result.FinalTasks
            .Where(t => t.MaterialId == ChildMaterialId)
            .OrderBy(t => t.PlannedEndTime)
            .ToList();
        Assert.Equal(2, childTasks.Count);
        return (childTasks[0].PlannedEndTime, childTasks[1].PlannedEndTime);
    }

    private static DomainSolveRequest BuildTwoParents(bool includeInventory)
        => Request(
            demands: new[]
            {
                Demand("C", ChildMaterialId, 1, 120m, 1),
                Demand("A", ParentAMaterialId, 2, 60m, 2),
                Demand("B", ParentBMaterialId, 3, 40m, 3)
            },
            links: new[]
            {
                Link("A", ParentAMaterialId, 60m),
                Link("B", ParentBMaterialId, 40m)
            },
            batchPolicies: new[]
            {
                Policy(ChildMaterialId, min: 60m, max: 60m),
                TestBatchPolicy.Permissive(ParentAMaterialId, DeptId)[0],
                TestBatchPolicy.Permissive(ParentBMaterialId, DeptId)[0]
            },
            includeInventory: includeInventory);

    /// <summary>
    /// P4 修复入口：A 的合格资源只有两段 30 分钟窗口（单窗装不下 60 分钟）⇒ P2 失败、P4 跨窗修复。
    /// 台账下界 T1 必须仍生效 —— 若 P4 忽略台账，A 会从 06:00 起。
    /// </summary>
    private static DomainSolveRequest BuildCrossWindowRepair()
    {
        var request = BuildTwoParents(includeInventory: false);
        return new DomainSolveRequest
        {
            PlanVersionId = request.PlanVersionId,
            DomainKey = request.DomainKey,
            PlanningStart = request.PlanningStart,
            PlanningEnd = request.PlanningEnd,
            LogicalProductionDemands = request.LogicalProductionDemands,
            MaterialRequirementLinks = request.MaterialRequirementLinks,
            RoutingOperations = request.RoutingOperations,
            OperationResourceEligibility = request.OperationResourceEligibility,
            MaterialStageDepartmentContexts = request.MaterialStageDepartmentContexts,
            Resources = request.Resources,
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = ChildResourceId, Start = WindowStart, End = WindowEnd, IsAvailable = true },
                // A：T1 后的两段 30 分钟（旧口径可用）；T2 之后再有连续两段 30 分钟供 P4 跨窗（v2.21 时点守恒）。
                new() { ResourceId = ParentAResourceId, Start = Day.AddHours(7), End = Day.AddHours(7).AddMinutes(30), IsAvailable = true },
                new() { ResourceId = ParentAResourceId, Start = Day.AddHours(7).AddMinutes(40), End = Day.AddHours(8), IsAvailable = true },
                new() { ResourceId = ParentAResourceId, Start = Day.AddHours(8), End = Day.AddHours(8).AddMinutes(30), IsAvailable = true },
                new() { ResourceId = ParentAResourceId, Start = Day.AddHours(8).AddMinutes(30), End = Day.AddHours(9), IsAvailable = true },
                // B：同样单窗不足（40 分钟 > 最长 30 分钟），且从 T2=08:00 起才有窗。
                new() { ResourceId = ParentBResourceId, Start = Day.AddHours(8), End = Day.AddHours(8).AddMinutes(30), IsAvailable = true },
                new() { ResourceId = ParentBResourceId, Start = Day.AddHours(8).AddMinutes(35), End = Day.AddHours(8).AddMinutes(45), IsAvailable = true }
            },
            AllocationLineage = request.AllocationLineage,
            ExecutionConstraints = request.ExecutionConstraints,
            StrategySnapshot = request.StrategySnapshot
        };
    }

    private static DomainSolveRequest BuildSingleParent100()
        => Request(
            demands: new[]
            {
                Demand("C", ChildMaterialId, 1, 120m, 1),
                Demand("P100", ParentP100MaterialId, 2, 100m, 2)
            },
            links: new[] { Link("P100", ParentP100MaterialId, 100m) },
            batchPolicies: new[]
            {
                Policy(ChildMaterialId, min: 60m, max: 60m),
                TestBatchPolicy.Permissive(ParentP100MaterialId, DeptId)[0]
            },
            includeInventory: false);

    private static DomainSolveRequest Request(
        LogicalProductionDemand[] demands,
        MaterialRequirementLink[] links,
        BatchPolicyRuleSnapshot[] batchPolicies,
        bool includeInventory)
        => new()
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = Day,
            PlanningEnd = Day.AddDays(30),
            LogicalProductionDemands = demands.ToList(),
            MaterialRequirementLinks = links.ToList(),
            RoutingOperations = demands.Select(d => Op(d.MaterialId)).ToList(),
            OperationResourceEligibility = demands.Select(d => Elig(d.MaterialId)).ToList(),
            MaterialStageDepartmentContexts = demands.Select(d => new MaterialStageDepartmentContextDto
            {
                MaterialId = d.MaterialId, StageCode = Stage, ProductionDepartmentId = DeptId
            }).ToList(),
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = ChildResourceId, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m },
                new() { ResourceId = ParentAResourceId, ResourceCode = "R2", FactoryCode = "F1", Capacity = 1m },
                new() { ResourceId = ParentBResourceId, ResourceCode = "R3", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = ChildResourceId, Start = WindowStart, End = WindowEnd, IsAvailable = true },
                new() { ResourceId = ParentAResourceId, Start = WindowStart, End = WindowEnd, IsAvailable = true },
                new() { ResourceId = ParentBResourceId, Start = WindowStart, End = WindowEnd, IsAvailable = true }
            },
            // 库存 30：按本体 DemandKey 归属，AvailableTime=null ⇒ 计划起点可用。
            AllocationLineage = includeInventory
                ? new List<AllocationLineage>
                {
                    new()
                    {
                        AllocationSequence = 1,
                        DemandKey = "C",
                        SupplyType = "INVENTORY",
                        Quantity = 30m,
                        AvailableTime = null
                    }
                }
                : new List<AllocationLineage>(),
            ExecutionConstraints = Array.Empty<ExecutionConstraint>(),
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = "FORWARD",
                    AllowMerge = false,
                    AllowSplit = false
                },
                BatchPolicies = batchPolicies,
                SetupTransitionRules = Array.Empty<SetupTransitionRuleSnapshot>()
            }
        };

    private static MaterialRequirementLink Link(string parentKey, int parentMaterialId, decimal requiredQty)
        => new()
        {
            ConsumerLogicalDemandKey = parentKey,
            ProducerLogicalDemandKey = "C",
            ChildDemandKey = "C",
            ConsumerMaterialId = parentMaterialId,
            ProducerMaterialId = ChildMaterialId,
            RequiredQty = requiredQty,
            ProducerAllocationSequence = 1L,
            LagMinutes = 0m
        };

    private static BatchPolicyRuleSnapshot Policy(int materialId, decimal min, decimal max)
        => new()
        {
            MaterialId = materialId,
            ProductionDepartmentId = DeptId,
            MinExecutionBatchQty = min,
            MaxExecutionBatchQty = max,
            AllowSplit = true,
            AllowMerge = false
        };

    private static LogicalProductionDemand Demand(
        string key, int materialId, long allocSeq, decimal qty, int demandSeq)
        => new()
        {
            LogicalDemandKey = key,
            PlanVersionId = 1L,
            DomainKey = "DOMAIN",
            AllocationSequence = allocSeq,
            DemandKey = key,
            MaterialId = materialId,
            FactoryId = 1,
            StartStageCode = Stage,
            NetOutputQty = qty,
            PlannedProcessQty = qty,
            RequiredAvailableTime = Day.AddHours(18),
            DemandSequence = demandSeq,
            QuantityAuthority = QuantityAuthorityValues.None
        };

    private static RoutingOperation Op(int materialId) => new()
    {
        MaterialId = materialId,
        ProductionDepartmentId = DeptId,
        RouteCode = "DEFAULT",
        PathId = 1,
        OperationCode = "OP10",
        StageCode = Stage,
        StandardDuration = 60m,   // 1 分钟/件
        OperationPlanningMode = "FINITE_RESOURCE"
    };

    private static OperationResourceEligibility Elig(int materialId) => new()
    {
        MaterialId = materialId,
        ProductionDepartmentId = DeptId,
        RouteCode = "DEFAULT",
        OperationCode = "OP10",
        ResourceId = materialId == ChildMaterialId
            ? ChildResourceId
            : materialId == ParentBMaterialId ? ParentBResourceId : ParentAResourceId,
        Priority = 1,
        CapacityFactor = 1m
    };
}
