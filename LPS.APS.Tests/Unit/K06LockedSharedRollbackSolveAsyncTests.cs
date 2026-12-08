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
/// **0号位 v2.21 §3.2：SolveAsync 入口上「共享供给 + 一父锁定 ⇒ 整次候选回滚」**。
///
/// <para>子件 C 一批 100，同时供父件 A（需 20）与父件 B（需 40，**已锁定**在 RB 08:00–09:00）。
/// A 的合格资源与 B 锁定块是同一台，且 A 唯一可用的日历窗与锁定块重叠 ⇒
/// A 的候选必须**整体拒绝**：不落部分 Task、不占共享份额、不挤压锁定件；
/// B 的锁定件逐值不变，C 的批照常落定。</para>
///
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public sealed class K06LockedSharedRollbackSolveAsyncTests
{
    private static readonly DateTime Day = new(2026, 12, 24, 0, 0, 0);
    private const int DeptId = 100;
    private const string Stage = "STAGE1";
    private const string OpCode = "OP10";
    private const int ChildMaterial = 941;
    private const int ParentAMaterial = 942;
    private const int ParentBMaterial = 943;
    private const int ChildResource = 1;
    private const int SharedResource = 2;

    [Fact]
    public async Task 共享子件_另一父锁定_重叠候选整体回滚_锁定件与份额均不变()
    {
        var request = Build();
        var result = await new FiniteCapacitySolver().SolveAsync(request);

        Assert.True(result.Success, result.ErrorMessage);

        // B 的锁定件逐值不变。
        var bList = result.FinalTasks.Where(t => t.MaterialId == ParentBMaterial).ToList();
        Assert.True(bList.Count == 1,
            "B 任务数=" + bList.Count + "；tasks=" + string.Join("；", result.FinalTasks.Select(
                t => $"draft={t.SourceDraftId}/mat={t.MaterialId}/{t.PlannedStartTime:HH:mm}-{t.PlannedEndTime:HH:mm}/r={t.ResourceId}/q={t.Quantity}"))
            + "；unsched=" + string.Join(",", result.UnscheduledTasks.Select(u => u.DraftId)));
        var b = bList[0];
        Assert.Equal(Day.AddHours(8), b.PlannedStartTime);
        Assert.Equal(Day.AddHours(9), b.PlannedEndTime);
        Assert.Equal(SharedResource, b.ResourceId);

        // A 一个 Task 都不落（候选整体拒绝，不留部分落位）。
        Assert.True(!result.FinalTasks.Any(t => t.MaterialId == ParentAMaterial),
            "A 落了部分 Task ⇒ 候选没有整体回滚；notes="
            + string.Join(" || ", result.SolveTraceNotes.Select(n => n.Key + ":" + n.ReasonCode)));
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "A");

        // C 的批照常落定，且不被 A 的部分落位挤占。
        var cList = result.FinalTasks.Where(t => t.MaterialId == ChildMaterial).ToList();
        Assert.True(cList.Count == 1,
            "C 任务数=" + cList.Count + "；tasks=" + string.Join("；", result.FinalTasks.Select(
                t => $"draft={t.SourceDraftId}/mat={t.MaterialId}/{t.PlannedStartTime:HH:mm}-{t.PlannedEndTime:HH:mm}/r={t.ResourceId}/q={t.Quantity}"))
            + "；notes=" + string.Join(" || ", result.SolveTraceNotes.Where(n => n.Key == "C").Select(n => n.ReasonCode)));
        var c = cList[0];
        Assert.Equal(100m, c.Quantity);

        // 结果不允许出现与锁定窗重叠的 Task（幽灵占用 / 挤动锁定件都是硬失败）。
        var sharedTasks = result.FinalTasks.Where(t => t.ResourceId == SharedResource && t.MaterialId != ParentBMaterial).ToList();
        Assert.DoesNotContain(sharedTasks, t =>
            t.PlannedStartTime < Day.AddHours(9) && t.PlannedEndTime > Day.AddHours(8));
    }

    private static DomainSolveRequest Build()
        => new()
        {
            PlanVersionId = 1,
            ScheduleRunId = 42L,
            DomainKey = "DOMAIN",
            PlanningStart = Day,
            PlanningEnd = Day.AddDays(30),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                Demand("C", ChildMaterial, allocSeq: 1, qty: 100m, seq: 1),
                Demand("A", ParentAMaterial, allocSeq: 2, qty: 20m, seq: 2),
                Demand("B", ParentBMaterial, allocSeq: 3, qty: 40m, seq: 3)
            },
            MaterialRequirementLinks = new List<MaterialRequirementLink>
            {
                new()
                {
                    ConsumerLogicalDemandKey = "A", ProducerLogicalDemandKey = "C", ChildDemandKey = "C",
                    ConsumerMaterialId = ParentAMaterial, ProducerMaterialId = ChildMaterial,
                    RequiredQty = 20m, ProducerAllocationSequence = 1L, LagMinutes = 0m
                },
                new()
                {
                    ConsumerLogicalDemandKey = "B", ProducerLogicalDemandKey = "C", ChildDemandKey = "C",
                    ConsumerMaterialId = ParentBMaterial, ProducerMaterialId = ChildMaterial,
                    RequiredQty = 40m, ProducerAllocationSequence = 1L, LagMinutes = 0m
                }
            },
            RoutingOperations = new List<RoutingOperation>
            {
                Op(ChildMaterial), Op(ParentAMaterial), Op(ParentBMaterial)
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                Elig(ChildMaterial, ChildResource),
                Elig(ParentAMaterial, SharedResource),
                Elig(ParentBMaterial, SharedResource)
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = ChildMaterial, StageCode = Stage, ProductionDepartmentId = DeptId },
                new() { MaterialId = ParentAMaterial, StageCode = Stage, ProductionDepartmentId = DeptId },
                new() { MaterialId = ParentBMaterial, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = ChildResource, ResourceCode = "RC", FactoryCode = "F1", Capacity = 1m },
                new() { ResourceId = SharedResource, ResourceCode = "RS", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = ChildResource, Start = Day.AddHours(6), End = Day.AddHours(10), IsAvailable = true },
                // 共享资源只有 08:00–08:20 这一小段空档 —— 正好被 B 的锁定块 08:00–09:00 覆盖。
                new() { ResourceId = SharedResource, Start = Day.AddHours(8), End = Day.AddHours(8).AddMinutes(20), IsAvailable = true }
            },
            ExecutionConstraints = new List<ExecutionConstraint>
            {
                new()
                {
                    DraftId = "B",
                    ResourceId = SharedResource,
                    LockedStart = Day.AddHours(8),
                    LockedEnd = Day.AddHours(9),
                    ConstraintType = "DISPATCHED_IMMOVABLE",
                    StageCode = Stage,
                    OperationCode = OpCode,
                    LockedQuantity = 40m,
                    LockedNetOutputQty = 40m,
                    LockedPlannedProcessQty = 40m
                }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = ChildMaterial, FactoryId = 1, Quantity = 1000m, AvailableTime = Day },
                new() { AllocationSequence = 2, MaterialId = ParentAMaterial, FactoryId = 1, Quantity = 1000m, AvailableTime = Day },
                new() { AllocationSequence = 3, MaterialId = ParentBMaterial, FactoryId = 1, Quantity = 1000m, AvailableTime = Day }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = "FORWARD",
                    AllowMerge = false,
                    AllowSplit = false
                },
                BatchPolicies = new[]
                {
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = ChildMaterial, ProductionDepartmentId = DeptId,
                        MinExecutionBatchQty = 100m, MaxExecutionBatchQty = 100m,
                        AllowSplit = false, AllowMerge = false
                    },
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = ParentAMaterial, ProductionDepartmentId = DeptId,
                        MinExecutionBatchQty = 20m, MaxExecutionBatchQty = 20m,
                        AllowSplit = false, AllowMerge = false
                    },
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = ParentBMaterial, ProductionDepartmentId = DeptId,
                        MinExecutionBatchQty = 40m, MaxExecutionBatchQty = 40m,
                        AllowSplit = false, AllowMerge = false
                    }
                }
            }
        };

    private static LogicalProductionDemand Demand(string key, int materialId, long allocSeq, decimal qty, int seq)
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
            RequiredAvailableTime = Day.AddDays(30),
            DemandSequence = seq,
            QuantityAuthority = QuantityAuthorityValues.None
        };

    private static RoutingOperation Op(int materialId) => new()
    {
        MaterialId = materialId, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT", PathId = 1,
        OperationCode = OpCode, StageCode = Stage, StandardDuration = 60m, SetupTime = 0m
    };

    private static OperationResourceEligibility Elig(int materialId, int resourceId) => new()
    {
        MaterialId = materialId, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT",
        OperationCode = OpCode, ResourceId = resourceId, Priority = 1, CapacityFactor = 1m
    };
}
