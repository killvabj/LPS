using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **P4 插入后邻接：后继 Setup 变大 ⇒ 跳过该后继继续找槽，并同步落值/占用**（K07 v1.31 §6 / R08 §二.3）。
///
/// <para>验三件事：</para>
/// <list type="number">
///   <item>后继新 Setup 前移占用起点压到候选槽 ⇒ **整条跳过该后继**，从其后继续找；</item>
///   <item>后继有新 Setup 但空间足够 ⇒ 仍取最早合法槽（不无谓后移）；</item>
///   <item>落值：后继 `SetupTime` 与占用图起点同步，其它字段（如 Priority）不丢。</item>
/// </list>
/// <para>纯内存，不连库。</para>
/// </summary>
public class PhaseFourSuccessorSetupTests
{
    private static readonly DateTime Day = new(2026, 12, 1, 0, 0, 0);
    private const int Res = 900;
    private const int Dept = 100;
    private const string Stage = "S1";
    private const string Op = "OP10";

    private static FinalTaskDraft Task(
        string id, int material, DateTime start, DateTime end, decimal setup = 0m, int priority = 0)
        => new()
        {
            FinalDraftId = id,
            SourceDraftId = "d-" + id,
            MaterialId = material,
            FactoryId = 1,
            StageCode = Stage,
            OperationCode = Op,
            ResourceId = Res,
            ResourceCode = "R900",
            RouteCode = "RT",
            PathId = 1,
            Quantity = 10m,
            PlannedProcessQty = 10m,
            UOM = "PS",
            PlannedStartTime = start,
            PlannedEndTime = end,
            SetupTime = setup,
            EffectiveProcessMinutes = (decimal)(end - start).TotalMinutes,
            Duration = (decimal)(end - start).TotalMinutes,
            Priority = priority,
            IsCriticalPath = true
        };

    private static ConstraintContext Ctx(decimal setupFrom, decimal setupTo)
    {
        var ctx = new ConstraintContext();
        ctx.DepartmentByMaterialStage[(2, Stage)] = Dept;
        ctx.DepartmentByMaterialStage[(3, Stage)] = Dept;
        ctx.SetupExactRules[new SetupOptimizer.SetupExactKey(Dept, Stage, Op, Res, (int)setupFrom, (int)setupTo)]
            = 90m;
        ctx.ResourceCalendars[Res] = new List<TimeWindow> { new(Day, Day.AddHours(20)) };
        return ctx;
    }

    // ── ① 后继 Setup 90min 把占用起点前移到 9:30，压到候选 8–10 ⇒ 跳过该后继，落 13–15 ──
    [Fact]
    public void 后继Setup增大压到我_跳过该后继继续找槽()
    {
        var successor = Task("S1", 3, Day.AddHours(11), Day.AddHours(13));
        var tasks = new List<FinalTaskDraft> { successor };
        var occupancy = new Dictionary<int, List<TimeWindow>>
        {
            [Res] = new() { new TimeWindow(Day.AddHours(11), Day.AddHours(13)) }
        };

        var slot = PhaseFourLocalRepair.FindSlotAvoidingSuccessorSetupForTest(
            floor: Day.AddHours(8),
            totalDuration: TimeSpan.FromHours(2),
            resourceId: Res,
            materialId: 2,
            constraints: Ctx(2, 3),
            resourceOccupancy: occupancy,
            tasks: tasks,
            planningEnd: Day.AddHours(20));

        // 首个 8–10 被后继新 Setup（9:30 起）顶到 ⇒ 从后继末端 13:00 起找到 13–15。
        Assert.NotNull(slot);
        Assert.Equal(Day.AddHours(13), slot!.Value.Start);
        Assert.Equal(Day.AddHours(15), slot.Value.End);
    }

    // ── ② 后继 Setup 变大但空间足够 ⇒ 仍取最早 8–10（不无谓后移）──
    [Fact]
    public void 后继Setup增大但空间足够_仍取最早槽()
    {
        var successor = Task("S1", 3, Day.AddHours(14), Day.AddHours(16));
        var tasks = new List<FinalTaskDraft> { successor };
        var occupancy = new Dictionary<int, List<TimeWindow>>
        {
            [Res] = new() { new TimeWindow(Day.AddHours(14), Day.AddHours(16)) }
        };

        var slot = PhaseFourLocalRepair.FindSlotAvoidingSuccessorSetupForTest(
            floor: Day.AddHours(8),
            totalDuration: TimeSpan.FromHours(2),
            resourceId: Res,
            materialId: 2,
            constraints: Ctx(2, 3),
            resourceOccupancy: occupancy,
            tasks: tasks,
            planningEnd: Day.AddHours(20));

        Assert.NotNull(slot);
        Assert.Equal(Day.AddHours(8), slot!.Value.Start);   // 14:00 − 90min = 12:30 ≥ 10:00
        Assert.Equal(Day.AddHours(10), slot.Value.End);
    }

    // ── ③ 落值：后继 SetupTime 与占用起点同步，Priority 等字段不丢 ──
    [Fact]
    public void 后继Setup落值_占用起点同步且字段不丢()
    {
        var successor = Task("S1", 3, Day.AddHours(11), Day.AddHours(13), setup: 0m, priority: 5);
        var tasks = new List<FinalTaskDraft> { successor };
        var occupancy = new Dictionary<int, List<TimeWindow>>
        {
            [Res] = new() { new TimeWindow(Day.AddHours(11), Day.AddHours(13)) }
        };

        PhaseFourLocalRepair.ApplySuccessorSetupRewritesForTest(
            tasks, occupancy, new[] { ("S1", 90m) });

        var updated = Assert.Single(tasks);
        Assert.Equal(90m, updated.SetupTime);
        Assert.Equal(5, updated.Priority);            // 克隆不得丢字段
        Assert.Equal(Day.AddHours(11), updated.PlannedStartTime);

        var window = Assert.Single(occupancy[Res]);
        Assert.Equal(Day.AddHours(9).AddMinutes(30), window.Start);   // 11:00 − 90min
        Assert.Equal(Day.AddHours(13), window.End);
    }
}
