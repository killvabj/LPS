using System.Collections.Generic;
using FluentAssertions;
using LPS.APS.BusinessRules.Services;
using Xunit;

namespace LPS.APS.Tests.Position5.Services;

/// <summary>
/// P02/P03 联合裁决（0号位 12-04 v1.0）§二/§三/§四.3 读侧纯函数真值表：
/// 节点定位键（不含易失 WorksetId）＋合并需求关联键（ORDER_{orderId}_{物料}_{厂Id}）＋需求厂判定五态。
/// 厂继承规则与 `BomExplosionService`（O65 ①~⑥）同款语义：空退**父件已解析厂**（非直接跳根订单厂）、
/// 主档无码不静默丢、UNKNOWN 态原始码回显。
/// </summary>
[Collection("Position5")]
public class BomDemandKeyResolverTests
{
    // 与实库/既有测试同口径：BJ=2、TJ=6
    private static readonly IReadOnlyDictionary<string, int> Map =
        new Dictionary<string, int>(System.StringComparer.Ordinal) { ["BJ"] = 2, ["TJ"] = 6 };

    [Fact]
    public void EdgeValueResolvable_IsEdge()
    {
        var r = BomDemandKeyResolver.Resolve("TJ", "BJ", "BJ", Map);
        r.Code.Should().Be("TJ"); r.Id.Should().Be(6); r.EdgeRawCode.Should().BeNull();
        r.Basis.Should().Be(BomDemandKeyResolver.BasisEdge);
    }

    [Fact]
    public void EdgeValueNotInMaster_FallsBackToAncestor_AndEchoesRaw()
    {
        // ③ 边有值但主档查无 ⇒ 保持父厂（不静默丢），原码回显
        var r = BomDemandKeyResolver.Resolve("XX", "TJ", "BJ", Map);
        r.Code.Should().Be("TJ"); r.Id.Should().Be(6); r.EdgeRawCode.Should().Be("XX");
        r.Basis.Should().Be(BomDemandKeyResolver.BasisUnknownEdgeValue);
    }

    [Fact]
    public void EdgeValueNotInMaster_WithoutAncestor_UsesOrderFactory_StillEchoesRaw()
    {
        var r = BomDemandKeyResolver.Resolve("XX", null, "BJ", Map);
        r.Code.Should().Be("BJ"); r.EdgeRawCode.Should().Be("XX");
        r.Basis.Should().Be(BomDemandKeyResolver.BasisUnknownEdgeValue);
    }

    [Fact]
    public void EmptyEdge_InheritsAncestor_NotOrder()
    {
        // ⑤ 孙件继承的是父件已解析的厂，不是根订单厂
        var r = BomDemandKeyResolver.Resolve(null, "TJ", "BJ", Map);
        r.Code.Should().Be("TJ"); r.Id.Should().Be(6);
        r.Basis.Should().Be(BomDemandKeyResolver.BasisAncestorInherited);
    }

    [Fact]
    public void EmptyEdge_NoAncestor_OrderFallback()
    {
        var r = BomDemandKeyResolver.Resolve("  ", null, "BJ", Map);
        r.Code.Should().Be("BJ"); r.Id.Should().Be(2);
        r.Basis.Should().Be(BomDemandKeyResolver.BasisOrderFallback);
    }

    [Fact]
    public void NothingResolvable_IsNone_NoCodeNoId()
    {
        var r = BomDemandKeyResolver.Resolve(null, null, null, Map);
        r.Code.Should().BeNull(); r.Id.Should().BeNull();
        r.Basis.Should().Be(BomDemandKeyResolver.BasisNone);
    }

    [Fact]
    public void NodeKey_ThreePartJoin_AndMissingMeansEmpty()
    {
        BomDemandKeyResolver.BuildNodeKey("REQ_20261121_4e7728513808440", 16415521, "P -> A -> X")
            .Should().Be("REQ_20261121_4e7728513808440|16415521|P -> A -> X");
        // 裁决 §4.3：键里不得出现 WorksetId——上面断言即全构成（三件套）
        BomDemandKeyResolver.BuildNodeKey(null, 1, "x").Should().BeEmpty();
        BomDemandKeyResolver.BuildNodeKey("b", null, "x").Should().BeEmpty();
        BomDemandKeyResolver.BuildNodeKey("b", 1, " ").Should().BeEmpty();
    }

    [Fact]
    public void MergedDemandKey_MatchesPosition2ReverseSpelling()
    {
        // 2号位《更正PSA口径》§二 反拼样例逐字对拍：ORDER_14711405_WIP-C2Q016-26D94047_2
        BomDemandKeyResolver.BuildMergedDemandKey(14711405, "WIP-C2Q016-26D94047", 2)
            .Should().Be("ORDER_14711405_WIP-C2Q016-26D94047_2");
    }

    [Fact]
    public void MergedDemandKey_MissingPartIsNeverFabricated()
    {
        BomDemandKeyResolver.BuildMergedDemandKey(7, "X", null).Should().BeNull();
        BomDemandKeyResolver.BuildMergedDemandKey(7, null, 2).Should().BeNull();
        BomDemandKeyResolver.BuildMergedDemandKey(7, " ", 2).Should().BeNull();
    }

    [Fact]
    public void MultiParentEdges_SameMergedKey_DifferentNodeKey()
    {
        // 裁决 §二层3 正反例：A-X/B-X → 同一合并需求键（共享账只计一次），节点键各不同（真实位置各保留）
        var kAX = BomDemandKeyResolver.BuildMergedDemandKey(1001, "X", 2);
        var kBX = BomDemandKeyResolver.BuildMergedDemandKey(1001, "X", 2);
        kAX.Should().Be(kBX);
        BomDemandKeyResolver.BuildNodeKey("b", 9, "P -> A -> X")
            .Should().NotBe(BomDemandKeyResolver.BuildNodeKey("b", 9, "P -> B -> X"));
    }

    [Fact]
    public void DifferentDemandFactory_NeverMerged()
    {
        // 裁决 §三「不得将不同合法需求身份合并为一个节点」「必须区分需求工厂与供给工厂」
        BomDemandKeyResolver.BuildMergedDemandKey(1001, "X", 2)
            .Should().NotBe(BomDemandKeyResolver.BuildMergedDemandKey(1001, "X", 6));
    }
}
