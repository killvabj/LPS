using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v1.47 §3 第三项「两侧 Setup」**（隔离原型，不接生产）。
///
/// <para>一次真实物理移动，同资源上的换型要**两侧都变**：</para>
/// <list type="bullet">
///   <item>**前侧**：被搬 Task 自己的换型（由 `FindSlotWithDynamicSetup` 解析，既有）；</item>
///   <item>**后侧**：同资源紧邻后继的前序物料变了 ⇒ 后继换型时间必须重解析。</item>
/// </list>
///
/// <para>只做前侧 ⇒ 后继仍按**旧物料**的换型时间占资源，任务表与占用图不一致：
/// 占用图少算/多算了换型时长，后续找槽会排进实际被换型占掉的那段。</para>
///
/// <para>本文件只证明「后侧确实被重解析并同步占用起点」，不证明份额/数量。</para>
/// </summary>
public sealed class K06TwoSidedSetupTests
{
    private static readonly DateTime Work0 = new(2026, 12, 1, 8, 0, 0);
    private static readonly DateTime Work1 = new(2026, 12, 1, 18, 0, 0);
    private const int Resource = 900;
    private const int Dept = 7;
    private const string Stage = "S1";
    private const string Op = "M101";

    /// <summary>
    /// 换型只由「前序物料 → 本物料」决定：`101 → 202` = 60 分钟。
    /// 后继 `S`（物料 202）原本前序是别人/无，Setup=0；`M`（物料 101）挪到它前面之后，
    /// 后继的换型必须变成 60 分钟，并且占用起点前移到 `开工 − 60`。
    /// </summary>
    [Fact]
    public void 搬批后_后继前序物料改变_后继Setup重解析且占用起点同步()
    {
        var tasks = new List<FinalTaskDraft>
        {
            // 08:00–09:00；搬到 09:00 之后（自身旧窗占位 ⇒ 实际落在 09:00–10:00）
            Draft("M", "demand_M", 101, Work0, Work0.AddHours(1), "B1"),
            // 13:00–14:00：离得够远，后继换型撑到 12:00 也不会顶到 M
            Draft("S", "demand_S", 202, Work0.AddHours(5), Work0.AddHours(6), "B2")
        };

        Assert.Equal(0m, tasks.Single(t => t.FinalDraftId == "S").SetupTime);

        var ok = BatchChangeTransaction.TryApply(
            tasks, Request(), Ctx(), "B1", Work0.AddHours(1), out var refusal);

        Assert.True(ok, refusal);

        var successor = tasks.Single(t => t.FinalDraftId == "S");
        Assert.Equal(60m, successor.SetupTime);                       // 101 → 202 换型命中
        Assert.Equal(
            Work0.AddHours(4),
            successor.PlannedStartTime.AddMinutes(-(double)successor.SetupTime));   // 占用起点 12:00

        // 搬后的 M 与后继的新占用窗不得重叠（整体校验已过，这里显式钉住）
        var mover = tasks.Single(t => t.FinalDraftId == "M");
        Assert.True(
            mover.PlannedEndTime <= successor.PlannedStartTime.AddMinutes(-(double)successor.SetupTime),
            $"M 完工 {mover.PlannedEndTime:O} 晚于后继占用起点");
    }

    /// <summary>
    /// 硬约束：后继换型撑大后**绝不把它顶掉**。
    ///
    /// <para>`FindSlotAvoidingSuccessorSetup` 发现「撑大的换型会压进我的占用窗」时，
    /// **整条跳过后继**继续往后找 ⇒ 本 Task 最终落到后继**之后**。</para>
    ///
    /// <para>落到之后 ⇒ 后继的前序没变 ⇒ **后继 Setup 保持原值**（不该被重算）。
    /// 这两条必须同时成立：既不能顶掉，也不能乱改别人的换型。</para>
    /// </summary>
    [Fact]
    public void 后继换型会顶到我_跳过该后继落到其后_且不改它的Setup()
    {
        var tasks = new List<FinalTaskDraft>
        {
            Draft("M", "demand_M", 101, Work0, Work0.AddHours(1), "B1"),
            // 后继紧贴：10:00–11:00。M 落在 09:00–10:00 后，换型 60 分钟会把后继占用起点顶到 09:00
            Draft("S", "demand_S", 202, Work0.AddHours(2), Work0.AddHours(3), "B2")
        };
        var before = tasks
            .Select(t => (t.FinalDraftId, t.PlannedStartTime, t.PlannedEndTime, t.SetupTime))
            .ToList();

        var ok = BatchChangeTransaction.TryApply(
            tasks, Request(), Ctx(), "B1", Work0.AddHours(1), out var refusal);

        Assert.True(ok, refusal);

        var mover = tasks.Single(t => t.FinalDraftId == "M");
        var successor = tasks.Single(t => t.FinalDraftId == "S");

        // 落到后继之后（被跳过的整条后继不再位于我前面）
        Assert.True(
            mover.PlannedStartTime >= successor.PlannedEndTime,
            $"M 开工 {mover.PlannedStartTime:O} 早于后继完工 {successor.PlannedEndTime:O}");

        // 后继前序未变 ⇒ Setup 保持 0，不被乱改
        Assert.Equal(0m, successor.SetupTime);

        // 全表仍满足资源互斥（校验器已过；这里独立复算一遍）
        AssertNoOverlap(tasks);
        Assert.NotEqual(before, tasks
            .Select(t => (t.FinalDraftId, t.PlannedStartTime, t.PlannedEndTime, t.SetupTime))
            .ToList());
    }

    // ── 夹具 ─────────────────────────────────────────────────────────────

    private static FinalTaskDraft Draft(
        string id, string demand, int material, DateTime start, DateTime end, string batch)
        => new()
        {
            FinalDraftId = id,
            SourceDraftId = demand,
            MaterialId = material,
            FactoryId = 1,
            StageCode = Stage,
            OperationCode = Op,
            ResourceId = Resource,
            RouteCode = "R",
            PathId = 1,
            Quantity = 1m,
            PlannedProcessQty = 1m,
            UOM = "PS",
            PlannedStartTime = start,
            PlannedEndTime = end,
            SetupTime = 0m,
            IsCriticalPath = true,
            Duration = (decimal)(end - start).TotalMinutes,
            EffectiveProcessMinutes = (decimal)(end - start).TotalMinutes,
            ExecutionBatchDraftKey = batch
        };

    private static DomainSolveRequest Request()
        => new() { PlanningEnd = Work0.AddDays(30) };

    private static ConstraintContext Ctx()
    {
        var c = new ConstraintContext();
        c.ResourceCalendars[Resource] = new List<TimeWindow> { new(Work0, Work1) };
        c.DepartmentByMaterialStage[(101, Stage)] = Dept;
        c.DepartmentByMaterialStage[(202, Stage)] = Dept;
        c.SetupExactRules[new SetupOptimizer.SetupExactKey(Dept, Stage, Op, Resource, 101, 202)] = 60m;
        return c;
    }

    private static void AssertNoOverlap(List<FinalTaskDraft> tasks)
    {
        var windows = tasks
            .Select(t => (t.FinalDraftId,
                Start: t.PlannedStartTime.AddMinutes(-(double)t.SetupTime),
                End: t.PlannedEndTime))
            .Where(w => w.End > w.Start)
            .OrderBy(w => w.Start)
            .ToList();

        for (var i = 1; i < windows.Count; i++)
        {
            Assert.False(
                windows[i].Start < windows[i - 1].End,
                $"{windows[i - 1].FinalDraftId} 与 {windows[i].FinalDraftId} 重叠");
        }
    }
}
