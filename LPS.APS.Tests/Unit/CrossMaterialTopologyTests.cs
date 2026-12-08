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
/// **I-02**：真实 Solver 的跨物料拓扑反例 —— `P→{A,C}`、`C→B`、`B→D`（四层分叉），
/// 断言**子先父后**在每条真实边上成立，且拓扑排序不重复扣边。
///
/// <para>依据：0号位 v2.6 §2 I-02「补真实Solver多层 P→{A,C},C→B,B→D 的反例」。
/// 纯内存，`SolveAsync` 全链，不连库。</para>
/// </summary>
public class CrossMaterialTopologyTests
{
    private static readonly DateTime PlanningStart = new DateTime(2026, 9, 1);
    private static readonly DateTime PlanningEnd = new DateTime(2026, 9, 30);

    private readonly FiniteCapacitySolver _solver = new();

    [Fact]
    public async Task 四层分叉拓扑_每条真实边都子先父后()
    {
        // 需求（键 → 物料 id）：P=1, A=2, C=3, B=4, D=5
        var demands = new (string Key, int MaterialId, DateTime Required, int Seq)[]
        {
            ("P", 1, new DateTime(2026, 9, 28), 1),
            ("A", 2, new DateTime(2026, 9, 24), 2),
            ("C", 3, new DateTime(2026, 9, 24), 3),
            ("B", 4, new DateTime(2026, 9, 20), 4),
            ("D", 5, new DateTime(2026, 9, 16), 5)
        };
        // 真实边：P←A、P←C、C←B、B←D
        var links = new (string Parent, string Child)[]
        {
            ("P", "A"), ("P", "C"), ("C", "B"), ("B", "D")
        };

        var request = Build(demands, links);
        var result = await _solver.SolveAsync(request);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(result.UnscheduledTasks);

        var byKey = result.FinalTasks
            .GroupBy(t => t.SourceDraftId)
            .ToDictionary(g => g.Key, g => g.OrderBy(t => t.PlannedStartTime).First());

        AssertChildBeforeParent(byKey, "A", "P");
        AssertChildBeforeParent(byKey, "C", "P");
        AssertChildBeforeParent(byKey, "B", "C");
        AssertChildBeforeParent(byKey, "D", "B");
    }

    [Fact]
    public async Task 同一子件喂两个父件_两边都满足且子件只排一次()
    {
        var demands = new (string Key, int MaterialId, DateTime Required, int Seq)[]
        {
            ("P1", 1, new DateTime(2026, 9, 28), 1),
            ("P2", 2, new DateTime(2026, 9, 28), 2),
            ("S", 3, new DateTime(2026, 9, 20), 3)
        };
        var links = new (string Parent, string Child)[]
        {
            ("P1", "S"), ("P2", "S")
        };

        var request = Build(demands, links);
        var result = await _solver.SolveAsync(request);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(result.UnscheduledTasks);

        // 子件只产一条 Task（未被两条边重复展开）
        Assert.Single(result.FinalTasks, t => t.SourceDraftId == "S");

        var s = result.FinalTasks.Single(t => t.SourceDraftId == "S");
        foreach (var parentKey in new[] { "P1", "P2" })
        {
            var p = result.FinalTasks.Single(t => t.SourceDraftId == parentKey);
            Assert.True(p.PlannedStartTime >= s.PlannedEndTime,
                $"{parentKey} 开工 {p.PlannedStartTime:O} 应 >= 子件 S 完工 {s.PlannedEndTime:O}");
        }
    }

    private static void AssertChildBeforeParent(
        IReadOnlyDictionary<string, FinalTaskDraft> byKey, string child, string parent)
    {
        Assert.True(byKey[parent].PlannedStartTime >= byKey[child].PlannedEndTime,
            $"{parent} 开工 {byKey[parent].PlannedStartTime:O} 应 >= {child} 完工 {byKey[child].PlannedEndTime:O}");
    }

    private static DomainSolveRequest Build(
        IReadOnlyList<(string Key, int MaterialId, DateTime Required, int Seq)> demands,
        IReadOnlyList<(string Parent, string Child)> links)
    {
        const int deptId = 100;
        const string stage = "STAGE1";
        const string opCode = "OP10";

        var logicalDemands = demands.Select(d => new LogicalProductionDemand
        {
            LogicalDemandKey = d.Key,
            PlanVersionId = 1L,
            DomainKey = "DOMAIN",
            AllocationSequence = d.MaterialId,
            DemandKey = d.Key,
            MaterialId = d.MaterialId,
            FactoryId = 1,
            StartStageCode = stage,
            NetOutputQty = 1m,
            PlannedProcessQty = 1m,
            RequiredAvailableTime = d.Required,
            DemandSequence = d.Seq
        }).ToList();

        var routingOps = demands.Select(d => new RoutingOperation
        {
            MaterialId = d.MaterialId,
            ProductionDepartmentId = deptId,
            RouteCode = "DEFAULT",
            OperationCode = opCode,
            StageCode = stage,
            StandardDuration = 60m * 60m,
            SetupTime = 0m
        }).ToList();

        var eligibilities = demands.Select(d => new OperationResourceEligibility
        {
            MaterialId = d.MaterialId,
            ProductionDepartmentId = deptId,
            RouteCode = "DEFAULT",
            OperationCode = opCode,
            ResourceId = d.MaterialId,
            Priority = 1,
            CapacityFactor = 1m
        }).ToList();

        var deptContexts = demands.Select(d => new MaterialStageDepartmentContextDto
        {
            MaterialId = d.MaterialId,
            StageCode = stage,
            ProductionDepartmentId = deptId
        }).ToList();

        var resources = demands.Select(d => new ResourceDefinition
        {
            ResourceId = d.MaterialId,
            ResourceCode = $"R{d.MaterialId}",
            FactoryCode = "F1",
            Capacity = 1m
        }).ToList();

        var calendarSlots = demands.Select(d => new ResourceCalendarSlot
        {
            ResourceId = d.MaterialId,
            Start = PlanningStart,
            End = PlanningEnd,
            IsAvailable = true
        }).ToList();

        // v2.19：RequiredQty 是该父边的**承接份额**，不是子件总量。
        // 夹具按「同一子件的消费者均分其 1 件产出」给份额，保证 Σ份额 ≤ 子件产出。
        var parentsPerChild = links.GroupBy(l => l.Child).ToDictionary(g => g.Key, g => g.Count());
        var linkDtos = links.Select(l =>
        {
            var parent = demands.First(d => d.Key == l.Parent);
            var child = demands.First(d => d.Key == l.Child);
            return new MaterialRequirementLink
            {
                ConsumerLogicalDemandKey = l.Parent,
                ProducerLogicalDemandKey = l.Child,
                ConsumerMaterialId = parent.MaterialId,
                ProducerMaterialId = child.MaterialId,
                RequiredQty = 1m / parentsPerChild[l.Child],
                ProducerAllocationSequence = child.MaterialId
            };
        }).ToList();

        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = PlanningStart,
            PlanningEnd = PlanningEnd,
            LogicalProductionDemands = logicalDemands,
            MaterialRequirementLinks = linkDtos,
            RoutingOperations = routingOps,
            OperationResourceEligibility = eligibilities,
            MaterialStageDepartmentContexts = deptContexts,
            Resources = resources,
            CalendarSlots = calendarSlots,
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters { SchedulingDirection = "FORWARD" },
                BatchPolicies = TestBatchPolicy.Permissive(logicalDemands.Select(d => d.MaterialId), deptId)
            }
        };
    }
}
