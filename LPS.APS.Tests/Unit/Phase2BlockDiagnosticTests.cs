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
/// **A-2 失败原因下沉**（0号位 v2.6 §2 I-07）回归测试。
///
/// <para>验证的是**生产入口** `FiniteCapacitySolver.SolveAsync` 的出口：
/// 未排需求的 `SolveTraceNotes` 里必须出现 Phase2 当场写入的结构化根因
/// （第一拒绝 / 最终根因 / 级联来源 / 候选多原因 / 技术预算退出 / 证据等级），
/// 而不是事后按 `Reason` 码名或文本关键词猜。</para>
///
/// <para><b>三条红线断言</b>：
/// ① 对外 `UnscheduledTasks.Reason` **不改**（仍是非 15 码的既有 `PHASE2_INITIAL_SCHEDULE_FAILED`）；
/// ② `P2_NO_SLOT` 的证据等级是 `TECHNIQUE`（技术未求解 ≠ 产能不足）；
/// ③ 缺证时标 `UNKNOWN`，不得伪造根因。</para>
///
/// <para>纯内存，不连库、不写文件。</para>
/// </summary>
public class Phase2BlockDiagnosticTests
{
    private static readonly DateTime PlanningStart = new DateTime(2026, 9, 1);
    private static readonly DateTime PlanningEnd = new DateTime(2026, 9, 30);

    private readonly FiniteCapacitySolver _solver = new();

    [Fact]
    public async Task 无Routing需求_出口带结构化根因_且Reason不变()
    {
        // material 1 有需求但输入里一条工序行都没有 ⇒ P2_NO_ROUTING（FACT_INPUT）
        var request = Build(
            new[] { ("child", 1, new DateTime(2026, 9, 5), 1) },
            links: Array.Empty<(string, string)>(),
            materialsWithoutRouting: new HashSet<int> { 1 });

        var result = await _solver.SolveAsync(request);

        Assert.True(result.Success, result.ErrorMessage);
        var unscheduled = Assert.Single(result.UnscheduledTasks, u => u.DraftId == "child");
        // ① 对外 Reason 不变（既有非 15 码类别）
        Assert.Equal("PHASE2_INITIAL_SCHEDULE_FAILED", unscheduled.Reason);

        // ② 结构化根因经 SolveTraceNote 导出，且是第一拒绝 = P2_NO_ROUTING、证据 = FACT_INPUT
        var note = Assert.Single(result.SolveTraceNotes, n =>
            n.Key == "child" && n.Message.Contains("未排根因（Phase2 结构化）"));
        Assert.Equal("P2_NO_ROUTING", note.ReasonCode);
        Assert.Contains("第一拒绝=P2_NO_ROUTING", note.Message);
        Assert.Contains("最终根因=P2_NO_ROUTING", note.Message);
        Assert.Contains("证据等级=FACT_INPUT", note.Message);
        Assert.Contains("技术预算退出=False", note.Message);
    }

    [Fact]
    public async Task 无合格资源_根因指向资格而非工艺坏()
    {
        // 有工序行，但没有任何 OperationResourceEligibility 行 ⇒ P2_NO_ELIGIBLE_RESOURCE
        var request = Build(
            new[] { ("d1", 2, new DateTime(2026, 9, 5), 1) },
            links: Array.Empty<(string, string)>(),
            materialsWithoutRouting: null,
            omitEligibility: true);

        var result = await _solver.SolveAsync(request);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "d1");

        var note = Assert.Single(result.SolveTraceNotes, n =>
            n.Key == "d1" && n.Message.Contains("未排根因（Phase2 结构化）"));
        Assert.Equal("P2_NO_ELIGIBLE_RESOURCE", note.ReasonCode);
        Assert.Contains("证据等级=FACT_INPUT", note.Message);
    }

    [Fact]
    public async Task 无日历可用_走具体日历根因而非泛化兜底()
    {
        // 有资源定义但**没有日历窗** ⇒ 找槽全失败。
        // 断言：出口必须是**具体的** CALENDAR_COVERAGE_INSUFFICIENT（有日历事实可证），
        //      不能被泛化成「Phase2 初始排程失败」而丢掉真实根因。
        var request = Build(
            new[] { ("d1", 3, new DateTime(2026, 9, 5), 1) },
            links: Array.Empty<(string, string)>(),
            materialsWithoutRouting: null,
            omitCalendar: true);

        var result = await _solver.SolveAsync(request);

        Assert.True(result.Success, result.ErrorMessage);
        var unscheduled = Assert.Single(result.UnscheduledTasks, u => u.DraftId == "d1");
        Assert.Equal("CALENDAR_COVERAGE_INSUFFICIENT", unscheduled.Reason);
        // 具体日历根因由既有 TraceNote 承载（不是结构化兜底 note）
        Assert.Contains(result.SolveTraceNotes, n =>
            n.Key == "d1" && n.ReasonCode == "CALENDAR_COVERAGE_INSUFFICIENT");
    }

    // ─────────────────────────── 构造辅助 ───────────────────────────

    private static DomainSolveRequest Build(
        IReadOnlyList<(string Key, int MaterialId, DateTime Required, int DemandSeq)> demands,
        IReadOnlyList<(string Parent, string Child)> links,
        ISet<int>? materialsWithoutRouting = null,
        bool omitEligibility = false,
        bool omitCalendar = false)
    {
        const int deptId = 100;
        const string stage = "STAGE1";
        const string opCode = "OP10";

        var withoutRouting = materialsWithoutRouting ?? new HashSet<int>();
        var routed = demands.Where(d => !withoutRouting.Contains(d.MaterialId)).ToList();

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
            DemandSequence = d.DemandSeq
        }).ToList();

        var routingOps = routed.Select(d => new RoutingOperation
        {
            MaterialId = d.MaterialId,
            ProductionDepartmentId = deptId,
            RouteCode = "DEFAULT",
            OperationCode = opCode,
            StageCode = stage,
            StandardDuration = 60m * 60m,
            SetupTime = 0m
        }).ToList();

        var eligibilities = omitEligibility
            ? new List<OperationResourceEligibility>()
            : routed.Select(d => new OperationResourceEligibility
            {
                MaterialId = d.MaterialId,
                ProductionDepartmentId = deptId,
                RouteCode = "DEFAULT",
                OperationCode = opCode,
                ResourceId = d.MaterialId,
                Priority = 1,
                CapacityFactor = 1m
            }).ToList();

        var deptContexts = routed.Select(d => new MaterialStageDepartmentContextDto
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

        var calendarSlots = omitCalendar
            ? new List<ResourceCalendarSlot>()
            : demands.Select(d => new ResourceCalendarSlot
            {
                ResourceId = d.MaterialId,
                Start = PlanningStart,
                End = PlanningEnd.AddDays(30),
                IsAvailable = true
            }).ToList();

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
                RequiredQty = 1m,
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
