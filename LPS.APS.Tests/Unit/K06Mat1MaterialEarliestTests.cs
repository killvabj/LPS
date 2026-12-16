using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **2026-12-16 MAT-1 固定反例（1号位 自建，不改他人测试）——直接驱动生产函数。**
///
/// <para>v1.9 §3 MAT-1：「`GetMaterialEarliestTime` 及真实子件边：足量已到、足量 TaskDerived、
/// 足量合法 TimingDerived、晚到、真不足、时间未知、来源漏 ⇒ 正确取最早时点与必要量，
/// **不使用计划期末上界冒充实际**；**不混淆数量不足和时点未知**，不更换 Pegging 来源」。
/// v1.9 §2 要求「先运行生产函数…如原实现通过，不改正确代码」，故本类**只驱动、不预设结论**：
/// 先跑，绿的就是原实现正确，红的才最小修。</para>
///
/// <para>被测函数 = <see cref="PhaseFourLocalRepair.GetMaterialEarliestTime"/>（internal static，
/// Phase2 正/倒排与 Phase5 Gap Compaction 共用同一口径）。</para>
///
/// <para>纯内存夹具，不连库、不跑批、不落盘。</para>
/// </summary>
public sealed class K06Mat1MaterialEarliestTests
{
    private static readonly DateTime Start = new(2027, 1, 10, 8, 0, 0);
    private static readonly DateTime End = new(2027, 6, 30, 0, 0, 0);   // 计划期末（保守上界，不是可用时间）
    private const long Seq = 10;

    private static MaterialAvailabilitySegment Seg(
        decimal qty, DateTime t, string basis = "KNOWN", string srcType = "INVENTORY", string srcKey = "INV|1")
        => new() { Quantity = qty, AvailableTime = t, TimeBasis = basis, SourceType = srcType, SourceKey = srcKey };

    private static ConstraintContext Ctx(params MaterialAvailabilitySegment[] segs)
    {
        var c = new ConstraintContext();
        if (segs.Length > 0) c.MaterialAvailability[Seq] = segs.ToList();
        return c;
    }

    private static (DateTime T, bool Ok) Call(ConstraintContext c, decimal required, DateTime floor = default)
    {
        var t = PhaseFourLocalRepair.GetMaterialEarliestTime(Seq, required, c, Start, out var ok, floor);
        return (t, ok);
    }

    // ══════════════════════════════════════════════════════════
    // ① MAT-1 点名的七种情形
    // ══════════════════════════════════════════════════════════

    /// <summary>**足量已到**：现货 KNOWN、量足 ⇒ 取该真实可用时点。</summary>
    [Fact]
    public void 足量已到_取真实可用时点()
    {
        var at = Start.AddHours(2);
        var (t, ok) = Call(Ctx(Seg(100m, at)), 100m);

        Assert.True(ok);
        Assert.Equal(at, t);
    }

    /// <summary>
    /// **足量 TaskDerived**：`UNRESOLVED`（数量真实、时间未定，AvailableTime 只是计划期末上界）
    /// ＋已排 Task 推得下界 ⇒ **必须取下界，不得用上界冒充实际**。
    /// </summary>
    [Fact]
    public void 足量TaskDerived_取任务推导下界而非计划期末上界()
    {
        var floor = Start.AddHours(5);
        var (t, ok) = Call(Ctx(Seg(100m, End, "UNRESOLVED", "PI", "PI|1")), 100m, floor);

        Assert.True(ok);
        Assert.Equal(floor, t);
        Assert.NotEqual(End, t);
    }

    /// <summary>
    /// **足量合法 TimingDerived**：`SH_LINKED` 的 AvailableTime=计划期起点只是**占位**，
    /// 真实可用时点由已排 Task 推导 ⇒ 取下界，不得把占位当「当期可用」。
    /// </summary>
    [Fact]
    public void 足量SH_LINKED_取下界而非计划期起点占位()
    {
        var floor = Start.AddHours(7);
        var (t, ok) = Call(Ctx(Seg(100m, Start, "SH_LINKED", "SH", "SH|1")), 100m, floor);

        Assert.True(ok);
        Assert.Equal(floor, t);
        Assert.NotEqual(Start, t);
    }

    /// <summary>**晚到**：真实可用时点晚于下界 ⇒ 取晚到时点（不得提前假齐料）。</summary>
    [Fact]
    public void 晚到_取晚到时点不得提前()
    {
        var late = Start.AddDays(3);
        var floor = Start.AddHours(1);
        var (t, ok) = Call(Ctx(Seg(100m, late)), 100m, floor);

        Assert.True(ok);
        Assert.Equal(late, t);
    }

    /// <summary>**真不足**：各段累计仍 &lt; 必要量 ⇒ 显式判不足（不得假齐套）。</summary>
    [Fact]
    public void 真不足_累计小于必要量_显式判不足()
    {
        var (_, ok) = Call(Ctx(Seg(40m, Start.AddHours(1)), Seg(30m, Start.AddHours(2))), 100m);

        Assert.False(ok);
    }

    /// <summary>
    /// **时间未知**：`UNRESOLVED` 且**下界不可得** ⇒ 判不足，
    /// 且返回值**不得是计划期末上界**（缺边不得假齐套，0号位 v1.5 §三 1-CF-B.4）。
    /// </summary>
    [Fact]
    public void 时间未知且下界不可得_判不足且不返回计划期末上界()
    {
        var (t, ok) = Call(Ctx(Seg(100m, End, "UNRESOLVED", "PI", "PI|1")), 100m);

        Assert.False(ok);
        Assert.NotEqual(End, t);
    }

    /// <summary>`SH_TIME_UNRESOLVED` 与 `UNRESOLVED` 同口径（都属时间未定）。</summary>
    [Fact]
    public void SH_TIME_UNRESOLVED_同样按时间未定处理()
    {
        var (t, ok) = Call(Ctx(Seg(100m, End, "SH_TIME_UNRESOLVED", "SH", "SH|1")), 100m);

        Assert.False(ok);
        Assert.NotEqual(End, t);
    }

    // ══════════════════════════════════════════════════════════
    // ② Quantity-Time 分段累计与必要量口径
    // ══════════════════════════════════════════════════════════

    /// <summary>**多段累计**：早段不足、晚段补足 ⇒ 取**补足那一刻**的时点，不是首段时点。</summary>
    [Fact]
    public void 多段累计_取补足必要量那一段的时点()
    {
        var t1 = Start.AddHours(1);
        var t2 = Start.AddHours(6);
        var (t, ok) = Call(Ctx(Seg(40m, t1), Seg(60m, t2)), 100m);

        Assert.True(ok);
        Assert.Equal(t2, t);
    }

    /// <summary>必要量恰等于首段量 ⇒ 取首段时点（边界相等合法，不必等后段）。</summary>
    [Fact]
    public void 必要量恰等于首段_取首段时点()
    {
        var t1 = Start.AddHours(1);
        var (t, ok) = Call(Ctx(Seg(100m, t1), Seg(50m, Start.AddHours(9))), 100m);

        Assert.True(ok);
        Assert.Equal(t1, t);
    }

    /// <summary>段序按**有效时点**排，不按载体到达顺序（乱序输入也要取对）。</summary>
    [Fact]
    public void 段乱序输入_仍按有效时点累计()
    {
        var t1 = Start.AddHours(1);
        var t2 = Start.AddHours(6);
        var (t, ok) = Call(Ctx(Seg(60m, t2), Seg(40m, t1)), 100m);

        Assert.True(ok);
        Assert.Equal(t2, t);
    }

    /// <summary>下界晚于段时点 ⇒ 取下界（开工不得早于物料可用，也不得早于已排下界）。</summary>
    [Fact]
    public void 下界晚于段时点_取下界()
    {
        var floor = Start.AddHours(10);
        var (t, ok) = Call(Ctx(Seg(100m, Start.AddHours(1))), 100m, floor);

        Assert.True(ok);
        Assert.Equal(floor, t);
    }

    /// <summary>零量段不得把累计推过必要量（不得用 0 量段冒充齐料）。</summary>
    [Fact]
    public void 零量段不推进累计()
    {
        var (t, ok) = Call(Ctx(Seg(0m, Start.AddHours(1)), Seg(100m, Start.AddHours(8))), 100m);

        Assert.True(ok);
        Assert.Equal(Start.AddHours(8), t);
    }

    /// <summary>
    /// **不混淆数量不足与时点未知**：两种成因都必须判不足，
    /// 但「量足而时间未知」不得因为量足就放行。
    /// </summary>
    [Fact]
    public void 量足但时间未知_不得因量足放行()
    {
        var (_, ok) = Call(Ctx(Seg(1000m, End, "UNRESOLVED", "PI", "PI|1")), 10m);

        Assert.False(ok);
    }

    /// <summary>**不更换 Pegging 来源**：函数只读，不得改写段的 SourceType / SourceKey / TimeBasis / 量。</summary>
    [Fact]
    public void 不更换Pegging来源_段原值不被改写()
    {
        var seg = Seg(100m, Start.AddHours(2), "KNOWN", "INVENTORY", "INV|42");
        var c = Ctx(seg);

        Call(c, 100m);

        Assert.Equal("INVENTORY", seg.SourceType);
        Assert.Equal("INV|42", seg.SourceKey);
        Assert.Equal("KNOWN", seg.TimeBasis);
        Assert.Equal(100m, seg.Quantity);
        Assert.Equal(Start.AddHours(2), seg.AvailableTime);
    }

    /// <summary>
    /// **来源漏（无该 seq 的物料行）—— 记录当前行为，供 0 裁，不擅自改语义。**
    /// <para>现实现：无段 ⇒ 返回 max(计划期起点, 下界) 且 `isSufficient=true`。
    /// 这既可解释为「本需求无物料约束」（合法），也可解释为「来源漏 ⇒ 假齐料」（E1 禁止）。
    /// 二者要补的东西不同，**属口径问题**，本例只钉住现状并在验收表里列为待 0 明确项，
    /// 不在本轮自行改成判不足（那会把合法无物料约束的需求误杀）。</para>
    /// </summary>
    [Fact]
    public void 来源漏_无物料行_现状记录待0明确口径()
    {
        var c = new ConstraintContext();   // MaterialAvailability 无该 seq
        var (t, ok) = Call(c, 100m);

        Assert.True(ok);                   // ← 现状：视为无物料约束
        Assert.Equal(Start, t);
    }

    /// <summary>空段列表与无键同口径（不得因空表抛异常或返回上界）。</summary>
    [Fact]
    public void 空段列表_与无键同口径()
    {
        var c = new ConstraintContext { MaterialAvailability = { [Seq] = new List<MaterialAvailabilitySegment>() } };
        var (t, ok) = Call(c, 100m);

        Assert.True(ok);
        Assert.Equal(Start, t);
    }
}
