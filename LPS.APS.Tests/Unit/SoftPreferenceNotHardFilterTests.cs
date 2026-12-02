using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **I-05：已裁软偏好不得当硬过滤**（主账 v1.27 I-05）。
///
/// <para>逐字要求：「立即核已裁软偏好不作硬过滤、合法资格及方向，补实际全链正反例；
/// 高偏好合法晚槽／低偏好按期合法槽，先按冻结 L0–L3 评价，不用单 OP 最早冒充完整路径最优」。</para>
///
/// <para>本文件用**真实 `SolveAsync`** 钉三条：</para>
/// <list type="number">
///   <item>高偏好资源**有合法晚槽**、低偏好资源**有按期早槽** ⇒ 必须选低偏好（按期优先，不是偏好优先）；</item>
///   <item>高偏好资源**完全无日历** ⇒ 必须用低偏好合法资源，不得因「不是偏好」拒绝整条需求；</item>
///   <item>两者都按期、高偏好更早 ⇒ 高偏好胜（偏好只作次键，未被忽略）。</item>
/// </list>
/// </summary>
public class SoftPreferenceNotHardFilterTests
{
    private static readonly DateTime D0 = new(2026, 9, 1, 8, 0, 0);
    private static readonly DateTime D1 = new(2026, 9, 30, 0, 0, 0);
    private const int DeptId = 100;
    private const string Stage = "S1";
    private const string OpCode = "OP10";

    // ── ① 高偏好晚槽 vs 低偏好按期早槽 ⇒ 选低偏好 ──
    [Fact]
    public async Task 高偏好仅有晚槽_低偏好按期早槽_选低偏好()
    {
        var result = await Solve(
            dueTime: D0.AddHours(10),                 // 低偏好 08:00-09:00 按期；高偏好 17:00-18:00 逾期
            r1FreeFrom: D0.AddHours(17),
            r2FreeFrom: D0);

        Assert.True(result.Success, result.ErrorMessage);
        var task = Assert.Single(result.FinalTasks);
        Assert.Equal(2, task.ResourceId);             // 低偏好，但按期
        Assert.Equal(D0, task.PlannedStartTime);
    }

    // ── ② 高偏好完全无日历 ⇒ 仍用低偏好合法资源 ──
    [Fact]
    public async Task 高偏好无日历_仍需用低偏好合法资源()
    {
        var result = await Solve(
            dueTime: D1,
            r1FreeFrom: null,                         // 资源 1 无任何日历
            r2FreeFrom: D0);

        Assert.True(result.Success, result.ErrorMessage);
        var task = Assert.Single(result.FinalTasks);
        Assert.Equal(2, task.ResourceId);
        Assert.Equal(D0, task.PlannedStartTime);
    }

    // ── ③ 两者都按期、高偏好更早 ⇒ 高偏好胜（偏好未被忽略） ──
    [Fact]
    public async Task 两者都按期且高偏好更早_选高偏好()
    {
        var result = await Solve(
            dueTime: D1,
            r1FreeFrom: D0,
            r2FreeFrom: D0.AddHours(4));

        Assert.True(result.Success, result.ErrorMessage);
        var task = Assert.Single(result.FinalTasks);
        Assert.Equal(1, task.ResourceId);
        Assert.Equal(D0, task.PlannedStartTime);
    }

    // ─────────────────────────── 夹具 ───────────────────────────

    /// <summary>
    /// 单需求单工序；资源 1 = Priority 1（高偏好），资源 2 = Priority 2（低偏好）。
    /// <paramref name="r1FreeFrom"/> 为 null ⇒ 资源 1 无日历。
    /// </summary>
    private static async Task<DomainSolveResult> Solve(
        DateTime dueTime, DateTime? r1FreeFrom, DateTime r2FreeFrom)
    {
        var demand = new LogicalProductionDemand
        {
            LogicalDemandKey = "d1",
            PlanVersionId = 1L,
            DomainKey = "DOMAIN",
            AllocationSequence = 1,
            DemandKey = "d1",
            MaterialId = 1,
            FactoryId = 1,
            StartStageCode = Stage,
            NetOutputQty = 1m,
            PlannedProcessQty = 1m,
            RequiredAvailableTime = dueTime,
            DemandSequence = 1
        };

        var calendars = new List<ResourceCalendarSlot>
        {
            new() { ResourceId = 2, Start = r2FreeFrom, End = D1, IsAvailable = true }
        };
        if (r1FreeFrom is DateTime r1From)
        {
            calendars.Add(new ResourceCalendarSlot { ResourceId = 1, Start = r1From, End = D1, IsAvailable = true });
        }

        var request = new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D1,
            LogicalProductionDemands = new List<LogicalProductionDemand> { demand },
            RoutingOperations = new List<RoutingOperation>
            {
                new()
                {
                    MaterialId = 1,
                    ProductionDepartmentId = DeptId,
                    RouteCode = "DEFAULT",
                    PathId = 1,
                    OperationCode = OpCode,
                    StageCode = Stage,
                    StandardDuration = 3600m,   // 60 分钟/件
                    SetupTime = 0m
                }
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                new()
                {
                    MaterialId = 1, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT",
                    OperationCode = OpCode, ResourceId = 1, Priority = 1, CapacityFactor = 1m
                },
                new()
                {
                    MaterialId = 1, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT",
                    OperationCode = OpCode, ResourceId = 2, Priority = 2, CapacityFactor = 1m
                }
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = 1, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = 1, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m },
                new() { ResourceId = 2, ResourceCode = "R2", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = calendars,
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = 1, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters { SchedulingDirection = "FORWARD" },
                BatchPolicies = TestBatchPolicy.Permissive(new[] { 1 }, DeptId)
            }
        };

        return await new FiniteCapacitySolver().SolveAsync(request);
    }
}
