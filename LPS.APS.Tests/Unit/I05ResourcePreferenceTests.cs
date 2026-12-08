using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using RoutingDependency = LPS.APS.Core.Entities.APS.RoutingDependency;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **I-05：资源软偏好完整路径**（v1.31 I-05）——软偏好**不是硬过滤**，冻结目标优先。
///
/// <para>三格判别：</para>
/// <list type="number">
///   <item>两资源都按期：**高偏好晚槽** 胜过低偏好早槽（L4：显式偏好 → Priority 层 → 完成更早）；</item>
///   <item>高偏好资源无合法槽：**不得硬拒**，回落到低偏好合法早槽；</item>
///   <item>高偏好槽不按期、低偏好槽按期：**按期优先**（L0 压过 L4）。</item>
/// </list>
/// <para>纯内存、合成 DTO，不连库。</para>
/// </summary>
public class I05ResourcePreferenceTests
{
    private static readonly DateTime Day = new(2026, 12, 1);
    private const int MaterialId = 1;
    private const int DeptId = 100;
    private const string Stage = "STAGE1";
    private const string Op = "OP10";

    [Fact]
    public async Task 双资源都按期_高偏好晚槽胜过低偏好早槽()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(
            Build(
                due: Day.AddDays(10),
                r1Priority: 1, r1Start: Day.AddHours(24),
                r2Priority: 10, r2Start: Day));

        Assert.True(result.Success, result.ErrorMessage);
        var task = Assert.Single(result.FinalTasks);
        Assert.Equal(1, task.ResourceId);
        Assert.Equal(Day.AddHours(24), task.PlannedStartTime);
        Assert.Equal(Day.AddHours(25), task.PlannedEndTime);
    }

    [Fact]
    public async Task 高偏好资源无合法槽_软偏好不硬拒_回落低偏好早槽()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(
            Build(
                due: Day.AddDays(10),
                r1Priority: 1, r1Start: Day.AddHours(24), r1WindowHours: 0.5,   // 30min < 1h ⇒ 无槽
                r2Priority: 10, r2Start: Day));

        Assert.True(result.Success, result.ErrorMessage);
        var task = Assert.Single(result.FinalTasks);
        Assert.Equal(2, task.ResourceId);
        Assert.Equal(Day, task.PlannedStartTime);
    }

    [Fact]
    public async Task 高偏好槽不按期_低偏好按期_按期优先()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(
            Build(
                due: Day.AddDays(10),
                r1Priority: 1, r1Start: Day.AddDays(11),   // 晚于交期
                r2Priority: 10, r2Start: Day));

        Assert.True(result.Success, result.ErrorMessage);
        var task = Assert.Single(result.FinalTasks);
        Assert.Equal(2, task.ResourceId);
        Assert.Equal(Day, task.PlannedStartTime);
    }

    // ─────────────────────────── 夹具 ───────────────────────────

    private static DomainSolveRequest Build(
        DateTime due,
        int r1Priority, DateTime r1Start, double r1WindowHours = 6,
        int r2Priority = 10, DateTime r2Start = default)
    {
        if (r2Start == default) r2Start = Day;

        const string RouteCode = "RT";
        const int PathId = 1;
        const decimal Qty = 1m;

        var routingOp = new RoutingOperation
        {
            MaterialId = MaterialId,
            ProductionDepartmentId = DeptId,
            RouteCode = RouteCode,
            PathId = PathId,
            OperationCode = Op,
            StageCode = Stage,
            StandardDuration = 3600m,               // 1 件 = 60min（按分钟口径，3600 秒折算）
            OperationPlanningMode = "FINITE_RESOURCE"
        };

        var elig = new[]
        {
            new OperationResourceEligibility
            {
                MaterialId = MaterialId, ProductionDepartmentId = DeptId,
                RouteCode = RouteCode, PathId = PathId,
                OperationCode = Op, ResourceId = 1, Priority = r1Priority, CapacityFactor = 1m
            },
            new OperationResourceEligibility
            {
                MaterialId = MaterialId, ProductionDepartmentId = DeptId,
                RouteCode = RouteCode, PathId = PathId,
                OperationCode = Op, ResourceId = 2, Priority = r2Priority, CapacityFactor = 1m
            }
        };

        return new DomainSolveRequest
        {
            PlanVersionId = 1,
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
                    StartStageCode = Stage,
                    NetOutputQty = Qty, PlannedProcessQty = Qty,
                    RequiredAvailableTime = due,
                    DemandSequence = 1,
                    RouteCode = RouteCode, PathId = PathId
                }
            },
            RoutingOperations = new List<RoutingOperation> { routingOp },
            RoutingDependencies = Array.Empty<RoutingDependency>(),
            OperationResourceEligibility = elig,
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = MaterialId, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            ExecutionConstraints = Array.Empty<ExecutionConstraint>(),
            Resources = new[] { 1, 2 }.Select(rid => new ResourceDefinition
            {
                ResourceId = rid, ResourceCode = $"R{rid}", FactoryCode = "F1", Capacity = 1m
            }).ToList(),
            CalendarSlots = new[]
            {
                new ResourceCalendarSlot
                {
                    ResourceId = 1, Start = r1Start,
                    End = r1Start.AddHours(r1WindowHours), IsAvailable = true
                },
                new ResourceCalendarSlot
                {
                    ResourceId = 2, Start = r2Start,
                    End = r2Start.AddHours(6), IsAvailable = true
                }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = "FORWARD",
                    AllowMerge = false,
                    AllowSplit = false
                },
                BatchPolicies = TestBatchPolicy.Permissive(MaterialId, DeptId, allowMerge: false, allowSplit: false),
                SetupTransitionRules = Array.Empty<SetupTransitionRuleSnapshot>()
            }
        };
    }
}
