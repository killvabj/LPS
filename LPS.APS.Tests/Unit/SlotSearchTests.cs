using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **K07 统一找槽原语**（0号位 执行函 v2.7 §3.2 首个增量）：覆盖 §3.2「最低验收」清单。
///
/// <para>本文件验的是**原语行为**（候选/四类结论/跨窗语义），不是 P2/4/5 生产接线。</para>
/// </summary>
public class SlotSearchTests
{
    private static readonly DateTime D0 = new(2026, 12, 1, 0, 0, 0);

    private static TimeWindow W(int day, int fromHour, int toHour)
        => new(D0.AddDays(day).AddHours(fromHour), D0.AddDays(day).AddHours(toHour));

    private static TimeWindow Occ(int day, double fromHour, double toHour)
        => new(D0.AddDays(day).AddHours(fromHour), D0.AddDays(day).AddHours(toHour));

    private static SlotResult Run(
        decimal duration, IEnumerable<TimeWindow> cal, IEnumerable<TimeWindow>? occ = null,
        DateTime? earliest = null, SlotDirection dir = SlotDirection.Forward,
        bool allowCross = false, int maxCandidates = 2, int[]? resources = null)
        => SlotSearch.FindSlots(
            new SlotRequest
            {
                DurationHours = duration,
                ResourceIds = resources ?? new[] { 1 },
                EarliestStart = earliest ?? D0,
                Direction = dir,
                AllowCrossWindow = allowCross,
                MaxCandidatesPerResource = maxCandidates
            },
            new Dictionary<int, List<TimeWindow>> { [1] = cal.ToList() },
            new Dictionary<int, List<TimeWindow>> { [1] = (occ ?? Array.Empty<TimeWindow>()).ToList() });

    // ── ① 短窗不误拒：6 分钟需求落在 10:00-10:30 空档 ──
    [Fact]
    public void 六分钟需求_落在中间短空档()
    {
        var r = Run(0.1m, new[] { W(0, 8, 17) },
            new[] { Occ(0, 8, 10), Occ(0, 10.5, 12) },
            earliest: D0.AddHours(10));

        var res = Assert.Single(r.PerResource);
        Assert.Equal(SlotOutcome.Legal, res.Outcome);
        Assert.Equal(D0.AddHours(10), res.Candidates[0].Start);
    }

    // ── ② 多次冲突：多个阻挡逐个让位，不二次撞占用 ──
    [Fact]
    public void 多次阻挡_候选避开全部占用()
    {
        var r = Run(2m, new[] { W(0, 8, 17) },
            new[] { Occ(0, 9, 10), Occ(0, 10.5, 12) },
            earliest: D0.AddHours(8));

        var res = Assert.Single(r.PerResource);
        Assert.Equal(SlotOutcome.Legal, res.Outcome);
        foreach (var c in res.Candidates)
        {
            Assert.False(c.Start < D0.AddHours(10) && D0.AddHours(9) < c.End);
            Assert.False(c.Start < D0.AddHours(12) && D0.AddHours(10.5) < c.End);
        }
    }

    // ── ③ 540/833.25：单窗 9h(540min) 装不下 833.25min ⇒ 累计够则报"跨窗语义未证"，不判产能不足 ──
    [Fact]
    public void 需求833_25分钟_单窗540分钟_报跨窗语义未证而非产能不足()
    {
        var r = Run(833.25m / 60m, new[] { W(0, 8, 17), W(1, 8, 17) });

        var res = Assert.Single(r.PerResource);
        Assert.Equal(SlotOutcome.CrossWindowSemanticsUnverified, res.Outcome);
        Assert.Empty(res.Candidates);
        Assert.Contains("技术未求解", res.Evidence);
    }

    // ── ④ 显式允许跨窗 ⇒ 产出跨窗候选，OFF 不计工时 ──
    [Fact]
    public void 显式允许跨窗_产出跨窗候选_OFF不计工时()
    {
        var r = Run(833.25m / 60m, new[] { W(0, 8, 17), W(1, 8, 17) }, allowCross: true);

        var res = Assert.Single(r.PerResource);
        Assert.Equal(SlotOutcome.Legal, res.Outcome);
        var c = Assert.Single(res.Candidates);
        Assert.True(c.IsCrossWindow);
        Assert.Equal(2, c.WindowsUsed.Count);
        Assert.Equal(833.25m / 60m, c.WindowsUsed.Sum(x => x.Hours));
    }

    // ── ⑤ 日历够长但被占满 ⇒ 当前安排冲突（不是"无产能"） ──
    [Fact]
    public void 日历够长但被占满_报当前安排冲突()
    {
        var r = Run(2m, new[] { W(0, 8, 17) }, new[] { Occ(0, 8, 17) });

        var res = Assert.Single(r.PerResource);
        Assert.Equal(SlotOutcome.OccupiedNoGap, res.Outcome);
    }

    // ── ⑥ 无日历 ⇒ 输入硬阻断（不是排不下） ──
    [Fact]
    public void 无日历_报输入硬阻断()
    {
        var r = Run(2m, Array.Empty<TimeWindow>());

        var res = Assert.Single(r.PerResource);
        Assert.Equal(SlotOutcome.NoCalendar, res.Outcome);
        Assert.Contains("输入硬阻断", res.Evidence);
    }

    // ── ⑦ 不 first-fit：每台资源给多个候选，且不替调用方选资源 ──
    [Fact]
    public void 每台资源给多个候选_不替调用方选资源()
    {
        var r = Run(1m, new[] { W(0, 8, 17), W(1, 8, 17) }, maxCandidates: 2);

        var res = Assert.Single(r.PerResource);
        Assert.Equal(SlotOutcome.Legal, res.Outcome);
        Assert.Equal(2, res.Candidates.Count);
        Assert.True(res.Candidates[0].Start < res.Candidates[1].Start);
    }

    // ── ⑧ 多资源：各自出结论，缺日历的那台单独报，不拖累其它台 ──
    [Fact]
    public void 多资源_各自出结论_互不拖累()
    {
        var r = SlotSearch.FindSlots(
            new SlotRequest { DurationHours = 1m, ResourceIds = new[] { 1, 2 }, EarliestStart = D0 },
            new Dictionary<int, List<TimeWindow>>
            {
                [1] = new() { W(0, 8, 17) },
                [2] = new()
            },
            new Dictionary<int, List<TimeWindow>> { [1] = new(), [2] = new() });

        Assert.Equal(SlotOutcome.Legal, r.PerResource.Single(x => x.ResourceId == 1).Outcome);
        Assert.Equal(SlotOutcome.NoCalendar, r.PerResource.Single(x => x.ResourceId == 2).Outcome);
        Assert.True(r.HasLegalCandidate);
    }

    // ── ⑨ 倒排：从最晚可用的窗口末端往前推，且不早于 EarliestStart ──
    [Fact]
    public void 倒排_从窗口末端往前推()
    {
        var r = SlotSearch.FindSlots(
            new SlotRequest
            {
                DurationHours = 2m,
                ResourceIds = new[] { 1 },
                EarliestStart = D0.AddHours(8),
                LatestEnd = D0.AddHours(17),
                Direction = SlotDirection.Backward
            },
            new Dictionary<int, List<TimeWindow>> { [1] = new() { W(0, 8, 17) } },
            new Dictionary<int, List<TimeWindow>> { [1] = new() });

        var c = Assert.Single(Assert.Single(r.PerResource).Candidates);
        Assert.Equal(D0.AddHours(17), c.End);
        Assert.Equal(D0.AddHours(15), c.Start);
    }
}
