using System.Collections.Generic;
using FluentAssertions;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **可信起点量**（`SumTrustedNextOperationQty`）——2026-12-10，PM v1.4 §2 Q3 落地。
///
/// <para>规则：只有「同物料 + 同 Stage + 非 UNLOCATED 保守起点」的 `SliceQty` 才计入可新成批毛量。
/// `IsUnlocated=true` 或 `IssueCode=UNLOCATED_CONSERVATIVE` 的份额保留在 `NextOperationContexts` 里
/// （规划占位／诊断），但**不得进 StageFreeEligibleQty、C 桶可新增数量、下发资格**。</para>
///
/// <para>反例基线（17288733 型）：可信位置 67、可信起点 20、保守起点 933 ⇒ 只应得 20，不得得 1000。</para>
/// </summary>
public class TrustedNextOperationQtyTests
{
    private static NextOperationContextDto Ctx(
        decimal qty,
        int materialId = 1001,
        string stage = "CN_MACH",
        bool unlocated = false,
        string? issueCode = null) => new()
    {
        ProductionInstructionNo = "PI-TEST",
        MaterialId = materialId,
        MaterialCode = "M-001",
        PositionType = unlocated ? "UNLOCATED" : "STAGE_WAITING",
        SliceQty = qty,
        StartStageCode = stage,
        IsUnlocated = unlocated,
        IssueCode = issueCode,
        DataCutoffTime = new System.DateTime(2026, 12, 10)
    };

    [Fact(DisplayName = "全部可信 ⇒ 求和")]
    public void AllTrusted_SumsAll()
    {
        var ctx = new List<NextOperationContextDto> { Ctx(20m), Ctx(47m) };
        PeggingOrchestrator.SumTrustedNextOperationQty(ctx, 1001, "CN_MACH").Should().Be(67m);
    }

    [Fact(DisplayName = "17288733 型：可信 20 + 保守 933 ⇒ 只取 20（PM §0.3 反例表）")]
    public void UnlocatedConservative_Excluded()
    {
        var ctx = new List<NextOperationContextDto>
        {
            Ctx(20m),
            Ctx(933m, unlocated: true),
        };
        PeggingOrchestrator.SumTrustedNextOperationQty(ctx, 1001, "CN_MACH").Should().Be(20m);
    }

    [Fact(DisplayName = "IssueCode=UNLOCATED_CONSERVATIVE 即使 IsUnlocated=false 也剔除")]
    public void IssueCodeUnlocatedConservative_ExcludedEvenIfFlagFalse()
    {
        var ctx = new List<NextOperationContextDto> { Ctx(10m), Ctx(500m, issueCode: "UNLOCATED_CONSERVATIVE") };
        PeggingOrchestrator.SumTrustedNextOperationQty(ctx, 1001, "CN_MACH").Should().Be(10m);
    }

    [Fact(DisplayName = "累计段标记 STAGE_CUMULATIVE_UNPROVEN ⇒ 排除出起点腿（5号位 缺口1 甲方案）")]
    public void StageCumulativeUnproven_Excluded()
    {
        var ctx = new List<NextOperationContextDto>
        {
            Ctx(20m),
            Ctx(500m, issueCode: "STAGE_CUMULATIVE_UNPROVEN")
        };
        PeggingOrchestrator.SumTrustedNextOperationQty(ctx, 1001, "CN_MACH")
            .Should().Be(20m, "累计段来源=StageProgress 动态量、完成未证 ⇒ 不得进本段起点量");
    }

    [Fact(DisplayName = "全部保守 ⇒ 0（不是把整个 Stage 判成 0，只是本量无可信起点）")]
    public void AllConservative_ReturnsZero()
    {
        var ctx = new List<NextOperationContextDto> { Ctx(600m, unlocated: true), Ctx(400m, issueCode: "UNLOCATED_CONSERVATIVE") };
        PeggingOrchestrator.SumTrustedNextOperationQty(ctx, 1001, "CN_MACH").Should().Be(0m);
    }

    [Fact(DisplayName = "其它物料/其它 Stage 的份额不计入")]
    public void OtherMaterialOrStage_Excluded()
    {
        var ctx = new List<NextOperationContextDto>
        {
            Ctx(30m),
            Ctx(999m, materialId: 2002),
            Ctx(888m, stage: "BJ_SURF"),
        };
        PeggingOrchestrator.SumTrustedNextOperationQty(ctx, 1001, "CN_MACH").Should().Be(30m);
    }

    [Fact(DisplayName = "空集合 / null ⇒ 0，不抛")]
    public void EmptyOrNull_ReturnsZero()
    {
        PeggingOrchestrator.SumTrustedNextOperationQty(null, 1001, "CN_MACH").Should().Be(0m);
        PeggingOrchestrator.SumTrustedNextOperationQty(new List<NextOperationContextDto>(), 1001, "CN_MACH").Should().Be(0m);
        PeggingOrchestrator.SumTrustedNextOperationQty(new List<NextOperationContextDto> { Ctx(5m) }, 1001, "  ")
            .Should().Be(0m);
    }

    [Fact(DisplayName = "Stage 比较大小写敏感为 Ordinal（同源字符串，不做兼容映射）")]
    public void StageComparison_IsOrdinal()
    {
        var ctx = new List<NextOperationContextDto> { Ctx(10m, stage: "cn_mach") };
        PeggingOrchestrator.SumTrustedNextOperationQty(ctx, 1001, "CN_MACH").Should().Be(0m);
    }
}
