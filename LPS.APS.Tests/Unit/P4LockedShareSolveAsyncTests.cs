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
/// **P4 修复单元的「一父锁定」整链路反例**（0号位 v2.14 §2 Q2/Q3 的 SolveAsync 层补证）。
///
/// <para>场景：同一条需求里 60 件已被 MES 执行事实锁定在 08:00–09:00，剩余 40 件由 1号位 排。
/// 若锁定份额被当成可移动（或剩余份额不避让锁定窗），剩余件会落到 08:00 与锁定窗重叠 ——
/// 本文件用「剩余件必须从 09:00 开始」这一点做**判别性**断言，不是只看结果非空。</para>
///
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public class P4LockedShareSolveAsyncTests
{
    private static readonly DateTime Day = new(2026, 12, 8, 0, 0, 0);
    private const int DeptId = 100;
    private const int MaterialId = 701;
    private const int ResourceId = 1;
    private const string Stage = "STAGE1";
    private const string OpCode = "OP10";
    private const string DemandKey = "L1";

    [Fact]
    public async Task 一父锁定60_剩余40避让锁定窗()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(Build());

        Assert.True(result.Success, result.ErrorMessage);

        var tasks = result.FinalTasks.Where(t => t.SourceDraftId == DemandKey)
            .OrderBy(t => t.PlannedStartTime).ToList();
        Assert.Equal(2, tasks.Count);

        // ① 锁定份额原地继承：起止逐值不变、数量 = 锁定数量。
        var locked = tasks[0];
        Assert.Equal(Day.AddHours(8), locked.PlannedStartTime);
        Assert.Equal(Day.AddHours(9), locked.PlannedEndTime);
        Assert.Equal(60m, locked.Quantity);

        // ② 剩余份额必须从锁定窗结束之后开始（若锁定被当成可移动，这里会落到 08:00）。
        var remaining = tasks[1];
        Assert.Equal(40m, remaining.Quantity);
        Assert.True(remaining.PlannedStartTime >= Day.AddHours(9),
            $"剩余份额 [{remaining.PlannedStartTime:O}] 侵入了锁定窗");

        // ③ 不重复计数：两条 Task 数量合计 = 需求数量 100。
        Assert.Equal(100m, tasks.Sum(t => t.Quantity));
    }

    // ── 锁定件不得被修复挪动；修复失败不得留下任何部分落位 ──
    [Fact]
    public async Task 修复失败_锁定件原样_无残留Task()
    {
        // dL 锁在 10:00–12:00（不可移动）；d1 需 180min，日历 08:00–12:00 ⇒
        // 锁前只有 120min、锁后被日历截断 ⇒ d1 任何窗口都装不下。
        var result = await new FiniteCapacitySolver().SolveAsync(BuildLockedBlocking());

        Assert.True(result.Success, result.ErrorMessage);

        // ① 锁定件逐值不变（起止、资源）。
        var locked = Assert.Single(result.FinalTasks.Where(t => t.SourceDraftId == "dL"));
        Assert.Equal(Day.AddHours(10), locked.PlannedStartTime);
        Assert.Equal(Day.AddHours(12), locked.PlannedEndTime);
        Assert.Equal(ResourceId, locked.ResourceId);

        // ② d1 一点都没落（修复失败 ⇒ 不得留下部分 Task）。
        Assert.DoesNotContain(result.FinalTasks, t => t.SourceDraftId == "d1");
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "d1");
    }

    /// <summary>dL 锁定占 10:00–12:00；d1 需 180 分钟、日历只有 08:00–12:00。</summary>
    private static DomainSolveRequest BuildLockedBlocking()
    {
        var baseReq = Build();
        return new DomainSolveRequest
        {
            PlanVersionId = baseReq.PlanVersionId,
            ScheduleRunId = baseReq.ScheduleRunId,
            DomainKey = baseReq.DomainKey,
            PlanningStart = baseReq.PlanningStart,
            PlanningEnd = baseReq.PlanningEnd,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = "d1", AllocationSequence = 1, DemandKey = "d1",
                    OrderId = 1001, MaterialId = MaterialId, FactoryId = 1,
                    StartStageCode = Stage, StartOperationCode = OpCode,
                    // 180 件 × 1 分钟/件 = 180 分钟（锁前只剩 120 分钟，必然装不下）
                    NetOutputQty = 180m, PlannedProcessQty = 180m,
                    RequiredAvailableTime = Day.AddDays(20), DemandSequence = 1,
                    QuantityAuthority = QuantityAuthorityValues.None
                },
                new()
                {
                    LogicalDemandKey = "dL", AllocationSequence = 2, DemandKey = "dL",
                    OrderId = 1002, MaterialId = MaterialId, FactoryId = 1,
                    StartStageCode = Stage, StartOperationCode = OpCode,
                    NetOutputQty = 60m, PlannedProcessQty = 60m,
                    RequiredAvailableTime = Day.AddDays(20), DemandSequence = 2,
                    QuantityAuthority = QuantityAuthorityValues.None
                }
            },
            RoutingOperations = baseReq.RoutingOperations,
            OperationResourceEligibility = baseReq.OperationResourceEligibility,
            MaterialStageDepartmentContexts = baseReq.MaterialStageDepartmentContexts,
            Resources = baseReq.Resources,
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = ResourceId, Start = Day.AddHours(8), End = Day.AddHours(12), IsAvailable = true }
            },
            ExecutionConstraints = new List<ExecutionConstraint>
            {
                new()
                {
                    DraftId = "dL",
                    ResourceId = ResourceId,
                    LockedStart = Day.AddHours(10),
                    LockedEnd = Day.AddHours(12),
                    ConstraintType = "DISPATCHED_IMMOVABLE",
                    StageCode = Stage,
                    OperationCode = OpCode,
                    LockedQuantity = 60m,
                    LockedNetOutputQty = 60m,
                    LockedPlannedProcessQty = 60m
                }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = MaterialId, FactoryId = 1, Quantity = 1000m, AvailableTime = Day },
                new() { AllocationSequence = 2, MaterialId = MaterialId, FactoryId = 1, Quantity = 1000m, AvailableTime = Day }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = "FORWARD",
                    AllowMerge = false,
                    AllowSplit = false
                },
                BatchPolicies = TestBatchPolicy.Permissive(new[] { MaterialId }, DeptId),
                SetupTransitionRules = new List<SetupTransitionRuleSnapshot>()
            }
        };
    }

    private static DomainSolveRequest Build()
        => new()
        {
            PlanVersionId = 1,
            ScheduleRunId = 42,
            DomainKey = "DOMAIN",
            PlanningStart = Day,
            PlanningEnd = Day.AddDays(30),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = DemandKey,
                    AllocationSequence = 1,
                    DemandKey = DemandKey,
                    OrderId = 1001,
                    MaterialId = MaterialId,
                    FactoryId = 1,
                    StartStageCode = Stage,
                    StartOperationCode = OpCode,
                    NetOutputQty = 100m,
                    PlannedProcessQty = 100m,
                    RequiredAvailableTime = Day.AddDays(20),
                    DemandSequence = 1
                }
            },
            RoutingOperations = new List<RoutingOperation>
            {
                new()
                {
                    MaterialId = MaterialId, ProductionDepartmentId = DeptId,
                    RouteCode = "DEFAULT", PathId = 1,
                    OperationCode = OpCode, StageCode = Stage,
                    StandardDuration = 60m, SetupTime = 0m   // 1 分钟/件
                }
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                new()
                {
                    MaterialId = MaterialId, ProductionDepartmentId = DeptId,
                    RouteCode = "DEFAULT", OperationCode = OpCode,
                    ResourceId = ResourceId, Priority = 1, CapacityFactor = 1m
                }
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = MaterialId, StageCode = Stage, ProductionDepartmentId = DeptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = ResourceId, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = ResourceId, Start = Day.AddHours(8), End = Day.AddHours(18), IsAvailable = true }
            },
            ExecutionConstraints = new List<ExecutionConstraint>
            {
                new()
                {
                    DraftId = DemandKey,
                    ResourceId = ResourceId,
                    LockedStart = Day.AddHours(8),
                    LockedEnd = Day.AddHours(9),
                    // 字面量 = `ExecutionConstraintTypes.DispatchedImmovable`（该常量在 Application 层，
                    // 本用例不引 Application；值口径由 `ExecutionConstraintProjectorTests` 钉住）。
                    ConstraintType = "DISPATCHED_IMMOVABLE",
                    StageCode = Stage,
                    OperationCode = OpCode,
                    LockedQuantity = 60m,
                    LockedNetOutputQty = 60m,
                    LockedPlannedProcessQty = 60m
                }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>(),
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = "FORWARD",
                    AllowMerge = false,
                    AllowSplit = false
                },
                BatchPolicies = TestBatchPolicy.Permissive(new[] { MaterialId }, DeptId),
                SetupTransitionRules = new List<SetupTransitionRuleSnapshot>()
            }
        };
}
