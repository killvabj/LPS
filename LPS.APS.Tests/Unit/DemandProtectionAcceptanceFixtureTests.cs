using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Enum;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// 需求保护验收夹具（0号位 2026-11-30 §5）：**真实入口组合**——
/// `SortRoundWithProtection`（生产同一函数）→ `TryAtomicAllocation`（生产同一分配原语），
/// 用真实 `AllocationSequence` 验证：
///   · 保护 SO 在未保护 EXPEDITE 之前承接（A60/B100/池140 ⇒ A60、B80）；
///   · 跨 Run 只剩 PI-02 时保护订单仍先承接（无历史锁阻挡）；
///   · STRICT_BINDING 不被抢。
/// 合成供给/需求，不触库、不写库；不复刻排序/分配代码。
/// </summary>
public class DemandProtectionAcceptanceFixtureTests
{
    private const string Mat = "RAW-PROT-001";
    private const int MatId = 9101;
    private const int FacId = 7;
    private const string Fac = "CN";

    private static readonly DemandPriorityExecutor Executor =
        new(NullLogger<DemandPriorityExecutor>.Instance);

    private static PrioritySegmentConfig Segment()
        => new()
        {
            SegmentOrder = 1,
            IsEnabled = true,
            MatchConditions = Array.Empty<MatchCondition>(),
            SortFields = new List<SortField> { new() { FieldName = "DUEDATE", Direction = "ASC" } },
            StableTieBreakFields = new List<string>()
        };

    private static UpstreamDemand Ord(string key, long canonicalId, DateTime due, bool isProtected)
        => new()
        {
            DemandKey = key,
            OrderCanonicalId = canonicalId,
            DueDate = due,
            OrderType = "SALES_ORDER",
            ProtectionStatus = isProtected
                ? DemandProtectionTriggerEvaluator.ProtectedStatus
                : DemandProtectionTriggerEvaluator.UnprotectedStatus
        };

    private static DemandBalance Balance(string key, decimal qty) => new()
    {
        RequiredQty = qty,
        RemainingQty = qty,
        MaterialId = MatId,
        MaterialCode = Mat,
        FactoryId = FacId,
        FactoryCode = Fac,
        DemandType = DemandType.ORDER,
        DemandKey = key,
        BomLevel = 0
    };

    private static PeggingOrchestrator.SupplyPool Pool(
        decimal qty, SupplySourceType type = SupplySourceType.INVENTORY, string refKey = "INV")
    {
        var pool = new PeggingOrchestrator.SupplyPool();
        pool.Add(Mat, MatId, FacId, qty, new DateTime(2026, 11, 1), type, refKey, Fac,
            sort: type == SupplySourceType.PRODUCTION_INSTRUCTION
                ? new PeggingOrchestrator.SupplySortFacts(PiNo: refKey, IssueDate: new DateTime(2026, 11, 1))
                : null);
        return pool;
    }

    [Fact(DisplayName = "A60/B100/池140：保护 SO 先拿 60，未保护 EXPEDITE 再拿 80（真实 AllocationSequence）")]
    public void ProtectedSo_First_ThenExpedite()
    {
        // B 交期更早且被 EXPEDITE 前置 ⇒ 排序器先把 B 排前；保护分区再把 A 整体前置
        var demands = new List<UpstreamDemand>
        {
            Ord("A-PROTECTED", 1, new DateTime(2026, 12, 2), true),
            Ord("B-EXPEDITE", 2, new DateTime(2026, 12, 1), false)
        };
        var sorted = DemandProtectionOrdering.SortRoundWithProtection(
            Executor, demands, new DemandPriorityConfig { Segments = new[] { Segment() } },
            new HashSet<long> { 2 }, round: 1);

        var pool = Pool(140m);
        var entry = pool.GetEntries(Mat, FacId, isPurchased: false, includeInventory: true, includePi: true).Single();
        var voucher = new PeggingResultVoucher();

        var results = new List<(string Key, bool Ok, decimal Qty, long Seq)>();
        foreach (var d in sorted)
        {
            var bal = Balance(d.DemandKey, d.DemandKey.StartsWith("A") ? 60m : 100m);
            var r = PeggingOrchestrator.TryAtomicAllocation(entry, bal, 0, voucher, bal.RemainingQty);
            results.Add((d.DemandKey, r.Success, r.AllocatedQty, r.AllocationSequence));
        }

        Assert.Equal(new[] { "A-PROTECTED", "B-EXPEDITE" }, results.Select(x => x.Key));
        Assert.True(results[0].Ok);
        Assert.Equal(60m, results[0].Qty);
        Assert.Equal(1L, results[0].Seq);
        Assert.True(results[1].Ok);
        Assert.Equal(80m, results[1].Qty);
        Assert.Equal(2L, results[1].Seq);
        Assert.Equal(0m, entry.RemainingQty);   // 60+80=140，供给余量归零（数量守恒）
    }

    [Fact(DisplayName = "跨 Run 供给由 PI-01 变 PI-02：保护订单仍先承接（无历史锁阻挡）")]
    public void CrossRunSupplyChange_StillProtectedFirst()
    {
        var demands = new List<UpstreamDemand>
        {
            Ord("A-PROTECTED", 1, new DateTime(2026, 12, 2), true),
            Ord("B-UNPROTECTED", 2, new DateTime(2026, 12, 1), false)
        };
        var sorted = DemandProtectionOrdering.SortRoundWithProtection(
            Executor, demands, new DemandPriorityConfig { Segments = new[] { Segment() } },
            null, round: 1);
        Assert.Equal("A-PROTECTED", sorted[0].DemandKey);

        var pool = Pool(140m, SupplySourceType.PRODUCTION_INSTRUCTION, "PI-02");
        var entry = pool.GetEntries(Mat, FacId, isPurchased: false, includeInventory: true, includePi: true).Single();
        var voucher = new PeggingResultVoucher();

        var a = PeggingOrchestrator.TryAtomicAllocation(entry, Balance("A-PROTECTED", 60m), 0, voucher, 60m);
        var b = PeggingOrchestrator.TryAtomicAllocation(entry, Balance("B-UNPROTECTED", 100m), 0, voucher, 100m);

        Assert.True(a.Success);
        Assert.Equal(60m, a.AllocatedQty);
        Assert.True(b.Success);
        Assert.Equal(80m, b.AllocatedQty);
    }

    [Fact(DisplayName = "STRICT_BINDING 不可抢：未保护需求被明确拒绝")]
    public void StrictBinding_CannotBeGrabbed()
    {
        var pool = Pool(140m);
        var entry = pool.GetEntries(Mat, FacId, isPurchased: false, includeInventory: true, includePi: true).Single();
        entry.Locks.Add(new PeggingOrchestrator.LockRecord
        {
            LockType = PeggingOrchestrator.LockType.STRICT_BINDING,
            LockedQty = 140m,
            LockedToOrderId = 99,
            LockedToDemandKey = "OTHER-DEMAND",
            LockedAt = new DateTime(2026, 11, 30)
        });

        var voucher = new PeggingResultVoucher();
        var b = PeggingOrchestrator.TryAtomicAllocation(entry, Balance("B-UNPROTECTED", 100m), 0, voucher, 100m);

        Assert.False(b.Success);
        Assert.Contains("Strict", b.FailureReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(DisplayName = "下阶共同零件：子需求按根处理顺序竞争剩余（先者先得，余量正常竞争）")]
    public void ChildDemand_InheritsRootOrder_CompetesNormally()
    {
        // 根顺序：A（保护）在前、B 在后（由 SortRoundWithProtection 保证）
        var roots = new List<UpstreamDemand>
        {
            Ord("A-PROTECTED", 1, new DateTime(2026, 12, 2), true),
            Ord("B-UNPROTECTED", 2, new DateTime(2026, 12, 1), false)
        };
        var rootOrder = DemandProtectionOrdering.SortRoundWithProtection(
            Executor, roots, new DemandPriorityConfig { Segments = new[] { Segment() } },
            null, round: 1);
        Assert.Equal(new[] { "A-PROTECTED", "B-UNPROTECTED" }, rootOrder.Select(d => d.DemandKey));

        // 共同子件池 50：按根顺序产生的两条子需求依次竞争
        var pool = Pool(50m);
        var entry = pool.GetEntries(Mat, FacId, isPurchased: false, includeInventory: true, includePi: true).Single();
        var voucher = new PeggingResultVoucher();

        var childA = PeggingOrchestrator.TryAtomicAllocation(
            entry, Balance("CHILD-A", 60m), 1, voucher, 60m);
        var childB = PeggingOrchestrator.TryAtomicAllocation(
            entry, Balance("CHILD-B", 60m), 1, voucher, 60m);

        Assert.True(childA.Success);
        Assert.Equal(50m, childA.AllocatedQty);
        Assert.False(childB.Success, "共同子件余量已被先处理的子需求取尽");
    }
}
