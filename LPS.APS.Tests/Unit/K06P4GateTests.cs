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
/// **K06 P4 受控入口闸**（0号位 v2.9 §3「接入受控P4主循环，开启新路径跑小型SolveAsync」）。
///
/// <para>验三件事：</para>
/// <list type="number">
///   <item>默认 `Off` ⇒ **不产** `K06_P4_GATE` 诊断，最终任务与基线逐项相同；</item>
///   <item>`Validate` ⇒ 只追加一条诊断，**不改**任何任务；</item>
///   <item>`Enforce` ⇒ 无分配行的独立需求不触发拦截（缺 ATS 的拦截路径见 K06StageBatchLedgerTests）。</item>
/// </list>
/// </summary>
public class K06P4GateTests
{
    private static readonly DateTime D0 = new(2026, 9, 1, 8, 0, 0);
    private static readonly DateTime D1 = new(2026, 9, 30, 0, 0, 0);

    // ── ① 关闭：不产诊断 ──
    [Fact]
    public async Task 关闭_不产诊断()
    {
        var result = await new FiniteCapacitySolver { K06P4ModeOverride = K06P4Mode.Off }
            .SolveAsync(BuildRequest());

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.SolveTraceNotes, n => n.ReasonCode == "K06_P4_GATE");
    }

    // ── ② Validate：只追加诊断，任务逐项不变 ──
    [Fact]
    public async Task Validate_只追加诊断_不改任务()
    {
        var baseline = await new FiniteCapacitySolver { K06P4ModeOverride = K06P4Mode.Off }
            .SolveAsync(BuildRequest());
        var validated = await new FiniteCapacitySolver { K06P4ModeOverride = K06P4Mode.Validate }
            .SolveAsync(BuildRequest());

        Assert.True(baseline.Success, baseline.ErrorMessage);
        Assert.True(validated.Success, validated.ErrorMessage);
        Assert.Equal(TaskKeys(baseline), TaskKeys(validated));

        var note = Assert.Single(validated.SolveTraceNotes.Where(n => n.ReasonCode == "K06_P4_GATE"));
        Assert.Contains("Validate", note.Message);
        Assert.Contains("仅诊断", note.Message);
        Assert.Contains("不用 TimeBasis", note.Message);
    }

    // ── ③ Enforce：无分配行的独立需求不触发拦截 ──
    [Fact]
    public async Task Enforce_独立需求不触发拦截()
    {
        var baseline = await new FiniteCapacitySolver { K06P4ModeOverride = K06P4Mode.Off }
            .SolveAsync(BuildRequest());
        var enforced = await new FiniteCapacitySolver { K06P4ModeOverride = K06P4Mode.Enforce }
            .SolveAsync(BuildRequest());

        Assert.True(enforced.Success, enforced.ErrorMessage);
        Assert.Equal(TaskKeys(baseline), TaskKeys(enforced));

        var note = Assert.Single(enforced.SolveTraceNotes.Where(n => n.ReasonCode == "K06_P4_GATE"));
        Assert.Contains("拒绝 0 条", note.Message);
    }

    private static string[] TaskKeys(DomainSolveResult r)
        => r.FinalTasks.Select(t => $"{t.SourceDraftId}|{t.OperationCode}|{t.ResourceId}|"
                                    + $"{t.PlannedStartTime:O}|{t.PlannedEndTime:O}|{t.Quantity}").ToArray();

    /// <summary>两片 4h 日历、需求 6h ⇒ Phase2 排不下、由 Phase4 修复（真实走 P4 路径）。</summary>
    private static DomainSolveRequest BuildRequest()
    {
        const int deptId = 100;
        const string stage = "STAGE1";
        const string opCode = "OP10";

        var demand = new LogicalProductionDemand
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
            RequiredAvailableTime = D1,
            DemandSequence = 1
        };

        return new DomainSolveRequest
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
                    ProductionDepartmentId = deptId,
                    RouteCode = "DEFAULT",
                    PathId = 1,
                    OperationCode = opCode,
                    StageCode = stage,
                    StandardDuration = 21600m,   // 360 分钟/件
                    SetupTime = 0m
                }
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                new()
                {
                    MaterialId = 1, ProductionDepartmentId = deptId, RouteCode = "DEFAULT",
                    OperationCode = opCode, ResourceId = 1, Priority = 1, CapacityFactor = 1m
                }
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = 1, StageCode = stage, ProductionDepartmentId = deptId }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = 1, ResourceCode = "R1", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = 1, Start = D0, End = D0.AddHours(4), IsAvailable = true },
                new() { ResourceId = 1, Start = D0.AddHours(16), End = D0.AddHours(20), IsAvailable = true }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = 1, FactoryId = 1, Quantity = 1000m, AvailableTime = D0 }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters { SchedulingDirection = "FORWARD" },
                BatchPolicies = TestBatchPolicy.Permissive(new[] { 1 }, deptId)
            }
        };
    }
}
