using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **K02 核证原型**（0号位 执行函 v2.7 §3.3）：覆盖其给出的**两个可复算例** + 边界。
///
/// <para>本文件验的是**公式与分配口径**，不是生产资源选择（未接线）。</para>
/// </summary>
public class LoadCapacityProbeTests
{
    private static readonly DateTime D0 = new(2026, 12, 1, 0, 0, 0);
    private static readonly DateTime D1 = new(2026, 12, 1, 23, 59, 59);

    private static TimeWindow T(double fromHour, double toHour)
        => new(D0.AddHours(fromHour), D0.AddHours(toHour));

    private static PendingOpLoad Op(string key, decimal minutes, params int[] resources)
        => new() { OpKey = key, Minutes = minutes, ResourceIds = resources };

    // ── ① 0号位 例一：R1/R2 各 480min；B 仅 R1(480min)，A 两台(480min)
    //      ⇒ 独占 B→R1、A→R2；**每台 100%**，不许 R1 变 200% ──
    [Fact]
    public void 独占资格优先_替代资源只计一次_不得出现200percent()
    {
        var r = LoadCapacityProbe.Evaluate(
            resourceIds: new[] { 1, 2 },
            workWindows: new[] { T(8, 16) },
            fixedBlocks: Array.Empty<TimeWindow>(),
            existingOccupancy: Array.Empty<TimeWindow>(),
            pendingOps: new[] { Op("B", 480m, 1), Op("A", 480m, 1, 2) },
            windowStart: D0, windowEnd: D1);

        var r1 = r.Single(x => x.ResourceId == 1);
        var r2 = r.Single(x => x.ResourceId == 2);

        Assert.Equal(480m, r1.CapacityMinutes);
        Assert.Equal(480m, r2.CapacityMinutes);

        // 两个物理 OP 各 480min ⇒ 合计 960；"只计一次"体现在 **A 没有同时记到两台**
        Assert.Equal(960m, r1.PredictedMinutes + r2.PredictedMinutes);
        Assert.Equal(480m, r1.PredictedMinutes);   // 独占 B
        Assert.Equal(480m, r2.PredictedMinutes);   // 柔性 A（若重复计，R1 会变 960）
        Assert.Equal(1.0m, r1.LoadRate);
        Assert.Equal(1.0m, r2.LoadRate);
        Assert.NotEqual(2.0m, r1.LoadRate);
    }

    // ── ② 0号位 例二：WORK 480、锁 120、外域 120 且有 60 重叠 ⇒ 固定并集 180、C=300；
    //      待排 360 ⇒ 压力 120%，**不证明全域不可行** ──
    [Fact]
    public void 固定块取并集_重叠只算一次_剩余300不是240()
    {
        var r = LoadCapacityProbe.Evaluate(
            resourceIds: new[] { 1 },
            workWindows: new[] { T(0, 8) },
            fixedBlocks: new[] { T(0, 2), T(1, 3) },
            existingOccupancy: Array.Empty<TimeWindow>(),
            pendingOps: new[] { Op("A", 360m, 1) },
            windowStart: D0, windowEnd: D1);

        var x = Assert.Single(r);
        Assert.Equal(480m, x.WorkMinutes);
        Assert.Equal(180m, x.FixedMinutes);
        Assert.Equal(300m, x.CapacityMinutes);
        Assert.Equal(360m, x.PredictedMinutes);
        Assert.Equal(1.2m, x.LoadRate);
    }

    // ── ③ 固定块不得被重复计入 Load：已排占用落在固定块内 ⇒ Existing 为 0 ──
    [Fact]
    public void 固定块内已有占用_不得重复计入已有负荷()
    {
        var r = LoadCapacityProbe.Evaluate(
            resourceIds: new[] { 1 },
            workWindows: new[] { T(0, 8) },
            fixedBlocks: new[] { T(0, 2) },
            existingOccupancy: new[] { T(0, 2) },
            pendingOps: Array.Empty<PendingOpLoad>(),
            windowStart: D0, windowEnd: D1);

        var x = Assert.Single(r);
        Assert.Equal(120m, x.FixedMinutes);
        Assert.Equal(360m, x.CapacityMinutes);
        Assert.Equal(0m, x.ExistingMinutes);
        Assert.Equal(0m, x.LoadRate);
    }

    // ── ④ C=0 ⇒ ZERO_CAPACITY 且 LoadRate 为 null（不以除零默认 0） ──
    [Fact]
    public void 容量为零_报零容量且不给负荷率()
    {
        var r = LoadCapacityProbe.Evaluate(
            resourceIds: new[] { 1 },
            workWindows: new[] { T(0, 8) },
            fixedBlocks: new[] { T(0, 8) },
            existingOccupancy: Array.Empty<TimeWindow>(),
            pendingOps: new[] { Op("A", 60m, 1) },
            windowStart: D0, windowEnd: D1);

        var x = Assert.Single(r);
        Assert.Equal(0m, x.CapacityMinutes);
        Assert.Null(x.LoadRate);
        Assert.Equal("ZERO_CAPACITY", x.Status);
    }

    // ── ⑤ 无 WORK 窗 ⇒ NO_WINDOW（输入事实缺失 ≠ 零容量） ──
    [Fact]
    public void 无工作窗_报无窗口()
    {
        var r = LoadCapacityProbe.Evaluate(
            resourceIds: new[] { 1 },
            workWindows: Array.Empty<TimeWindow>(),
            fixedBlocks: Array.Empty<TimeWindow>(),
            existingOccupancy: Array.Empty<TimeWindow>(),
            pendingOps: Array.Empty<PendingOpLoad>(),
            windowStart: D0, windowEnd: D1);

        var x = Assert.Single(r);
        Assert.Equal("NO_WINDOW", x.Status);
        Assert.Null(x.LoadRate);
    }

    // ── ⑥ 资格未知（候选为空）⇒ 不分配，状态单列，不丢 OP ──
    [Fact]
    public void 资格未知_不分配且状态单列()
    {
        var r = LoadCapacityProbe.Evaluate(
            resourceIds: new[] { 1 },
            workWindows: new[] { T(0, 8) },
            fixedBlocks: Array.Empty<TimeWindow>(),
            existingOccupancy: Array.Empty<TimeWindow>(),
            pendingOps: new[] { Op("A", 60m) },
            windowStart: D0, windowEnd: D1);

        var x = Assert.Single(r);
        Assert.Equal(0m, x.PredictedMinutes);
        Assert.Equal("UNASSIGNED_OPS", x.Status);
    }
}
