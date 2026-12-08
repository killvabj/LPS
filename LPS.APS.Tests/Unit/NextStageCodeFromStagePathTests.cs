using System.Collections.Generic;
using FluentAssertions;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// `NextStageCode` 填值（2026-12-04，冻结 07:4222「下一需执行阶段」）。
/// **语义按 PositionType 分**（5号位 计算器里各类型的 StageCode 含义不同）：
/// <list type="bullet">
/// <item><c>STAGE_WAITING</c>：数量＝本段完工−下段完工 ⇒ 料已做完本段 ⇒ 取链上**下一段**；</item>
/// <item><c>FIRST_STAGE_PENDING</c>：首段尚未开工 ⇒ 下一需执行阶段**就是本段**；</item>
/// <item>其它（XC／INTERPLANT_TRANSIT／UNLOCATED／未知）：**null，不猜**。</item>
/// </list>
/// </summary>
public class NextStageCodeFromStagePathTests
{
    private static StagePathFact S(int seq, string code) => new()
    {
        StageSequence = seq,
        StageCode = code,
        IsStartStage = seq == 10,
        IsEndStage = false
    };

    private static IReadOnlyList<StagePathFact> Path(params (int Seq, string Code)[] items)
    {
        var list = new List<StagePathFact>();
        foreach (var (seq, code) in items) list.Add(S(seq, code));
        return list;
    }

    private static IReadOnlyList<StagePathFact> TwoStages() =>
        Path((10, "BJ_MACH"), (20, "BJ_SURF"));

    // ── STAGE_WAITING：本段已做完，取下一段 ───────────────────────────────
    [Fact(DisplayName = "STAGE_WAITING：BJ_MACH → BJ_SURF（冻结示例同形）")]
    public void StageWaiting_ReturnsNext()
    {
        PeggingOrchestrator.ResolveNextStageCode(TwoStages(), "BJ_MACH", "STAGE_WAITING")
            .Should().Be("BJ_SURF");
    }

    [Fact(DisplayName = "STAGE_WAITING 末段 ⇒ null")]
    public void StageWaiting_LastStage_ReturnsNull()
    {
        PeggingOrchestrator.ResolveNextStageCode(TwoStages(), "BJ_SURF", "STAGE_WAITING")
            .Should().BeNull();
    }

    [Fact(DisplayName = "STAGE_WAITING 单段链 ⇒ null")]
    public void StageWaiting_SingleStage_ReturnsNull()
    {
        PeggingOrchestrator.ResolveNextStageCode(Path((20, "CN_SURF")), "CN_SURF", "STAGE_WAITING")
            .Should().BeNull();
    }

    [Fact(DisplayName = "STAGE_WAITING 当前段不在链上 ⇒ null")]
    public void StageWaiting_NotInPath_ReturnsNull()
    {
        PeggingOrchestrator.ResolveNextStageCode(TwoStages(), "TJ_MACH", "STAGE_WAITING")
            .Should().BeNull();
    }

    // ── FIRST_STAGE_PENDING：还没开工，下一件要做的事就是本段 ──────────────
    [Fact(DisplayName = "FIRST_STAGE_PENDING ⇒ 返回本段，不往后推")]
    public void FirstStagePending_ReturnsItself()
    {
        PeggingOrchestrator.ResolveNextStageCode(TwoStages(), "BJ_MACH", "FIRST_STAGE_PENDING")
            .Should().Be("BJ_MACH", "首段待生产时，下一需执行阶段是首段本身");
    }

    [Fact(DisplayName = "FIRST_STAGE_PENDING 不在链上 ⇒ 仍返回本段（它是计算器给的首段）")]
    public void FirstStagePending_NotInPath_StillItself()
    {
        PeggingOrchestrator.ResolveNextStageCode(TwoStages(), "TJ_ASSY", "FIRST_STAGE_PENDING")
            .Should().Be("TJ_ASSY");
    }

    // ── XC：线边仓的货在本段等处理 ⇒ 下一执行段＝本段（5号位 12-04 定案）────────
    [Fact(DisplayName = "XC ⇒ 返回本段，不是 NULL、也不是下一段")]
    public void Xc_ReturnsItself()
    {
        PeggingOrchestrator.ResolveNextStageCode(TwoStages(), "BJ_SURF", "XC")
            .Should().Be("BJ_SURF", "XC 的货就在 BJ_SURF 线边仓，下一执行阶段是 BJ_SURF 本段");
    }

    [Fact(DisplayName = "XC 链为空也返回本段（阶段本身已知）")]
    public void Xc_EmptyPath_StillItself()
    {
        PeggingOrchestrator.ResolveNextStageCode(null, "BJ_SURF", "XC")
            .Should().Be("BJ_SURF");
    }

    // ── INTERPLANT_TRANSIT：取 ToStageCode ───────────────────────────────
    private static CrossFactoryEdgeFact Edge(string from, string to) => new()
    {
        FromStageCode = from,
        ToStageCode = to,
        FromFactoryCode = "BJ",
        ToFactoryCode = "CN"
    };

    [Fact(DisplayName = "在途：唯一 ToStageCode ⇒ 返回它")]
    public void Transit_UniqueTarget_ReturnsToStage()
    {
        PeggingOrchestrator.ResolveNextStageCode(
                TwoStages(), "BJ_MACH", "INTERPLANT_TRANSIT",
                new[] { Edge("BJ_MACH", "BJ_SURF") })
            .Should().Be("BJ_SURF");
    }

    [Fact(DisplayName = "在途：无边 ⇒ null，不填 FromStage")]
    public void Transit_NoEdge_ReturnsNull()
    {
        PeggingOrchestrator.ResolveNextStageCode(
                TwoStages(), "BJ_MACH", "INTERPLANT_TRANSIT",
                new[] { Edge("CN_MACH", "BJ_SURF") })
            .Should().BeNull();
        PeggingOrchestrator.ResolveNextStageCode(
                TwoStages(), "BJ_MACH", "INTERPLANT_TRANSIT", null)
            .Should().BeNull();
    }

    [Fact(DisplayName = "在途：多条不同 ToStageCode ⇒ null，不猜")]
    public void Transit_MultipleTargets_ReturnsNull()
    {
        PeggingOrchestrator.ResolveNextStageCode(
                TwoStages(), "BJ_MACH", "INTERPLANT_TRANSIT",
                new[] { Edge("BJ_MACH", "BJ_SURF"), Edge("BJ_MACH", "CN_SURF") })
            .Should().BeNull();
    }

    // ── 其它类型：不猜 ────────────────────────────────────────────────────
    [Theory(DisplayName = "UNLOCATED／未知类型 ⇒ null")]
    [InlineData("UNLOCATED")]
    [InlineData("SOMETHING_ELSE")]
    public void OtherTypes_ReturnNull(string positionType)
    {
        PeggingOrchestrator.ResolveNextStageCode(TwoStages(), "BJ_MACH", positionType)
            .Should().BeNull();
    }

    // ── 链的边界 ──────────────────────────────────────────────────────────
    [Fact(DisplayName = "空链/null ⇒ null")]
    public void EmptyPath_ReturnsNull()
    {
        PeggingOrchestrator.ResolveNextStageCode(null, "BJ_MACH", "STAGE_WAITING").Should().BeNull();
        PeggingOrchestrator.ResolveNextStageCode(new List<StagePathFact>(), "BJ_MACH", "STAGE_WAITING").Should().BeNull();
    }

    [Fact(DisplayName = "同码多序号（多 Workset 并集）⇒ null，不猜")]
    public void DuplicateStageDifferentSeq_ReturnsNull()
    {
        PeggingOrchestrator.ResolveNextStageCode(
            Path((10, "BJ_MACH"), (20, "CN_SURF"), (30, "BJ_MACH"), (40, "TJ_SURF")),
            "BJ_MACH", "STAGE_WAITING")
            .Should().BeNull();
    }

    [Fact(DisplayName = "重复行（同码同序号）不算歧义")]
    public void DuplicateIdenticalRows_StillResolves()
    {
        PeggingOrchestrator.ResolveNextStageCode(
            Path((10, "BJ_MACH"), (10, "BJ_MACH"), (20, "BJ_SURF"), (20, "BJ_SURF")),
            "BJ_MACH", "STAGE_WAITING")
            .Should().Be("BJ_SURF", "StagePath 原始行有重复，去重后不应判成歧义");
    }

    [Fact(DisplayName = "下一序号上出现两个不同 StageCode ⇒ null")]
    public void AmbiguousNextSequence_ReturnsNull()
    {
        PeggingOrchestrator.ResolveNextStageCode(
            Path((10, "BJ_MACH"), (20, "BJ_SURF"), (20, "CN_SURF")),
            "BJ_MACH", "STAGE_WAITING")
            .Should().BeNull();
    }

    [Fact(DisplayName = "跳段：直接取链上存在的下一段")]
    public void SkippedSequence_TakesNextExisting()
    {
        PeggingOrchestrator.ResolveNextStageCode(Path((10, "BJ_MACH"), (30, "BJ_SURF")), "BJ_MACH", "STAGE_WAITING")
            .Should().Be("BJ_SURF");
    }

    [Fact(DisplayName = "大小写不敏感")]
    public void CaseInsensitive()
    {
        PeggingOrchestrator.ResolveNextStageCode(TwoStages(), "bj_mach", "stage_waiting")
            .Should().Be("BJ_SURF");
    }
}
