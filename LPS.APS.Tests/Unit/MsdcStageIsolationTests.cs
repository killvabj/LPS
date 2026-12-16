using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using RoutingDependency = LPS.APS.Core.Entities.APS.RoutingDependency;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **MSDC 缩小错误阻断范围**（0号位 裁决 v1.2 §4 MSDC，2026-12-16，line 78，已批准）。
///
/// 旧 <c>PhaseOneConstraintBuilder.ApplyDepartmentLock</c> L587–589 / L655–658：任一在范围 Stage 缺
///   <c>MaterialStageDepartmentContext</c>（MSDC）⇒ **整物料**剔除全部工序 ⇒ 同物料**所有**需求连坐转 U。
/// 本轮批准最小范围调整：**真实需要缺失/冲突 Stage 且无合法完整替代路径的需求仍局部 U；
///   同物料其他拥有独立完整合法加工链的需求不连坐**。
///
/// 关键护栏（裁决原文）：**「不能删缺行工序后当完整成功」**——若只把缺行 Stage 的工序剔掉，
///   <c>GetOperationsFromStage</c> 建邻接表时只接两端都在图里的边（PhaseTwoInitialScheduler:3893–3900），
///   缺行工序的前后依赖会被丢弃 ⇒ 必要链穿过缺行 Stage 的需求会把剩余工序当**完整链**排下（部分成功）。
///   故必须加**需求级完整链闸门**：必要链穿过缺失/冲突 Stage 且无合法完整替代路径 ⇒ 调度前判 U。
///
/// 本文件固定裁决要求的两类反例：
///   ① 同物料两需求**不同必要范围**（A 起点 STAGE1 需 STAGE1→2→3；B 起点 STAGE3 只需 STAGE3），
///      STAGE2 缺 MSDC ⇒ A 局部 U、B 独立完整链不连坐照常排程（红→绿）。
///   ② **确需缺行 Stage** 的负例：A 必须仍 U，且**不得**把 OP10+OP30 当完整链排下（守住「不排部分链」）。
/// 另附全 MSDC 对照（绿·正常不变）与冲突 Stage 隔离（红→绿·fail-closed 仍局部 U）。
/// </summary>
public class MsdcStageIsolationTests
{
    private static readonly DateTime Day = new(2026, 9, 1);
    private const int MaterialId = 1;
    private const int DeptId = 100;
    private const string RouteCode = "RT";
    private const int PathId = 1;

    // ══════════════════════════════════════════════════════════
    // ① 同物料两需求不同必要范围：独立完整合法链不连坐（红→绿）
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **鉴别正例（红→绿）**：STAGE2 缺 MSDC。A（起点 STAGE1，必要链 STAGE1→STAGE2→STAGE3）真实需要
    /// 缺行 Stage ⇒ 局部 U（Reason=MISSING_PRODUCTION_DEPARTMENT_CONTEXT）；B（起点 STAGE3，只需 STAGE3，
    /// MSDC 齐全）拥有独立完整合法链 ⇒ **不连坐**，照常排程 OP30。改前整物料连坐 ⇒ B 也被误判 U（红）。
    /// </summary>
    [Fact]
    public async Task MSDC缩小_同物料两需求不同必要范围_独立完整链不连坐()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(
            BuildTwoDemands(stage2Present: false));

        Assert.True(result.Success, result.ErrorMessage);

        // B：独立完整合法链（只需 STAGE3，MSDC 齐全）⇒ 不连坐，排得出来。
        var bTask = Assert.Single(result.FinalTasks.Where(t => t.SourceDraftId == "B"));
        Assert.Equal("OP30", bTask.OperationCode);
        Assert.Equal(3, bTask.ResourceId);

        // A：真实需要缺行 STAGE2 ⇒ 仍局部 U，原因码正确。
        Assert.Contains(result.UnscheduledTasks,
            u => u.DraftId == "A" && u.Reason == "MISSING_PRODUCTION_DEPARTMENT_CONTEXT");
    }

    // ══════════════════════════════════════════════════════════
    // ② 确需缺行 Stage：仍局部 U，且不得排部分链当完整成功（负例护栏）
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **鉴别负例（护栏）**：STAGE2 缺 MSDC，A 必要链穿过它且无合法完整替代路径 ⇒ A 必须仍 U，
    /// **不得**把 OP10(STAGE1)+OP30(STAGE3) 当完整链排下。若只做 Stage 级剔工序而无需求级闸门，
    /// OP20 的前后依赖被丢弃 ⇒ A 会部分排程 OP10+OP30（本断言转红）⇒ 守住裁决「不能删缺行工序后当完整成功」。
    /// </summary>
    [Fact]
    public async Task MSDC缩小_确需缺行Stage_不排部分链当完整成功()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(
            BuildTwoDemands(stage2Present: false));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "A");
        // A 一道工序都不能排（不能 OP10+OP30 部分成功）。
        Assert.DoesNotContain(result.FinalTasks, t => t.SourceDraftId == "A");
    }

    // ══════════════════════════════════════════════════════════
    // ③ 全 Stage 有 MSDC：两需求照常排程（对照·绿·正常不变）
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **对照（绿·改前改后均绿）**：STAGE1/2/3 MSDC 齐全 ⇒ 无缺失 ⇒ A 排完整链 OP10→OP20→OP30（3 道），
    /// B 排 OP30（1 道），无未排。证明缩小阻断范围**不影响**正常齐全数据的排程。
    /// </summary>
    [Fact]
    public async Task MSDC缩小_全Stage有MSDC_两需求照常排程()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(
            BuildTwoDemands(stage2Present: true));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(result.UnscheduledTasks);
        Assert.Equal(3, result.FinalTasks.Count(t => t.SourceDraftId == "A"));
        Assert.Single(result.FinalTasks.Where(t => t.SourceDraftId == "B"));
    }

    // ══════════════════════════════════════════════════════════
    // ④ 冲突 Stage：受影响需求仍 fail-closed 局部 U，独立需求不连坐（红→绿）
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **鉴别正例（红→绿）·冲突同口径**：STAGE2 同键多部门（冲突）⇒ A 真实需要冲突 Stage ⇒ 仍局部 U
    /// 并留 PRODUCTION_DEPARTMENT_CONFLICT；B 独立完整链不连坐照常排程。改前整物料连坐 ⇒ B 误判 U（红）。
    /// </summary>
    [Fact]
    public async Task MSDC缩小_冲突Stage_受影响需求U_独立需求不连坐()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(
            BuildTwoDemands(stage2Present: false, stage2Conflict: true));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Single(result.FinalTasks.Where(t => t.SourceDraftId == "B"));
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "A");
        Assert.Contains(result.SolveTraceNotes, n => n.ReasonCode == "PRODUCTION_DEPARTMENT_CONFLICT");
    }

    // ─────────────────────────── 夹具 ───────────────────────────

    /// <summary>
    /// 同物料三工序串行链 OP10(r1,10min,STAGE1)→OP20(r2,10min,STAGE2)→OP30(r3,60min,STAGE3)，
    /// 两需求：A（起点 STAGE1，必要链全三段）/ B（起点 STAGE3，只需末段）。
    /// MSDC：STAGE1/STAGE3 恒齐全；STAGE2 由参数控制（齐全 / 缺行 / 冲突）。
    /// 物料在计划起点足量；三资源日历全程可用；交期宽松（+20d）⇒ 不触发倒排救援，隔离 MSDC 单一变量。
    /// </summary>
    private static DomainSolveRequest BuildTwoDemands(bool stage2Present, bool stage2Conflict = false)
    {
        const decimal Qty = 1m;
        var ops = new[]
        {
            (Stage: "STAGE1", Op: "OP10", Res: 1, Min: 10m),
            (Stage: "STAGE2", Op: "OP20", Res: 2, Min: 10m),
            (Stage: "STAGE3", Op: "OP30", Res: 3, Min: 60m)
        };

        var routingOps = ops.Select(o => new RoutingOperation
        {
            MaterialId = MaterialId, ProductionDepartmentId = DeptId,
            RouteCode = RouteCode, PathId = PathId,
            OperationCode = o.Op, StageCode = o.Stage,
            StandardDuration = o.Min * 60m,   // 秒/件 × qty1 ⇒ o.Min 分钟
            OperationPlanningMode = "FINITE_RESOURCE"
        }).ToList();

        var elig = ops.Select(o => new OperationResourceEligibility
        {
            MaterialId = MaterialId, ProductionDepartmentId = DeptId,
            RouteCode = RouteCode, PathId = PathId,
            OperationCode = o.Op, ResourceId = o.Res, Priority = 1, CapacityFactor = 1m
        }).ToList();

        var deps = new[] { ("OP10", "OP20"), ("OP20", "OP30") }.Select(d => new RoutingDependency
        {
            MaterialId = MaterialId, ProductionDepartmentId = DeptId,
            RouteCode = RouteCode, PathId = PathId,
            FromOperationCode = d.Item1, ToOperationCode = d.Item2,
            DependencyType = "ES", LagTime = 0m, IsActive = true
        }).ToList();

        var msdc = new List<MaterialStageDepartmentContextDto>
        {
            new() { MaterialId = MaterialId, StageCode = "STAGE1", ProductionDepartmentId = DeptId },
            new() { MaterialId = MaterialId, StageCode = "STAGE3", ProductionDepartmentId = DeptId }
        };
        if (stage2Present)
        {
            msdc.Add(new() { MaterialId = MaterialId, StageCode = "STAGE2", ProductionDepartmentId = DeptId });
        }
        if (stage2Conflict)
        {
            msdc.Add(new() { MaterialId = MaterialId, StageCode = "STAGE2", ProductionDepartmentId = DeptId });
            msdc.Add(new() { MaterialId = MaterialId, StageCode = "STAGE2", ProductionDepartmentId = DeptId + 1 });
        }

        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            ScheduleRunId = 42,
            DomainKey = "DOMAIN",
            PlanningStart = Day,
            PlanningEnd = Day.AddDays(90),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = "A", PlanVersionId = 1L, DomainKey = "DOMAIN",
                    AllocationSequence = 1, DemandKey = "A",
                    MaterialId = MaterialId, FactoryId = 1,
                    StartStageCode = "STAGE1",
                    NetOutputQty = Qty, PlannedProcessQty = Qty,
                    RequiredAvailableTime = Day.AddDays(20), DemandSequence = 1,
                    RouteCode = RouteCode, PathId = PathId,
                    QuantityAuthority = QuantityAuthorityValues.None
                },
                new()
                {
                    LogicalDemandKey = "B", PlanVersionId = 1L, DomainKey = "DOMAIN",
                    AllocationSequence = 2, DemandKey = "B",
                    MaterialId = MaterialId, FactoryId = 1,
                    StartStageCode = "STAGE3",
                    NetOutputQty = Qty, PlannedProcessQty = Qty,
                    RequiredAvailableTime = Day.AddDays(20), DemandSequence = 2,
                    RouteCode = RouteCode, PathId = PathId,
                    QuantityAuthority = QuantityAuthorityValues.None
                }
            },
            RoutingOperations = routingOps,
            RoutingDependencies = deps,
            OperationResourceEligibility = elig,
            MaterialStageDepartmentContexts = msdc,
            ExecutionConstraints = Array.Empty<ExecutionConstraint>(),
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = 1, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m },
                new() { ResourceId = 2, ResourceCode = "R2", FactoryCode = "F1", Capacity = 1m },
                new() { ResourceId = 3, ResourceCode = "R3", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = 1, Start = Day, End = Day.AddDays(30), IsAvailable = true },
                new() { ResourceId = 2, Start = Day, End = Day.AddDays(30), IsAvailable = true },
                new() { ResourceId = 3, Start = Day, End = Day.AddDays(30), IsAvailable = true }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = MaterialId, FactoryId = 1, Quantity = 1000m, AvailableTime = Day },
                new() { AllocationSequence = 2, MaterialId = MaterialId, FactoryId = 1, Quantity = 1000m, AvailableTime = Day }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = "FORWARD", AllowMerge = false, AllowSplit = false
                },
                BatchPolicies = TestBatchPolicy.Permissive(MaterialId, DeptId, allowMerge: false, allowSplit: false),
                SetupTransitionRules = Array.Empty<SetupTransitionRuleSnapshot>()
            }
        };
    }
}
