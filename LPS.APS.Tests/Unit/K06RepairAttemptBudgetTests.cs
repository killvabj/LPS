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
/// **`MaxRepairAttempts` 的实际执行次数**（0号位 v2.17 §3：「按原预算语义核实际执行次数/停止边界，
/// 不能仅凭诊断或无分支证明正确」）。
///
/// <para>做法：3 个必然排不下的需求（有路由、无合格资源），`MaxRepairAttempts=1`。
/// 若预算被当硬上限，第 2、3 个单元不会被尝试 ⇒ 观测到的 Phase4 单元处理数会小于总数。
/// 本轮断言 <c>Phase4UnitsProcessed == Phase4UnitsTotal == 3</c>（**实际执行次数**，
/// 不是靠「代码里没有 break」推断）。</para>
///
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public class K06RepairAttemptBudgetTests
{
    private static readonly DateTime D0 = new(2026, 12, 17, 6, 0, 0);
    private static readonly DateTime D1 = new(2026, 12, 30, 0, 0, 0);
    private const int DeptId = 100;
    private const int ResourceId = 1;
    private const string Stage = "STAGE1";
    private const string OpCode = "OP10";

    [Fact]
    public async Task 预算1_而失败单元3个_三个单元都被实际尝试()
    {
        using var scope = SolverDiagnostics.BeginScope();

        var result = await new FiniteCapacitySolver().SolveAsync(Build());

        var counters = scope.Counters;
        Assert.Equal(3, counters.Phase4UnitsTotal);
        Assert.Equal(3, counters.Phase4UnitsProcessed);

        // 三个需求确实都未排（否则「被尝试」无从谈起）。
        Assert.Empty(result.FinalTasks);
        Assert.Equal(3, result.UnscheduledTasks.Count);
        Assert.All(result.UnscheduledTasks, u => Assert.False(string.IsNullOrWhiteSpace(u.Reason)));
    }

    /// <summary>3 个需求各有路由，但资格行全部指向一台**没有日历**的资源 ⇒ P2 必然排不下。</summary>
    private static DomainSolveRequest Build()
        => new()
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D1,
            LogicalProductionDemands = Enumerable.Range(1, 3)
                .Select(i => new LogicalProductionDemand
                {
                    LogicalDemandKey = "d" + i,
                    PlanVersionId = 1L,
                    DomainKey = "DOMAIN",
                    AllocationSequence = i,
                    DemandKey = "d" + i,
                    MaterialId = 1,
                    FactoryId = 1,
                    StartStageCode = Stage,
                    NetOutputQty = 1m,
                    PlannedProcessQty = 1m,
                    RequiredAvailableTime = D1,
                    DemandSequence = i
                })
                .ToList(),
            RoutingOperations = new List<RoutingOperation>
            {
                new()
                {
                    MaterialId = 1, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT", PathId = 1,
                    OperationCode = OpCode, StageCode = Stage, StandardDuration = 3600m, SetupTime = 0m
                }
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                new()
                {
                    MaterialId = 1, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT",
                    OperationCode = OpCode, ResourceId = ResourceId, Priority = 1, CapacityFactor = 1m
                }
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = 1, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = ResourceId, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m }
            },
            // 刻意不给该资源任何日历 ⇒ 输入事实缺失，三个需求都排不下。
            CalendarSlots = new List<ResourceCalendarSlot>(),
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = 1, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters { SchedulingDirection = "FORWARD" },
                BatchPolicies = TestBatchPolicy.Permissive(new[] { 1 }, DeptId),
                // 预算 = 1：若被当硬上限，只能修 1 个单元。
                CandidateGuardrail = new CandidateGuardrailBlock { MaxRepairAttempts = 1 }
            }
        };
}
