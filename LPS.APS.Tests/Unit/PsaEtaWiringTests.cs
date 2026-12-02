using System;
using System.Linq;
using FluentAssertions;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Enum;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **PSA.`ETA` 接线**（2026-12-02，5号位 核实「列在表上、从没接线，全表 0/4,058,382」）。
///
/// <para>钉住三件事：</para>
/// <list type="number">
/// <item>采购在途（PIPELINE）分配行必须带**原预计到达**；</item>
/// <item>库存／在制等**无到货语义**的供给必须留 null（不拿可用时间顶替）；</item>
/// <item>`ETA` 与 `KnownAvailableTime`(AvailableAt) **不是同一个值**——前者未加 Offset、未重估。</item>
/// </list>
///
/// <para>为什么必须单独钉：这一列判错不会编译报错，只会让 4号位 页面永远显示「未提供」，
/// 或反过来把归一后的可用时点当成供应商承诺的到货时间（两者在逾期重估时能差好几天）。</para>
/// </summary>
public class PsaEtaWiringTests
{
    private const string Mat = "RAW-ETA-001";
    private const int MatId = 9101;
    private const int FacId = 7;
    private const string Fac = "CN";

    private static readonly DateTime ErpEta = new(2026, 12, 10, 8, 0, 0);
    private static readonly DateTime AvailableAt = new(2026, 12, 12, 8, 0, 0);   // ETA + 2 天（Offset/重估后的口径）

    private static (PeggingOrchestrator.SupplyPool Pool, PeggingResultVoucher Voucher) Allocate(
        SupplySourceType type, DateTime? rawEta, DateTime? availableAt = null)
    {
        var pool = new PeggingOrchestrator.SupplyPool();
        pool.Add(Mat, MatId, FacId, 10m, availableAt ?? AvailableAt, type, "PO123", Fac,
                 rawEta: rawEta);

        // WIP 属 PI 类，只有在 `isPurchased=false` 且 `includePi=true` 时才会被 `GetEntries` 选中；
        //   采购/库存走 `isPurchased=true`。夹具按供给类型给对应取数口径，避免「取不到 = 断言假通过」。
        var isPurchased = type is SupplySourceType.PIPELINE or SupplySourceType.INVENTORY;
        var entry = pool.GetEntries(Mat, FacId, isPurchased, includeInventory: true, includePi: true).Single();
        var voucher = new PeggingResultVoucher();
        var demand = new DemandBalance
        {
            RequiredQty = 5m, RemainingQty = 5m, MaterialId = MatId, MaterialCode = Mat,
            FactoryId = FacId, FactoryCode = Fac, DemandType = DemandType.ORDER,
            DemandKey = "D1", BomLevel = 1
        };

        var r = PeggingOrchestrator.TryAtomicAllocation(entry, demand, 1, voucher, 5m);
        r.Success.Should().BeTrue("夹具前提：该分配应当成功");
        return (pool, voucher);
    }

    [Fact]
    public void 采购在途_分配行带原ETA且与可用时间不同()
    {
        var (_, voucher) = Allocate(SupplySourceType.PIPELINE, rawEta: ErpEta);

        var item = voucher.SupplyAllocations.Single();
        item.Eta.Should().Be(ErpEta, "PSA.ETA 记的是原预计到达，不是归一后的可用时点");
        item.AvailableAt.Should().Be(AvailableAt, "可用时间仍走原口径（ETA＋Offset／重估）");
        item.Eta.Should().NotBe(item.AvailableAt, "两者一旦相同，说明又把 AvailableAt 当成 ETA 抄了一遍");
    }

    [Fact]
    public void 库存供给_无到货语义_ETA留空()
    {
        var (_, voucher) = Allocate(SupplySourceType.INVENTORY, rawEta: null);

        var item = voucher.SupplyAllocations.Single();
        item.Eta.Should().BeNull("库存没有「预计到达」，不得拿可用时间顶替");
        item.AvailableAt.Should().NotBeNull("可用时间照常有值");
    }

    [Fact]
    public void 在制供给_无到货语义_ETA留空()
    {
        var (_, voucher) = Allocate(SupplySourceType.WIP, rawEta: null);

        voucher.SupplyAllocations.Single().Eta.Should().BeNull("在制没有到货时间，只有预计完成时间");
    }

    [Fact]
    public void 未传原ETA_不因可用时间存在而推导()
    {
        // 这条是「不知道就不造数」的钉子：AvailableAt 有值 ≠ 可以倒推出 ETA。
        var (_, voucher) = Allocate(SupplySourceType.PIPELINE, rawEta: null);

        voucher.SupplyAllocations.Single().Eta.Should().BeNull(
            "上游没给原 ETA 时，不得由 AvailableAt 反推一个「看起来像」的到货时间");
    }
}
