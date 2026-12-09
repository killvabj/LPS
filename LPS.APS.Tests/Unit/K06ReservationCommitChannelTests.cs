using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v2.24 §2.1-2：检查与提交必须是同一份明细。**
///
/// <para>旧实现（P4 提交点）在两种错账下都「留痕后继续」：</para>
/// <list type="bullet">
///   <item>拿不到逐来源明细 ⇒ 按 `已消费总量` FIFO 重推来源，并把总量记成 `reservation.Value`；</item>
///   <item>明细合计 ≠ 预留 ⇒ 只提交明细部分（总量记 sliceSum）。</item>
/// </list>
/// <para>两者都等于**默认接受一份不同源的账**：检查时选中 S1、提交却落到 S2，
/// 四账当场分叉且下游 P5 无从察觉。0号位 判：**拒绝提交**，不许 warning 后继续。</para>
///
/// <para>纯内存，不连库、不跑求解器。</para>
/// </summary>
public sealed class K06ReservationCommitChannelTests
{
    private const string Child = "C";
    private const string Parent = "A";

    private static InitialScheduleResult EmptyResult() => new()
    {
        ScheduledTasks = new List<FinalTaskDraft>()
    };

    private static ConstraintContext LedgerWithExistingConsumption()
    {
        // 已有别的父件占了 10：用来证明「拒绝时不写」而不是「清零」。
        var constraints = new ConstraintContext();
        constraints.SharedSupplyConsumedQty[Child] = 10m;
        constraints.SharedSupplyConsumedBySource[(Child, "LINEAGE:9")] = 10m;
        constraints.SharedSupplyCommittedByEdge[("B", Child)] = 10m;
        return constraints;
    }

    private static (decimal Total, int SourceRows, int EdgeRows, int ParentRows) Snapshot(ConstraintContext c)
        => (
            c.SharedSupplyConsumedQty.GetValueOrDefault(Child),
            c.SharedSupplyConsumedBySource.Count(kv => kv.Key.ChildKey == Child),
            c.SharedSupplyCommittedByEdge.Count(kv => kv.Key.Child == Child),
            c.SharedSupplyCommittedByParentSource.Count(kv => kv.Key.Child == Child));

    /// <summary>
    /// 明细缺失 ⇒ 返回 false（v2.29 §2.3：整单元拒绝，不是「留痕后跳过」），四账一笔都不写。
    /// </summary>
    [Fact]
    public void 明细缺失_必须整单元拒绝_四账不动()
    {
        var constraints = LedgerWithExistingConsumption();
        var before = Snapshot(constraints);

        var ok = PhaseFourLocalRepair.CommitSharedSupplyReservationsForTest(
            new DomainSolveRequest(), EmptyResult(), new List<FinalTaskDraft>(), constraints, Parent,
            new Dictionary<string, decimal> { [Child] = 40m },
            reservationDetails: null,
            out var failure);

        Assert.False(ok);
        Assert.Contains("缺少逐来源明细", failure);
        Assert.Equal(before, Snapshot(constraints));
    }

    /// <summary>明细合计 ≠ 预留 ⇒ 同样整单元拒绝（旧实现会只提交明细部分）。</summary>
    [Fact]
    public void 明细合计不符_必须整单元拒绝_四账不动()
    {
        var constraints = LedgerWithExistingConsumption();
        var before = Snapshot(constraints);

        var ok = PhaseFourLocalRepair.CommitSharedSupplyReservationsForTest(
            new DomainSolveRequest(), EmptyResult(), new List<FinalTaskDraft>(), constraints, Parent,
            new Dictionary<string, decimal> { [Child] = 40m },
            new Dictionary<(string ChildKey, string SourceId), decimal>
            {
                [(Child, "LINEAGE:1")] = 30m   // 30 ≠ 40
            },
            out var failure);

        Assert.False(ok);
        Assert.Contains("≠ 汇总预留", failure);
        Assert.Equal(before, Snapshot(constraints));
    }

    /// <summary>明细齐、合计相符 ⇒ 按明细逐条提交，四账同点写。</summary>
    [Fact]
    public void 明细相符_按明细提交且四账同源()
    {
        var constraints = LedgerWithExistingConsumption();

        var ok = PhaseFourLocalRepair.CommitSharedSupplyReservationsForTest(
            new DomainSolveRequest(), EmptyResult(), new List<FinalTaskDraft>(), constraints, Parent,
            new Dictionary<string, decimal> { [Child] = 40m },
            new Dictionary<(string ChildKey, string SourceId), decimal>
            {
                [(Child, "LINEAGE:1")] = 25m,
                [(Child, "TASK:SB1")] = 15m
            },
            out _);

        Assert.True(ok);

        Assert.Equal(50m, constraints.SharedSupplyConsumedQty[Child]);          // 10 既有 + 40 本次
        Assert.Equal(25m, constraints.SharedSupplyConsumedBySource[(Child, "LINEAGE:1")]);
        Assert.Equal(15m, constraints.SharedSupplyConsumedBySource[(Child, "TASK:SB1")]);
        Assert.Equal(40m, constraints.SharedSupplyCommittedByEdge[(Parent, Child)]);
        Assert.Equal(25m, constraints.SharedSupplyCommittedByParentSource[(Parent, Child, "LINEAGE:1")]);
        Assert.Equal(15m, constraints.SharedSupplyCommittedByParentSource[(Parent, Child, "TASK:SB1")]);
        Assert.DoesNotContain(constraints.TraceNotes,
            n => n.ReasonCode == "K06_RESERVATION_DETAIL_MISMATCH");
    }
}
