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
/// **M12 / A-1：未排出口不变量**（v1.31 I-06 / M12）——「每个真实未排有可追溯原因
/// 或明确无法判定状态，不静默遗漏」。
///
/// <para>同一 Run 四类需求：无 Routing、有 Routing 但资源无日历、PI Stage 自由量为 0、正常可排。
/// 断言：</para>
/// <list type="number">
///   <item>每条未排行 `Reason` 非空；</item>
///   <item>`DraftId` 落在 `LogicalDemandKey` 域内；</item>
///   <item>同一需求不重复出行；</item>
///   <item>`UnscheduledQty &gt; 0`（零量不冒充未排）；</item>
///   <item>正常需求不得出现在未排表。</item>
/// </list>
/// <para>纯内存，不连库。</para>
/// </summary>
public class M12UnscheduledExitInvariantTests
{
    private static readonly DateTime Day = new(2026, 12, 1, 8, 0, 0);
    private const int Dept = 100;
    private const int ResNormal = 900;   // 有日历：C/D
    private const int ResNoCal = 901;    // 无日历：B
    private const string Stage = "S1";
    private const string PiNo = "PI-M12";

    [Fact]
    public async Task 四类需求_每个未排都有原因且键量不重复()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(Build());

        Assert.True(result.Success, result.ErrorMessage);

        var demandKeys = new HashSet<string>(new[] { "A", "B", "C", "D" }, StringComparer.Ordinal);
        Assert.NotEmpty(result.UnscheduledTasks);

        foreach (var u in result.UnscheduledTasks)
        {
            Assert.False(string.IsNullOrWhiteSpace(u.Reason), $"未排 {u.DraftId} 的原因为空");
            Assert.True(demandKeys.Contains(u.DraftId), $"未排键 {u.DraftId} 不在需求域内");
            Assert.True(u.UnscheduledQty > 0m, $"未排 {u.DraftId} 的 U={u.UnscheduledQty} 应 > 0");
        }

        var duplicated = result.UnscheduledTasks
            .GroupBy(u => u.DraftId, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();
        Assert.Empty(duplicated);

        // 正常需求 D 不得出现在未排表
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D");
        Assert.Contains(result.FinalTasks, t => t.SourceDraftId == "D");
    }

    // ─────────────────────────── 夹具 ───────────────────────────

    private static DomainSolveRequest Build()
    {
        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = Day,
            PlanningEnd = Day.AddDays(30),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                // A：无 Routing、无 LT ⇒ 真实未排
                new()
                {
                    LogicalDemandKey = "A", PlanVersionId = 1L, DomainKey = "DOMAIN",
                    AllocationSequence = 1, DemandKey = "A",
                    MaterialId = 1, FactoryId = 1, StartStageCode = "NO_ROUTE",
                    NetOutputQty = 10m, PlannedProcessQty = 10m,
                    RequiredAvailableTime = Day.AddDays(20), DemandSequence = 1
                },
                // B：有 Routing，但唯一合格资源无日历 ⇒ 未排
                new()
                {
                    LogicalDemandKey = "B", PlanVersionId = 1L, DomainKey = "DOMAIN",
                    AllocationSequence = 2, DemandKey = "B",
                    MaterialId = 2, FactoryId = 1, StartStageCode = Stage,
                    NetOutputQty = 10m, PlannedProcessQty = 10m,
                    RequiredAvailableTime = Day.AddDays(20), DemandSequence = 2,
                    RouteCode = "RT", PathId = 1
                },
                // C：日历正常，但 PI Stage 自由量为 0 ⇒ 真实越限
                new()
                {
                    LogicalDemandKey = "C", PlanVersionId = 1L, DomainKey = "DOMAIN",
                    AllocationSequence = 3, DemandKey = "C",
                    MaterialId = 3, FactoryId = 1, StartStageCode = Stage,
                    ProductionInstructionNo = PiNo,
                    NetOutputQty = 10m, PlannedProcessQty = 10m,
                    RequiredAvailableTime = Day.AddDays(20), DemandSequence = 3,
                    RouteCode = "RT", PathId = 1
                },
                // D：正常可排
                new()
                {
                    LogicalDemandKey = "D", PlanVersionId = 1L, DomainKey = "DOMAIN",
                    AllocationSequence = 4, DemandKey = "D",
                    MaterialId = 4, FactoryId = 1, StartStageCode = Stage,
                    NetOutputQty = 10m, PlannedProcessQty = 10m,
                    RequiredAvailableTime = Day.AddDays(20), DemandSequence = 4,
                    RouteCode = "RT", PathId = 1
                }
            },
            RoutingOperations = new List<RoutingOperation>
            {
                Op(2, ResNoCal), Op(3, ResNormal), Op(4, ResNormal)
            },
            RoutingDependencies = Array.Empty<RoutingDependency>(),
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                Eligible(2, ResNoCal), Eligible(3, ResNormal), Eligible(4, ResNormal)
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                Ctx(2), Ctx(3), Ctx(4)
            },
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = ResNormal, ResourceCode = "R900", FactoryCode = "F1", Capacity = 1m },
                new() { ResourceId = ResNoCal, ResourceCode = "R901", FactoryCode = "F1", Capacity = 1m }
            },
            // 只有 900 有日历；901 无日历 ⇒ B 真实未排。
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new()
                {
                    ResourceId = ResNormal, Start = Day, End = Day.AddDays(30), IsAvailable = true
                }
            },
            DepartmentWorkWindows = new[]
            {
                new DepartmentWorkWindow
                {
                    FactoryId = 1, DepartmentId = Dept,
                    Start = Day, End = Day.AddDays(30)
                }
            },
            ExecutionConstraints = Array.Empty<ExecutionConstraint>(),
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = "FORWARD", AllowMerge = false, AllowSplit = false
                },
                BatchPolicies = new[]
                {
                    Policy(2), Policy(3), Policy(4)
                },
                SetupTransitionRules = Array.Empty<SetupTransitionRuleSnapshot>()
            },
            PiRemainingFacts = new List<PiRemainingFact>
            {
                new()
                {
                    ProductionInstructionNo = PiNo, MaterialId = 3, FactoryId = 1,
                    OrderType = "MTS", PiQuantity = 100m, PiReceivedQty = 100m, PiRemainingQty = 0m
                }
            },
            PiStageQuantityBaselines = new List<PiStageQuantityBaseline>
            {
                new()
                {
                    ProductionInstructionNo = PiNo, MaterialId = 3, StageCode = Stage,
                    StageFreeEligibleQty = 0m, AlreadyCommittedQty = 0m
                }
            }
        };
    }

    private static RoutingOperation Op(int materialId, int resourceId) => new()
    {
        MaterialId = materialId, ProductionDepartmentId = Dept,
        RouteCode = "RT", PathId = 1,
        OperationCode = "OP1", StageCode = Stage,
        StandardDuration = 3600m, OperationPlanningMode = "FINITE_RESOURCE"
    };

    private static OperationResourceEligibility Eligible(int materialId, int resourceId) => new()
    {
        MaterialId = materialId, ProductionDepartmentId = Dept,
        RouteCode = "RT", PathId = 1,
        OperationCode = "OP1", ResourceId = resourceId, Priority = 1, CapacityFactor = 1m
    };

    private static MaterialStageDepartmentContextDto Ctx(int materialId) => new()
    {
        MaterialId = materialId, StageCode = Stage, ProductionDepartmentId = Dept
    };

    private static BatchPolicyRuleSnapshot Policy(int materialId) => new()
    {
        MaterialId = materialId, ProductionDepartmentId = Dept,
        MinExecutionBatchQty = null, MaxExecutionBatchQty = null,
        AllowSplit = false, AllowMerge = false
    };
}
