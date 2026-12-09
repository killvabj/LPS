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
    /// **0号位 v2.24 §2.1-3（2026-12-08 改判）**：逐来源账与总量账对不上 ⇒ **明确拒绝**，
    /// 不再退回前缀口径继续分配。
    ///
    /// <para>改前本用例断言 `ok == true` 且「按前缀 FIFO 摊成 T1 20 + T2 20」——
    /// 0号位 原文：这等于「用错位的账算出可执行预留」，提交时必然与四账分叉，
    /// 属于「证明错误账本被继续使用」，必须改为拒绝。</para>
    /// </summary>
    [Fact]
    public void 账本对不上_必须明确拒绝_不得退回前缀()
    {
        var t1 = D0.AddHours(1);
        var t2 = D0.AddHours(3);
        var request = RequestWithT1T2(t1, t2);
        var constraints = Baseline();
        constraints.SharedSupplyConsumedBySource.Remove(("C", S2));   // 20 ≠ 40 ⇒ 错位

        var ok = Run(request, constraints, new List<FinalTaskDraft>(),
            out _, out var reservations, out var details, out var failures);

        Assert.False(ok, "账本对不上仍被放行 —— 等于承认一份不存在的来源消费");
        Assert.Contains(failures, f => f.Contains("K06_RESERVATION_DETAIL_MISMATCH", StringComparison.Ordinal));
        // 拒绝 ⇒ 不产生任何预留/明细，调用方据此走局部未闭合。
        Assert.Empty(reservations);
        Assert.Empty(details);
    }

    /// <summary>
    /// 来源账**多于**总账同样说明错位 ⇒ 同样必须明确拒绝（旧实现退回前缀后照样分配）。
    /// </summary>
    [Fact]
    public void 来源账多于总账_必须明确拒绝()
    {
        var t1 = D0.AddHours(1);
        var t2 = D0.AddHours(3);
        var request = RequestWithT1T2(t1, t2);
        var constraints = Baseline();
        constraints.SharedSupplyConsumedQty["C"] = 20m;   // 总量 20 < 来源合计 40

        var ok = Run(request, constraints, new List<FinalTaskDraft>(),
            out _, out _, out var details, out var failures);

        Assert.False(ok);
        Assert.Contains(failures, f => f.Contains("K06_RESERVATION_DETAIL_MISMATCH", StringComparison.Ordinal));
        Assert.Empty(details);
    }

    /// <summary>
    /// **总量为 0、来源账却有正量** —— 旧写法 `totalCommitted &lt;= 0m` 直接放行进逐来源分支。
    /// 0号位 v2.24 §2.1-3 明确点名：这也是账本错位，必须拒绝。
    /// </summary>
    [Fact]
    public void 总量为零但来源账有正量_必须明确拒绝()
    {
        var t1 = D0.AddHours(1);
        var t2 = D0.AddHours(3);
        var request = RequestWithT1T2(t1, t2);
        var constraints = Baseline();
        constraints.SharedSupplyConsumedQty.Remove("C");   // 总量 0，来源仍 20+20

        var ok = Run(request, constraints, new List<FinalTaskDraft>(),
            out _, out _, out var details, out var failures);

        Assert.False(ok);
        Assert.Contains(failures, f => f.Contains("K06_RESERVATION_DETAIL_MISMATCH", StringComparison.Ordinal));
        Assert.Empty(details);
    }

    /// <summary>
    /// **0号位 v2.24 §2.1-1**：多批需求，第二批必须看得见**第一批的逐来源份额**。
    ///
    /// <para>现场判据（0号位 原反例）：只把先落批的**总量**叠进 consumedView、不叠**逐来源**，
    /// 就会「总量含先批、来源账不含」⇒ 逐来源分支必然对不上 ⇒ 第二批起被迫回落旧前缀，
    /// 拿错位的账算时点。本用例钉住：传了逐来源覆盖层 ⇒ 正常按真实来源算；
    /// 不传 ⇒ 明确拒绝（绝不静默回落前缀）。</para>
    /// </summary>
    [Fact]
    public void 第二批必须看见第一批的逐来源份额()
    {
        var t1 = D0.AddHours(1);
        var t2 = D0.AddHours(3);
        var request = RequestWithT1T2(t1, t2);

        (bool Ok, DateTime Floor, Dictionary<(string ChildKey, string SourceId), decimal> Details, string Fail)
            RunSecondBatch(bool passSourceOverlay)
        {
            var constraints = Baseline();   // B 已占 T1 20 + T2 20（四账齐全）
            var pending = new Dictionary<string, decimal>(StringComparer.Ordinal);
            var reported = new HashSet<string>(StringComparer.Ordinal);
            var floor = D0;

            var status = PhaseTwoInitialScheduler.TryApplySharedSupplyFloor(
                request,
                new List<FinalTaskDraft>(),
                "A",
                constraints,
                pending,
                reported,
                ref floor,
                out var details,
                attemptQty: 30m,              // 本批 30（父净量 60 ⇒ 线性折算 20）
                parentNetOutputQty: 60m,
                extraConsumedByChild: new Dictionary<string, decimal> { ["C"] = 30m },
                extraConsumedBySource: passSourceOverlay
                    ? new Dictionary<(string ChildKey, string SourceId), decimal> { [("C", S1)] = 30m }
                    : null);

            return (status == PhaseTwoInitialScheduler.SharedSupplyFloorStatus.Ok,
                    floor, details, status.ToString());
        }

        // ① 带逐来源覆盖层 ⇒ 账本自洽，按真实来源取 T1。
        var withOverlay = RunSecondBatch(passSourceOverlay: true);
        Assert.True(withOverlay.Ok, withOverlay.Fail);
        Assert.Equal(t1, withOverlay.Floor);

        // ② 只叠总量、不叠逐来源 ⇒ 账本对不上，必须明确拒绝，绝不回落旧前缀。
        var withoutOverlay = RunSecondBatch(passSourceOverlay: false);
        Assert.False(withoutOverlay.Ok, "总量含先批、来源账不含，却仍被放行 —— 第二批会拿错位的账算时点");
    }

    /// <summary>
    /// **0号位 v2.24 §2.1-3**：只核「合计相等」不够 —— 负值、已失效来源、超容量
    /// 都能让合计碰巧对上。三个反例逐个钉住「必须明确拒绝」。
    /// </summary>
    [Theory]
    [InlineData("negative")]
    [InlineData("not-live")]
    [InlineData("over-capacity")]
    public void 账本非负与来源存在与容量_必须核(string defect)
    {
        var t1 = D0.AddHours(1);
        var t2 = D0.AddHours(3);
        var request = RequestWithT1T2(t1, t2);
        var constraints = Baseline();
        // 先保证「合计相等」，再让某一维出错 —— 证明不是靠合计碰上的。
        constraints.SharedSupplyConsumedBySource.Clear();
        switch (defect)
        {
            case "negative":
                // 合计 40 对得上，但含一条负值来源。
                constraints.SharedSupplyConsumedBySource[("C", S1)] = 20m;
                constraints.SharedSupplyConsumedBySource[("C", S2)] = 25m;
                constraints.SharedSupplyConsumedBySource[("C", "LINEAGE:9")] = -5m;
                break;

            case "not-live":
                // 合计 40 对得上，但 LINEAGE:404 不在当前供给时间线上（来源已失效）。
                constraints.SharedSupplyConsumedBySource[("C", S1)] = 20m;
                constraints.SharedSupplyConsumedBySource[("C", "LINEAGE:404")] = 20m;
                break;

            default:
                // S1 事件只供 60，账上却记了 80 ⇒ 超容量（合计 80 仍自洽）。
                constraints.SharedSupplyConsumedBySource[("C", S1)] = 80m;
                constraints.SharedSupplyConsumedQty["C"] = 80m;
                break;
        }

        var ok = Run(request, constraints, new List<FinalTaskDraft>(),
            out _, out _, out var details, out var failures);

        Assert.False(ok, $"账本缺陷（{defect}）未被发现");
        Assert.Empty(details);

        // 超容量这一档可能先被「总量守恒闸」拦下（总提交 + 本次请求 > 可证明供给），
        //   那也是**拒绝**，符合要求；这里只钉「必须拒绝」，不钉具体是哪一道闸先响。
        if (defect == "over-capacity")
        {
            Assert.Contains(failures, f => f.Contains("K06_SHARED_SUPPLY_UNREACHED", StringComparison.Ordinal)
                                           || f.Contains("K06_RESERVATION_DETAIL_MISMATCH", StringComparison.Ordinal));
        }
        else
        {
            Assert.Contains(failures, f => f.Contains("K06_RESERVATION_DETAIL_MISMATCH", StringComparison.Ordinal));
        }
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
