using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using RoutingDependency = LPS.APS.Core.Entities.APS.RoutingDependency;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **K07 受控入口：正排 / 倒排 / MIXED 的真实 `SolveAsync` 用例**（v1.31 §6）。
///
/// <para>在受控开关（默认 Off，仅内部注入）下跑完整求解器，核三件事：</para>
/// <list type="number">
///   <item>MIXED 的倒排部分成功→失败→正排，仍彻底撤销残留（`OP30` 落 DAG 最早位）；</item>
///   <item>纯倒排全程可落时，任务时间与日历/占用一致；</item>
///   <item>正排 + Both 模式不跨窗、产出与 Off 一致。</item>
/// </list>
/// <para>纯内存，不连库、不长跑。</para>
/// </summary>
public class K07DirectionSolveTests
{
    private static readonly DateTime Day = new(2026, 9, 1, 0, 0, 0);
    private const int MaterialId = 1;
    private const int DeptId = 100;

    // ── ① MIXED + Both：倒排部分成功→失败→正排，残留必须撤销 ──
    [Fact]
    public async Task MIXED_适配器Both_倒排残留撤销_OP30落DAG最早位()
    {
        var result = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Both }
            .SolveAsync(Build(direction: "MIXED", anchorMinutes: 65));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(result.UnscheduledTasks);

        var op30 = Assert.Single(result.FinalTasks.Where(t => t.OperationCode == "OP30"));
        Assert.Equal(Day.AddMinutes(20), op30.PlannedStartTime);   // 幽灵未撤销 ⇒ Day+65
        Assert.Equal(Day.AddMinutes(80), op30.PlannedEndTime);
    }

    // ── ② MIXED + Forward（倒排仍走旧判据）：结果与 Both 一致 ──
    [Fact]
    public async Task MIXED_适配器Forward_结果与Both一致()
    {
        var both = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Both }
            .SolveAsync(Build(direction: "MIXED", anchorMinutes: 65));
        var forward = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Forward }
            .SolveAsync(Build(direction: "MIXED", anchorMinutes: 65));

        Assert.True(both.Success, both.ErrorMessage);
        Assert.True(forward.Success, forward.ErrorMessage);
        Assert.Equal(
            both.FinalTasks.OrderBy(t => t.OperationCode).Select(t => (t.PlannedStartTime, t.PlannedEndTime)),
            forward.FinalTasks.OrderBy(t => t.OperationCode).Select(t => (t.PlannedStartTime, t.PlannedEndTime)));
    }

    // ── ③ 纯倒排 + Both：锚足够远，全链倒排成功，时间须在日历内且不重叠 ──
    [Fact]
    public async Task 倒排_适配器Both_全链落定且不重叠()
    {
        var result = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Both }
            .SolveAsync(Build(direction: "BACKWARD", anchorMinutes: 120));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(3, result.FinalTasks.Count);

        // 倒排：OP30 60–120、OP20 50–60、OP10 40–50（分钟）
        var tasks = result.FinalTasks.ToDictionary(t => t.OperationCode);
        Assert.Equal(Day.AddMinutes(40), tasks["OP10"].PlannedStartTime);
        Assert.Equal(Day.AddMinutes(50), tasks["OP10"].PlannedEndTime);
        Assert.Equal(Day.AddMinutes(50), tasks["OP20"].PlannedStartTime);
        Assert.Equal(Day.AddMinutes(60), tasks["OP20"].PlannedEndTime);
        Assert.Equal(Day.AddMinutes(60), tasks["OP30"].PlannedStartTime);
        Assert.Equal(Day.AddMinutes(120), tasks["OP30"].PlannedEndTime);
    }

    // ── ④ 正排 + Both：不跨窗，与 Off 产出一致 ──
    [Fact]
    public async Task 正排_适配器Both_与Off产出一致且不跨窗()
    {
        var off = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Off }
            .SolveAsync(Build(direction: "FORWARD", anchorMinutes: 65));
        var both = await new FiniteCapacitySolver { K07AdapterModeOverride = K07AdapterMode.Both }
            .SolveAsync(Build(direction: "FORWARD", anchorMinutes: 65));

        Assert.True(off.Success, off.ErrorMessage);
        Assert.True(both.Success, both.ErrorMessage);
        Assert.Equal(
            off.FinalTasks.OrderBy(t => t.OperationCode).Select(t => (t.PlannedStartTime, t.PlannedEndTime)),
            both.FinalTasks.OrderBy(t => t.OperationCode).Select(t => (t.PlannedStartTime, t.PlannedEndTime)));
    }

    // ─────────────────────────── 夹具 ───────────────────────────

    private static readonly IReadOnlyList<(int ResourceId, DateTime Start, DateTime End)> Calendar =
        new[]
        {
            (1, Day, Day.AddDays(30)),
            (2, Day, Day.AddDays(30)),
            (3, Day, Day.AddDays(30))
        };

    /// <summary>
    /// 三工序串行链 OP10(r1,10min) → OP20(r2,10min) → OP30(r3,60min)；
    ///   `anchorMinutes` 控制倒排锚（65 ⇒ OP30 成功、OP20 失败；120 ⇒ 全链成功）。
    /// </summary>
    private static DomainSolveRequest Build(string direction, int anchorMinutes)
    {
        const string RouteCode = "RT";
        const int PathId = 1;
        const decimal Qty = 10m;

        var ops = new[]
        {
            (Stage: "STAGE1", Op: "OP10", Res: 1, Min: 1m),
            (Stage: "STAGE2", Op: "OP20", Res: 2, Min: 1m),
            (Stage: "STAGE3", Op: "OP30", Res: 3, Min: 6m)
        };

        var routingOps = ops.Select(o => new RoutingOperation
        {
            MaterialId = MaterialId, ProductionDepartmentId = DeptId,
            RouteCode = RouteCode, PathId = PathId,
            OperationCode = o.Op, StageCode = o.Stage,
            StandardDuration = o.Min * 60m, OperationPlanningMode = "FINITE_RESOURCE"
        }).ToList();

        var elig = ops.Select(o => new OperationResourceEligibility
        {
            MaterialId = MaterialId, ProductionDepartmentId = DeptId,
            RouteCode = RouteCode, PathId = PathId,
            OperationCode = o.Op, ResourceId = o.Res, Priority = 1, CapacityFactor = 1m
        }).ToList();

        var deps = new[] { ("OP10", "OP20"), ("OP20", "OP30") }.Select(d => new RoutingDependency
        {
            MaterialId = MaterialId, ProductionDepartmentId = DeptId,
            RouteCode = RouteCode, PathId = PathId,
            FromOperationCode = d.Item1, ToOperationCode = d.Item2,
            DependencyType = "ES", LagTime = 0m, IsActive = true
        }).ToList();

        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = Day,
            PlanningEnd = Day.AddDays(90),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = "A", PlanVersionId = 1L, DomainKey = "DOMAIN",
                    AllocationSequence = 1, DemandKey = "A",
                    MaterialId = MaterialId, FactoryId = 1,
                    StartStageCode = "STAGE1",
                    NetOutputQty = Qty, PlannedProcessQty = Qty,
                    RequiredAvailableTime = Day.AddMinutes(anchorMinutes),
                    DemandSequence = 1,
                    RouteCode = RouteCode, PathId = PathId
                }
            },
            RoutingOperations = routingOps,
            RoutingDependencies = deps,
            OperationResourceEligibility = elig,
            MaterialStageDepartmentContexts = ops.Select(o => new MaterialStageDepartmentContextDto
            {
                MaterialId = MaterialId, StageCode = o.Stage, ProductionDepartmentId = DeptId
            }).ToList(),
            ExecutionConstraints = Array.Empty<ExecutionConstraint>(),
            Resources = new[] { 1, 2, 3 }.Select(rid => new ResourceDefinition
            {
                ResourceId = rid, ResourceCode = $"R{rid}", FactoryCode = "F1", Capacity = 1m
            }).ToList(),
            CalendarSlots = Calendar.Select(c => new ResourceCalendarSlot
            {
                ResourceId = c.ResourceId, Start = c.Start, End = c.End, IsAvailable = true
            }).ToList(),
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = direction,
                    AllowMerge = false,
                    AllowSplit = false
                },
                BatchPolicies = TestBatchPolicy.Permissive(MaterialId, DeptId, allowMerge: false, allowSplit: false),
                SetupTransitionRules = Array.Empty<SetupTransitionRuleSnapshot>()
            }
        };
    }
}
