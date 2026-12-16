using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Enum;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **T2-02 规划采购占位估算闭环**（0号位 v1.66 唯一明确代码缺口，2026-12-15 授权开工）。
///
/// 缺口：采购缺口分支旧行为只 Add 内存占位＋ShortageQuantity＋return null，占位与当前需求
/// 无分配关联 ⇒ AllocationLineage / BuildMaterialConstraints（均由 voucher.SupplyAllocations 投影）
/// 永远看不到这笔估算供给，1号位 无法用「预计到货时间」推演。
///
/// 修正：占位复用 TryAtomicAllocation 同一原子入口承接给当前需求（ESTIMATED/NOT_COMMITTED
/// 随分配行透传）；估算承接部分不再计 ShortageQuantity（红线①守恒）；PSA 写侧显式排除占位。
///
/// 固定例（v1.66 §1）：合法下阶采购 100、正式供给 0、DefaultLT 20 天 ⇒ 估算缺口 100 带真实
/// DemandKey＋估算可用时间。对照：部分真实采购+缺口／真实 PO 补齐／零缺口／同料多需求。
/// **完全合成、不触库**；NetAndAllocate 等入口 private→internal 沿用既有测试先例。
/// </summary>
public class PlanningPurchasePlaceholderClosureTests
{
    private const string Mat = "RAW-T202-TEST";
    private const int MatId = 990001;
    private const int Fid = 3;
    private const string Fcode = "BJ";
    private static readonly DateTime Cutoff = new(2026, 12, 15, 9, 15, 13);

    private static FrozenStrategySnapshot Snapshot(int ltDays) => new()
    {
        Procurement = new ProcurementBlock
        {
            DefaultPurchaseLt = new List<PurchaseLtRule>
            {
                new() { MaterialId = null, DefaultLtDays = ltDays }   // Warehouse 级默认（MaterialId 空）
            }
        }
    };

    private static PeggingOrchestrator.SupplyPool Pool(int ltDays = 20) =>
        new(Snapshot(ltDays)) { DataCutoffTime = Cutoff };

    private static PeggingOrchestrator.BomSnapshot Bom(bool purchased = true) => new(
        ByParent: Array.Empty<PeggingOrchestrator.BomEdge>().ToLookup(e => e.ParentCode),
        LLCByMaterial: new Dictionary<string, int>(),
        IsPurchasedByMaterial: new Dictionary<string, bool> { [Mat] = purchased },
        EdgeCount: 0,
        MaterialUniverse: new HashSet<string> { Mat },
        ParentsByBomChild: new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyCollection<string>>>(),
        ThresholdsByBomChild: new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyCollection<string>>>());

    private static PeggingOrchestrator.OrderPeggingRow Order(long orderId) => new()
    {
        OrderId = orderId,
        MaterialId = MatId,
        MaterialCode = Mat,
        FactoryId = Fid,
        FactoryCode = Fcode,
        DueDate = Cutoff.AddDays(30),
        DemandQty = 100m
    };

    private static PeggingResultVoucher NewVoucher() => new() { PlanVersionId = 999999 };

    private static PeggingOrchestrator.NetAllocationOutcome? Run(
        PeggingOrchestrator.OrderPeggingRow order, decimal qty,
        PeggingOrchestrator.SupplyPool pool, PeggingResultVoucher voucher,
        PeggingOrchestrator.BomSnapshot? bom = null) =>
        PeggingOrchestrator.NetAndAllocate(
            order, Mat, MatId, Fid, Fcode, qty,
            bomLevel: 1, demandSequence: 1, bom ?? Bom(), pool, voucher,
            consumerLogicalDemandKey: null, consumerMaterialId: 0);

    /// <summary>固定正例：采购 100、正式供给 0、LT 20 天 ⇒ 估算 100 带真实 DemandKey＋估算可用时间进凭证。</summary>
    [Fact]
    public void FixedExample_Purchased100_NoSupply_LT20_EstimateBoundToDemand()
    {
        var pool = Pool();
        var voucher = NewVoucher();

        var outcome = Run(Order(16222943), 100m, pool, voucher);

        outcome.Should().BeNull("采购占位无生产、不下钻（BFS Case B 口径不变）");

        var alloc = voucher.SupplyAllocations.Should().ContainSingle().Subject;
        alloc.DemandKey.Should().Be($"ORDER_16222943_{Mat}_{Fid}", "估算必须挂当前需求的真实 DemandKey");
        alloc.AllocatedQuantity.Should().Be(100m);
        alloc.DemandQuantity.Should().Be(100m);
        alloc.SourceType.Should().Be(SupplySourceType.PLANNING_PURCHASE_PLACEHOLDER);
        alloc.Commitment.Should().Be("NOT_COMMITTED", "估算不是正式承诺");
        alloc.Confidence.Should().Be("ESTIMATED");
        alloc.AvailableAt.Should().Be(Cutoff.AddDays(20), "P0-07：DataCutoff＋冻结 DefaultPurchaseLt");

        voucher.ShortageQuantity.Should().Be(0m, "估算承接部分不再计短缺（否则双重累计破坏红线①守恒）");
        voucher.DemandQuantity.Should().Be(100m);
        voucher.LogicalProductionDemands.Should().BeEmpty("占位不产 LPD/不产 Task");
        PeggingOrchestrator.ValidatePeggingResult(pool, voucher).Should().BeEmpty();

        // 估算供给经物料可用时间入口到达 Solver 输入（数量/时间/承诺属性齐全）
        var slice = PeggingOrchestrator.BuildMaterialConstraints(voucher, Cutoff)
            .Should().ContainSingle().Subject;
        slice.MaterialId.Should().Be(MatId);
        slice.Quantity.Should().Be(100m);
        slice.AvailableTime.Should().Be(Cutoff.AddDays(20));
        slice.SourceType.Should().Be("PLANNING_PURCHASE_PLACEHOLDER");
        slice.Commitment.Should().Be("NOT_COMMITTED");
        slice.Confidence.Should().Be("ESTIMATED");

        // 占位自身被本需求扣净、不产生产
        var entry = pool.GetAllEntries().Single(e => e.SourceType == SupplySourceType.PLANNING_PURCHASE_PLACEHOLDER);
        entry.RemainingQty.Should().Be(0m);
        entry.Allocations.Single().RequiresProduction.Should().BeFalse();
    }

    /// <summary>对照①：部分真实采购 60＋缺口 40 ⇒ 真实 60（COMMITTED）＋估算 40（ESTIMATED），守恒 100。</summary>
    [Fact]
    public void PartialRealPo60_PlusEstimate40_Conservation()
    {
        var pool = Pool();
        pool.Add(Mat, MatId, Fid, 60m, Cutoff.AddDays(5), SupplySourceType.PURCHASE_ORDER,
            "PO-T202-1", Fcode);
        var voucher = NewVoucher();

        Run(Order(1), 100m, pool, voucher);

        voucher.SupplyAllocations.Should().HaveCount(2);
        var real = voucher.SupplyAllocations.Single(a => a.SourceType == SupplySourceType.PURCHASE_ORDER);
        var est = voucher.SupplyAllocations.Single(a => a.SourceType == SupplySourceType.PLANNING_PURCHASE_PLACEHOLDER);
        real.AllocatedQuantity.Should().Be(60m);
        real.Commitment.Should().Be("COMMITTED");
        est.AllocatedQuantity.Should().Be(40m, "估算只补自身剩余缺口");
        est.Commitment.Should().Be("NOT_COMMITTED");
        est.AvailableAt.Should().Be(Cutoff.AddDays(20));
        voucher.ShortageQuantity.Should().Be(0m);
        voucher.DemandQuantity.Should().Be(100m);
        PeggingOrchestrator.ValidatePeggingResult(pool, voucher).Should().BeEmpty();
    }

    /// <summary>对照②：真实 PO 100 补齐 ⇒ 不建占位。</summary>
    [Fact]
    public void RealPoCovers_NoPlaceholderCreated()
    {
        var pool = Pool();
        pool.Add(Mat, MatId, Fid, 100m, Cutoff.AddDays(5), SupplySourceType.PURCHASE_ORDER,
            "PO-T202-2", Fcode);
        var voucher = NewVoucher();

        Run(Order(2), 100m, pool, voucher);

        voucher.SupplyAllocations.Should().ContainSingle()
            .Which.SourceType.Should().Be(SupplySourceType.PURCHASE_ORDER);
        pool.GetAllEntries().Should().NotContain(e => e.SourceType == SupplySourceType.PLANNING_PURCHASE_PLACEHOLDER);
        voucher.ShortageQuantity.Should().Be(0m);
    }

    /// <summary>对照③：零缺口（库存全覆盖）⇒ 不建占位。</summary>
    [Fact]
    public void InventoryCovers_ZeroShortage_NoPlaceholder()
    {
        var pool = Pool();
        pool.Add(Mat, MatId, Fid, 100m, Cutoff, SupplySourceType.INVENTORY,
            "INV-T202-1", Fcode);
        var voucher = NewVoucher();

        Run(Order(3), 100m, pool, voucher);

        voucher.SupplyAllocations.Should().ContainSingle()
            .Which.SourceType.Should().Be(SupplySourceType.INVENTORY);
        pool.GetAllEntries().Should().NotContain(e => e.SourceType == SupplySourceType.PLANNING_PURCHASE_PLACEHOLDER);
        voucher.ShortageQuantity.Should().Be(0m);
    }

    /// <summary>同料多需求：各按自身缺口闭合，首单占位不被后单消费、不重复计量。</summary>
    [Fact]
    public void TwoDemandsSameMaterial_EachOwnEstimate_NoCrossUse()
    {
        var pool = Pool();
        var voucher = NewVoucher();

        Run(Order(10), 100m, pool, voucher);
        Run(Order(20), 50m, pool, voucher);

        var placeholders = voucher.SupplyAllocations
            .Where(a => a.SourceType == SupplySourceType.PLANNING_PURCHASE_PLACEHOLDER).ToList();
        placeholders.Should().HaveCount(2);
        placeholders.Single(a => a.DemandKey == $"ORDER_10_{Mat}_{Fid}").AllocatedQuantity.Should().Be(100m);
        placeholders.Single(a => a.DemandKey == $"ORDER_20_{Mat}_{Fid}").AllocatedQuantity.Should().Be(50m);
        voucher.DemandQuantity.Should().Be(150m);
        voucher.ShortageQuantity.Should().Be(0m);
        PeggingOrchestrator.ValidatePeggingResult(pool, voucher).Should().BeEmpty();

        var entries = pool.GetAllEntries()
            .Where(e => e.SourceType == SupplySourceType.PLANNING_PURCHASE_PLACEHOLDER).ToList();
        entries.Should().HaveCount(2, "每单自建占位，不共享首单占位");
        entries.Should().OnlyContain(e => e.RemainingQty == 0m);
    }

    /// <summary>PSA 写侧分流：两类虚拟供给不落正式供给事实；真实供给类型不受影响。</summary>
    [Theory]
    [InlineData(SupplySourceType.NEW_REQUIREMENT, true)]
    [InlineData(SupplySourceType.PLANNING_PURCHASE_PLACEHOLDER, true)]
    [InlineData(SupplySourceType.INVENTORY, false)]
    [InlineData(SupplySourceType.PIPELINE, false)]
    [InlineData(SupplySourceType.PURCHASE_ORDER, false)]
    [InlineData(SupplySourceType.WIP, false)]
    [InlineData(SupplySourceType.INTER_FACTORY_ORDER, false)]
    public void PsaWriteSide_VirtualSupplyExcluded(SupplySourceType type, bool excluded)
    {
        PeggingOrchestrator.IsVirtualNonPersistableSupply(type).Should().Be(excluded);
    }
}