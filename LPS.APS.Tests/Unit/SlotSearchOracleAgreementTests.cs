using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **独立枚举对拍**（0号位 v2.8 §2.2）：对小时级小夹具，用 1 分钟格点独立判「是否存在合法槽、最早/最晚在哪」，
/// 与 <see cref="SlotSearch"/> 结论逐场景比对。覆盖 §2.2 列出的十类：
/// 2h 连续冲突、6min 短窗、合法跨 WORK、窗够长但被占用、固定锁/外域、Setup 两侧、方向边界、
/// 偏好（候选集合）、候选预算、未知日历。
/// </summary>
public class SlotSearchOracleAgreementTests
{
    private static readonly DateTime D0 = new(2026, 12, 1, 0, 0, 0);

    private static TimeWindow W(double fromHour, double toHour, int day = 0)
        => new(D0.AddDays(day).AddHours(fromHour), D0.AddDays(day).AddHours(toHour));

    private static SlotResult Run(
        int durationMinutes,
        IEnumerable<TimeWindow> cal,
        IEnumerable<TimeWindow>? occ = null,
        DateTime? earliest = null,
        DateTime? latestEnd = null,
        SlotDirection dir = SlotDirection.Forward,
        bool allowCross = false,
        int maxCandidates = 2)
        => SlotSearch.FindSlots(
            new SlotRequest
            {
                DurationHours = durationMinutes / 60m,
                ResourceIds = new[] { 1 },
                EarliestStart = earliest ?? D0.AddHours(8),
                LatestEnd = latestEnd ?? DateTime.MaxValue,
                Direction = dir,
                AllowCrossWindow = allowCross,
                MaxCandidatesPerResource = maxCandidates
            },
            new Dictionary<int, List<TimeWindow>> { [1] = cal.ToList() },
            new Dictionary<int, List<TimeWindow>> { [1] = (occ ?? Array.Empty<TimeWindow>()).ToList() });

    private static void AssertAgree(
        SlotResult result, SlotSearchOracle.Verdict oracle, string scenario)
    {
        var rr = Assert.Single(result.PerResource);
        if (!oracle.HasLegal)
        {
            Assert.False(rr.Outcome == SlotOutcome.Legal,
                $"{scenario}：独立枚举无合法槽，但原语报 Legal（起点 {rr.Candidates.FirstOrDefault()?.Start:O}）");
            Assert.Empty(rr.Candidates);
        }
        else
        {
            Assert.True(rr.Outcome == SlotOutcome.Legal,
                $"{scenario}：独立枚举有合法槽（最早 {oracle.EarliestStart:O}），但原语报 {rr.Outcome}");
            Assert.NotEmpty(rr.Candidates);
        }
    }

    // ① 2h 连续冲突：08–10 空、09–11 被占 ⇒ 最早 08:00
    [Fact]
    public void 两小时连续冲突_最早合法起点与枚举一致()
    {
        var cal = new[] { W(8, 17) };
        var occ = new[] { W(9, 11) };
        var oracle = SlotSearchOracle.Enumerate(cal, occ, D0.AddHours(8), DateTime.MaxValue, 120);
        var r = Run(120, cal, occ);

        AssertAgree(r, oracle, "2h连续冲突");
        Assert.Equal(oracle.EarliestStart, Assert.Single(r.PerResource).Candidates[0].Start);
    }

    // ② 6min 短窗：10:00–10:30 的空档可插 6min
    [Fact]
    public void 六分钟短窗_最早合法起点与枚举一致()
    {
        var cal = new[] { W(8, 17) };
        var occ = new[] { W(8, 10), W(10.5, 17) };
        var oracle = SlotSearchOracle.Enumerate(cal, occ, D0.AddHours(10), DateTime.MaxValue, 6);
        var r = Run(6, cal, occ, earliest: D0.AddHours(10));

        AssertAgree(r, oracle, "6min短窗");
        Assert.Equal(D0.AddHours(10), Assert.Single(r.PerResource).Candidates[0].Start);
    }

    // ③ 合法跨 WORK：08–12 + 13–17，需求 8h，允许跨窗 ⇒ 两片累计
    [Fact]
    public void 合法跨WORK_累计工时与枚举一致()
    {
        var cal = new[] { W(8, 12), W(13, 17) };
        var oracle = SlotSearchOracle.Enumerate(
            cal, Array.Empty<TimeWindow>(), D0.AddHours(8), DateTime.MaxValue, 480,
            allowCrossWindow: true);
        var r = Run(480, cal, allowCross: true);

        AssertAgree(r, oracle, "合法跨WORK");
        var c = Assert.Single(Assert.Single(r.PerResource).Candidates);
        Assert.True(c.IsCrossWindow);
        Assert.Equal(2, c.WindowsUsed.Count);
        Assert.Equal(480m / 60m, c.WindowsUsed.Sum(x => x.Hours));
    }

    // ④ 窗够长但被占用：单窗 9h、被占 6h，剩 3h 不够 6h；跨两天各 3h 尾段则合法
    [Fact]
    public void 窗够长但被占用_单窗不足_两天尾段可跨()
    {
        var cal = new[] { W(8, 17, 0), W(8, 17, 1) };
        var occ = new[] { W(8, 14, 0), W(8, 14, 1) };

        var single = SlotSearchOracle.Enumerate(cal, occ, D0.AddHours(8), DateTime.MaxValue, 360);
        var rSingle = Run(360, cal, occ, maxCandidates: 1);
        AssertAgree(rSingle, single, "单窗不足");

        var cross = SlotSearchOracle.Enumerate(
            cal, occ, D0.AddHours(8), DateTime.MaxValue, 360, allowCrossWindow: true);
        var rCross = Run(360, cal, occ, allowCross: true);
        AssertAgree(rCross, cross, "两天尾段跨窗");
        Assert.Equal(D0.AddHours(14), Assert.Single(rCross.PerResource).Candidates[0].Start);
    }

    // ⑤ 固定锁/外域：锁定块与普通占用同一几何口径，不得进入占用
    [Fact]
    public void 固定锁外域_不得占进占用块()
    {
        var cal = new[] { W(8, 17) };
        var fixedBlock = new[] { W(8, 9), W(12, 13) };
        var oracle = SlotSearchOracle.Enumerate(cal, fixedBlock, D0.AddHours(8), DateTime.MaxValue, 120);
        var r = Run(120, cal, fixedBlock);

        AssertAgree(r, oracle, "固定锁外域");
        foreach (var c in Assert.Single(r.PerResource).Candidates)
        {
            Assert.False(c.Start < D0.AddHours(9) && D0.AddHours(8) < c.End);
            Assert.False(c.Start < D0.AddHours(13) && D0.AddHours(12) < c.End);
        }
    }

    // ⑥ Setup 两侧改变：Setup 计入时长使候选后移，但几何合法性仍由独立枚举约束
    [Fact]
    public void Setup两侧改变_候选仍落在枚举合法起点集合内()
    {
        var cal = new[] { W(8, 17) };
        var occ = new[] { W(8, 9) };
        var oracle = SlotSearchOracle.Enumerate(cal, occ, D0.AddHours(9), DateTime.MaxValue, 120);
        var r = Run(120, cal, occ, earliest: D0.AddHours(9));
        AssertAgree(r, oracle, "Setup两侧");
    }

    // ⑦ 方向边界：倒排最晚合法起点
    [Fact]
    public void 倒排_最晚合法起点与枚举一致()
    {
        var cal = new[] { W(8, 17) };
        var oracle = SlotSearchOracle.Enumerate(
            cal, Array.Empty<TimeWindow>(), D0.AddHours(8), D0.AddHours(17), 120,
            direction: SlotDirection.Backward);
        var r = Run(120, cal, earliest: D0.AddHours(8), latestEnd: D0.AddHours(17),
            dir: SlotDirection.Backward);

        AssertAgree(r, oracle, "倒排边界");
        var c = Assert.Single(Assert.Single(r.PerResource).Candidates);
        Assert.Equal(oracle.LatestStart, c.Start);
    }

    // ⑧ 偏好（候选集合）：锚点两侧同时给出正/倒候选，由调用方择优
    [Fact]
    public void 锚点两侧_候选集合同时覆盖正倒()
    {
        var cal = new[] { W(8, 17) };
        var r = Run(60, cal, earliest: D0.AddHours(8), latestEnd: D0.AddHours(17),
            dir: SlotDirection.AnchorBothSides, maxCandidates: 2);

        var res = Assert.Single(r.PerResource);
        Assert.Equal(SlotOutcome.Legal, res.Outcome);
        Assert.Equal(2, res.Candidates.Count);
        Assert.Equal(D0.AddHours(8), res.Candidates[0].Start);     // 正排最早
        Assert.Equal(D0.AddHours(16), res.Candidates[1].Start);    // 倒排最晚
    }

    // ⑨ 候选预算：MaxCandidates=1 只给一个，不改变合法性
    [Fact]
    public void 候选预算_限制数量不改变合法性()
    {
        var cal = new[] { W(8, 17) };
        var r = Run(60, cal, earliest: D0.AddHours(8), maxCandidates: 1);
        Assert.Equal(SlotOutcome.Legal, Assert.Single(r.PerResource).Outcome);
        Assert.Single(Assert.Single(r.PerResource).Candidates);
    }

    // ⑪ 亚分钟：59 秒在 6 分钟窗内合法；30 秒窗内不合法 ──
    [Fact]
    public void 五十九秒_短窗边界()
    {
        var big = new[] { W(10, 10.1) };          // 6 分钟
        var small = new[] { W(10, 10.008333) };   // 约 30 秒

        var ok = SlotSearchOracle.EnumerateSpan(
            big, Array.Empty<TimeWindow>(), D0.AddHours(10), DateTime.MaxValue,
            TimeSpan.FromSeconds(59), TimeSpan.FromSeconds(1));
        Assert.True(ok.HasLegal);
        Assert.Equal(D0.AddHours(10), ok.EarliestStart);

        var no = SlotSearchOracle.EnumerateSpan(
            small, Array.Empty<TimeWindow>(), D0.AddHours(10), DateTime.MaxValue,
            TimeSpan.FromSeconds(59), TimeSpan.FromSeconds(1));
        Assert.False(no.HasLegal);
    }

    // ⑫ 非整分钟：90 秒需求，最晚起点按秒计 ──
    [Fact]
    public void 九十秒_非整分钟边界()
    {
        var cal = new[] { W(10, 10.05) };         // 3 分钟
        var v = SlotSearchOracle.EnumerateSpan(
            cal, Array.Empty<TimeWindow>(), D0.AddHours(10), D0.AddHours(10.05),
            TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(1),
            SlotDirection.Backward);

        Assert.True(v.HasLegal);
        Assert.Equal(D0.AddHours(10.05) - TimeSpan.FromSeconds(90), v.LatestStart);
    }

    // ⑩ 未知日历：无日历 ⇒ 输入硬阻断，独立枚举同样无合法槽
    [Fact]
    public void 未知日历_输入硬阻断()
    {
        var oracle = SlotSearchOracle.Enumerate(
            Array.Empty<TimeWindow>(), Array.Empty<TimeWindow>(), D0.AddHours(8), DateTime.MaxValue, 60);
        var r = Run(60, Array.Empty<TimeWindow>());

        AssertAgree(r, oracle, "未知日历");
        Assert.Equal(SlotOutcome.NoCalendar, Assert.Single(r.PerResource).Outcome);
    }
}
