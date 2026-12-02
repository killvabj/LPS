using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **独立枚举校验器**（0号位 v2.8 §2.2「对小时间轴做独立枚举……检查合法候选存在性、真实 WORK 累计、
/// 前后 Setup、资源互斥及方向界；比较旧、新及独立判据」）。
///
/// <para>本类**只用于小夹具**，不替换生产算法。按 **1 分钟格点**枚举候选起点，
/// 与 <see cref="SlotSearch"/> 的结论对拍；不依赖原语自身的实现。</para>
///
/// <para>Setup 不在本枚举里建模（Setup 由原语/调用方在候选上评估）；
/// 本枚举只回答「几何上是否存在合法槽、最早/最晚在哪」。</para>
/// </summary>
internal static class SlotSearchOracle
{
    internal sealed record Verdict(
        bool HasLegal,
        DateTime? EarliestStart,
        DateTime? LatestStart,
        int LegalStartCount);

    /// <param name="calendar">合法 WORK 窗（升序或乱序均可）。</param>
    /// <param name="occupancy">占用（锁定/外域/已排任务；区间互斥按并集扣除）。</param>
    /// <param name="earliestStart">最早允许开工。</param>
    /// <param name="latestEnd">最晚允许完成（倒排用；正排可传 MaxValue）。</param>
    /// <param name="durationMinutes">需求有效加工分钟（整数格点）。</param>
    /// <param name="direction">正排 / 倒排 / 锚点两侧。</param>
    /// <param name="allowCrossWindow">是否允许跨日历片累计。</param>
    internal static Verdict Enumerate(
        IReadOnlyList<TimeWindow> calendar,
        IReadOnlyList<TimeWindow> occupancy,
        DateTime earliestStart,
        DateTime latestEnd,
        int durationMinutes,
        SlotDirection direction = SlotDirection.Forward,
        bool allowCrossWindow = false)
    {
        if (durationMinutes <= 0 || calendar.Count == 0) return new Verdict(false, null, null, 0);

        var cal = Normalize(calendar);
        var occ = Normalize(occupancy);
        var horizon = cal[^1].End;
        if (direction != SlotDirection.Forward && latestEnd < horizon) horizon = latestEnd;
        if (horizon <= earliestStart) return new Verdict(false, null, null, 0);

        var dirs = direction == SlotDirection.AnchorBothSides
            ? new[] { SlotDirection.Forward, SlotDirection.Backward }
            : new[] { direction };

        var legalStarts = new List<DateTime>();

        // 逐分钟格点；测试轴很小（小时级），成本可忽略。
        for (var t = earliestStart; t < horizon; t = t.AddMinutes(1))
        {
            foreach (var d in dirs)
            {
                if (d == SlotDirection.Backward
                    && t.AddMinutes(durationMinutes) > latestEnd)
                {
                    continue;   // 倒排：完成时间不得晚于 latestEnd
                }

                if (IsLegal(t, durationMinutes, cal, occ, allowCrossWindow))
                {
                    legalStarts.Add(t);
                    break;      // 同一时刻只要有一向合法即计一次
                }
            }
        }

        if (legalStarts.Count == 0) return new Verdict(false, null, null, 0);
        return new Verdict(true, legalStarts.Min(), legalStarts.Max(), legalStarts.Count);
    }

    /// <summary>
    /// **亚分钟格点枚举**（0号位 v2.9 §5「1 分钟格点只对整分钟夹具成立；生产存在秒/小数分钟/Ticks」）。
    /// <para>按调用方给定的 <paramref name="step"/> 枚举起点，判定「是否存在合法槽、最早/最晚在哪」。
    /// 仅支持**单窗语义**，用于秒级/非整分钟边界的独立校验。</para>
    /// </summary>
    internal static Verdict EnumerateSpan(
        IReadOnlyList<TimeWindow> calendar,
        IReadOnlyList<TimeWindow> occupancy,
        DateTime earliestStart,
        DateTime latestEnd,
        TimeSpan duration,
        TimeSpan step,
        SlotDirection direction = SlotDirection.Forward)
    {
        if (duration <= TimeSpan.Zero || step <= TimeSpan.Zero || calendar.Count == 0)
        {
            return new Verdict(false, null, null, 0);
        }

        var cal = Normalize(calendar);
        var occ = Normalize(occupancy);
        var horizon = cal[^1].End;
        if (direction != SlotDirection.Forward && latestEnd < horizon) horizon = latestEnd;
        if (horizon <= earliestStart) return new Verdict(false, null, null, 0);

        var legalStarts = new List<DateTime>();
        for (var t = earliestStart; t < horizon; t += step)
        {
            if (direction == SlotDirection.Backward && t + duration > latestEnd) continue;
            if (IsLegalSpan(t, duration, cal, occ)) legalStarts.Add(t);
        }

        if (legalStarts.Count == 0) return new Verdict(false, null, null, 0);
        return new Verdict(true, legalStarts.Min(), legalStarts.Max(), legalStarts.Count);
    }

    /// <summary>单窗语义的跨秒判定：整段必须落在同一片内，且不与占用重叠。</summary>
    internal static bool IsLegalSpan(
        DateTime start, TimeSpan duration,
        IReadOnlyList<TimeWindow> cal, IReadOnlyList<TimeWindow> occ)
    {
        var end = start + duration;
        // TimeWindow 是值类型：用 Any 判定，不能用 FirstOrDefault==null
        if (!cal.Any(w => w.Start <= start && w.End >= end)) return false;
        return !occ.Any(o => o.Start < end && start < o.End);
    }

    /// <summary>独立合法性判定：从 <paramref name="start"/> 起累计 <paramref name="minutes"/> 有效分钟。</summary>
    internal static bool IsLegal(
        DateTime start, int minutes,
        IReadOnlyList<TimeWindow> cal, IReadOnlyList<TimeWindow> occ,
        bool allowCrossWindow)
    {
        var remaining = minutes;
        var cursor = start;

        foreach (var w in cal)
        {
            if (w.End <= cursor) continue;

            if (!allowCrossWindow && w.Start > cursor)
            {
                // 单窗语义：候选必须整体落在同一片内；片起点晚于 cursor ⇒ 起点落在 OFF 上，非法
                return false;
            }

            var segStart = w.Start > cursor ? w.Start : cursor;
            var segEnd = w.End;
            if (segEnd <= segStart) continue;

            var t = segStart;
            while (t < segEnd && remaining > 0)
            {
                if (IsOccupied(t, occ))
                {
                    if (!allowCrossWindow)
                    {
                        // 单窗：撞占用 ⇒ 该起点非法
                        return false;
                    }

                    // 跨窗：跳到占用结束；若跳出本片，交给下一片
                    var jump = NextFree(t, occ);
                    if (jump >= segEnd)
                    {
                        t = segEnd;
                        break;
                    }

                    t = jump;
                    continue;
                }

                t = t.AddMinutes(1);
                remaining--;
            }

            if (remaining == 0) return true;

            if (!allowCrossWindow)
            {
                // 单窗：本片不够 ⇒ 非法（不允许换片）
                return false;
            }

            cursor = segEnd;
        }

        return false;
    }

    private static bool IsOccupied(DateTime t, IReadOnlyList<TimeWindow> occ)
        => occ.Any(o => o.Start <= t && t < o.End);

    private static DateTime NextFree(DateTime t, IReadOnlyList<TimeWindow> occ)
    {
        var end = t;
        foreach (var o in occ)
        {
            if (o.Start <= end && end < o.End) end = o.End;
        }
        return end > t ? end : t.AddMinutes(1);
    }

    private static List<TimeWindow> Normalize(IReadOnlyList<TimeWindow> windows)
    {
        var list = windows.Where(w => w.End > w.Start).OrderBy(w => w.Start).ToList();
        if (list.Count <= 1) return list;

        var merged = new List<TimeWindow> { list[0] };
        for (var i = 1; i < list.Count; i++)
        {
            var last = merged[^1];
            if (list[i].Start <= last.End)
                merged[^1] = new TimeWindow(last.Start, list[i].End > last.End ? list[i].End : last.End);
            else
                merged.Add(list[i]);
        }
        return merged;
    }
}
