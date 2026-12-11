using System.Collections.Generic;
using FluentAssertions;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Enum;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **G 的可计入数量**（`SumStageEligibleQty`）——2026-12-11，0号位 回复 #3 落地。
///
/// <para>规则：位置量按**下一执行 Stage**归集，而不是按货物理所在 Stage；</para>
/// <list type="bullet">
/// <item>FSP / 首段残差 ⇒ 计入本段；</item>
/// <item>完成差分 ⇒ 沿唯一链取下一段：计入下一段；本段已末段 ⇒ 完成待入库，**不计入任何 G**；</item>
/// <item>链缺失/歧义/本段不在链上 ⇒ **不计入**，并计入 unknown（保守不漏排、不误排）。</item>
/// </list>
/// </summary>
public class StageEligibleQtyTests
{
    private static PositionSlice Slice(PositionType type, decimal qty, string stage, string? sourceKey = null)
        => new() { PositionType = type, Quantity = qty, StageCode = stage, SourceKey = sourceKey };

    private static StageSequenceStep Step(string code, int seq) => new() { StageCode = code, StageSeq = seq };

    private static IReadOnlyList<StageSequenceStep> TwoStages() => new[]
    {
        Step("CN_MACH", 10), Step("CN_SURF", 20)
    };

    [Fact(DisplayName = "单段链：末段完成量 409 ⇒ 不计入 G（已完成待入库）")]
    public void LastStageCompletion_Excluded()
    {
        var (qty, unknown) = PeggingOrchestrator.SumStageEligibleQty(
            new[] { Slice(PositionType.STAGE_WAITING, 409m, "CN_MACH", sourceKey: "12345") },
            new[] { Step("CN_MACH", 10) },
            "CN_MACH");

        qty.Should().Be(0m);
        unknown.Should().Be(0);
    }

    [Fact(DisplayName = "首段残差 591 ⇒ 计入本段 G")]
    public void FirstStageResidual_Counted()
    {
        var (qty, unknown) = PeggingOrchestrator.SumStageEligibleQty(
            new[] { Slice(PositionType.STAGE_WAITING, 591m, "CN_MACH", sourceKey: "FIRST_STAGE_RESIDUAL") },
            new[] { Step("CN_MACH", 10) },
            "CN_MACH");

        qty.Should().Be(591m);
        unknown.Should().Be(0);
    }

    [Fact(DisplayName = "两段链：MACH 完成差分 300 归 SURF，不计入 MACH 的 G")]
    public void MiddleStageDiff_NotCountedAtCurrentStage()
    {
        var (qty, _) = PeggingOrchestrator.SumStageEligibleQty(
            new[] { Slice(PositionType.STAGE_WAITING, 300m, "CN_MACH", sourceKey: "12345") },
            TwoStages(), "CN_MACH");

        qty.Should().Be(0m, "MACH 已完成 300，新排应发生在 SURF，不是 MACH");
    }

    [Fact(DisplayName = "两段链：MACH 完成差分 300 计入 SURF 的 G")]
    public void MiddleStageDiff_CountedAtNextStage()
    {
        var (qty, _) = PeggingOrchestrator.SumStageEligibleQty(
            new[] { Slice(PositionType.STAGE_WAITING, 300m, "CN_MACH", sourceKey: "12345") },
            TwoStages(), "CN_SURF");

        qty.Should().Be(300m);
    }

    [Fact(DisplayName = "链缺失/歧义 ⇒ 完成差分不计入并计入 unknown")]
    public void UnknownChain_ExcludedAndCounted()
    {
        var (qty, unknown) = PeggingOrchestrator.SumStageEligibleQty(
            new[] { Slice(PositionType.STAGE_WAITING, 300m, "CN_MACH", sourceKey: "12345") },
            chain: null, "CN_MACH");

        qty.Should().Be(0m);
        unknown.Should().Be(1);
    }

    [Fact(DisplayName = "本段不在唯一链上 ⇒ 完成差分不计入并计入 unknown")]
    public void StageNotInChain_ExcludedAndCounted()
    {
        var (qty, unknown) = PeggingOrchestrator.SumStageEligibleQty(
            new[] { Slice(PositionType.STAGE_WAITING, 100m, "BJ_MACH", sourceKey: "12345") },
            TwoStages(), "BJ_MACH");

        qty.Should().Be(0m);
        unknown.Should().Be(1);
    }

    [Fact(DisplayName = "FSP 100 ⇒ 计入本段（不需要链）")]
    public void FirstStagePending_Counted()
    {
        var (qty, unknown) = PeggingOrchestrator.SumStageEligibleQty(
            new[] { Slice(PositionType.FIRST_STAGE_PENDING, 100m, "CN_MACH") },
            chain: null, "CN_MACH");

        qty.Should().Be(100m);
        unknown.Should().Be(0);
    }

    [Fact(DisplayName = "XC/UNLOCATED 不进入可新增毛量")]
    public void OtherPositionTypes_Excluded()
    {
        var (qty, _) = PeggingOrchestrator.SumStageEligibleQty(
            new[]
            {
                Slice(PositionType.XC, 200m, "CN_MACH"),
                Slice(PositionType.UNLOCATED, 800m, "CN_MACH", sourceKey: "X"),
            },
            TwoStages(), "CN_MACH");

        qty.Should().Be(0m);
    }

    [Fact(DisplayName = "多份额混合：残差计入本段、完成量归下段、末段完成不计")]
    public void MixedSlices_AggregateCorrectly()
    {
        var slices = new[]
        {
            Slice(PositionType.STAGE_WAITING, 591m, "CN_MACH", "FIRST_STAGE_RESIDUAL"),
            Slice(PositionType.STAGE_WAITING, 300m, "CN_MACH", "12345"),
            Slice(PositionType.STAGE_WAITING, 409m, "CN_SURF", "23456"),
        };

        var mach = PeggingOrchestrator.SumStageEligibleQty(slices, TwoStages(), "CN_MACH");
        mach.Quantity.Should().Be(591m, "300 归 SURF、409 是末段完成");

        var surf = PeggingOrchestrator.SumStageEligibleQty(slices, TwoStages(), "CN_SURF");
        surf.Quantity.Should().Be(300m, "SURF 自己的末段完成 409 不计入");
    }
}
