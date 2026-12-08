using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **A34 `BindingRefs` 的边级父 LPD 与真实父边必要量**（PM 联合裁决 §55.4／§55.5；G4 S-008）。
///
/// <para>四个必须钉住的点：</para>
/// <list type="bullet">
///   <item>Qty 取**重写前**的父边必要量，不取 `RequiredQty`（承接份额）、不回退需求净量；</item>
///   <item>**保留多合法关联**：父需求被分桶切成 `/WO:…`、`#S{n}`、`/FREE` 多片时，链接里的源键要展开成
///     当前全部切片键（不取首条、不抹成 null）；</item>
///   <item>同一（父件码, 子需求键）有**多条来源链接**时无法逐边归属 ⇒ Qty 为 null（不猜）；</item>
///   <item>父件物料码取自 `MaterialRequirementLink.ConsumerMaterialId`，不依赖父 LPD 是否还在。</item>
/// </list>
/// </summary>
public class BindingEdgeMetaTests
{
    private static MaterialRequirementLink Link(int consumerMaterialId, string consumerLpd, string childDemandKey, decimal qty)
        => new()
        {
            ConsumerMaterialId = consumerMaterialId,
            ConsumerLogicalDemandKey = consumerLpd,
            ChildDemandKey = childDemandKey,
            RequiredQty = qty
        };

    private static DemandStageChainBinding Binding(
        string childLpd, string bindingKey, string? parentCode, string? parentDemandKey = null)
        => new()
        {
            LogicalDemandKey = childLpd,
            BindingKey = bindingKey,
            ParentMaterialCode = parentCode,
            ParentDemandKey = parentDemandKey
        };

    private static LogicalProductionDemand Demand(string lpd, int materialId, string demandKey)
        => new()
        {
            LogicalDemandKey = lpd,
            MaterialId = materialId,
            DemandKey = demandKey,
            NetOutputQty = 1m
        };

    private static IReadOnlyDictionary<int, string> Codes() => new Dictionary<int, string>
    {
        [100] = "X", [200] = "A", [201] = "B"
    };

    private static IReadOnlyDictionary<string, string> ChildDemandKeys() => new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["X_LPD"] = "ORDER_1_X_2"
    };

    // ── ① 源键解析 ─────────────────────────────────────────────────────────
    [Theory(DisplayName = "切片键 → 源键")]
    [InlineData("999692_100/WO:17270056103021", "999692_100")]
    [InlineData("999692_100/WO:17270056103021#S2", "999692_100")]
    [InlineData("999692_100/FREE", "999692_100")]
    [InlineData("999692_100", "999692_100")]
    public void SourceKey(string key, string expected)
        => PeggingOrchestrator.SourceDemandKeyOf(key).Should().Be(expected);

    // ── ② 源键 → 当前全部键 ────────────────────────────────────────────────
    [Fact(DisplayName = "父需求被切两片：源键映射到两条切片")]
    public void CurrentKeys_TwoSlices()
    {
        var map = PeggingOrchestrator.BuildCurrentKeysBySource(new[]
        {
            Demand("P_1/WO:9001#S1", 200, "ORDER_1_A_2"),
            Demand("P_1/WO:9001#S2", 200, "ORDER_1_A_2")
        });

        map["P_1"].Should().BeEquivalentTo(new[] { "P_1/WO:9001#S1", "P_1/WO:9001#S2" });
    }

    // ── ③ A-X / B-X：不同父件各自一条 ──────────────────────────────────────
    [Fact(DisplayName = "A-X60/B-X40：两条边各自的父LPD与数量")]
    public void TwoParents_SeparateEdges()
    {
        var links = new[]
        {
            Link(200, "LPD_A", "ORDER_1_X_2", 60m),
            Link(201, "LPD_B", "ORDER_1_X_2", 40m)
        };
        var snap = new Dictionary<(string, string), decimal?>
        {
            [("LPD_A", "ORDER_1_X_2")] = 60m,
            [("LPD_B", "ORDER_1_X_2")] = 40m
        };
        var current = PeggingOrchestrator.BuildCurrentKeysBySource(new[] { Demand("X_LPD", 100, "ORDER_1_X_2") });

        var meta = PeggingOrchestrator.BuildBindingEdgeMeta(
            new[] { Binding("X_LPD", "EDGE|B1|A|11", "A"), Binding("X_LPD", "EDGE|B1|B|11", "B") },
            links, snap, Codes(), ChildDemandKeys(), current);

        var ka = DemandStageTimingProjector.BindingMetaKey("X_LPD", "EDGE|B1|A|11");
        var kb = DemandStageTimingProjector.BindingMetaKey("X_LPD", "EDGE|B1|B|11");
        meta.ConsumerLpdsByBinding[ka].Should().Equal("LPD_A");
        meta.EdgeQtyByBinding[ka].Should().Be(60m);
        meta.ConsumerLpdsByBinding[kb].Should().Equal("LPD_B");
        meta.EdgeQtyByBinding[kb].Should().Be(40m);
    }

    // ── ④ 父需求被切片：保留多关联，Qty 仍为源级一条 ───────────────────────
    [Fact(DisplayName = "父需求切两片：关联保留两条，Qty 仍只一条（源级）")]
    public void SlicedParent_KeepsAllAssociations()
    {
        var links = new[] { Link(200, "P_1", "ORDER_1_X_2", 60m) };   // 链接持**源键**
        var snap = new Dictionary<(string, string), decimal?> { [("P_1", "ORDER_1_X_2")] = 60m };
        var current = PeggingOrchestrator.BuildCurrentKeysBySource(new[]
        {
            Demand("P_1/WO:9001#S1", 200, "ORDER_1_A_2"),
            Demand("P_1/WO:9001#S2", 200, "ORDER_1_A_2"),
            Demand("X_LPD", 100, "ORDER_1_X_2")
        });

        var meta = PeggingOrchestrator.BuildBindingEdgeMeta(
            new[] { Binding("X_LPD", "EDGE|B1|A|11", "A") },
            links, snap, Codes(), ChildDemandKeys(), current);

        var k = DemandStageTimingProjector.BindingMetaKey("X_LPD", "EDGE|B1|A|11");
        meta.ConsumerLpdsByBinding[k].Should().BeEquivalentTo(new[] { "P_1/WO:9001#S1", "P_1/WO:9001#S2" },
            "多合法关联必须全部保留，不取首条");
        meta.EdgeQtyByBinding[k].Should().Be(60m, "Qty 是源级父边必要量，与切片数无关");
    }

    // ── ⑤ 同（父件码, 子需求键）多条来源链接 ⇒ Qty 不可判定 ────────────────
    [Fact(DisplayName = "两条来源链接指向同一父件码 ⇒ Qty 为 null，但关联仍保留")]
    public void MultipleSourceLinks_QtyNull()
    {
        var links = new[]
        {
            Link(200, "P_1", "ORDER_1_X_2", 30m),
            Link(200, "P_2", "ORDER_1_X_2", 30m)
        };
        var snap = new Dictionary<(string, string), decimal?>
        {
            [("P_1", "ORDER_1_X_2")] = 30m,
            [("P_2", "ORDER_1_X_2")] = 30m
        };
        var current = PeggingOrchestrator.BuildCurrentKeysBySource(new[]
        {
            Demand("P_1", 200, "ORDER_1_A_2"),
            Demand("P_2", 200, "ORDER_1_A_2"),
            Demand("X_LPD", 100, "ORDER_1_X_2")
        });

        var meta = PeggingOrchestrator.BuildBindingEdgeMeta(
            new[] { Binding("X_LPD", "EDGE|B1|A|11", "A") },
            links, snap, Codes(), ChildDemandKeys(), current);

        var k = DemandStageTimingProjector.BindingMetaKey("X_LPD", "EDGE|B1|A|11");
        meta.ConsumerLpdsByBinding[k].Should().BeEquivalentTo(new[] { "P_1", "P_2" });
        meta.EdgeQtyByBinding[k].Should().BeNull("两条来源无法逐边归属，不猜");
    }

    // ── ⑥ 无链接 / ROOT（无父件码）⇒ 空关联 ───────────────────────────────
    [Fact(DisplayName = "无对应链接 ⇒ 关联为空")]
    public void NoLinks_Empty()
    {
        var meta = PeggingOrchestrator.BuildBindingEdgeMeta(
            new[] { Binding("X_LPD", "EDGE|B1|A|11", "A") },
            Array.Empty<MaterialRequirementLink>(),
            new Dictionary<(string, string), decimal?>(),
            Codes(), ChildDemandKeys(),
            PeggingOrchestrator.BuildCurrentKeysBySource(new[] { Demand("X_LPD", 100, "ORDER_1_X_2") }));

        var k = DemandStageTimingProjector.BindingMetaKey("X_LPD", "EDGE|B1|A|11");
        meta.ConsumerLpdsByBinding[k].Should().BeEmpty();
        meta.EdgeQtyByBinding[k].Should().BeNull();
    }

    [Fact(DisplayName = "ROOT 绑定（无父件码）⇒ 关联为空")]
    public void RootBinding_Empty()
    {
        var meta = PeggingOrchestrator.BuildBindingEdgeMeta(
            new[] { Binding("X_LPD", "ROOT|B1|-|-", null) },
            new[] { Link(200, "P_1", "ORDER_1_X_2", 60m) },
            new Dictionary<(string, string), decimal?> { [("P_1", "ORDER_1_X_2")] = 60m },
            Codes(), ChildDemandKeys(),
            PeggingOrchestrator.BuildCurrentKeysBySource(new[] { Demand("X_LPD", 100, "ORDER_1_X_2") }));

        var k = DemandStageTimingProjector.BindingMetaKey("X_LPD", "ROOT|B1|-|-");
        meta.ConsumerLpdsByBinding[k].Should().BeEmpty();
        meta.EdgeQtyByBinding[k].Should().BeNull();
    }

    // ── ⑦ 2026-12-07：父件物料码与父 LPD 实际物料不同 ⇒ 按真实父 LPD 键匹配 ──
    [Fact(DisplayName = "父件码不匹配父 LPD 物料，但 ParentDemandKey 命中 ⇒ 仍填父 LPD 与 Qty")]
    public void ParentLpdKey_PreferredOverMaterialCode()
    {
        var meta = PeggingOrchestrator.BuildBindingEdgeMeta(
            // 结构父件码 = A；真实消费 LPD 的物料码 = B（link 的 ConsumerMaterialId=201）
            new[] { Binding("X_LPD", "EDGE|B1|A|11", "A", parentDemandKey: "P_REAL") },
            new[] { Link(201, "P_REAL", "ORDER_1_X_2", 60m) },
            new Dictionary<(string, string), decimal?> { [("P_REAL", "ORDER_1_X_2")] = 60m },
            Codes(), ChildDemandKeys(),
            PeggingOrchestrator.BuildCurrentKeysBySource(new[] { Demand("X_LPD", 100, "ORDER_1_X_2") }));

        var k = DemandStageTimingProjector.BindingMetaKey("X_LPD", "EDGE|B1|A|11");
        meta.ConsumerLpdsByBinding[k].Should().Equal("P_REAL");
        meta.EdgeQtyByBinding[k].Should().Be(60m);
    }

    [Fact(DisplayName = "ParentDemandKey 为空 ⇒ 回退父件码+子需求键的既有口径")]
    public void NoParentLpdKey_FallsBackToMaterialCode()
    {
        var meta = PeggingOrchestrator.BuildBindingEdgeMeta(
            new[] { Binding("X_LPD", "EDGE|B1|A|11", "A", parentDemandKey: null) },
            new[] { Link(200, "P_BY_CODE", "ORDER_1_X_2", 60m) },
            new Dictionary<(string, string), decimal?> { [("P_BY_CODE", "ORDER_1_X_2")] = 60m },
            Codes(), ChildDemandKeys(),
            PeggingOrchestrator.BuildCurrentKeysBySource(new[] { Demand("X_LPD", 100, "ORDER_1_X_2") }));

        var k = DemandStageTimingProjector.BindingMetaKey("X_LPD", "EDGE|B1|A|11");
        meta.ConsumerLpdsByBinding[k].Should().Equal("P_BY_CODE");
        meta.EdgeQtyByBinding[k].Should().Be(60m);
    }
}
