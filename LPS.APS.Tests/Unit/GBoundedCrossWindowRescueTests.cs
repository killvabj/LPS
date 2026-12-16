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
/// **G 有界跨窗救援**（0号位 裁决 v1.2 §4，已批准扩大原内层门槛，2026-12-16）。
///
/// <para>裁决逐字：「保留原单窗及常规修复成功结果，仅在常规失败且零合法Task的执行批，利用现有P4救援入口
/// 尝试**时长≤最长窗但单窗内连续空档不足**、确实存在合法跨OFF的同资源同批方案。WORK累计真实有效加工时间，
/// OFF不计，不能跨越他人占用（遇占用重置/另寻起点），不插入已锁批、不重复Setup、不叠压、不虚增有效工时、
/// 不改变经济批量Min、资源资格、已有合法计划。真实合法两窗反例、占用穿越负例、Setup和原单窗结果不变。」</para>
///
/// <para><b>落码</b>：<c>CrossWindowSlotLocator.Locate</c> 增可选参 <c>allowBoundedRescue</c>（默认 false 逐字不变），
/// 仅 <c>PhaseFourLocalRepair.FindForwardSlot</c> 末尾两处（外层 <c>AllowCrossWindowSlot</c> 已收窄到「0 Task」重试）
/// 显式放行；内层 <c>AnySingleWindowFits</c> 守卫保证任一单窗仍装得下即交回单窗。</para>
///
/// <para>本类：① 纯函数鉴别（救援成立 / 单窗守卫 / 累计不够 / 占用穿越重置 / 默认不变）；
/// ② 公开 <c>SolveAsync</c> 端到端（外域阻挡块碎片化两窗 ⇒ P2/P4 常规 0 Task ⇒ P4 救援跨 OFF 落 1 Task；
/// 原单窗可装下的需求结果不变）。纯内存、不连库、不跑批。</para>
/// </summary>
public sealed class GBoundedCrossWindowRescueTests
{
    private static readonly DateTime Day = new(2027, 1, 11);   // 周一
    private static DateTime At(int minutes) => Day.AddMinutes(minutes);
    private static TimeWindow W(int fromMinute, int toMinute) => new(At(fromMinute), At(toMinute));

    // ══════════════════════════════════════════════════════════
    // ① 纯函数：驱动真实 CrossWindowSlotLocator.Locate
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// **鉴别正例（红→绿）**：时长 400 ≤ 最长窗 500，但两窗各自被占用碎片化（首窗剩 300、次窗剩 200），
    /// 任一单窗都装不下 400；跨 OFF 累计 300+200=500 ≥ 400 ⇒ 放行救援后必须落 [200,700]。
    /// 默认（未放行）则交回单窗路径 null。
    /// </summary>
    [Fact]
    public void 有界救援_两窗各自装不下_跨OFF累计够_放行后落槽()
    {
        var calendar = new List<TimeWindow> { W(0, 500), W(600, 1100) };   // 最长窗 500，OFF [500,600]
        var occupied = new List<TimeWindow> { W(0, 200), W(800, 1100) };   // 首窗剩[200,500]=300、次窗剩[600,800]=200

        // 默认（未放行有界救援）：时长≤最长窗 ⇒ 交回单窗路径（与改前逐字相同）。
        Assert.Null(CrossWindowSlotLocator.Locate(calendar, At(0), TimeSpan.FromMinutes(400), occupied));

        // 放行有界救援：任一单窗都装不下 400，跨 OFF 累计够 ⇒ 落 [200,700]。
        var slot = CrossWindowSlotLocator.Locate(
            calendar, At(0), TimeSpan.FromMinutes(400), occupied, allowBoundedRescue: true);

        Assert.NotNull(slot);
        var s = slot!.Value;
        Assert.Equal(At(200), s.Start);
        Assert.Equal(At(700), s.End);
        // 墙钟 500 > 有效加工 400，差额 100 正是 OFF [500,600]（OFF 不计有效工时）。
        Assert.Equal(500d, (s.End - s.Start).TotalMinutes);
        // 不得完整落在任一单窗内（确属跨窗救援，不是单窗结果）。
        Assert.False(s.Start >= At(0) && s.End <= At(500));
        Assert.False(s.Start >= At(600) && s.End <= At(1100));
    }

    /// <summary>
    /// **单窗守卫**：次窗完全空闲（单窗本就装得下 400）⇒ 即便放行救援也须交回单窗路径 null，
    /// 绝不抢单窗的活（原单窗/常规修复成功结果逐位不变）。
    /// </summary>
    [Fact]
    public void 有界救援_任一单窗仍装得下_交回单窗不抢活()
    {
        var calendar = new List<TimeWindow> { W(0, 500), W(600, 1100) };
        var occupied = new List<TimeWindow> { W(0, 200) };   // 只碎首窗；次窗 [600,1100] 全空 ⇒ 单窗装得下 400

        var slot = CrossWindowSlotLocator.Locate(
            calendar, At(0), TimeSpan.FromMinutes(400), occupied, allowBoundedRescue: true);

        Assert.Null(slot);   // 单窗可装 ⇒ 交回单窗路径（由调用方单窗循环落位），不在此跨窗
    }

    /// <summary>
    /// **累计不够负例**：放行救援但跨 OFF 总空档仍 &lt; 时长 ⇒ 如实 null，不编造超日历完成点。
    /// </summary>
    [Fact]
    public void 有界救援_跨OFF累计仍不够_如实null不编造()
    {
        var calendar = new List<TimeWindow> { W(0, 500), W(600, 1100) };
        var occupied = new List<TimeWindow> { W(0, 200), W(700, 1100) };   // 首窗剩300、次窗剩[600,700]=100 ⇒ 总400

        // 时长 450 ≤ 最长窗 500，但总空档 400 < 450 ⇒ 救援也凑不够。
        var slot = CrossWindowSlotLocator.Locate(
            calendar, At(0), TimeSpan.FromMinutes(450), occupied, allowBoundedRescue: true);

        Assert.Null(slot);
    }

    /// <summary>
    /// **占用穿越负例**：跨 OFF 累计途中遇到他人占用块 ⇒ 已攒进度重置（2026-10-29 防重叠口径），
    /// 重置后凑不够 ⇒ 如实 null，绝不把占用块套进连续段。
    /// </summary>
    [Fact]
    public void 有界救援_累计途中遇占用块_重置后不够_不套住他人()
    {
        var calendar = new List<TimeWindow> { W(0, 500), W(600, 1100) };
        // 首窗剩[200,500]=300；次窗被 [600,700] 与 [900,1100] 夹出只剩 [700,900]=200。
        var occupied = new List<TimeWindow> { W(0, 200), W(600,700), W(900, 1100) };

        var slot = CrossWindowSlotLocator.Locate(
            calendar, At(0), TimeSpan.FromMinutes(400), occupied, allowBoundedRescue: true);

        // 首窗攒 300 后跨 OFF，次窗起点 600 即遇占用 [600,700] ⇒ 重置；剩 [700,900]=200 < 400 ⇒ null。
        Assert.Null(slot);
    }

    /// <summary>
    /// **默认行为不变**：未放行救援时，时长≤最长窗一律交回单窗（既有 F2/闸门边界口径逐字保持）。
    /// </summary>
    [Fact]
    public void 默认未放行_时长不超过最长窗_一律交回单窗()
    {
        var calendar = new List<TimeWindow> { W(0, 500), W(600, 1100) };
        var occupied = new List<TimeWindow> { W(0, 200), W(800, 1100) };

        Assert.Null(CrossWindowSlotLocator.Locate(calendar, At(0), TimeSpan.FromMinutes(400), occupied));
        Assert.Null(CrossWindowSlotLocator.Locate(calendar, At(0), TimeSpan.FromMinutes(500), occupied));   // 恰等最长窗
        // 时长 > 最长窗 ⇒ 原跨窗路径不受本次改动影响（累计够仍落槽）。
        Assert.NotNull(CrossWindowSlotLocator.Locate(calendar, At(0), TimeSpan.FromMinutes(501), null));
    }

    // ══════════════════════════════════════════════════════════
    // ② 端到端：公开 SolveAsync，外域阻挡块碎片化两窗 ⇒ P4 救援
    // ══════════════════════════════════════════════════════════

    private static readonly DateTime E0 = new(2026, 12, 16, 0, 0, 0);
    private const int DeptId = 100;
    private const int ResourceId = 1;
    private const string Stage = "STAGE1";
    private const string OpCode = "OP10";

    /// <summary>
    /// **端到端正例**：两窗各 5h，外域阻挡块把首窗剩 3h、次窗剩 2h（各自装不下 4h 需求），
    /// 跨 OFF 累计 5h ≥ 4h。P2 单窗失败、P4 常规修复 0 Task ⇒ 现有 P4 救援入口放行有界跨窗 ⇒ 落 1 个跨 OFF Task。
    /// </summary>
    [Fact]
    public async Task 端到端_两窗被外域块碎片化_P4有界救援跨OFF落一个Task()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(BuildFragmented(durationMinutes: 240));

        Assert.True(result.Success, result.ErrorMessage);
        var task = Assert.Single(result.FinalTasks);
        Assert.Equal(240m, task.EffectiveProcessMinutes);          // 有效加工 4h，OFF 不计
        Assert.Equal(E0.AddHours(2), task.PlannedStartTime);        // 首窗占用块尾 02:00 起
        Assert.Equal(E0.AddHours(7), task.PlannedEndTime);          // 跨 OFF 后落在次窗 07:00
        // 确属跨窗：不完整落在任一单窗内。
        var inWin1 = task.PlannedStartTime >= E0 && task.PlannedEndTime <= E0.AddHours(5);
        var inWin2 = task.PlannedStartTime >= E0.AddHours(6) && task.PlannedEndTime <= E0.AddHours(11);
        Assert.False(inWin1 || inWin2, "任务完整落在单窗内，与「两窗各自装不下、跨OFF救援」矛盾");
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "d1");
    }

    /// <summary>
    /// **端到端负例（原单窗结果不变）**：同一碎片化日历，但需求只 2h，次窗空档 [06:00,08:00] 单窗就装得下
    /// ⇒ 必须仍按单窗落位（不得被救援改写成跨窗），证明「保留原单窗成功结果」。
    /// </summary>
    [Fact]
    public async Task 端到端_单窗本就装得下_结果不变不被救援改写()
    {
        var result = await new FiniteCapacitySolver().SolveAsync(BuildFragmented(durationMinutes: 120));

        Assert.True(result.Success, result.ErrorMessage);
        var task = Assert.Single(result.FinalTasks);
        Assert.Equal(120m, task.EffectiveProcessMinutes);
        // 单窗可装 ⇒ 完整落在某一个真实日历窗内（不跨 OFF）。
        var inWin1 = task.PlannedStartTime >= E0 && task.PlannedEndTime <= E0.AddHours(5);
        var inWin2 = task.PlannedStartTime >= E0.AddHours(6) && task.PlannedEndTime <= E0.AddHours(11);
        Assert.True(inWin1 || inWin2,
            $"单窗可装的需求被改写成跨窗：[{task.PlannedStartTime:O},{task.PlannedEndTime:O}]");
    }

    /// <summary>
    /// 两窗各 5h（[00,05] 与 [06,11]），外域不可移动阻挡块 [00,02] 与 [08,11]
    /// ⇒ 首窗连续空档 [02,05]=3h、次窗 [06,08]=2h。需求时长由参数给定（分钟）。
    /// </summary>
    private static DomainSolveRequest BuildFragmented(int durationMinutes)
    {
        var demand = new LogicalProductionDemand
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
            RequiredAvailableTime = E0.AddDays(20),
            DemandSequence = 1,
            QuantityAuthority = QuantityAuthorityValues.None
        };

        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = E0,
            PlanningEnd = E0.AddDays(30),
            LogicalProductionDemands = new List<LogicalProductionDemand> { demand },
            RoutingOperations = new List<RoutingOperation>
            {
                new()
                {
                    MaterialId = 1, ProductionDepartmentId = DeptId, RouteCode = "DEFAULT", PathId = 1,
                    OperationCode = OpCode, StageCode = Stage,
                    StandardDuration = durationMinutes * 60m,   // 秒/件 × qty1 ⇒ durationMinutes 分钟
                    SetupTime = 0m, OperationPlanningMode = "FINITE_RESOURCE"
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
                new() { ResourceId = ResourceId, Start = E0, End = E0.AddHours(5), IsAvailable = true },
                new() { ResourceId = ResourceId, Start = E0.AddHours(6), End = E0.AddHours(11), IsAvailable = true }
            },
            // 外域不可移动阻挡块：碎片化两窗（P2/P4 占用表都会计入）。
            UpstreamDomainResourceBlocks = new List<ResourceBlock>
            {
                new() { ResourceId = ResourceId, StartTime = E0, EndTime = E0.AddHours(2), Reason = "UPSTREAM", Immutable = true },
                new() { ResourceId = ResourceId, StartTime = E0.AddHours(8), EndTime = E0.AddHours(11), Reason = "UPSTREAM", Immutable = true }
            },
            MaterialConstraints = new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = 1, FactoryId = 1, Quantity = 1000m, AvailableTime = E0 }
            },
            ExecutionConstraints = Array.Empty<ExecutionConstraint>(),
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = "FORWARD", AllowMerge = false, AllowSplit = false
                },
                BatchPolicies = TestBatchPolicy.Permissive(1, DeptId),
                SetupTransitionRules = Array.Empty<SetupTransitionRuleSnapshot>()
            }
        };
    }
}
