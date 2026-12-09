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
/// **T-08（09 验收包 v2.5）端到端**：部分承接不丢需求、不把缺口当零。
///
/// <para>夹具：单需求净量 100，PI Stage 合法自由量只有 60。</para>
///
/// <para>必要结果：排下 60、缺口 40 以真实未排保留（Σ份额 + U = 100），
/// 不得把需求改小成 60，也不得虚排 100。</para>
/// </summary>
public sealed class T08PartialCarryEndToEndTests
{
    private static readonly DateTime D0 = new(2026, 12, 21, 8, 0, 0);
    private const int DeptId = 941;
    private const string Stage = "CN_MACH";
    private const int MaterialId = 1003465;
    private const int ResourceId = 9001;
    private const string Pi = "17288735";

    [Fact]
    public async Task 部分承接60_净量100_缺口40保留为U()
    {
        var request = Build();
        var result = await new FiniteCapacitySolver().SolveAsync(request);
        Assert.True(result.Success, result.ErrorMessage);

        var tasks = result.FinalTasks;
        var uns = result.UnscheduledTasks;

        // Σ份额 + U = 100（需求不得被改小，缺口不得消失）。
        var share = result.AllocationShares
            .Where(s => tasks.Any(t => t.FinalDraftId == s.FinalDraftId && t.SourceDraftId == "A"))
            .Sum(s => s.ComponentQty);
        var u = uns.Where(x => x.DraftId == "A").Sum(x => x.UnscheduledQty);
        Assert.Equal(100m, share + u);

        // 不得虚排：实排不超过 PI 合法上限 60。
        Assert.True(tasks.Sum(t => t.Quantity) <= 60m,
            "实排量超过 PI 合法上限：" + string.Join(",", tasks.Select(t => t.Quantity)));

        // 缺口 40 必须带真实原因，不得静默丢。
        if (u > 0m)
        {
            var one = Assert.Single(uns.Where(x => x.DraftId == "A"));
            Assert.Equal(40m, one.UnscheduledQty);
            Assert.False(string.IsNullOrWhiteSpace(one.Reason));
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
            new()
            {
                LogicalDemandKey = "A",
                DemandKey = "ORDER_A",
                AllocationSequence = 1,
                MaterialId = MaterialId,
                FactoryId = 2,
                IsRootDemand = true,
                StartStageCode = Stage,
                NetOutputQty = 100m,
                PlannedProcessQty = 100m,
                UOM = "PS",
                DemandSequence = 1,
                RequiredAvailableTime = D0.AddDays(20),
                ProductionInstructionNo = Pi,
                QuantityAuthority = QuantityAuthorityValues.None
            }
        },
        PiRemainingFacts = new List<PiRemainingFact>
        {
            new()
            {
                ProductionInstructionNo = Pi, MaterialId = MaterialId, FactoryId = 2,
                OrderType = "PRODUCTION_INSTRUCTION",
                PiQuantity = 1000m, PiReceivedQty = 0m, PiRemainingQty = 1000m
            }
        },
        PiStageQuantityBaselines = new List<PiStageQuantityBaseline>
        {
            new()
            {
                ProductionInstructionNo = Pi, MaterialId = MaterialId, StageCode = Stage,
                StageFreeEligibleQty = 60m, AlreadyCommittedQty = 0m
            }
        },
        RoutingOperations = new List<RoutingOperation>
        {
            new()
            {
                MaterialId = MaterialId, ProductionDepartmentId = DeptId, RouteCode = "R1", PathId = 1,
                OperationCode = "J101", OperationName = "NC", StageCode = Stage,
                StandardDuration = 10m, SetupTime = 0m
            }
        },
        OperationResourceEligibility = new List<OperationResourceEligibility>
        {
            new()
            {
                MaterialId = MaterialId, ProductionDepartmentId = DeptId, RouteCode = "R1",
                OperationCode = "J101", ResourceId = ResourceId, Priority = 1, CapacityFactor = 1m
            }
        },
        MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
        {
            new() { MaterialId = MaterialId, StageCode = Stage, ProductionDepartmentId = DeptId }
        },
        Resources = new List<ResourceDefinition>
        {
            new() { ResourceId = ResourceId, ResourceCode = "R1", FactoryCode = "CN", Capacity = 1m }
        },
        CalendarSlots = new List<ResourceCalendarSlot>
        {
            new() { ResourceId = ResourceId, Start = D0, End = D0.AddDays(30), IsAvailable = true }
        },
        MaterialConstraints = new List<MaterialAvailabilitySlice>
        {
            new() { AllocationSequence = 1, MaterialId = MaterialId, FactoryId = 2, Quantity = 1000m, AvailableTime = D0 }
        },
        StrategySnapshot = new SolverStrategySnapshot
        {
            Parameters = new FiniteCapacityParameters
            {
                SchedulingDirection = "FORWARD", AllowMerge = false, AllowSplit = true
            },
            BatchPolicies = new[]
            {
                new BatchPolicyRuleSnapshot
                {
                    MaterialId = MaterialId, ProductionDepartmentId = DeptId,
                    MinExecutionBatchQty = 1m, MaxExecutionBatchQty = 1000m,
                    AllowSplit = true, AllowMerge = false
                }
            }
        }
    };
}
