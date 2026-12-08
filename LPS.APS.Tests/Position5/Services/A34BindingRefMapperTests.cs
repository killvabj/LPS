using System.Collections.Generic;
using FluentAssertions;
using LPS.APS.BusinessRules.Services;
using Xunit;

namespace LPS.APS.Tests.Position5.Services;

/// <summary>
/// A34 BindingRefs 读侧映射（2026-12-05，联合裁决 §七职责②）真值表：
/// 解析（合法/非法/缺数组）＋匹配（唯一给量、多值冲突不取首条、BOMNO 限定、Consumer LPD 唯一才给）。
/// JSON 形状对齐 2号位 r14755 投影（BuildEvidence 逐边元素）。
/// </summary>
[Collection("Position5")]
public class A34BindingRefMapperTests
{
    private const string EvidenceOk = """
    {
      "AllocationSequence": 354918,
      "BindingRefs": [
        {"BindingKey": "S|B1|A|77", "ParentDemandKey": null, "ParentMaterialCode": "A",
         "ConsumerLogicalDemandKey": "LPD_A_1", "Scope": "EDGE", "BOMNO": "B1", "WorksetId": 77,
         "NeedBy": "2026-12-20T00:00:00", "Qty": 60, "QtySource": "EDGE_REQUIRED_OR_NULL", "ChainRefId": 9, "Status": "OK"},
        {"BindingKey": "S|B1|B|78", "ParentDemandKey": null, "ParentMaterialCode": "B",
         "ConsumerLogicalDemandKey": "LPD_B_1", "Scope": "EDGE", "BOMNO": "B1", "WorksetId": 78,
         "NeedBy": null, "Qty": 40, "QtySource": "EDGE_REQUIRED_OR_NULL", "ChainRefId": 10, "Status": "OK"}
      ],
      "EdgeCount": 2, "QtyScope": "EDGE_REQUIRED"
    }
    """;

    private const string EvidenceQtyMissing = """
    {"BindingRefs": [
      {"BindingKey": "S|B1|A|77", "ParentMaterialCode": "A", "ConsumerLogicalDemandKey": "LPD_A_1",
       "BOMNO": "B1", "Qty": null, "QtySource": "EDGE_REQUIRED_OR_NULL", "Status": "OK"}]}
    """;

    private const string EvidenceMultiQty = """
    {"BindingRefs": [
      {"BindingKey": "K1", "ParentMaterialCode": "A", "BOMNO": "B1", "ConsumerLogicalDemandKey": "LPD_A_1", "Qty": 60},
      {"BindingKey": "K2", "ParentMaterialCode": "A", "BOMNO": "B1", "ConsumerLogicalDemandKey": "LPD_A_1", "Qty": 55}]}
    """;

    [Fact]
    public void Parse_NullOrEmpty_NotInvalid()
    {
        A34BindingRefMapper.ParseEvidence(null).InvalidJson.Should().BeFalse();
        var (refs, bad) = A34BindingRefMapper.ParseEvidence("  ");
        bad.Should().BeFalse(); refs.Should().BeEmpty();
    }

    [Fact]
    public void Parse_Malformed_IsInvalid()
    {
        var (refs, bad) = A34BindingRefMapper.ParseEvidence("{not json");
        bad.Should().BeTrue(); refs.Should().BeEmpty();
    }

    [Fact]
    public void Parse_NoBindingRefsKey_NotInvalidEmpty()
    {
        var (refs, bad) = A34BindingRefMapper.ParseEvidence("{\"AllocationSequence\":1}");
        bad.Should().BeFalse(); refs.Should().BeEmpty();
    }

    [Fact]
    public void Parse_Valid_ExtractsEdgeFields()
    {
        var (refs, bad) = A34BindingRefMapper.ParseEvidence(EvidenceOk);
        bad.Should().BeFalse();
        refs.Should().HaveCount(2);
        refs[0].ParentMaterialCode.Should().Be("A");
        refs[0].ConsumerLpd.Should().Be("LPD_A_1");
        refs[0].Qty.Should().Be(60m);
        refs[0].BomNo.Should().Be("B1");
    }

    [Fact]
    public void Resolve_UniqueEdge_GivesQtyAndLpd()
    {
        var (refs, _) = A34BindingRefMapper.ParseEvidence(EvidenceOk);
        var r = A34BindingRefMapper.Resolve(refs, "B", "B1");
        r.Qty.Should().Be(40m);
        r.ConsumerLpd.Should().Be("LPD_B_1");
        r.Basis.Should().Be(A34BindingRefMapper.BasisEdgeRequired);
    }

    [Fact]
    public void Resolve_QtyNull_EdgeNotProvided()
    {
        var (refs, _) = A34BindingRefMapper.ParseEvidence(EvidenceQtyMissing);
        var r = A34BindingRefMapper.Resolve(refs, "A", "B1");
        r.Qty.Should().BeNull();
        r.Basis.Should().Be(A34BindingRefMapper.BasisEdgeNotProvided);
    }

    [Fact]
    public void Resolve_ConflictingQtys_MultiQty_NoFirstWins()
    {
        var (refs, _) = A34BindingRefMapper.ParseEvidence(EvidenceMultiQty);
        var r = A34BindingRefMapper.Resolve(refs, "A", "B1");
        r.Qty.Should().BeNull();          // 多值冲突：不取首条
        r.Basis.Should().Be(A34BindingRefMapper.BasisEdgeMultiQty);
    }

    [Fact]
    public void Resolve_ParentAbsent_NoMatch()
    {
        var (refs, _) = A34BindingRefMapper.ParseEvidence(EvidenceOk);
        var r = A34BindingRefMapper.Resolve(refs, "C", "B1");
        r.Qty.Should().BeNull();
        r.Basis.Should().Be(A34BindingRefMapper.BasisNoMatch);
    }

    [Fact]
    public void Resolve_BomNoMismatch_NoMatch_EmptyBomUnrestricted()
    {
        var (refs, _) = A34BindingRefMapper.ParseEvidence(EvidenceOk);
        A34BindingRefMapper.Resolve(refs, "A", "B2").Basis.Should().Be(A34BindingRefMapper.BasisNoMatch);
        // ref 侧 BOMNO 视为未限定时（本夹具不含空 BOMNO 元素）以空查询侧放行——独立小夹具：
        var loose = new List<A34BindingRefMapper.BindingRef>
        {
            new("K", "A", null, "LPD_A_1", 60m, null, "OK")
        };
        A34BindingRefMapper.Resolve(loose, "A", "B1").Basis.Should().Be(A34BindingRefMapper.BasisEdgeRequired);
    }

    [Fact]
    public void Resolve_MultipleConsumerLpds_LpdNull_QtyStillUnique()
    {
        var multi = new List<A34BindingRefMapper.BindingRef>
        {
            new("K1", "A", "B1", "LPD_A_1", 60m, null, "OK"),
            new("K2", "A", "B1", "LPD_A_2", 60m, null, "OK")
        };
        var r = A34BindingRefMapper.Resolve(multi, "A", "B1");
        r.ConsumerLpd.Should().BeNull();   // 多合法消费：不取首条
        r.Qty.Should().Be(60m);            // 数量唯一仍给（同值去重后）
        r.Basis.Should().Be(A34BindingRefMapper.BasisEdgeRequired);
    }

    [Fact]
    public void Resolve_EmptyOrNullRefs_NoMatch()
    {
        A34BindingRefMapper.Resolve(null!, "A", "B1").Basis.Should().Be(A34BindingRefMapper.BasisNoMatch);
        A34BindingRefMapper.Resolve(new List<A34BindingRefMapper.BindingRef>(), "A", "B1")
            .Basis.Should().Be(A34BindingRefMapper.BasisNoMatch);
    }
}
