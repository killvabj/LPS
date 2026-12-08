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
/// **I-07：级联父源进入未排出口**（v1.31 I-07）——父件因**子件未排**而未排时，
/// 结构化诊断必须给出真实 `CascadeSourceDemandKey`，且对外正式 Reason 不新增自造码。
///
/// <para>夹具：子件 C 无 Routing（必然未排）；父件 P 有一条合法工序但依赖 C。</para>
/// <para>纯内存，不连库。</para>
/// </summary>
public class I07CascadeDiagnosticsTests
{
    private static readonly DateTime Day = new(2026, 12, 1, 8, 0, 0);
    private const int ParentMaterial = 1;
    private const int ChildMaterial = 2;
    private const int Dept = 100;
    private const int ResourceId = 900;

    [Fact]
    public async Task 父件因子件未排而未排_出口必须带真实级联来源()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(Build());

        Assert.True(result.Success, result.ErrorMessage);

        // 子件：无 Routing ⇒ 真实未排
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "C");

        // 父件：也必须出未排行（不得因「自身工序合法」而静默消失）
        var parentUnscheduled = Assert.Single(result.UnscheduledTasks.Where(u => u.DraftId == "P"));
        Assert.False(string.IsNullOrWhiteSpace(parentUnscheduled.Reason));

        // 结构化诊断：根因/级联来源必须是真实键 C（不是空、不是文本猜）
        var note = Assert.Single(result.SolveTraceNotes.Where(
            n => n.Key == "P" && n.Message.Contains("级联来源")));
        Assert.Contains("级联来源=C", note.Message);
        Assert.Contains("第一拒绝=", note.Message);
        Assert.Contains("最终根因=", note.Message);
    }

    // ─────────────────────────── 夹具 ───────────────────────────

    private static DomainSolveRequest Build()
    {
        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = Day,
            PlanningEnd = Day.AddYears(5),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = "P", PlanVersionId = 1L, DomainKey = "DOMAIN",
                    AllocationSequence = 1, DemandKey = "P",
                    MaterialId = ParentMaterial, FactoryId = 1,
                    StartStageCode = "S1",
                    NetOutputQty = 10m, PlannedProcessQty = 10m,
                    RequiredAvailableTime = Day.AddDays(10),
                    DemandSequence = 1, RouteCode = "RT", PathId = 1
                },
                new()
                {
                    LogicalDemandKey = "C", PlanVersionId = 1L, DomainKey = "DOMAIN",
                    AllocationSequence = 2, DemandKey = "C",
                    MaterialId = ChildMaterial, FactoryId = 1,
                    StartStageCode = "CS1",
                    NetOutputQty = 10m, PlannedProcessQty = 10m,
                    RequiredAvailableTime = Day.AddDays(10),
                    DemandSequence = 2
                }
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
                    LagMinutes = 0m
                }
            },
            RoutingOperations = new List<RoutingOperation>
            {
                new()
                {
                    MaterialId = ParentMaterial, ProductionDepartmentId = Dept,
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
                    MaterialId = ParentMaterial, ProductionDepartmentId = Dept,
                    RouteCode = "RT", PathId = 1,
                    OperationCode = "OP1", ResourceId = ResourceId,
                    Priority = 1, CapacityFactor = 1m
                }
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = ParentMaterial, StageCode = "S1", ProductionDepartmentId = Dept }
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = ResourceId, ResourceCode = "R900", FactoryCode = "F1", Capacity = 1m }
            },
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = ResourceId, Start = Day, End = Day.AddDays(30), IsAvailable = true }
            },
            DepartmentWorkWindows = new[]
            {
                new DepartmentWorkWindow
                {
                    FactoryId = 1, DepartmentId = Dept,
                    Start = Day, End = Day.AddYears(5)
                }
            },
            ExecutionConstraints = Array.Empty<ExecutionConstraint>(),
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = "FORWARD", AllowMerge = false, AllowSplit = false
                },
                BatchPolicies = TestBatchPolicy.Permissive(ParentMaterial, Dept, allowMerge: false, allowSplit: false),
                SetupTransitionRules = Array.Empty<SetupTransitionRuleSnapshot>()
            }
        };
    }
}
