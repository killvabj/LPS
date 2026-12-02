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
/// **K07 统一找槽原语的只读生产接入点**（0号位 执行函 v2.7 §3.2 第一个 P2 入口）。
///
/// <para>验的是三件事：</para>
/// <list type="number">
///   <item>探针会话能把旧实现的「没有槽」按四类分开（输入硬阻断 / 当前安排冲突 / 技术未求解 / 已证不足）；</item>
///   <item>探针**不修改**传入的日历/占用列表（只读副本）；</item>
///   <item>接入生产入口后**只追加一条 Info 诊断**，`FinalTasks` 与关闭时逐项相同。</item>
/// </list>
///
/// <para>纯内存，`SolveAsync` 全链，不连库。</para>
/// </summary>
public class K07ProbeTests
{
    private static readonly DateTime D0 = new(2026, 9, 1, 8, 0, 0);
    private static readonly DateTime D1 = new(2026, 9, 30, 0, 0, 0);

    private static TimeWindow W(double fromHour, double toHour)
        => new(D0.AddHours(fromHour), D0.AddHours(toHour));

    // ── ① 四类结论：会话直接驱动统一原语 ──
    [Fact]
    public void 探针会话_按四类分开记录()
    {
        var session = new K07ProbeSession();

        // NoCalendar：无日历（输入硬阻断）
        session.Probe(1, D0, TimeSpan.FromHours(2), calendar: null, occupancy: null);

        // OccupiedNoGap：日历够、被占满（当前安排冲突）
        session.Probe(2, D0, TimeSpan.FromHours(2),
            calendar: new[] { W(0, 8) }, occupancy: new[] { W(0, 8) });

        // CrossWindowSemanticsUnverified：单窗都不够、累计够（技术未求解）
        session.Probe(3, D0, TimeSpan.FromHours(14),
            calendar: new[] { W(0, 9), W(24, 33) }, occupancy: Array.Empty<TimeWindow>());

        // InsufficientWork：累计也不够（已证不足）
        session.Probe(4, D0, TimeSpan.FromHours(2),
            calendar: new[] { W(0, 1) }, occupancy: Array.Empty<TimeWindow>());

        Assert.Equal(4, session.Records);

        var summary = session.Summary();
        Assert.Contains("NoCalendar=1", summary);
        Assert.Contains("OccupiedNoGap=1", summary);
        Assert.Contains("CrossWindowSemanticsUnverified=1", summary);
        Assert.Contains("InsufficientWork=1", summary);
    }

    // ── ② 只读：传入的日历/占用列表不得被修改 ──
    [Fact]
    public void 探针会话_不修改传入的日历与占用()
    {
        var calendar = new List<TimeWindow> { W(0, 8) };
        var occupancy = new List<TimeWindow> { W(0, 2) };

        var calSnapshot = calendar.ToArray();
        var occSnapshot = occupancy.ToArray();

        var session = new K07ProbeSession();
        session.Probe(1, D0, TimeSpan.FromHours(2), calendar, occupancy);

        Assert.Equal(calSnapshot, calendar);
        Assert.Equal(occSnapshot, occupancy);
        Assert.Equal(1, session.Records);
    }

    // ── ③ 零时长不找槽：与生产同口径，不记一条假结论 ──
    [Fact]
    public void 探针会话_零时长不记录()
    {
        var session = new K07ProbeSession();
        session.Probe(1, D0, TimeSpan.Zero, new[] { W(0, 8) }, Array.Empty<TimeWindow>());

        Assert.Equal(0, session.Records);
        Assert.Equal("0 次", session.Summary());
    }

    // ── ④ CompareAll：成功路径也复核，与旧实现一致时计入 CompareAgree ──
    [Fact]
    public async Task CompareAll_成功路径复核_只读不改结果()
    {
        var request = BuildRequest(calHours: 30, durationSeconds: 3600m, qty: 1m);

        var baseline = await new FiniteCapacitySolver { K07ProbeOverride = false }
            .SolveAsync(request);
        var compared = await new FiniteCapacitySolver { K07ProbeModeOverride = K07ProbeMode.CompareAll }
            .SolveAsync(BuildRequest(calHours: 30, durationSeconds: 3600m, qty: 1m));

        Assert.True(baseline.Success, baseline.ErrorMessage);
        Assert.True(compared.Success, compared.ErrorMessage);

        // 结果逐项不变（只读）
        Assert.Equal(
            baseline.FinalTasks.Select(TaskKey).ToArray(),
            compared.FinalTasks.Select(TaskKey).ToArray());

        // 诊断里有比对计数
        var note = Assert.Single(compared.SolveTraceNotes.Where(n => n.ReasonCode == "K07_SLOT_PROBE"));
        Assert.Contains("新旧分类", note.Message);
        Assert.Contains("SameSlotAgree=", note.Message);
    }

    // ── ⑤ 生产入口：关闭时不发诊断；开启时只追加一条 Info，FinalTasks 不变 ──
    [Fact]
    public async Task 生产入口_开启只追加诊断_不改变最终任务()
    {
        var baseline = await new FiniteCapacitySolver { K07ProbeOverride = false }
            .SolveAsync(BuildRequest());
        var probed = await new FiniteCapacitySolver { K07ProbeOverride = true }
            .SolveAsync(BuildRequest());

        // 关闭：不得出现探针痕迹（默认行为逐字不变）
        Assert.DoesNotContain(baseline.SolveTraceNotes, n => n.ReasonCode == "K07_SLOT_PROBE");

        // 开启：必须有一条 Info 汇总，且分类来自真实找槽失败
        var note = Assert.Single(probed.SolveTraceNotes.Where(n => n.ReasonCode == "K07_SLOT_PROBE"));
        Assert.Equal("Info", note.Level);
        Assert.Contains("InsufficientWork=", note.Message);

        // 只读：最终任务逐项相同（数量/资源/起止时间）
        Assert.Equal(
            baseline.FinalTasks.Select(TaskKey).ToArray(),
            probed.FinalTasks.Select(TaskKey).ToArray());
    }

    private static string TaskKey(FinalTaskDraft t)
        => $"{t.SourceDraftId}|{t.OperationCode}|{t.ResourceId}|"
           + $"{t.PlannedStartTime:O}|{t.PlannedEndTime:O}|{t.Quantity}";

    private static DomainSolveRequest BuildRequest(
        double calHours = 1, decimal durationSeconds = 3600m, decimal qty = 60m)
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
            NetOutputQty = qty,
            PlannedProcessQty = qty,
            RequiredAvailableTime = new DateTime(2026, 9, 20),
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
                    // AE-003：入口秒→分只换算一次 ⇒ durationSeconds/件 × qty 件
                    StandardDuration = durationSeconds,
                    SetupTime = 0m
                }
            },
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                new()
                {
                    MaterialId = 1,
                    ProductionDepartmentId = deptId,
                    RouteCode = "DEFAULT",
                    OperationCode = opCode,
                    ResourceId = 1,
                    Priority = 1,
                    CapacityFactor = 1m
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
            // 日历 < 需求 ⇒ 正排返回 null（探针记 InsufficientWork）；给足 ⇒ 正排成功（CompareAll 用）
            CalendarSlots = new List<ResourceCalendarSlot>
            {
                new() { ResourceId = 1, Start = D0, End = D0.AddHours(calHours), IsAvailable = true }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new()
                {
                    AllocationSequence = 1,
                    MaterialId = 1,
                    FactoryId = 1,
                    Quantity = 100m,
                    AvailableTime = D0
                }
            },
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters { SchedulingDirection = "FORWARD" },
                BatchPolicies = TestBatchPolicy.Permissive(new[] { 1 }, deptId)
            }
        };
    }
}
