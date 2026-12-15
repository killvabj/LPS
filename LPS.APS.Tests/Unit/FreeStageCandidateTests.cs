using System;
using FluentAssertions;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **C 的合法 Stage 级自由范围**（2026-12-14 5→2 消费合同 §2.2.1／§3.3／§4.2）：
/// 只认 `StartStageCode` 有值、`StartOperationCode` 为空、`IssueCode` 为空、非 `UNLOCATED` 的 Next；
/// 带小工序的 Next（该工序还有活）与受控码（累计段/末节点/歧义/保守 UNLOCATED）一律不得形成 C。
/// </summary>
public class FreeStageCandidateTests
{
    private static NextOperationContextDto Ctx(
        string? stage, string? op = null, string? issue = null, bool unlocated = false, decimal qty = 30m) => new()
    {
        ProductionInstructionNo = "PI-1",
        MaterialId = 1001,
        SliceQty = qty,
        StartStageCode = stage,
        StartOperationCode = op,
        IssueCode = issue,
        IsUnlocated = unlocated
    };

    private static ProductionInstructionPositionResult Pos(params NextOperationContextDto[] contexts) => new()
    {
        ProductionInstructionNo = "PI-1",
        TotalRemainingQty = 100m,
        NextOperationContexts = contexts
    };

    [Fact(DisplayName = "Stage 级自由份额（OP=null、Issue=null、非 UNLOCATED）⇒ 可作 C 的 Stage")]
    public void StageLevelFreeShare_IsCandidate()
    {
        var stages = PeggingOrchestrator.ResolveFreeStageCandidates(Pos(Ctx("CN_MACH")));
        stages.Should().ContainSingle().Which.Should().Be("CN_MACH");
    }

    [Fact(DisplayName = "带小工序的 Next 不是自由份额 ⇒ 不得据此形成 C")]
    public void OperationLevelNext_IsNotCandidate()
    {
        var stages = PeggingOrchestrator.ResolveFreeStageCandidates(Pos(Ctx("CN_MACH", op: "J101")));
        stages.Should().BeEmpty();
    }

    [Fact(DisplayName = "同一 Stage 的 OP 级 + Stage 级并存 ⇒ 只取 Stage 级，且去重")]
    public void MixedOperationAndStageLevel_DedupesToStageLevel()
    {
        var stages = PeggingOrchestrator.ResolveFreeStageCandidates(
            Pos(Ctx("CN_MACH", op: "J101"), Ctx("CN_MACH")));
        stages.Should().ContainSingle().Which.Should().Be("CN_MACH");
    }

    [Theory(DisplayName = "任何非空 IssueCode／保守位置 ⇒ 不进 C 的自由范围（资格＝IssueCode 为空，非排除列举码）")]
    [InlineData("STAGE_CUMULATIVE_UNPROVEN", false)]
    [InlineData("UNLOCATED_CONSERVATIVE", false)]
    [InlineData("NEXT_OPERATION_NO_SUCCESSOR", false)]
    [InlineData("NEXT_OPERATION_AMBIGUOUS", false)]
    // 0号位 r15038 审核 §3.1 反例：未列举的非空 Issue 也必须排除（旧“四码排除”会漏放）。
    [InlineData("HIST_RESIDUAL_UNPROVEN", false)]
    [InlineData("SOME_OTHER_UNLISTED_ISSUE", false)]
    [InlineData(null, true)]
    public void ControlledOrUnlocated_IsNotCandidate(string? issue, bool unlocated)
    {
        var stages = PeggingOrchestrator.ResolveFreeStageCandidates(
            Pos(Ctx("CN_MACH", issue: issue, unlocated: unlocated)));
        stages.Should().BeEmpty();
    }

    [Fact(DisplayName = "多 Stage 自由份额 ⇒ 全部返回，由调用方判歧义（不取第一条）")]
    public void MultipleStages_ReturnsAll()
    {
        var stages = PeggingOrchestrator.ResolveFreeStageCandidates(
            Pos(Ctx("CN_MACH"), Ctx("CN_SURF")));
        stages.Should().HaveCount(2).And.Contain(new[] { "CN_MACH", "CN_SURF" });
    }

    [Fact(DisplayName = "零量自由份额不是真实自由范围 ⇒ 不进 C（正数量资格，与 G 同口径）")]
    public void ZeroQtyFreeShare_IsNotCandidate()
    {
        var stages = PeggingOrchestrator.ResolveFreeStageCandidates(
            Pos(Ctx("CN_MACH", qty: 0m)));
        stages.Should().BeEmpty();
    }
}
