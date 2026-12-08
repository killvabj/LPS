using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **生产入口**（`PhaseFourLocalRepair.Repair`）上的 K06-3 数量阈值下界：
/// 父件 P 只需子件 C 的 60（C 分两批 60@T1、40@T2，且 C 只有 P 一个消费者），
/// P 的开工下界应为 **T1**；旧口径「等全部子件完工」会拖到 T2。
/// </summary>
public sealed class P4RequiredQuantityFloorRepairEntryTests
{
    private static readonly DateTime T0 = new(2026, 12, 7, 8, 0, 0, DateTimeKind.Unspecified);
    private const int DeptId = 100;
    private const string Stage = "S1";
    private const string Op = "OP10";

    private static FinalTaskDraft ChildTask(string id, DateTime end, decimal qty, string batch)
        => new()
        {
            FinalDraftId = id,
            SourceDraftId = "C",
            MaterialId = 200,
            FactoryId = 1,
            StageCode = Stage,
            OperationCode = Op,
            ResourceId = 1,
            ResourceCode = "R1",
            Quantity = qty,
            PlannedProcessQty = qty,
            UOM = "PCS",
            PlannedStartTime = end.AddHours(-1),
            PlannedEndTime = end,
            Duration = 60m,
            ExecutionBatchDraftKey = batch,
            StageExecutionBatchDraftKey = batch
        };

    private static DomainSolveRequest BuildRequest(bool withSecondConsumer = false)
    {
        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            ScheduleRunId = 42L,
            DomainKey = "DOMAIN",
            PlanningStart = T0,
            PlanningEnd = T0.AddDays(30),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = "C", PlanVersionId = 1L, DomainKey = "DOMAIN",
                    AllocationSequence = 100, DemandKey = "ORDER_C", MaterialId = 200, FactoryId = 1,
                    StartStageCode = Stage, NetOutputQty = 100m, PlannedProcessQty = 100m,
                    RequiredAvailableTime = T0.AddDays(30), DemandSequence = 1,
                    QuantityAuthority = QuantityAuthorityValues.None
                },
                new()
                {
                    LogicalDemandKey = "P", PlanVersionId = 1L, DomainKey = "DOMAIN",
                    AllocationSequence = 200, DemandKey = "ORDER_P", MaterialId = 100, FactoryId = 1,
                    StartStageCode = Stage, NetOutputQty = 60m, PlannedProcessQty = 60m,
                    RequiredAvailableTime = T0.AddDays(30), DemandSequence = 2,
                    QuantityAuthority = QuantityAuthorityValues.None
                }
            }.Concat(withSecondConsumer
                ? new[]
                {
                    new LogicalProductionDemand
                    {
                        LogicalDemandKey = "B", PlanVersionId = 1L, DomainKey = "DOMAIN",
                        AllocationSequence = 201, DemandKey = "ORDER_B", MaterialId = 100, FactoryId = 1,
                        StartStageCode = Stage, NetOutputQty = 40m, PlannedProcessQty = 40m,
                        RequiredAvailableTime = T0.AddDays(30), DemandSequence = 3,
                        QuantityAuthority = QuantityAuthorityValues.None
                    }
                }
                : Array.Empty<LogicalProductionDemand>()).ToList(),
            MaterialRequirementLinks = new List<MaterialRequirementLink>
            {
                new()
                {
                    ConsumerLogicalDemandKey = "P",
                    ProducerLogicalDemandKey = "C",
                    ChildDemandKey = "ORDER_C",
                    ConsumerMaterialId = 100,
                    ProducerMaterialId = 200,
                    RequiredQty = 60m,
                    ProducerAllocationSequence = 100,
                    LagMinutes = 0m
                }
            }.Concat(withSecondConsumer
                ? new[]
                {
                    new MaterialRequirementLink
                    {
                        ConsumerLogicalDemandKey = "B",
                        ProducerLogicalDemandKey = "C",
                        ChildDemandKey = "ORDER_C",
                        ConsumerMaterialId = 100,
                        ProducerMaterialId = 200,
                        RequiredQty = 40m,
                        ProducerAllocationSequence = 100,
                        LagMinutes = 0m
                    }
                }
                : Array.Empty<MaterialRequirementLink>()).ToList(),
            RoutingOperations = new List<RoutingOperation>
            {
                new() { MaterialId = 100, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT",
                        OperationCode = Op, StageCode = Stage,
                        StandardDuration = 60m, OperationPlanningMode = "FINITE_RESOURCE" },
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                new() { MaterialId = 100, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT",
                        OperationCode = Op, ResourceId = 2, Priority = 1, CapacityFactor = 1m },
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = 100, StageCode = Stage, ProductionDepartmentId = DeptId },
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = 1, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m },
                new() { ResourceId = 2, ResourceCode = "R2", FactoryCode = "F1", Capacity = 1m },
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = 1, Start = T0, End = T0.AddDays(30), IsAvailable = true },
                new() { ResourceId = 2, Start = T0, End = T0.AddDays(30), IsAvailable = true },
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = "FORWARD",
                    AllowMerge = false,
                    AllowSplit = false,
                },
                BatchPolicies = Array.Empty<BatchPolicyRuleSnapshot>(),
            },
        };
    }

    [Fact]
    public void 共享子件两父_按顺序消费_P先T1_B等T2()
    {
        // 0号位 v2.16 §3：共享供给按父件顺序消费 —— P（seq 2）先 60，B（seq 3）再 40。
        var request = BuildRequest(withSecondConsumer: true);

        var scheduleResult = new InitialScheduleResult
        {
            ScheduledTasks = new List<FinalTaskDraft>
            {
                ChildTask("C_T1", T0.AddHours(1), 60m, "SB1"),
                ChildTask("C_T2", T0.AddHours(2), 40m, "SB2")
            },
            UnscheduledDemandKeys = new List<string> { "P", "B" }
        };

        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);
        var result = new PhaseFourLocalRepair().Repair(
            request, scheduleResult, new DiagnosticsResult(), constraints);

        var repairedP = result.RepairedTasks.Where(t => t.SourceDraftId == "P").ToList();
        Assert.NotEmpty(repairedP);
        var startP = repairedP.Min(t => t.PlannedStartTime);
        Assert.True(startP >= T0.AddHours(1), $"P 不得早于首批 60；实际 {startP:O}");
        Assert.True(startP < T0.AddHours(2), $"P 只需自己的 60；实际 {startP:O}");

        var repairedB = result.RepairedTasks.Where(t => t.SourceDraftId == "B").ToList();
        Assert.NotEmpty(repairedB);
        Assert.True(repairedB.Min(t => t.PlannedStartTime) >= T0.AddHours(2),
            "B 须等共享供给累计到 100（P 先消费 60）");
    }

    [Fact]
    public void 父件只需子件首批_生产入口修复下界取阈值时点而非全部完工()
    {
        var request = BuildRequest();
        var scheduleResult = new InitialScheduleResult
        {
            ScheduledTasks = new List<FinalTaskDraft>
            {
                ChildTask("C_T1", T0.AddHours(1), 60m, "SB1"),
                ChildTask("C_T2", T0.AddHours(2), 40m, "SB2")
            },
            UnscheduledDemandKeys = new List<string> { "P" }
        };

        var constraints = new PhaseOneConstraintBuilder().BuildConstraints(request);
        var result = new PhaseFourLocalRepair().Repair(
            request, scheduleResult, new DiagnosticsResult(), constraints);

        var repaired = result.RepairedTasks.Where(t => t.SourceDraftId == "P").ToList();
        Assert.NotEmpty(repaired);
        var start = repaired.Min(t => t.PlannedStartTime);

        Assert.True(start >= T0.AddHours(1), $"父件不得早于其 60 到达时点；实际 {start:O}");
        Assert.True(start < T0.AddHours(2),
            $"父件只需首批 60，不得被拖到子件全部完工 T2；实际 {start:O}");
        Assert.DoesNotContain(constraints.TraceNotes, n =>
            n.ReasonCode == "K06_REQUIRED_QTY_FALLBACK" && n.Key == "P");
    }
}
