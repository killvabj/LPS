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
/// **I-05**：软偏好（`PreferredResourceId`）与资格（`OperationResourceEligibility`）不得被误作成硬限制。
///
/// <para>依据：0号位 v2.6 §2 I-05「合法资源不因软 Priority 被错误拒绝；不颠倒硬约束」。
/// 现行 `PhaseTwoInitialScheduler.OrderResourcesByPreference` 只调顺序、不删候选。</para>
///
/// <para>纯内存，`SolveAsync` 全链，不连库。</para>
/// </summary>
public class ResourcePreferenceNotHardLimitTests
{
    private static readonly DateTime PlanningStart = new DateTime(2026, 9, 1);
    private static readonly DateTime PlanningEnd = new DateTime(2026, 9, 30);

    private readonly FiniteCapacitySolver _solver = new();

    [Fact]
    public async Task 偏好资源不合格_仍用合格资源排下_不误拒()
    {
        // PreferredResourceId = 99 不在资格里；合格资源是 1 和 2
        var request = Build(preferredResourceId: 99, blockedResourceId: null);

        var result = await _solver.SolveAsync(request);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(result.UnscheduledTasks);
        var task = Assert.Single(result.FinalTasks);
        Assert.Contains(task.ResourceId, new int?[] { 1, 2 });   // 用了合格资源，没被偏好误拒
    }

    [Fact]
    public async Task 高优先资源被占满_低优先合格资源仍可承接()
    {
        // 资源 1（Priority=1）被别的需求占满；资源 2（Priority=3）空闲
        var request = Build(preferredResourceId: 1, blockedResourceId: 1);

        var result = await _solver.SolveAsync(request);

        Assert.True(result.Success, result.ErrorMessage);
        // 前置：blocker 必须真的排上（否则资源 1 没被占，本用例不成立）
        Assert.Contains(result.FinalTasks, t => t.SourceDraftId == "blocker" && t.ResourceId == 1);
        var task = Assert.Single(result.FinalTasks, t => t.SourceDraftId == "d1");
        // 软 Priority 不是硬限制：低优先资源 2 必须能被选中
        Assert.Equal(2, task.ResourceId);
    }

    private static DomainSolveRequest Build(int? preferredResourceId, int? blockedResourceId)
    {
        const int deptId = 100;
        const string stage = "STAGE1";
        const string opCode = "OP10";

        var demands = new List<LogicalProductionDemand>
        {
            new()
            {
                LogicalDemandKey = "d1",
                PlanVersionId = 1L,
                DomainKey = "DOMAIN",
                AllocationSequence = 1,
                DemandKey = "d1",
                MaterialId = 1,
                FactoryId = 1,
                StartStageCode = stage,
                NetOutputQty = 1m,
                PlannedProcessQty = 1m,
                RequiredAvailableTime = new DateTime(2026, 9, 20),
                DemandSequence = 2,
                PreferredResourceId = preferredResourceId
            }
        };

        // 占满资源的需求（只用于第二例；第一例不会被占）
        if (blockedResourceId is int blocked)
        {
            demands.Add(new LogicalProductionDemand
            {
                LogicalDemandKey = "blocker",
                PlanVersionId = 1L,
                DomainKey = "DOMAIN",
                AllocationSequence = 2,
                DemandKey = "blocker",
                MaterialId = 2,
                FactoryId = 1,
                StartStageCode = stage,
                NetOutputQty = 1m,
                PlannedProcessQty = 1m,
                RequiredAvailableTime = new DateTime(2026, 9, 29),
                DemandSequence = 1,          // 先于 d1 排 ⇒ 真正占住资源 1
                PreferredResourceId = blocked,
                FallbackResourceId = blocked
            });
        }

        var routingOps = demands.Select(d => new RoutingOperation
        {
            MaterialId = d.MaterialId,
            ProductionDepartmentId = deptId,
            RouteCode = "DEFAULT",
            OperationCode = opCode,
            StageCode = stage,
            // blocker 用 18 天工时把资源 1 的前 18 天占住（日历 09-01~09-30 装得下）
            StandardDuration = d.MaterialId == 2 ? 18m * 24m * 60m * 60m : 60m * 60m,
            SetupTime = 0m
        }).ToList();

        var eligibilities = new List<OperationResourceEligibility>
        {
            new()
            {
                MaterialId = 1,
                ProductionDepartmentId = deptId,
                RouteCode = "DEFAULT",
                OperationCode = opCode,
                ResourceId = 1,
                Priority = 1,
                CapacityFactor = 1m
            },
            new()
            {
                MaterialId = 1,
                ProductionDepartmentId = deptId,
                RouteCode = "DEFAULT",
                OperationCode = opCode,
                ResourceId = 2,
                Priority = 3,          // 低优先，但仍是合法候选
                CapacityFactor = 1m
            }
        };

        if (blockedResourceId is int blockedRes)
        {
            // blocker 的物料 2 只允许该资源
            eligibilities.Add(new OperationResourceEligibility
            {
                MaterialId = 2,
                ProductionDepartmentId = deptId,
                RouteCode = "DEFAULT",
                OperationCode = opCode,
                ResourceId = blockedRes,
                Priority = 1,
                CapacityFactor = 1m
            });
        }

        var resources = new List<ResourceDefinition>
        {
            new() { ResourceId = 1, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m },
            new() { ResourceId = 2, ResourceCode = "R2", FactoryCode = "F1", Capacity = 1m }
        };

        var calendarSlots = new List<ResourceCalendarSlot>
        {
            // 资源 1（偏好资源）日历只到 09-19 ⇒ blocker 的 18 天正好占满 ⇒ d1 在该资源找不到槽
            new()
            {
                ResourceId = 1,
                Start = PlanningStart,
                End = blockedResourceId is null ? PlanningEnd : PlanningStart.AddDays(18),
                IsAvailable = true
            },
            new() { ResourceId = 2, Start = PlanningStart, End = PlanningEnd, IsAvailable = true }
        };

        var deptContexts = demands.Select(d => new MaterialStageDepartmentContextDto
        {
            MaterialId = d.MaterialId,
            StageCode = stage,
            ProductionDepartmentId = deptId
        }).ToList();

        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = PlanningStart,
            PlanningEnd = PlanningEnd,
            LogicalProductionDemands = demands,
            RoutingOperations = routingOps,
            OperationResourceEligibility = eligibilities,
            MaterialStageDepartmentContexts = deptContexts,
            Resources = resources,
            CalendarSlots = calendarSlots,
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters { SchedulingDirection = "FORWARD" },
                BatchPolicies = TestBatchPolicy.Permissive(demands.Select(d => d.MaterialId), deptId)
            }
        };
    }
}
