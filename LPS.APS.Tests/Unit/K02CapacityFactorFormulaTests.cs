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
/// **K02 产能系数公式可复算核证**（0号位 执行函 v2.8 §5）。
///
/// <para>冻结公式（0号位 §5 逐字）：</para>
/// <para><c>P(op,r) = 标准单位加工分钟 × 实际加工量 ÷ 合法 CapacityFactor(op,r)</c></para>
///
/// <para>源码依据（2026-12-02 复核，行号会随改动漂移，按内容检索）：</para>
/// <list type="bullet">
///   <item><c>PhaseOneConstraintBuilder.cs</c> <c>ResourceCapacityFactors</c> 构建：与
///         <c>OperationResourcePriorities</c> **同一 eligibilities 列表、同一 GroupBy 键**
///         （MaterialId, ProductionDepartmentId, RouteCode, PathId, OperationCode）→ ResourceId → CapacityFactor。</item>
///   <item><c>PhaseTwoInitialScheduler.GetCapacityFactor</c>：缺键/缺资源 ⇒ <c>null</c>，
///         **不静默回落 1.0**（注释逐字「第5轮修复」）。</item>
///   <item>正排/倒排/合批三处时长均用同一式（<c>adjustedDuration</c> / <c>mergedDuration</c>）。</item>
///   <item>非资源工序（WAIT_ONLY / UNCONSTRAINED）**不除** CapacityFactor（无产能系数）。</item>
/// </list>
///
/// <para>本文件只钉「同一需求、同一工序、同一实际加工量」下，换合法系数/换资格池的算术与选择结果；
/// 纯内存合成夹具，不连库、不长跑。</para>
/// </summary>
public class K02CapacityFactorFormulaTests
{
    private static readonly DateTime D0 = new(2026, 9, 1, 8, 0, 0);
    private static readonly DateTime D1 = new(2026, 9, 30, 0, 0, 0);

    /// <summary>480 分钟/件：AE-003 入口秒→分只换算一次 ⇒ StandardDuration 用 28800 秒/件。</summary>
    private const decimal PerPieceSeconds = 28800m;   // = 480 分钟/件

    // ── ① 同一需求同一数量：CF=1 ⇒ 480 分钟；CF=2 ⇒ 240 分钟 ──
    [Fact]
    public async Task 系数一与系数二_同一实际加工量分别得480和240分钟()
    {
        var cf1 = await Solve(singleFactor: 1m);
        var t1 = Assert.Single(cf1.FinalTasks);
        Assert.Equal(480m, t1.EffectiveProcessMinutes);
        Assert.Equal(D0.AddMinutes(480), t1.PlannedEndTime);

        var cf2 = await Solve(singleFactor: 2m);
        var t2 = Assert.Single(cf2.FinalTasks);
        Assert.Equal(240m, t2.EffectiveProcessMinutes);
        Assert.Equal(D0.AddMinutes(240), t2.PlannedEndTime);
    }

    // ── ② 不同资格池：同一需求只被排一次，不因两个资源各排一次 ──
    [Fact]
    public async Task 两个合格资源不同系数_同一需求只产一个任务_且取更早完成()
    {
        var result = await Solve(
            resourceFactors: new[] { (Id: 1, Factor: 1m), (Id: 2, Factor: 2m) });

        // 「同一实际加工量」只被消费一次：若逻辑上排了两遍，会有两个同 SourceDraftId 的任务。
        var task = Assert.Single(result.FinalTasks);
        Assert.Equal("d1", task.SourceDraftId);

        // 两资源同为按期/同 Priority ⇒ 完成更早者胜 ⇒ CF=2（240 分钟）。
        Assert.Equal(2, task.ResourceId);
        Assert.Equal(240m, task.EffectiveProcessMinutes);
        Assert.Equal(D0.AddMinutes(240), task.PlannedEndTime);
    }

    // ── ③ 系数为零（非法）只跳过该资源，不封杀其余合法资源（R2-F2） ──
    [Fact]
    public async Task 零系数资源被跳过_另一合法资源仍排下()
    {
        var result = await Solve(
            resourceFactors: new[] { (Id: 1, Factor: 0m), (Id: 2, Factor: 1m) });

        var task = Assert.Single(result.FinalTasks);
        Assert.Equal(2, task.ResourceId);
        Assert.Equal(480m, task.EffectiveProcessMinutes);

        // 资源 1 不得产出任何任务（零系数算不出时长，不按 0 分钟排下）
        Assert.DoesNotContain(result.FinalTasks, t => t.ResourceId == 1);
    }

    // ── ④ 实际加工量参与乘算：qty=2 ⇒ 960 分钟（CF=1） ──
    [Fact]
    public async Task 实际加工量参与乘算_两件得960分钟()
    {
        var result = await Solve(singleFactor: 1m, qty: 2m, calHours: 40);

        var task = Assert.Single(result.FinalTasks);
        Assert.Equal(960m, task.EffectiveProcessMinutes);
        Assert.Equal(D0.AddMinutes(960), task.PlannedEndTime);
    }

    // ── ⑤ 日历只够 CF=2 不够 CF=1：证明时长确实按系数变了，不是固定值 ──
    [Fact]
    public async Task 日历仅容240分钟_CF1排不下而CF2排下()
    {
        var cf1 = await Solve(singleFactor: 1m, calHours: 4);    // 240 分钟日历 < 480
        Assert.Empty(cf1.FinalTasks);

        var cf2 = await Solve(singleFactor: 2m, calHours: 4);    // 240 分钟日历 = 240
        var task = Assert.Single(cf2.FinalTasks);
        Assert.Equal(240m, task.EffectiveProcessMinutes);
    }

    // ─────────────────────────── 夹具 ───────────────────────────

    private static async Task<DomainSolveResult> Solve(
        decimal? singleFactor = null,
        (int Id, decimal Factor)[]? resourceFactors = null,
        decimal qty = 1m,
        double calHours = 20)
    {
        const int deptId = 100;
        const string stage = "STAGE1";
        const string opCode = "OP10";

        var factors = resourceFactors
                      ?? new[] { (Id: 1, Factor: singleFactor ?? 1m) };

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
            NetOutputQty = qty,
            PlannedProcessQty = qty,
            RequiredAvailableTime = D1,
            DemandSequence = 1
        };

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
                    ProductionDepartmentId = deptId,
                    RouteCode = "DEFAULT",
                    PathId = 1,
                    OperationCode = opCode,
                    StageCode = stage,
                    StandardDuration = PerPieceSeconds,
                    SetupTime = 0m
                }
            },
            OperationResourceEligibility = factors.Select(f => new OperationResourceEligibility
            {
                MaterialId = 1,
                ProductionDepartmentId = deptId,
                RouteCode = "DEFAULT",
                OperationCode = opCode,
                ResourceId = f.Id,
                Priority = 1,
                CapacityFactor = f.Factor
            }).ToList(),
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = 1, StageCode = stage, ProductionDepartmentId = deptId }
            },
            Resources = factors.Select(f => new ResourceDefinition
            {
                ResourceId = f.Id,
                ResourceCode = $"R{f.Id}",
                FactoryCode = "F1",
                Capacity = 1m
            }).ToList(),
            CalendarSlots = factors.Select(f => new ResourceCalendarSlot
            {
                ResourceId = f.Id,
                Start = D0,
                End = D0.AddHours(calHours),
                IsAvailable = true
            }).ToList(),
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new()
                {
                    AllocationSequence = 1,
                    MaterialId = 1,
                    FactoryId = 1,
                    Quantity = 1000m,
                    AvailableTime = D0
                }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters { SchedulingDirection = "FORWARD" },
                BatchPolicies = TestBatchPolicy.Permissive(new[] { 1 }, deptId)
            }
        };

        return await new FiniteCapacitySolver().SolveAsync(request);
    }
}
