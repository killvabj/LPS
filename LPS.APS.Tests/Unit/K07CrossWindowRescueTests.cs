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
/// **合法跨窗救援正反例**（0号位 v2.17 §1；保留原 PV195 触发边界：P2 恒不跨窗，
/// 只在 Phase4「常规修复 0 Task」后**重试一次**）。
///
/// <list type="number">
///   <item><b>正例</b>：需求 6h、两段各 4h（单窗装不下、累计 8h 够）⇒ P2 单窗失败，
///     P4 跨窗救援落成一个 Task，占用横跨两段；</item>
///   <item><b>反例</b>：需求 10h、两段各 4h（累计 8h 也不够）⇒ **不得**强行落位，
///     必须保持未排并给出可读原因（技术未求解 ≠ 业务不可行）。</item>
/// </list>
///
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public class K07CrossWindowRescueTests
{
    private static readonly DateTime D0 = new(2026, 12, 16, 6, 0, 0);
    private static readonly DateTime D1 = new(2026, 12, 30, 0, 0, 0);
    private const int DeptId = 100;
    private const int ResourceId = 1;
    private const string Stage = "STAGE1";
    private const string OpCode = "OP10";

    [Fact]
    public async Task 正例_单窗不足累计够_由P4跨窗救下落成一个Task()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(Build(hours: 6));

        Assert.True(result.Success, result.ErrorMessage);

        var task = Assert.Single(result.FinalTasks);
        // 起点在第一段内，终点在第二段内 ⇒ 确实跨窗（不是被截断成 6h 连续段）。
        Assert.True(task.PlannedStartTime < D0.AddHours(6)
                    && task.PlannedEndTime > D0.AddHours(7),
            $"未跨窗：[{task.PlannedStartTime:O},{task.PlannedEndTime:O})");
        Assert.True(task.PlannedEndTime <= D0.AddHours(11));
    }

    // ── Both 模式下跨窗救援必须与 Off 一致（否则启用适配器就是功能退化）──
    [Fact]
    public async Task Both模式_跨窗救援仍成立()
    {
        var result = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Both }
            .SolveAsync(Build(hours: 6));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(result.FinalTasks.Count == 1,
            "Both 下跨窗救援未发生：tasks=" + result.FinalTasks.Count
            + "；notes=" + string.Join(" | ", result.SolveTraceNotes.Select(n => n.ReasonCode)));

        var task = result.FinalTasks[0];
        Assert.True(task.PlannedStartTime < D0.AddHours(6) && task.PlannedEndTime > D0.AddHours(7),
            $"Both 下未跨窗：[{task.PlannedStartTime:O},{task.PlannedEndTime:O})");
    }

    [Fact]
    public async Task 反例_累计也不够_不得强行落位且给可读原因()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(Build(hours: 10));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(result.FinalTasks);

        var unscheduled = Assert.Single(result.UnscheduledTasks);
        Assert.Equal("d1", unscheduled.DraftId);
        Assert.False(string.IsNullOrWhiteSpace(unscheduled.Reason),
            "未排必须给可读原因，不得静默丢弃");
    }

    /// <summary>两段各 4h（08:00–12:00、13:00–17:00），需求时长由参数给定。</summary>
    private static DomainSolveRequest Build(double hours)
        => new()
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D1,
            LogicalProductionDemands = new List<LogicalProductionDemand>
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
                    StartStageCode = Stage,
                    NetOutputQty = 1m,
                    PlannedProcessQty = 1m,
                    RequiredAvailableTime = D1,
                    DemandSequence = 1
                }
            },
            RoutingOperations = new List<RoutingOperation>
            {
                new()
                {
                    MaterialId = 1, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT", PathId = 1,
                    // 标准工时按秒：hours × 3600s/件，qty=1
                    OperationCode = OpCode, StageCode = Stage,
                    StandardDuration = (decimal)(hours * 3600d), SetupTime = 0m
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
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = ResourceId, Start = D0.AddHours(2), End = D0.AddHours(6), IsAvailable = true },
                new() { ResourceId = ResourceId, Start = D0.AddHours(7), End = D0.AddHours(11), IsAvailable = true }
            },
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
}
