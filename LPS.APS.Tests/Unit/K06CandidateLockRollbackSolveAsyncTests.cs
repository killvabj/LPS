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
/// **0号位 v2.21 §3.2：Candidate 传播路径上「共享批 + 锁定父件」不得把候选写成半成品**。
///
/// <para>子件 C 一批同供父件 A 与 B；B 已锁定在 RA 09:00–10:00（`DISPATCHED_IMMOVABLE`）。
/// 以 A 为变化种子进入 Candidate 传播：A 的候选位置**不得侵入 B 的锁定窗**，
/// 锁定件逐值不变，C 的共享批不被挤动或重排；无论 A 最终落定还是被拒，
/// 结果里都不允许出现与锁定窗重叠的 Task（幽灵占用），且 A 的量必须三量闭合。</para>
///
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public sealed class K06CandidateLockRollbackSolveAsyncTests
{
    private static readonly DateTime Day = new(2026, 12, 25, 0, 0, 0);
    private const int DeptId = 100;
    private const string Stage = "STAGE1";
    private const string OpCode = "OP10";
    private const int ChildMaterial = 951;
    private const int ParentAMaterial = 952;
    private const int ParentBMaterial = 953;
    private const int ChildResource = 1;
    private const int SharedResource = 2;

    [Fact]
    public async Task 候选传播_共享子件与锁定父件_不侵入锁定窗且锁定件不变()
    {
        var request = Build();

        var result = await new FiniteCapacitySolver().SolveAsync(request);

        Assert.True(result.Success, result.ErrorMessage);

        // ① B 的锁定件逐值不变。
        var bList = result.FinalTasks.Where(t => t.MaterialId == ParentBMaterial).ToList();
        Assert.True(bList.Count == 1,
            "B 任务数=" + bList.Count + "；tasks=" + Dump(result));
        var b = bList[0];
        Assert.Equal(Day.AddHours(9), b.PlannedStartTime);
        Assert.Equal(Day.AddHours(10), b.PlannedEndTime);
        Assert.Equal(SharedResource, b.ResourceId);

        // ② 共享子件 C 的批不被候选挤动（同一批只落一次，数量不变）。
        var c = Assert.Single(result.FinalTasks.Where(t => t.MaterialId == ChildMaterial));
        Assert.Equal(60m, c.Quantity);

        // ③ 共享资源上不得出现任何与锁定窗重叠的 Task（幽灵占用/侵入锁定都是硬失败）。
        var intruders = result.FinalTasks
            .Where(t => t.ResourceId == SharedResource && t.MaterialId != ParentBMaterial)
            .Where(t => t.PlannedStartTime < Day.AddHours(10) && t.PlannedEndTime > Day.AddHours(9))
            .ToList();
        Assert.True(intruders.Count == 0,
            "出现侵入锁定窗的 Task：" + string.Join("；",
                intruders.Select(t => $"{t.MaterialId}/{t.PlannedStartTime:HH:mm}-{t.PlannedEndTime:HH:mm}")));

        // ④ A 要么合法落在锁定窗之外，要么整体未排 —— 不得出现「半个 A」。
        var aTasks = result.FinalTasks.Where(t => t.MaterialId == ParentAMaterial).ToList();
        var aU = result.UnscheduledTasks.Where(u => u.DraftId == "A").Sum(u => u.UnscheduledQty);
        Assert.True(aTasks.Sum(t => t.Quantity) + aU == 20m,
            $"A 三量不闭合：已落 {aTasks.Sum(t => t.Quantity)} + U {aU} ≠ 20；tasks=" + Dump(result));
        Assert.All(aTasks, t =>
            Assert.False(t.PlannedStartTime < Day.AddHours(10) && t.PlannedEndTime > Day.AddHours(9),
                $"A 的 Task [{t.PlannedStartTime:HH:mm}-{t.PlannedEndTime:HH:mm}] 侵入了锁定窗"));
    }

    private static string Dump(DomainSolveResult r)
        => string.Join("；", r.FinalTasks.Select(
            t => $"draft={t.SourceDraftId}/mat={t.MaterialId}/{t.PlannedStartTime:HH:mm}-{t.PlannedEndTime:HH:mm}/r={t.ResourceId}/q={t.Quantity}"));

    private static DomainSolveRequest Build()
        => new()
        {
            PlanVersionId = 1,
            ScheduleRunId = 42L,
            DomainKey = "DOMAIN",
            PlanningStart = Day,
            PlanningEnd = Day.AddDays(30),
            // v2.21 §3.2：以 A 为变化种子进入 Candidate 传播路径。
            CandidateContext = new CandidateContext
            {
                BasePlanVersionId = 1,
                ChangeSeedKeys = new[] { "A" }
            },
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                Demand("C", ChildMaterial, allocSeq: 1, qty: 60m, seq: 1),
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
                new() { ResourceId = ChildResource, Start = Day.AddHours(6), End = Day.AddHours(8), IsAvailable = true },
                // 共享资源 08:00–12:00 可用；其中 09:00–10:00 被 B 锁定。
                new() { ResourceId = SharedResource, Start = Day.AddHours(8), End = Day.AddHours(12), IsAvailable = true }
            },
            ExecutionConstraints = new List<ExecutionConstraint>
            {
                new()
                {
                    DraftId = "B",
                    ResourceId = SharedResource,
                    LockedStart = Day.AddHours(9),
                    LockedEnd = Day.AddHours(10),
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
                        MinExecutionBatchQty = 60m, MaxExecutionBatchQty = 60m,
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
