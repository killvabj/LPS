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
/// **模式B MB-T01（09 验收包 v2.5）端到端**：单父单子，一条真实 BOM 父边，真实求解。
///
/// <para>夹具：子 C（物料 200，10 件）→ 父 P（物料 100，10 件），各一道工序、各一台资源，
/// 父边 `RequiredQty=10 / Lag=0`。</para>
///
/// <para>必要结果：父子都真实排下；父不得早于子完工（ES 边生效）；量守恒。</para>
/// </summary>
public sealed class MBT01SingleEdgeEndToEndTests
{
    private static readonly DateTime D0 = new(2026, 12, 21, 8, 0, 0);
    private const int DeptId = 941;
    private const string Stage = "S1";
    private const int ParentMaterial = 100;
    private const int ChildMaterial = 200;
    private const int ParentResource = 9001;
    private const int ChildResource = 9002;

    [Fact]
    public async Task 单父单子_真实求解_父不早于子完工()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(Build());

        Assert.True(result.Success, result.ErrorMessage);

        var child = result.FinalTasks.Where(t => t.SourceDraftId == "C").ToList();
        var parent = result.FinalTasks.Where(t => t.SourceDraftId == "P").ToList();
        Assert.NotEmpty(child);
        Assert.NotEmpty(parent);

        // 父边 ES：父开工不得早于子完工（Lag=0）。
        Assert.True(parent.Min(t => t.PlannedStartTime) >= child.Max(t => t.PlannedEndTime),
            $"父 {parent.Min(t => t.PlannedStartTime):O} 早于子完工 {child.Max(t => t.PlannedEndTime):O}");

        // 量守恒：Σ份额 + ΣU = 声明量（两需求各 10）。
        foreach (var key in new[] { "P", "C" })
        {
            var share = result.AllocationShares
                .Where(s => result.FinalTasks.Any(t => t.FinalDraftId == s.FinalDraftId && t.SourceDraftId == key))
                .Sum(s => s.ComponentQty);
            var u = result.UnscheduledTasks.Where(x => x.DraftId == key).Sum(x => x.UnscheduledQty);
            Assert.Equal(10m, share + u);
        }
    }

    private static DomainSolveRequest Build() => new()
    {
        PlanVersionId = 1,
        DomainKey = "DOMAIN",
        PlanningStart = D0,
        PlanningEnd = D0.AddDays(30),
        LogicalProductionDemands = new List<LogicalProductionDemand>
        {
            Demand("C", ChildMaterial, seq: 1),
            Demand("P", ParentMaterial, seq: 2)
        },
        MaterialRequirementLinks = new List<MaterialRequirementLink>
        {
            new()
            {
                ConsumerLogicalDemandKey = "P",
                ProducerLogicalDemandKey = "C",
                ChildDemandKey = "C",
                ConsumerMaterialId = ParentMaterial,
                ProducerMaterialId = ChildMaterial,
                RequiredQty = 10m,
                ProducerAllocationSequence = 1,
                LagMinutes = 0m
            }
        },
        RoutingOperations = new List<RoutingOperation>
        {
            Op(ChildMaterial, "C10"), Op(ParentMaterial, "P10")
        },
        OperationResourceEligibility = new List<OperationResourceEligibility>
        {
            Elig(ChildMaterial, "C10", ChildResource), Elig(ParentMaterial, "P10", ParentResource)
        },
        MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
        {
            new() { MaterialId = ChildMaterial, StageCode = Stage, ProductionDepartmentId = DeptId },
            new() { MaterialId = ParentMaterial, StageCode = Stage, ProductionDepartmentId = DeptId }
        },
        Resources = new List<ResourceDefinition>
        {
            new() { ResourceId = ChildResource, ResourceCode = "RC", FactoryCode = "F1", Capacity = 1m },
            new() { ResourceId = ParentResource, ResourceCode = "RP", FactoryCode = "F1", Capacity = 1m }
        },
        CalendarSlots = new List<ResourceCalendarSlot>
        {
            new() { ResourceId = ChildResource, Start = D0, End = D0.AddDays(30), IsAvailable = true },
            new() { ResourceId = ParentResource, Start = D0, End = D0.AddDays(30), IsAvailable = true }
        },
        MaterialConstraints = new List<MaterialAvailabilitySlice>
        {
            new() { AllocationSequence = 1, MaterialId = ChildMaterial, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 },
            new() { AllocationSequence = 2, MaterialId = ParentMaterial, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 }
        },
        StrategySnapshot = new SolverStrategySnapshot
        {
            Parameters = new FiniteCapacityParameters
            {
                SchedulingDirection = "FORWARD", AllowMerge = false, AllowSplit = false
            },
            BatchPolicies = new[]
            {
                new BatchPolicyRuleSnapshot
                {
                    MaterialId = ChildMaterial, ProductionDepartmentId = DeptId,
                    MinExecutionBatchQty = 10m, MaxExecutionBatchQty = 10m,
                    AllowSplit = false, AllowMerge = false
                },
                new BatchPolicyRuleSnapshot
                {
                    MaterialId = ParentMaterial, ProductionDepartmentId = DeptId,
                    MinExecutionBatchQty = 10m, MaxExecutionBatchQty = 10m,
                    AllowSplit = false, AllowMerge = false
                }
            }
        }
    };

    private static LogicalProductionDemand Demand(string key, int materialId, int seq) => new()
    {
        LogicalDemandKey = key,
        DemandKey = "ORDER_" + key,
        AllocationSequence = seq,
        MaterialId = materialId,
        FactoryId = 1,
        IsRootDemand = true,
        StartStageCode = Stage,
        NetOutputQty = 10m,
        PlannedProcessQty = 10m,
        UOM = "PS",
        DemandSequence = seq,
        RequiredAvailableTime = D0.AddDays(20),
        QuantityAuthority = QuantityAuthorityValues.None
    };

    private static RoutingOperation Op(int materialId, string op) => new()
    {
        MaterialId = materialId, ProductionDepartmentId = DeptId, RouteCode = "R1", PathId = 1,
        OperationCode = op, OperationName = op, StageCode = Stage, StandardDuration = 60m, SetupTime = 0m
    };

    private static OperationResourceEligibility Elig(int materialId, string op, int resourceId) => new()
    {
        MaterialId = materialId, ProductionDepartmentId = DeptId, RouteCode = "R1",
        OperationCode = op, ResourceId = resourceId, Priority = 1, CapacityFactor = 1m
    };
}
