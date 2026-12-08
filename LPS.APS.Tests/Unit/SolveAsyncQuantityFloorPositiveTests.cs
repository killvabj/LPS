using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **SolveAsync 全链路正例**（K06-3 数量阈值）：子件 100 分两批（60@T1、40@T2），
/// 父件只需自己那 60 ⇒ 父件应在 T1 后即可开工，不必等 T2。
///
/// <para>几何（确定性）：窗口 6:00–20:00；BACKWARD；子件交期 7:30 ⇒ 批 1 [6:30,7:30] 落定、
/// 批 2 越界失败；父件交期 6:00 ⇒ Phase2 未排。Phase4 正排：批 2 → [7:30,8:10]；
/// 父件「按阈值」应在 7:30 开工（旧口径会等 8:10）。</para>
/// </summary>
public sealed class SolveAsyncQuantityFloorPositiveTests
{
    private static readonly DateTime Day = new(2026, 9, 1, 0, 0, 0);
    private static readonly DateTime WindowStart = Day.AddHours(6);
    private static readonly DateTime WindowEnd = Day.AddHours(20);
    private const int DeptId = 100;
    private const int ChildMaterialId = 901;
    private const int ParentMaterialId = 902;
    private const int ChildResourceId = 1;
    private const int ParentResourceId = 2;
    private const string Stage = "STAGE1";

    private readonly FiniteCapacitySolver _solver = new();

    [Fact]
    public async Task 父件只需首批60_不必等第二批40()
    {
        var result = await _solver.SolveAsync(Build());

        var childTasks = result.FinalTasks.Where(t => t.MaterialId == ChildMaterialId)
            .OrderBy(t => t.PlannedEndTime).ToList();
        var parentTask = Assert.Single(result.FinalTasks.Where(t => t.MaterialId == ParentMaterialId));

        Assert.Equal(2, childTasks.Count);                    // 夹具自检：两批都在
        var t1 = childTasks[0].PlannedEndTime;
        var t2 = childTasks[1].PlannedEndTime;
        Assert.True(t2 > t1, "夹具未形成「第二批更晚」");

        // 诊断：若阈值未参与，会落 K06_REQUIRED_QTY_FALLBACK（带失败原因）。
        var fallbacks = result.SolveTraceNotes
            .Where(n => n.ReasonCode == "K06_REQUIRED_QTY_FALLBACK" && n.Key == "P1")
            .Select(n => n.Message)
            .ToList();
        Assert.True(fallbacks.Count == 0, string.Join("\n", fallbacks));

        Assert.True(parentTask.PlannedStartTime >= t1.AddMinutes(-1),
            $"父件不得早于首批完成 {t1:O}；实际 {parentTask.PlannedStartTime:O}");
        Assert.True(parentTask.PlannedStartTime < t2,
            $"父件只需 60，不应被拖到第二批完成 {t2:O}；实际 {parentTask.PlannedStartTime:O}");
    }

    private static DomainSolveRequest Build()
    {
        var demands = new List<LogicalProductionDemand>
        {
            Demand("C1", ChildMaterialId, 1L, 120m, 1, Day.AddHours(7).AddMinutes(30)),
            Demand("P1", ParentMaterialId, 2L, 60m, 2, Day.AddHours(6)),
        };

        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = Day,
            PlanningEnd = Day.AddDays(30),
            LogicalProductionDemands = demands,
            MaterialRequirementLinks = new List<MaterialRequirementLink>
            {
                new()
                {
                    ConsumerLogicalDemandKey = "P1",
                    ProducerLogicalDemandKey = "C1",
                    ChildDemandKey = "C1",
                    ConsumerMaterialId = ParentMaterialId,
                    ProducerMaterialId = ChildMaterialId,
                    RequiredQty = 60m,
                    ProducerAllocationSequence = 1L,
                    LagMinutes = 0m
                }
            },
            RoutingOperations = new List<RoutingOperation>
            {
                Op(ChildMaterialId),
                Op(ParentMaterialId),
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                Elig(ChildMaterialId, ChildResourceId),
                Elig(ParentMaterialId, ParentResourceId),
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = ChildMaterialId, StageCode = Stage, ProductionDepartmentId = DeptId },
                new() { MaterialId = ParentMaterialId, StageCode = Stage, ProductionDepartmentId = DeptId },
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = ChildResourceId, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m },
                new() { ResourceId = ParentResourceId, ResourceCode = "R2", FactoryCode = "F1", Capacity = 1m },
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = ChildResourceId, Start = WindowStart, End = WindowEnd, IsAvailable = true },
                new() { ResourceId = ParentResourceId, Start = WindowStart, End = WindowEnd, IsAvailable = true },
            },
            ExecutionConstraints = Array.Empty<ExecutionConstraint>(),
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = "BACKWARD",
                    AllowMerge = false,
                    AllowSplit = false
                },
                BatchPolicies = new[]
                {
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = ChildMaterialId, ProductionDepartmentId = DeptId,
                        MinExecutionBatchQty = 60m, MaxExecutionBatchQty = 60m,
                        AllowSplit = true, AllowMerge = false
                    },
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = ParentMaterialId, ProductionDepartmentId = DeptId,
                        MinExecutionBatchQty = 60m, MaxExecutionBatchQty = 60m,
                        AllowSplit = false, AllowMerge = false
                    }
                },
                SetupTransitionRules = Array.Empty<SetupTransitionRuleSnapshot>()
            }
        };
    }

    private static LogicalProductionDemand Demand(
        string key, int materialId, long allocSeq, decimal qty, int demandSeq, DateTime due)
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
            RequiredAvailableTime = due,
            DemandSequence = demandSeq,
            QuantityAuthority = QuantityAuthorityValues.None
        };

    private static RoutingOperation Op(int materialId) => new()
    {
        MaterialId = materialId,
        ProductionDepartmentId = DeptId,
        RouteCode = "DEFAULT",
        OperationCode = "OP10",
        StageCode = Stage,
        StandardDuration = 60m,            // 60 秒/件 = 1 分钟/件
        OperationPlanningMode = "FINITE_RESOURCE"
    };

    private static OperationResourceEligibility Elig(int materialId, int resourceId) => new()
    {
        MaterialId = materialId,
        ProductionDepartmentId = DeptId,
        RouteCode = "DEFAULT",
        OperationCode = "OP10",
        ResourceId = resourceId,
        Priority = 1,
        CapacityFactor = 1m
    };
}
