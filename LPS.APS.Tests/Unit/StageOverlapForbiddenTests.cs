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
/// **AE-005 / O-049**：V1 全局不允许 **Stage 部分重叠 / Transfer Batch 提前放行**。
///
/// <para>冻结逐字：「V1全局`AllowOverlap=false`，上游Stage整批完成后方可依合法有向关系交接；
/// Stage Overlap/Transfer Batch提前放行不属于可开启能力」。</para>
///
/// <para>本测试断言：即使输入 `StageOverlap.AllowOverlap=true` + `TransferBatchQty`，
/// Solver 仍按整批串行，下游 Stage 不得早于上游 Stage 完工。</para>
///
/// <para>纯内存，`SolveAsync` 全链，不连库。</para>
/// </summary>
public class StageOverlapForbiddenTests
{
    private static readonly DateTime PlanningStart = new DateTime(2026, 9, 1, 8, 0, 0);
    private static readonly DateTime PlanningEnd = new DateTime(2026, 9, 30);

    private readonly FiniteCapacitySolver _solver = new();

    [Fact]
    public async Task 输入允许重叠时_下游Stage仍不得早于上游完工()
    {
        var request = Build(allowOverlap: true);

        var result = await _solver.SolveAsync(request);

        Assert.True(result.Success, result.ErrorMessage);

        var s1 = result.FinalTasks.Single(t => t.StageCode == "S1" && t.OperationCode == "OP10");
        var s2 = result.FinalTasks.Single(t => t.StageCode == "S2" && t.OperationCode == "OP20");

        // ★ 核心断言：整批串行 —— 下游开工不早于上游完工
        Assert.True(s2.PlannedStartTime >= s1.PlannedEndTime,
            $"S2 开工 {s2.PlannedStartTime:O} 早于 S1 完工 {s1.PlannedEndTime:O}（出现部分重叠/提前放行）");

        // 留痕：明确记录「输入开了、但被冻结规则强制关闭」
        Assert.Contains(result.SolveTraceNotes, n =>
            n.ReasonCode == "STAGE_OVERLAP_FORCED_OFF");
    }

    [Fact]
    public async Task 输入关闭重叠时_下游同样整批串行()
    {
        var request = Build(allowOverlap: false);

        var result = await _solver.SolveAsync(request);

        Assert.True(result.Success, result.ErrorMessage);
        var s1 = result.FinalTasks.Single(t => t.StageCode == "S1" && t.OperationCode == "OP10");
        var s2 = result.FinalTasks.Single(t => t.StageCode == "S2" && t.OperationCode == "OP20");
        Assert.True(s2.PlannedStartTime >= s1.PlannedEndTime);
        // 未开启时不产强制关闭留痕
        Assert.DoesNotContain(result.SolveTraceNotes, n => n.ReasonCode == "STAGE_OVERLAP_FORCED_OFF");
    }

    private static DomainSolveRequest Build(bool allowOverlap)
    {
        const int deptId = 100;
        const string route = "DEFAULT";

        var demand = new LogicalProductionDemand
        {
            LogicalDemandKey = "d1",
            PlanVersionId = 1L,
            DomainKey = "DOMAIN",
            AllocationSequence = 1,
            DemandKey = "d1",
            MaterialId = 1,
            FactoryId = 1,
            StartStageCode = "S1",
            NetOutputQty = 10m,
            PlannedProcessQty = 10m,
            RequiredAvailableTime = new DateTime(2026, 9, 20),
            DemandSequence = 1
        };

        var routingOps = new List<RoutingOperation>
        {
            new()
            {
                MaterialId = 1,
                ProductionDepartmentId = deptId,
                RouteCode = route,
                PathId = 1,
                OperationCode = "OP10",
                StageCode = "S1",
                StandardDuration = 60m * 60m,
                SetupTime = 0m
            },
            new()
            {
                MaterialId = 1,
                ProductionDepartmentId = deptId,
                RouteCode = route,
                PathId = 1,
                OperationCode = "OP20",
                StageCode = "S2",
                StandardDuration = 60m * 60m,
                SetupTime = 0m
            }
        };

        var dependencies = new List<RoutingDependency>
        {
            new()
            {
                MaterialId = 1,
                ProductionDepartmentId = deptId,
                RouteCode = route,
                PathId = 1,
                FromOperationCode = "OP10",
                ToOperationCode = "OP20",
                DependencyType = "ES",
                LagTime = 0m
            }
        };

        var eligibilities = new List<OperationResourceEligibility>
        {
            new()
            {
                MaterialId = 1,
                ProductionDepartmentId = deptId,
                RouteCode = route,
                OperationCode = "OP10",
                ResourceId = 1,
                Priority = 1,
                CapacityFactor = 1m
            },
            new()
            {
                MaterialId = 1,
                ProductionDepartmentId = deptId,
                RouteCode = route,
                OperationCode = "OP20",
                ResourceId = 2,
                Priority = 1,
                CapacityFactor = 1m
            }
        };

        var resources = new List<ResourceDefinition>
        {
            new() { ResourceId = 1, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m },
            new() { ResourceId = 2, ResourceCode = "R2", FactoryCode = "F1", Capacity = 1m }
        };

        var calendarSlots = new List<ResourceCalendarSlot>
        {
            new() { ResourceId = 1, Start = PlanningStart, End = PlanningEnd, IsAvailable = true },
            new() { ResourceId = 2, Start = PlanningStart, End = PlanningEnd, IsAvailable = true }
        };

        var deptContexts = new List<MaterialStageDepartmentContextDto>
        {
            new() { MaterialId = 1, StageCode = "S1", ProductionDepartmentId = deptId },
            new() { MaterialId = 1, StageCode = "S2", ProductionDepartmentId = deptId }
        };

        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = PlanningStart,
            PlanningEnd = PlanningEnd,
            LogicalProductionDemands = new List<LogicalProductionDemand> { demand },
            RoutingOperations = routingOps,
            RoutingDependencies = dependencies,
            OperationResourceEligibility = eligibilities,
            MaterialStageDepartmentContexts = deptContexts,
            Resources = resources,
            CalendarSlots = calendarSlots,
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters { SchedulingDirection = "FORWARD" },
                SolverStrategy = new SolverStrategyBlock
                {
                    StageOverlap = new StageOverlapParams
                    {
                        AllowOverlap = allowOverlap,
                        TransferBatchQty = 5m,
                        ThresholdQty = 5m,
                        ThresholdPercent = 50m
                    }
                },
                BatchPolicies = TestBatchPolicy.Permissive(new[] { 1 }, deptId)
            }
        };
    }
}
