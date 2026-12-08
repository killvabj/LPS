using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v2.23 §2.1：检查选中的来源必须原样带到提交点，不得按「已消费总量」FIFO 重推。**
///
/// <para>判别场景（0号位 原反例）：T1 供 60、T2 供 40；B 真实占 T1 20 + T2 20；A 需 40。</para>
/// <list type="bullet">
///   <item>合法预留 = **A 占 T1 40**（T1 即时齐套）；</item>
///   <item>旧提交口径用 `skip=已消费总量 40` 再 FIFO ⇒ 落成 **T1 20 + T2 20**，时点与账本当场分叉；</item>
///   <item>本用例钉住：带出的明细**只有 T1 40**，不含 T2；且明细合计恒等于本子件预留量。</item>
/// </list>
///
/// <para>同时钉住保守方向：逐来源账与总量账对不上时退回前缀口径，绝不据此算早。
/// 纯内存、合成夹具，不连库。</para>
/// </summary>
public sealed class K06ReservationDetailTests
{
    private static readonly DateTime D0 = new(2026, 12, 27, 8, 0, 0);
    private const string Stage = "STAGE1";
    private const string S1 = "LINEAGE:1";
    private const string S2 = "LINEAGE:2";

    /// <summary>B 真实占 T1 20 + T2 20（逐来源账与总量账一致，共 40）。</summary>
    private static ConstraintContext Baseline()
    {
        var constraints = new ConstraintContext();
        foreach (var parent in new[] { "A", "B" })
        {
            constraints.CrossMaterialEdges[(parent, "C")] = new List<ConstraintContext.CrossMaterialEdge>
            {
                new() { ParentKey = parent, ChildKey = "C", RequiredQty = 40m, LagMinutes = 0m }
            };
        }

        constraints.SharedSupplyCommittedByEdge[("B", "C")] = 40m;
        constraints.SharedSupplyConsumedQty["C"] = 40m;
        constraints.SharedSupplyConsumedBySource[("C", S1)] = 20m;
        constraints.SharedSupplyConsumedBySource[("C", S2)] = 20m;
        constraints.SharedSupplyCommittedByParentSource[("B", "C", S1)] = 20m;
        constraints.SharedSupplyCommittedByParentSource[("B", "C", S2)] = 20m;
        return constraints;
    }

    private static bool Run(
        DomainSolveRequest request,
        ConstraintContext constraints,
        List<FinalTaskDraft> tasks,
        out DateTime floor,
        out Dictionary<string, decimal> reservations,
        out List<SupplyReservation> details,
        out IReadOnlyList<string> failures)
        => SharedSupplyLedger.TryComputeEdgeFloors(
            new[] { ("C", 40m, 0m) },
            _ => SharedSupplyLedger.BuildTimelineForDemand(request, tasks, "C"),
            constraints.SharedSupplyConsumedQty,
            out floor,
            out reservations,
            out failures,
            out details,
            businessPrefixByChild: new Dictionary<string, decimal> { ["C"] = 80m },  // B40 + A40
            ownCommittedByChild: new Dictionary<string, decimal> { ["C"] = 0m },
            requestedQtyByChild: new Dictionary<string, decimal> { ["C"] = 40m },
            committedBySource: constraints.SharedSupplyConsumedBySource);

    [Fact]
    public void 检查选中T1_40_明细只含T1_不摊到T2()
    {
        var t1 = D0.AddHours(1);
        var t2 = D0.AddHours(3);
        var request = RequestWithT1T2(t1, t2);
        var constraints = Baseline();

        var ok = Run(request, constraints, new List<FinalTaskDraft>(),
            out var floor, out var reservations, out var details, out var failures);

        Assert.True(ok, string.Join("；", failures));
        Assert.Equal(t1, floor);                    // T1 即时齐套（B 只占 T1 20，余 40）
        Assert.Equal(40m, reservations["C"]);

        // ── 判别点：旧提交口径会摊成 T1 20 + T2 20；正确结果只有 T1 40 ──
        var only = Assert.Single(details);
        Assert.Equal("C", only.ChildKey);
        Assert.Equal(S1, only.SourceId);
        Assert.Equal(40m, only.Qty);
        Assert.DoesNotContain(details, d => d.SourceId == S2);

        // 不变式：明细合计 = 本子件预留量（提交点据此提交，四账才不会分叉）。
        Assert.Equal(reservations["C"], details.Sum(d => d.Qty));
    }

    /// <summary>
    /// 逐来源账与总量账**对不上** ⇒ 必须退回前缀口径（不得用错位的账算早）：
    /// 前缀 80 ⇒ 本边占 [40,80) ⇒ T1 余段 20 + T2 20。这是保守方向，不是「等于 T1」。
    /// </summary>
    [Fact]
    public void 账本对不上_退回前缀口径_明细按其FIFO段()
    {
        var t1 = D0.AddHours(1);
        var t2 = D0.AddHours(3);
        var request = RequestWithT1T2(t1, t2);
        var constraints = Baseline();
        constraints.SharedSupplyConsumedBySource.Remove(("C", S2));   // 20 ≠ 40 ⇒ 错位

        var ok = Run(request, constraints, new List<FinalTaskDraft>(),
            out var floor, out var reservations, out var details, out var failures);

        Assert.True(ok, string.Join("；", failures));
        Assert.Equal(t2, floor);                    // 前缀 80 落在 T2
        Assert.Equal(40m, reservations["C"]);

        var bySource = details.ToDictionary(d => d.SourceId, d => d.Qty, StringComparer.Ordinal);
        Assert.Equal(20m, bySource[S1]);
        Assert.Equal(20m, bySource[S2]);
        Assert.Equal(reservations["C"], details.Sum(d => d.Qty));
    }

    /// <summary>
    /// 0号位 v2.23 §2.2：`sourceCommittedTotal &gt; totalCommitted` 不再自动放行。
    /// 来源账**多于**总账同样说明错位 ⇒ 退回前缀口径（旧实现用 `&gt;=` 会照样进逐来源分支）。
    /// </summary>
    [Fact]
    public void 来源账多于总账_不得据此算早_退回前缀口径()
    {
        var t1 = D0.AddHours(1);
        var t2 = D0.AddHours(3);
        var request = RequestWithT1T2(t1, t2);
        var constraints = Baseline();
        constraints.SharedSupplyConsumedQty["C"] = 20m;   // 总量 20 < 来源合计 40

        var ok = Run(request, constraints, new List<FinalTaskDraft>(),
            out var floor, out _, out var details, out var failures);

        Assert.True(ok, string.Join("；", failures));
        // 退回前缀：prefix = max(80, 20+40=60) = 80 ⇒ T2。
        Assert.Equal(t2, floor);
        Assert.Equal(2, details.Count);
    }

    private static DomainSolveRequest RequestWithT1T2(DateTime t1, DateTime t2)
        => new()
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D0.AddDays(30),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = "C", DemandKey = "C", AllocationSequence = 1, MaterialId = 901,
                    FactoryId = 1, StartStageCode = Stage, NetOutputQty = 100m,
                    PlannedProcessQty = 100m, DemandSequence = 1,
                    RequiredAvailableTime = D0.AddDays(30), QuantityAuthority = QuantityAuthorityValues.None
                },
                new()
                {
                    LogicalDemandKey = "B", DemandKey = "B", AllocationSequence = 3, MaterialId = 903,
                    FactoryId = 1, StartStageCode = Stage, NetOutputQty = 40m,
                    PlannedProcessQty = 40m, DemandSequence = 2,
                    RequiredAvailableTime = D0.AddDays(30), QuantityAuthority = QuantityAuthorityValues.None
                },
                new()
                {
                    LogicalDemandKey = "A", DemandKey = "A", AllocationSequence = 2, MaterialId = 902,
                    FactoryId = 1, StartStageCode = Stage, NetOutputQty = 40m,
                    PlannedProcessQty = 40m, DemandSequence = 3,
                    RequiredAvailableTime = D0.AddDays(30), QuantityAuthority = QuantityAuthorityValues.None
                }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new()
                {
                    AllocationSequence = 1, DemandKey = "C", MaterialId = 901,
                    SupplyType = "INVENTORY", SupplyKey = "T1", Quantity = 60m, AvailableTime = t1
                },
                new()
                {
                    AllocationSequence = 2, DemandKey = "C", MaterialId = 901,
                    SupplyType = "INVENTORY", SupplyKey = "T2", Quantity = 40m, AvailableTime = t2
                }
            }
        };
}
