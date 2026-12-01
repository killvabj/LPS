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
/// **排序稀缺供给隔离夹具**（0号位 2026-11-29 §十 授权；PM 五点的 ①/⑤ ＋ ④ 分类）。
///
/// 与 <c>DemandPriorityConfigAbProbe</c> 的分工：探针跑真实 PV（口径受数据影响，实测复现不出竞争），
/// 本夹具**完全合成**——自建供给池、自定需求顺序，验证：
///   · 稀缺时按到达顺序承接、后到者无份（不超量）；
///   · 交换顺序结果对调；
///   · 同一输入两趟结果一致（CF-T18）；
///   · 供给选择顺序：库存先于 PI、PI 按可用时间升序；
///   · 竞争轮次分类：孤儿 MTS（P 行 ∧ 非成品）⇒ 第 3 轮，成品顶层/普通 SO ⇒ 第 1 轮。
///
/// **不触库、不写库、不改生产 RuleSet/供给数据。**
/// 依赖：`PeggingOrchestrator` 的分配原语（`SupplyPool`/`TryAtomicAllocation`/`ClassifyCompetitionRound`）
/// 于 2026-11-29 由 private 改 internal，供本程序集（`InternalsVisibleTo`）直接调用。
/// </summary>
public class ScarcityCompetitionFixtureTests
{
    private const string Mat = "RAW-TEST-001";
    private const int MatId = 9001;
    private const int FacId = 7;
    private const string Fac = "CN";

    private static PeggingOrchestrator.SupplyPool PoolWith(decimal qty,
        SupplySourceType type = SupplySourceType.INVENTORY,
        DateTime? availableAt = null, string? refKey = null)
    {
        var pool = new PeggingOrchestrator.SupplyPool();
        pool.Add(Mat, MatId, FacId, qty, availableAt ?? new DateTime(2026, 11, 1),
            type, refKey ?? "SRC", Fac);
        return pool;
    }

    private static DemandBalance Demand(string key, decimal qty) => new()
    {
        RequiredQty = qty,
        RemainingQty = qty,
        MaterialId = MatId,
        MaterialCode = Mat,
        FactoryId = FacId,
        FactoryCode = Fac,
        DemandType = DemandType.ORDER,
        DemandKey = key,
        BomLevel = 1
    };

    private static (bool FirstOk, decimal FirstQty, bool SecondOk, decimal SecondQty)
        AllocateInOrder(params DemandBalance[] demands)
    {
        var pool = PoolWith(5m);
        var entry = pool.GetEntries(Mat, FacId, isPurchased: false, includeInventory: true, includePi: true).Single();
        var voucher = new PeggingResultVoucher();
        var results = new List<(bool Ok, decimal Qty)>();
        foreach (var d in demands)
        {
            var r = PeggingOrchestrator.TryAtomicAllocation(entry, d, 1, voucher, d.RemainingQty);
            results.Add((r.Success, r.AllocatedQty));
        }
        return (results[0].Ok, results[0].Qty, results[1].Ok, results[1].Qty);
    }

    [Fact]
    public void 稀缺供给_先到先得_后到者无份()
    {
        var r = AllocateInOrder(Demand("D1", 8m), Demand("D2", 8m));

        r.FirstOk.Should().BeTrue();
        r.FirstQty.Should().Be(5m, "池只有 5 件，先到者按 min(供给,需求) 取 5");
        r.SecondOk.Should().BeFalse("供给已被取尽，后者不得再分");
    }

    [Fact]
    public void 稀缺供给_交换顺序_结果对调()
    {
        var r = AllocateInOrder(Demand("D2", 8m), Demand("D1", 8m));

        r.FirstOk.Should().BeTrue();
        r.FirstQty.Should().Be(5m, "谁先到谁拿满剩余供给");
        r.SecondOk.Should().BeFalse("后者仍然无份 —— 结果由顺序决定，不是由需求身份决定");
    }

    [Fact]
    public void 同输入两趟_分配结果逐项一致()
    {
        var first = AllocateInOrder(Demand("D1", 8m), Demand("D2", 8m));
        var second = AllocateInOrder(Demand("D1", 8m), Demand("D2", 8m));

        second.Should().Be(first, "同输入连续两趟必须一致（CF-T18）");
    }

    [Fact]
    public void 供给选择_库存先于PI_PI按签发日升序()
    {
        var pool = new PeggingOrchestrator.SupplyPool();
        pool.Add(Mat, MatId, FacId, 2m, new DateTime(2026, 11, 5), SupplySourceType.PRODUCTION_INSTRUCTION,
            "PI-LATE", Fac, sort: new PeggingOrchestrator.SupplySortFacts(PiNo: "PI-LATE", IssueDate: new DateTime(2026, 11, 5)));
        pool.Add(Mat, MatId, FacId, 4m, new DateTime(2026, 11, 3), SupplySourceType.PRODUCTION_INSTRUCTION,
            "PI-EARLY", Fac, sort: new PeggingOrchestrator.SupplySortFacts(PiNo: "PI-EARLY", IssueDate: new DateTime(2026, 11, 3)));
        pool.Add(Mat, MatId, FacId, 3m, new DateTime(2026, 11, 9), SupplySourceType.INVENTORY, "INV", Fac);

        var entries = pool.GetEntries(Mat, FacId, isPurchased: false, includeInventory: true, includePi: true);

        entries.Should().NotBeEmpty();
        entries[0].SourceType.Should().Be(SupplySourceType.INVENTORY, "库存先于 PI 参与承接");
        var pi = entries.Where(e => e.SourceType == SupplySourceType.PRODUCTION_INSTRUCTION).ToList();
        pi.Should().HaveCount(2);
        pi.Select(e => e.IssueDate).Should().BeInAscendingOrder("多 PI 供给按签发日升序（默认 IssueDateAsc）");
    }

    [Fact]
    public void 轮次分类_孤儿MTS为第3轮_成品顶层与普通SO为第1轮()
    {
        PeggingOrchestrator.ClassifyCompetitionRound("P123", "RAW-X").Should().Be(3, "P 行 ∧ 非成品 = 孤儿 MTS");
        PeggingOrchestrator.ClassifyCompetitionRound("P123", "FINAL_FG-A").Should().Be(1, "P 行 ∧ 成品 = 顶层 MTS");
        PeggingOrchestrator.ClassifyCompetitionRound("O456", "RAW-X").Should().Be(1, "普通销售订单 = 第 1 轮");
    }
}
