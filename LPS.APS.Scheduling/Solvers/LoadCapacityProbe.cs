using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Shared.Models;

namespace LPS.APS.Scheduling.Solvers;

/// <summary>一台资源的容量/负荷核证结论（**不是硬拒排依据**）。</summary>
internal sealed class ResourceLoadResult
{
    public required int ResourceId { get; init; }

    /// <summary>`W_r` ＝ WORK ∩ 窗口 的分钟数。</summary>
    public required decimal WorkMinutes { get; init; }

    /// <summary>`Fixed_r` ＝ WORK ∩ 窗口 ∩ **并集**(锁定/外域/其它固定块)。**取并集，不求和**。</summary>
    public required decimal FixedMinutes { get; init; }

    /// <summary>`C_r` ＝ `W_r − Fixed_r`（不小于 0）。</summary>
    public required decimal CapacityMinutes { get; init; }

    /// <summary>已排**可移动**占用（含 Setup；已剔除与固定块重叠部分，避免重复计）。</summary>
    public required decimal ExistingMinutes { get; init; }

    /// <summary>本探针分配给该资源的待排占用（每个物理 OP 份额**只计一次**）。</summary>
    public required decimal PredictedMinutes { get; init; }

    /// <summary>
    /// `LoadRate = (Existing + Predicted) / C`。`C == 0` 或事实未知时为 <c>null</c>，
    /// **不以除零默认 0**（0号位 v2.7 §3.3）。
    /// </summary>
    public required decimal? LoadRate { get; init; }

    /// <summary>`OK` / `NO_WINDOW` / `ZERO_CAPACITY` / `UNASSIGNED_OPS`。</summary>
    public required string Status { get; init; }
}

/// <summary>未完成物理 OP 的待排压力（一条 = 一个物理 OP 份额）。</summary>
internal sealed class PendingOpLoad
{
    public required string OpKey { get; init; }
    public required decimal Minutes { get; init; }

    /// <summary>合法候选资源（空 = 资格未知 ⇒ 不分配、单列）。</summary>
    public required IReadOnlyList<int> ResourceIds { get; init; }
}

/// <summary>
/// **K02 核证原型**（0号位 执行函 v2.7 §3.3「暂不批准生产算法；立即核证、修公式并运行最小原型」）。
///
/// <para><b>修正的量纲错误（§3.3 逐字）</b>：原方案
/// `Load = 工时 / WORK` 是**无量纲比例**，`Capacity = WORK − Locked − External − …` 是**分钟**，
/// 两者相加比较 ⇒ 量纲错。本类统一为**分钟**：</para>
/// <code>
/// W_r     = measure(WORK ∩ window)
/// Fixed_r = measure(WORK ∩ window ∩ **union**(locked, external, other fixed))
/// C_r     = W_r − Fixed_r
/// LoadRate_r = (已有非固定占用 + 预测待排占用) / C_r
/// </code>
///
/// <para><b>其余强制口径</b>：</para>
/// <list type="bullet">
///   <item>固定块取**并集**（重叠只算一次），不作为另一个独立扣减项重复扣；</item>
///   <item>已排占用只算**非固定**部分（`union(占用 ∪ 固定) − 固定`），避免固定块又被计入 Load；</item>
///   <item>替代资源：**独占资格优先，再按当前压力做有界贪心**，每个物理 OP 份额**只计一次**，
///         不把同一 OP 全量加到每台候选资源上；</item>
///   <item>结果**只作瓶颈/候选排序输入，不作硬拒排**；真实可行性仍由 K07 与依赖/数量约束见证。</item>
/// </list>
///
/// <para><b>不做</b>：不消费 `CapacityFactor`（真实合同未核实，按 §3.3 标未知、不猜乘除）；
/// 不接入生产资源选择/硬校验（补充审批前禁止）。</para>
/// </summary>
internal static class LoadCapacityProbe
{
    internal static IReadOnlyList<ResourceLoadResult> Evaluate(
        IReadOnlyList<int> resourceIds,
        IReadOnlyList<TimeWindow> workWindows,
        IReadOnlyList<TimeWindow> fixedBlocks,
        IReadOnlyList<TimeWindow> existingOccupancy,
        IReadOnlyList<PendingOpLoad> pendingOps,
        DateTime windowStart,
        DateTime windowEnd)
    {
        var work = Clip(workWindows, windowStart, windowEnd);
        var fixedUnion = Clip(Merge(fixedBlocks), windowStart, windowEnd);
        var occupancy = Clip(existingOccupancy, windowStart, windowEnd);

        // ① 每台资源的 W / Fixed / C
        var caps = new Dictionary<int, (decimal W, decimal F, decimal C)>();
        foreach (var rid in resourceIds)
        {
            var w = Measure(work);
            var f = Measure(Intersect(work, fixedUnion));
            var c = w - f; if (c < 0m) c = 0m;
            caps[rid] = (w, f, c);
        }

        // ② 已排占用：只算非固定部分（并集后减去固定并集）
        var existing = new Dictionary<int, decimal>();
        foreach (var rid in resourceIds)
        {
            var nonFixed = Measure(Intersect(work, occupancy))
                           - Measure(Intersect(work, Intersect(occupancy, fixedUnion)));
            existing[rid] = nonFixed < 0m ? 0m : nonFixed;
        }

        // ③ 待排压力：先独占资格，再柔性贪心；每 OP 只计一次
        var predicted = resourceIds.ToDictionary(r => r, _ => 0m);
        var unassigned = new List<string>();

        // 资格未知（候选 0 台）⇒ **不分配、单列**，绝不静默丢弃
        foreach (var op in pendingOps.Where(o => o.ResourceIds.Count == 0))
        {
            unassigned.Add(op.OpKey);
        }

        foreach (var op in pendingOps.Where(o => o.ResourceIds.Count == 1))
        {
            var rid = op.ResourceIds[0];
            if (predicted.ContainsKey(rid)) predicted[rid] += op.Minutes;
            else unassigned.Add(op.OpKey);
        }

        foreach (var op in pendingOps.Where(o => o.ResourceIds.Count > 1))
        {
            var candidates = op.ResourceIds.Where(predicted.ContainsKey).ToList();
            if (candidates.Count == 0) { unassigned.Add(op.OpKey); continue; }

            int? chosen = null;
            decimal bestPressure = decimal.MaxValue;
            foreach (var r in candidates.OrderBy(r => r))
            {
                // C = 0 且已有压力 ⇒ 不接（除零不默认 0）
                if (caps[r].C <= 0m && existing[r] + predicted[r] > 0m) continue;
                var used = existing[r] + predicted[r];
                var pressure = caps[r].C > 0m ? used / caps[r].C : decimal.MaxValue;
                if (pressure < bestPressure) { bestPressure = pressure; chosen = r; }
            }

            if (chosen is int c2) predicted[c2] += op.Minutes;
            else unassigned.Add(op.OpKey);
        }

        // ④ 汇总
        var results = new List<ResourceLoadResult>(resourceIds.Count);
        foreach (var rid in resourceIds)
        {
            var (w, f, c) = caps[rid];
            var used = existing[rid] + predicted[rid];
            var status =
                work.Count == 0 ? "NO_WINDOW"
                : c <= 0m ? "ZERO_CAPACITY"
                : unassigned.Count > 0 ? "UNASSIGNED_OPS"
                : "OK";

            results.Add(new ResourceLoadResult
            {
                ResourceId = rid,
                WorkMinutes = w,
                FixedMinutes = f,
                CapacityMinutes = c,
                ExistingMinutes = existing[rid],
                PredictedMinutes = predicted[rid],
                LoadRate = c > 0m ? used / c : null,
                Status = status
            });
        }

        return results;
    }

    /// <summary>区间相交（两组都已按 Start 升序且互不重叠）。</summary>
    private static List<TimeWindow> Intersect(List<TimeWindow> a, List<TimeWindow> b)
    {
        var result = new List<TimeWindow>();
        int i = 0, j = 0;
        while (i < a.Count && j < b.Count)
        {
            var start = a[i].Start > b[j].Start ? a[i].Start : b[j].Start;
            var end = a[i].End < b[j].End ? a[i].End : b[j].End;
            if (end > start) result.Add(new TimeWindow(start, end));

            if (a[i].End < b[j].End) i++; else j++;
        }
        return result;
    }

    private static List<TimeWindow> Merge(IReadOnlyList<TimeWindow> windows)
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

    private static List<TimeWindow> Clip(IReadOnlyList<TimeWindow> windows, DateTime from, DateTime to)
        => Merge(windows)
            .Select(w => new TimeWindow(
                w.Start > from ? w.Start : from,
                w.End < to ? w.End : to))
            .Where(w => w.End > w.Start)
            .ToList();

    private static decimal Measure(IEnumerable<TimeWindow> windows)
        => windows.Sum(w => (decimal)(w.End - w.Start).TotalMinutes);
}
