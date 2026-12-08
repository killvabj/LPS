using System;
using System.Collections.Generic;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using RoutingDependency = LPS.APS.Core.Entities.APS.RoutingDependency;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **I-06：U&gt;0 出口与合法 TimingOnly 的边界**（v1.31 I-06）。
///
/// <para>同一无 Routing 夹具两格：</para>
/// <list type="number">
///   <item>链上各 Stage 都有合法 LT ⇒ **合法 TimingOnly**：不产 Task、不计未排（由 StageTiming 预测）；</item>
///   <item>缺合法 LT ⇒ 真实未排：必须有可追溯出口且 `UnscheduledQty = NetOutputQty`（不静默丢数）。</item>
/// </list>
/// <para>纯内存、合成 DTO，不连库。</para>
/// </summary>
public class I06UnscheduledExitTests
{
    private static readonly DateTime Day = new(2026, 12, 1, 8, 0, 0);
    private const int MaterialId = 2001;
    private const int Dept = 9001;
    private const int FactoryId = 0;

    private static DomainSolveRequest Build(bool withLeadTime)
    {
        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = Day,
            PlanningEnd = Day.AddYears(10),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = "A", PlanVersionId = 1L, DomainKey = "DOMAIN",
                    AllocationSequence = 1, DemandKey = "A",
                    MaterialId = MaterialId, FactoryId = FactoryId,
                    StartStageCode = "CN_PRE",
                    NetOutputQty = 10m, PlannedProcessQty = 10m,
                    RequiredAvailableTime = Day.AddDays(5),
                    DemandSequence = 1
                }
            },
            RoutingOperations = Array.Empty<RoutingOperation>(),
            RoutingDependencies = Array.Empty<RoutingDependency>(),
            OperationResourceEligibility = Array.Empty<OperationResourceEligibility>(),
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = MaterialId, StageCode = "CN_PRE", ProductionDepartmentId = Dept }
            },
            StageLeadTimes = withLeadTime
                ? new List<StageLeadTimeFact>
                {
                    new() { MaterialId = MaterialId, StageCode = "CN_PRE", LeadTimeHours = 4m, MatchLevel = "DEPT_EXACT" }
                }
                : new List<StageLeadTimeFact>(),
            StageSequenceChains = new List<StageSequenceChain>
            {
                new()
                {
                    MaterialId = MaterialId,
                    Stages = new List<StageSequenceStep>
                    {
                        new()
                        {
                            StageCode = "CN_PRE", StageSeq = 1,
                            StageFactoryCode = "F0", StageFactoryId = FactoryId
                        }
                    }
                }
            },
            DepartmentWorkWindows = new[]
            {
                new DepartmentWorkWindow
                {
                    FactoryId = FactoryId, DepartmentId = Dept,
                    Start = Day, End = Day.AddYears(10)
                }
            },
            Resources = Array.Empty<ResourceDefinition>(),
            CalendarSlots = Array.Empty<ResourceCalendarSlot>(),
            ExecutionConstraints = Array.Empty<ExecutionConstraint>(),
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = "FORWARD", AllowMerge = false, AllowSplit = false
                },
                BatchPolicies = Array.Empty<BatchPolicyRuleSnapshot>(),
                SetupTransitionRules = Array.Empty<SetupTransitionRuleSnapshot>()
            }
        };
    }

    [Fact]
    public async System.Threading.Tasks.Task 合法TimingOnly_不产Task且不计未排()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(Build(withLeadTime: true));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(result.FinalTasks);          // 合法的「只计时」不伪造 Task
        Assert.Empty(result.UnscheduledTasks);    // 也不当作真实未排
    }

    [Fact]
    public async System.Threading.Tasks.Task 缺合法LT_真实未排必须带U出口()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(Build(withLeadTime: false));

        Assert.True(result.Success, result.ErrorMessage);
        var unscheduled = Assert.Single(result.UnscheduledTasks);
        Assert.Equal("A", unscheduled.DraftId);              // 键域 = LogicalDemandKey
        Assert.Equal(10m, unscheduled.UnscheduledQty);       // 量 = NetOutputQty，不静默丢数
        Assert.False(string.IsNullOrWhiteSpace(unscheduled.Reason));
    }
}
