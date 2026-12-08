using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using RoutingDependency = LPS.APS.Core.Entities.APS.RoutingDependency;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **I-07：技术预算只限制“比较工作量”，不得冒充业务无解**（v1.31 I-07）。
///
/// <para>把 `MaxOptimizationSplitCount` 压到 1（默认 3）⇒ 候选被预算挤掉并计数；
/// 但需求仍必须**正常排下**、`UnscheduledTasks` 为空——预算停止 ≠ 产能不足/业务不可行。</para>
/// <para>纯内存，不连库。</para>
/// </summary>
public class I07BudgetDiagnosticsTests
{
    private static readonly DateTime Day = new(2026, 12, 1, 8, 0, 0);
    private const int MaterialId = 1;
    private const int Dept = 100;
    private const int ResourceId = 900;
    private const decimal Qty = 10m;

    [Fact]
    public async Task 预算挤掉候选_需求仍正常排下且无未排出()
    {
        using var scope = SolverDiagnostics.BeginScope();

        var result = await new FiniteCapacitySolver().SolveAsync(Build(maxOptimizationSplitCount: 1));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(result.UnscheduledTasks);          // 预算 ≠ 未排
        Assert.NotEmpty(result.FinalTasks);              // 正常产任务

        // 预算确实发生了截断（否则本用例没有鉴别力）
        Assert.True(scope.Counters.BatchCandidateOmittedByBudget > 0,
            $"预算注入未生效：BatchCandidateOmittedByBudget={scope.Counters.BatchCandidateOmittedByBudget}");
    }

    [Fact]
    public async Task 默认预算与压缩预算均不改变需求可排性()
    {
        var normal = await new FiniteCapacitySolver().SolveAsync(Build(maxOptimizationSplitCount: 3));
        var tight = await new FiniteCapacitySolver().SolveAsync(Build(maxOptimizationSplitCount: 1));

        Assert.True(normal.Success, normal.ErrorMessage);
        Assert.True(tight.Success, tight.ErrorMessage);
        Assert.Empty(normal.UnscheduledTasks);
        Assert.Empty(tight.UnscheduledTasks);
    }

    // ─────────────────────────── 夹具 ───────────────────────────

    [Fact]
    public async Task 预算截断且无槽_最终根因带预算退出标记()
    {
        // 资源日历为空 ⇒ 第 1 批必落不了；预算同时挤掉过候选。
        var result = await new FiniteCapacitySolver().SolveAsync(
            Build(maxOptimizationSplitCount: 1, calendarDays: 0));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "A");

        var matching = result.SolveTraceNotes
            .Where(n => n.Key == "A"
                        && n.Message.Contains("技术预算挤掉 1 个候选")
                        && n.Message.Contains("预算停止≠业务无解"))
            .ToList();
        Assert.True(matching.Count == 1,
            "期望恰好 1 条预算退出留痕；实际 A 的留痕："
            + string.Join(" || ", result.SolveTraceNotes
                .Where(n => n.Key == "A")
                .Select(n => $"{n.ReasonCode}|{n.Message}")));
        // 未排原因仍是既有真实码（本夹具=无日历覆盖），不因预算新增业务无解码。
        var unscheduled = Assert.Single(result.UnscheduledTasks.Where(u => u.DraftId == "A"));
        Assert.Equal("CALENDAR_COVERAGE_INSUFFICIENT", unscheduled.Reason);
    }

    private static DomainSolveRequest Build(int maxOptimizationSplitCount, double calendarDays = 30)
    {
        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = Day,
            PlanningEnd = Day.AddDays(30),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = "A", PlanVersionId = 1L, DomainKey = "DOMAIN",
                    AllocationSequence = 1, DemandKey = "A",
                    MaterialId = MaterialId, FactoryId = 1,
                    StartStageCode = "S1",
                    NetOutputQty = Qty, PlannedProcessQty = Qty,
                    RequiredAvailableTime = Day.AddDays(20),
                    DemandSequence = 1, RouteCode = "RT", PathId = 1
                }
            },
            RoutingOperations = new List<RoutingOperation>
            {
                new()
                {
                    MaterialId = MaterialId, ProductionDepartmentId = Dept,
                    RouteCode = "RT", PathId = 1,
                    OperationCode = "OP1", StageCode = "S1",
                    StandardDuration = 3600m, OperationPlanningMode = "FINITE_RESOURCE"
                }
            },
            RoutingDependencies = Array.Empty<RoutingDependency>(),
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                new()
                {
                    MaterialId = MaterialId, ProductionDepartmentId = Dept,
                    RouteCode = "RT", PathId = 1,
                    OperationCode = "OP1", ResourceId = ResourceId,
                    Priority = 1, CapacityFactor = 1m
                }
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = MaterialId, StageCode = "S1", ProductionDepartmentId = Dept }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = ResourceId, ResourceCode = "R900", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = ResourceId, Start = Day, End = Day.AddDays(calendarDays), IsAvailable = true }
            },
            ExecutionConstraints = Array.Empty<ExecutionConstraint>(),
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
                        MaterialId = MaterialId,
                        ProductionDepartmentId = Dept,
                        MinExecutionBatchQty = 1m,
                        MaxExecutionBatchQty = 10m,
                        AllowSplit = true,
                        AllowMerge = false
                    }
                },
                SetupTransitionRules = Array.Empty<SetupTransitionRuleSnapshot>(),
                SolverStrategy = new SolverStrategyBlock
                {
                    Split = new SplitParams { MaxOptimizationSplitCount = maxOptimizationSplitCount }
                }
            }
        };
    }
}
