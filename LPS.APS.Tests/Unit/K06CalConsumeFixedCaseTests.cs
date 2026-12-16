using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;   // TimeWindow
using Xunit;
using OperationResourceEligibility = LPS.APS.Core.Entities.APS.OperationResourceEligibility;
using RoutingOperation = LPS.APS.Core.Entities.APS.RoutingOperation;
using RoutingDependency = LPS.APS.Core.Entities.APS.RoutingDependency;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **2026-12-16 F2 日历：CAL-1/2/3 的「1号位 消费侧」固定例（自建，不改他人测试）。**
///
/// <para>v1.9 §1 F2 行逐字：「既冻2按资源一次性合成三级合法窗口，非按需求预选资源/日期；
/// **1按需求选资源并搜索有效窗口，不重新继承**；5真实源。**CAL-1/2/3及独立LT-CAL固定例**，
/// 工厂有WORK且两下级MISSING必须继承，显式OFF不复活。2先修合成/投影，1同步修消费；不重扫1185。」</para>
///
/// <para><b>为什么另建本类</b>：既有 `CalSprintFixedCaseTests` 文件头明写
/// 「**2号位主责：合成/投影侧**」，覆盖的是三级继承与 G-2 投影；
/// 既有 `CalendarSlotLocatorTests` 覆盖的是**性能等价**（CAL-01…06 与旧写法对拍）。
/// **我方消费侧的 CAL-1/2/3 语义**（微小窗合法可用、OFF 不复活、占满/空窗判局部 U 且不补 8h/7×24、
/// 不跨窗拼接、不越窗、软边界 +180、正倒排）此前**无固定例**，本类补齐。</para>
///
/// <para>⚠ 只调 `CalendarSlotLocator.Locate`（internal，InternalsVisibleTo）与公开
/// `FiniteCapacitySolver.SolveAsync`；纯内存、不触库、不读写文件、不跑批。</para>
/// </summary>
public sealed class K06CalConsumeFixedCaseTests
{
    private static readonly DateTime Day = new(2027, 1, 11, 8, 0, 0);
    private const int M = 1;
    private const int Dept = 100;

    private readonly FiniteCapacitySolver _solver = new();

    // ══════════════════════════════════════════════════════════
    // 定位器层：消费侧「搜索有效窗口」的硬不变量
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// 简易找缝：给定起点，返回占用表里最早可行的槽（不看日历、无上界），
    /// 与生产契约「**不得返回 null**」一致。
    /// </summary>
    private static Func<DateTime, TimeWindow> GapFinder(List<TimeWindow> occ, TimeSpan dur)
        => t =>
        {
            var s = t;
            foreach (var o in occ.OrderBy(x => x.Start))
            {
                if (o.End <= s) continue;
                if (o.Start >= s.Add(dur)) break;
                s = o.End;
            }
            return new TimeWindow(s, s.Add(dur));
        };

    /// <summary>**CAL-1**：0.1 分钟级微小窗必须**原样可用**，不得被抹零或按最小粒度吞掉。</summary>
    [Fact]
    public void CAL1_定位器_01分钟微小窗_原样可用不被抹零()
    {
        var dur = TimeSpan.FromMinutes(0.1);
        var cal = new List<TimeWindow> { new(Day, Day.AddMinutes(0.1)) };

        var got = CalendarSlotLocator.Locate(cal, Day, GapFinder(new List<TimeWindow>(), dur));

        Assert.NotNull(got);
        Assert.Equal(Day, got!.Value.Start);
        Assert.Equal(Day.AddMinutes(0.1), got.Value.End);
    }

    /// <summary>**CAL-1**：1.95 分钟级窗口同样原样可用（非整分钟不得被取整掉）。</summary>
    [Fact]
    public void CAL1_定位器_195分钟窗_原样可用不被取整()
    {
        var dur = TimeSpan.FromMinutes(1.95);
        var cal = new List<TimeWindow> { new(Day, Day.AddMinutes(1.95)) };

        var got = CalendarSlotLocator.Locate(cal, Day, GapFinder(new List<TimeWindow>(), dur));

        Assert.NotNull(got);
        Assert.Equal(Day.AddMinutes(1.95), got!.Value.End);
    }

    /// <summary>**CAL-2**：空日历 ⇒ null，且**一次找缝都不调**（不得凭缺配补 8h/7×24）。</summary>
    [Fact]
    public void CAL2_定位器_空日历_返回null且零次找缝()
    {
        var calls = 0;
        var got = CalendarSlotLocator.Locate(
            new List<TimeWindow>(), Day,
            _ => { calls++; return new TimeWindow(Day, Day.AddHours(1)); });

        Assert.Null(got);
        Assert.Equal(0, calls);
    }

    /// <summary>**CAL-2**：日历被占用压满 ⇒ null（判局部 U 的依据），不得返回越窗的槽。</summary>
    [Fact]
    public void CAL2_定位器_日历内全被占满_返回null不越窗()
    {
        var dur = TimeSpan.FromHours(1);
        var cal = new List<TimeWindow> { new(Day, Day.AddHours(8)) };
        var occ = new List<TimeWindow> { new(Day, Day.AddHours(8)) };

        var got = CalendarSlotLocator.Locate(cal, Day, GapFinder(occ, dur));

        Assert.Null(got);
    }

    /// <summary>
    /// **CAL-2/CAL-3 区分**：**有窗但被占满** 与 **根本没有窗** 都必须返回 null，
    /// 但两者**调用次数不同** —— 前者要真的搜过（可据此区分「占满」与「NoCalendar」），
    /// 后者一次都不搜。消费侧不得把两者混成同一个「没日历」。
    /// </summary>
    [Fact]
    public void CAL2_定位器_占满与无窗都为null但占满必须真搜过()
    {
        var dur = TimeSpan.FromHours(1);
        var occ = new List<TimeWindow> { new(Day, Day.AddHours(8)) };
        var callsBooked = 0;
        var booked = CalendarSlotLocator.Locate(
            new List<TimeWindow> { new(Day, Day.AddHours(8)) }, Day,
            t => { callsBooked++; return GapFinder(occ, dur)(t); });

        var callsEmpty = 0;
        var empty = CalendarSlotLocator.Locate(
            new List<TimeWindow>(), Day,
            t => { callsEmpty++; return GapFinder(occ, dur)(t); });

        Assert.Null(booked);
        Assert.Null(empty);
        Assert.True(callsBooked > 0, "有窗被占满必须真的搜过，才能与 NoCalendar 区分");
        Assert.Equal(0, callsEmpty);
    }

    /// <summary>**CAL-3**：前缀被占 ⇒ 取后续**真实缝隙**，不得返回与占用重叠的槽。</summary>
    [Fact]
    public void CAL3_定位器_前缀被占_取后续真实缝隙不重叠()
    {
        var dur = TimeSpan.FromHours(1);
        var cal = new List<TimeWindow> { new(Day, Day.AddHours(8)) };
        var occ = new List<TimeWindow> { new(Day, Day.AddHours(2)) };

        var got = CalendarSlotLocator.Locate(cal, Day, GapFinder(occ, dur));

        Assert.NotNull(got);
        Assert.Equal(Day.AddHours(2), got!.Value.Start);
        Assert.True(got.Value.End <= Day.AddHours(8), "不得越出日历窗");
    }

    /// <summary>
    /// **CAL-3**：两个 30 分钟窗、任务 60 分钟 ⇒ **不得跨窗拼接**，返回 null。
    /// （跨窗是另一套显式能力，不由本定位器隐式拼。）
    /// </summary>
    [Fact]
    public void CAL3_定位器_两窗各30分钟任务60分钟_不得跨窗拼接()
    {
        var dur = TimeSpan.FromHours(1);
        var cal = new List<TimeWindow>
        {
            new(Day, Day.AddMinutes(30)),
            new(Day.AddHours(1), Day.AddHours(1).AddMinutes(30))
        };

        var got = CalendarSlotLocator.Locate(cal, Day, GapFinder(new List<TimeWindow>(), dur));

        Assert.Null(got);
    }

    /// <summary>**CAL-3**：窗在 `PlanningEnd` 之后但在**软边界 +180** 内 ⇒ 定位器照样可用（不截断）。</summary>
    [Fact]
    public void CAL3_定位器_软边界加180内的窗_仍可用不截断()
    {
        var dur = TimeSpan.FromHours(1);
        var late = Day.AddDays(120);
        var cal = new List<TimeWindow> { new(late, late.AddHours(8)) };

        var got = CalendarSlotLocator.Locate(cal, Day, GapFinder(new List<TimeWindow>(), dur));

        Assert.NotNull(got);
        Assert.Equal(late, got!.Value.Start);
    }

    /// <summary>**CAL-2**：显式 OFF（该段**不在**传入合法窗里）不得被复活 —— 定位器只认传入窗。</summary>
    [Fact]
    public void CAL2_定位器_显式OFF段不在合法窗内_不得复活()
    {
        var dur = TimeSpan.FromHours(2);
        // 08–10 与 12–14 合法；10–12 是显式 OFF，**不出现在窗表里**
        var cal = new List<TimeWindow>
        {
            new(Day, Day.AddHours(2)),
            new(Day.AddHours(4), Day.AddHours(6))
        };

        var got = CalendarSlotLocator.Locate(cal, Day.AddHours(2), GapFinder(new List<TimeWindow>(), dur));

        Assert.NotNull(got);
        Assert.Equal(Day.AddHours(4), got!.Value.Start);   // 必须跳到 OFF 之后，不得占 OFF
    }

    // ══════════════════════════════════════════════════════════
    // 求解器层：真实消费（选资源 + 搜有效窗 + 局部 U）
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// ⚠ **实测口径（不是推断）**：本夹具下 `StandardDuration=60` ＋ `PlannedProcessQty=1`
    /// ＋ `CapacityFactor=1` ⇒ 实际 `EffectiveProcessMinutes = 1`、Task 跨度 08:00→08:01。
    /// 即**入参数值与实际分钟之间存在 60 倍换算**，而 `RoutingOperation.StandardDuration`
    /// 的 DTO 注释写的是「标准工时（**分钟**）」。
    /// <para>本类**不擅自改生产**、也不假设哪边对：
    /// ① 夹具按**实测**换算（入参 = 目标分钟 × 60），使「微小窗」等例真正贴着窗边界；
    /// ② 另立 <see cref="口径钉住_StandardDuration60在qty1下实际为1分钟"/> 把现状钉死并上报 0号位；
    /// ③ 每例都断言实际分钟，换算若变**立即转红**，不会静默失效。</para>
    /// </summary>
    private const decimal RawPerEffectiveMinute = 60m;

    private static DomainSolveRequest Build(
        decimal durationMinutes,
        (DateTime Start, DateTime End, bool Available)[] slots,
        string direction = "FORWARD",
        string resourceFactory = "F1",
        DateTime? planningEnd = null)
    {
        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "D",
            PlanningStart = Day,
            PlanningEnd = planningEnd ?? Day.AddDays(90),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = "D1", PlanVersionId = 1, DomainKey = "D",
                    AllocationSequence = 1, DemandKey = "D1",
                    MaterialId = M, FactoryId = 1,
                    StartStageCode = "STAGE1", StartOperationCode = null,
                    NetOutputQty = 1m, PlannedProcessQty = 1m,
                    RequiredAvailableTime = Day.AddDays(20),
                    RouteCode = null, PathId = null
                }
            },
            RoutingOperations = new List<RoutingOperation>
            {
                new()
                {
                    MaterialId = M, ProductionDepartmentId = Dept, RouteCode = "RT", PathId = 1,
                    StageCode = "STAGE1", OperationCode = "OP10", OperationName = "OP10",
                    OperationPlanningMode = "FINITE_RESOURCE",
                    StandardDuration = durationMinutes * RawPerEffectiveMinute
                }
            },
            RoutingDependencies = new List<RoutingDependency>(),
            OperationResourceEligibility = new List<OperationResourceEligibility>
            {
                new()
                {
                    MaterialId = M, ProductionDepartmentId = Dept, RouteCode = "RT", PathId = 1,
                    OperationCode = "OP10", ResourceId = 1, Priority = 1, CapacityFactor = 1m
                }
            },
            MaterialStageDepartmentContexts = new List<MaterialStageDepartmentContextDto>
            {
                new() { MaterialId = M, StageCode = "STAGE1", ProductionDepartmentId = Dept }
            },
            DepartmentWorkWindows = new[]
            {
                new DepartmentWorkWindow
                {
                    FactoryId = 1, DepartmentId = Dept, Start = Day, End = Day.AddYears(100)
                }
            },
            StageLeadTimes = new List<StageLeadTimeFact>(),
            StageSequenceChains = new List<StageSequenceChain>
            {
                new()
                {
                    MaterialId = M,
                    Stages = new List<StageSequenceStep>
                    {
                        new()
                        {
                            StageCode = "STAGE1", StageSeq = 10,
                            StageFactoryCode = "F1", StageFactoryId = 1
                        }
                    }
                }
            },
            ExecutionConstraints = Array.Empty<ExecutionConstraint>(),
            Resources = new List<ResourceDefinition>
            {
                new() { ResourceId = 1, ResourceCode = "R1", FactoryCode = resourceFactory, Capacity = 1m }
            },
            CalendarSlots = slots.Select(s => new ResourceCalendarSlot
            {
                ResourceId = 1, Start = s.Start, End = s.End, IsAvailable = s.Available
            }).ToList(),
            StrategySnapshot = new SolverStrategySnapshot
            {
                Parameters = new FiniteCapacityParameters
                {
                    SchedulingDirection = direction, AllowMerge = true, AllowSplit = false
                },
                BatchPolicies = new[]
                {
                    new BatchPolicyRuleSnapshot
                    {
                        MaterialId = M, ProductionDepartmentId = Dept,
                        MinExecutionBatchQty = null, MaxExecutionBatchQty = null,
                        AllowSplit = false, AllowMerge = true
                    }
                },
                SetupTransitionRules = Array.Empty<SetupTransitionRuleSnapshot>()
            }
        };
    }

    /// <summary>**CAL-1 端到端**：设备只有 0.1 分钟窗、工序 0.1 分钟 ⇒ 必须合法排上（微小窗不被吞）。</summary>
    [Fact]
    public async Task CAL1端到端_设备01分钟窗_工序01分钟_必须合法排上()
    {
        var result = await _solver.SolveAsync(Build(
            0.1m, new[] { (Day, Day.AddMinutes(0.1), true) }));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");
        var t = Assert.Single(result.FinalTasks);
        // 必须**贴着窗边界**：工序时长恰好等于窗长，才算真的验到「微小窗可用」
        Assert.Equal(0.1d, (t.PlannedEndTime - t.PlannedStartTime).TotalMinutes, 3);
        Assert.True(t.PlannedEndTime <= Day.AddMinutes(0.1), "不得越出 0.1 分钟窗");
    }

    /// <summary>**CAL-1 端到端**：1.95 分钟窗 + 1.95 分钟工序 ⇒ 同样合法排上。</summary>
    [Fact]
    public async Task CAL1端到端_设备195分钟窗_工序195分钟_必须合法排上()
    {
        var result = await _solver.SolveAsync(Build(
            1.95m, new[] { (Day, Day.AddMinutes(1.95), true) }));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");
        var t = Assert.Single(result.FinalTasks);
        Assert.Equal(1.95d, (t.PlannedEndTime - t.PlannedStartTime).TotalMinutes, 3);
        Assert.True(t.PlannedEndTime <= Day.AddMinutes(1.95), "不得越出 1.95 分钟窗");
    }

    /// <summary>**CAL-2 端到端**：资源槽 `IsAvailable=false`（显式不可用）⇒ 不得当可用，应局部未排。</summary>
    [Fact]
    public async Task CAL2端到端_资源槽显式不可用_不得当可用应局部未排()
    {
        var result = await _solver.SolveAsync(Build(
            60m, new[] { (Day, Day.AddHours(8), false) }));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "D1");
        Assert.Empty(result.FinalTasks);
    }

    /// <summary>**CAL-2 端到端**：**没有任何日历槽** ⇒ 局部未排，**不得补 8h/7×24 假造时间**。</summary>
    [Fact]
    public async Task CAL2端到端_无任何日历槽_局部未排不得补8h或7x24()
    {
        var result = await _solver.SolveAsync(Build(
            60m, Array.Empty<(DateTime, DateTime, bool)>()));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "D1");
        Assert.Empty(result.FinalTasks);
    }

    /// <summary>**CAL-2 端到端**：窗只有 30 分钟而工序 60 分钟 ⇒ 装不下应局部未排，不得跨窗凑。</summary>
    [Fact]
    public async Task CAL2端到端_窗30分钟工序60分钟_装不下应局部未排()
    {
        var result = await _solver.SolveAsync(Build(
            60m, new[] { (Day, Day.AddMinutes(30), true) }));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(result.FinalTasks);
        Assert.Contains(result.UnscheduledTasks, u => u.DraftId == "D1");
    }

    /// <summary>
    /// **口径钉住（现状，非认可）**：`StandardDuration=60` ＋ qty=1 ＋ CapacityFactor=1
    /// ⇒ 实际 **1 分钟**。DTO 注释写「标准工时（分钟）」，二者相差 60 倍。
    /// <para>本例把**实测现状**钉死并上报 0号位 裁定「是注释错还是消费错」。
    /// 我方**不擅自改生产**（改错方向会整体缩放全部工时，影响面极大）。
    /// 若将来口径统一，本例**必须转红**并同步改 <see cref="RawPerEffectiveMinute"/>。</para>
    /// </summary>
    [Fact]
    public async Task 口径钉住_StandardDuration60在qty1下实际为1分钟()
    {
        // 直接给原始 60（不经夹具换算），窗给足 8 小时排除窗约束
        var req = Build(1m, new[] { (Day, Day.AddHours(8), true) });   // 1 × 60 = 原始 60
        var result = await _solver.SolveAsync(req);

        Assert.True(result.Success, result.ErrorMessage);
        var t = Assert.Single(result.FinalTasks);
        Assert.Equal(1, t.EffectiveProcessMinutes);
        Assert.Equal(1d, (t.PlannedEndTime - t.PlannedStartTime).TotalMinutes, 3);
    }

    /// <summary>**CAL-3 端到端**：倒排（BACKWARD）同样按有效窗搜索，合法窗内必须排上。</summary>
    [Fact]
    public async Task CAL3端到端_倒排_同样按有效窗搜索并排上()
    {
        var result = await _solver.SolveAsync(Build(
            60m, new[] { (Day, Day.AddHours(8), true) }, direction: "BACKWARD"));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");
        Assert.NotEmpty(result.FinalTasks);
    }

    /// <summary>
    /// **CAL-3 端到端**：窗在 `PlanningEnd` 之后但在**软边界 +180** 内 ⇒ 仍应可用（不被截断）。
    /// </summary>
    [Fact]
    public async Task CAL3端到端_软边界加180内的窗_仍应可用()
    {
        var late = Day.AddDays(120);
        var result = await _solver.SolveAsync(Build(
            60m, new[] { (late, late.AddHours(8), true) },
            planningEnd: Day.AddDays(90)));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");
        Assert.NotEmpty(result.FinalTasks);
    }

    /// <summary>
    /// **CAL-1/CAL-3 回归**：正常 8 小时窗 + 60 分钟工序 ⇒ 正常排上，
    /// 行为不得因本类新增判定而改变。
    /// </summary>
    [Fact]
    public async Task 回归_正常8小时窗60分钟工序_正常排上()
    {
        var result = await _solver.SolveAsync(Build(
            60m, new[] { (Day, Day.AddHours(8), true) }));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.UnscheduledTasks, u => u.DraftId == "D1");
        Assert.NotEmpty(result.FinalTasks);
    }
}
