using System.Collections.Generic;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v2.29 §2.3：先核完整写集，再采纳。**
///
/// <para>原文：「必须先核完整写集……然后**原子提交或恢复**任务、占用、WORK/两侧Setup、
/// PI/Stage、ATS、U及四账；**多边一错整候选撤销，不能有部分账**；
/// 只在可证单批完整同源时允许兼容。」</para>
///
/// <para>本组钉住的是「核」这一步的判据：预留在四账明细里凑不齐/对不上 ⇒ 整份不提交。
/// 生产侧已在**采纳候选之前**调用它（`PhaseTwoInitialScheduler` 落定分支），
/// 因此拒绝时不产生任何写入（任务/占用/份额/时间线/选路都不动）。</para>
///
/// <para>纯内存、不连库。</para>
/// </summary>
public sealed class K06SharedCommitPreAdoptTests
{
    private const string Child = "C1";
    private const string SourceA = "TASK:EB|D1|001";
    private const string SourceB = "TASK:EB|D1|002";

    private static Dictionary<string, decimal> Batch(params (string Child, decimal Qty)[] rows)
    {
        var map = new Dictionary<string, decimal>();
        foreach (var (child, qty) in rows) map[child] = qty;
        return map;
    }

    private static Dictionary<(string ChildKey, string SourceId), decimal> Details(
        params (string Child, string Source, decimal Qty)[] rows)
    {
        var map = new Dictionary<(string ChildKey, string SourceId), decimal>();
        foreach (var (child, source, qty) in rows) map[(child, source)] = qty;
        return map;
    }

    /// <summary>明细与预留合计一致 ⇒ 通过。</summary>
    [Fact]
    public void 明细与预留同源_通过()
    {
        var refusal = PhaseTwoInitialScheduler.ValidateSharedCommitDetailsForTest(
            Batch((Child, 40m)),
            Details((Child, SourceA, 25m), (Child, SourceB, 15m)),
            Batch(), Details(), 1m);

        Assert.Null(refusal);
    }

    /// <summary>逐批预留 40，明细只有 20 ⇒ 拒绝（否则账面提交 40、来源只落 20，四账当场分叉）。</summary>
    [Fact]
    public void 逐批明细不足_拒绝()
    {
        var refusal = PhaseTwoInitialScheduler.ValidateSharedCommitDetailsForTest(
            Batch((Child, 40m)),
            Details((Child, SourceA, 20m)),
            Batch(), Details(), 1m);

        Assert.NotNull(refusal);
        Assert.Contains("逐批共享供给预留与来源明细不同源", refusal, System.StringComparison.Ordinal);
        Assert.Contains("预留 40", refusal, System.StringComparison.Ordinal);
        Assert.Contains("明细合计 20", refusal, System.StringComparison.Ordinal);
    }

    /// <summary>逐批预留 40，明细一笔都没有 ⇒ 拒绝。</summary>
    [Fact]
    public void 逐批明细缺失_拒绝()
    {
        var refusal = PhaseTwoInitialScheduler.ValidateSharedCommitDetailsForTest(
            Batch((Child, 40m)),
            Details(),
            Batch(), Details(), 1m);

        Assert.NotNull(refusal);
        Assert.Contains("明细合计 0", refusal, System.StringComparison.Ordinal);
    }

    /// <summary>回落路径（无逐批明细）：预留 40、明细 30、比例 1 ⇒ 拒绝。</summary>
    [Fact]
    public void 回落路径明细不同源_拒绝()
    {
        var refusal = PhaseTwoInitialScheduler.ValidateSharedCommitDetailsForTest(
            Batch(),
            Details(),
            Batch((Child, 40m)),
            Details((Child, SourceA, 30m)),
            1m);

        Assert.NotNull(refusal);
        Assert.Contains("共享供给预留与来源明细不同源", refusal, System.StringComparison.Ordinal);
    }

    /// <summary>回落路径但比例 = 0（零落定）⇒ 本来就不提交，不校验、不误报。</summary>
    [Fact]
    public void 回落路径零落定_不校验()
    {
        var refusal = PhaseTwoInitialScheduler.ValidateSharedCommitDetailsForTest(
            Batch(),
            Details(),
            Batch((Child, 40m)),
            Details((Child, SourceA, 30m)),
            0m);

        Assert.Null(refusal);
    }

    // ── 单批闸：本批明细自洽才允许落定（直跑分支也覆盖到）────────────────────

    /// <summary>本批预留 40、明细 25+15 ⇒ 允许落定。</summary>
    [Fact]
    public void 单批明细自洽_允许落定()
    {
        var ok = PhaseTwoInitialScheduler.SharedSupplyReservationDetailsConsistentForTest(
            Batch((Child, 40m)),
            Details((Child, SourceA, 25m), (Child, SourceB, 15m)),
            out var refusal);

        Assert.True(ok);
        Assert.Equal(string.Empty, refusal);
    }

    /// <summary>本批预留 40、明细只有 20 ⇒ **本批不落定**（任务/占用/份额一处不写）。</summary>
    [Fact]
    public void 单批明细不足_不允许落定()
    {
        var ok = PhaseTwoInitialScheduler.SharedSupplyReservationDetailsConsistentForTest(
            Batch((Child, 40m)),
            Details((Child, SourceA, 20m)),
            out var refusal);

        Assert.False(ok);
        Assert.Contains("预留 40", refusal, System.StringComparison.Ordinal);
        Assert.Contains("明细合计 20", refusal, System.StringComparison.Ordinal);
    }

    /// <summary>本批预留 40、明细缺失 ⇒ 不允许落定。</summary>
    [Fact]
    public void 单批明细缺失_不允许落定()
    {
        var ok = PhaseTwoInitialScheduler.SharedSupplyReservationDetailsConsistentForTest(
            Batch((Child, 40m)),
            Details(),
            out var refusal);

        Assert.False(ok);
        Assert.Contains("明细合计 0", refusal, System.StringComparison.Ordinal);
    }

    /// <summary>
    /// 同一子件已由**逐批明细**提交过 ⇒ 回落路径跳过它（不重复提交），
    /// 因此即使回落明细对不上也不报 —— 这条是既有语义，钉住防回归。
    /// </summary>
    [Fact]
    public void 已由逐批提交的子件_回落路径不重复校验()
    {
        var refusal = PhaseTwoInitialScheduler.ValidateSharedCommitDetailsForTest(
            Batch((Child, 40m)),
            Details((Child, SourceA, 40m)),          // 逐批同源 ⇒ 通过
            Batch((Child, 40m)),
            Details((Child, SourceB, 10m)),          // 回落明细对不上，但该子件已被逐批提交
            1m);

        Assert.Null(refusal);
    }
}
