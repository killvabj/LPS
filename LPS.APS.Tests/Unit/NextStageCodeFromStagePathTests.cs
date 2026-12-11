using System.Collections.Generic;
using FluentAssertions;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// `NextStageCode` 填值——**2026-12-11 0号位 v1.6 §0.1 后只剩两态**：
/// Stage 级累计完成量退出正式计算，不再从它推“本段已完成”，也不再用 StagePath 推下一段。
/// <list type="bullet">
/// <item>本段有可信工序起点（Plan B 的 s_i）⇒ 下一执行＝**本段**；</item>
/// <item>没有 ⇒ **NULL（未知）**，不推下一段；</item>
/// <item>XC ⇒ 本段（真实物流事实）；在途 ⇒ 唯一目标段。</item>
/// </list>
/// </summary>
public class NextStageCodeFromStagePathTests
{
    [Fact(DisplayName = "STAGE_WAITING 有可信工序起点 ⇒ 本段")]
    public void Waiting_WithTrustedStart_ReturnsSelf()
    {
        PeggingOrchestrator.ResolveNextStageCode("BJ_MACH", "STAGE_WAITING", hasTrustedStartAtStage: true)
            .Should().Be("BJ_MACH");
    }

    [Fact(DisplayName = "STAGE_WAITING 无可信起点 ⇒ NULL（不推下一段）")]
    public void Waiting_WithoutTrustedStart_ReturnsNull()
    {
        PeggingOrchestrator.ResolveNextStageCode("BJ_MACH", "STAGE_WAITING", hasTrustedStartAtStage: false)
            .Should().BeNull("Stage 累计完成量已退出计算，没有起点就不猜");
    }

    [Fact(DisplayName = "FIRST_STAGE_PENDING 同样只看有没有可信起点")]
    public void FirstStagePending_DependsOnTrustedStart()
    {
        PeggingOrchestrator.ResolveNextStageCode("BJ_MACH", "FIRST_STAGE_PENDING", hasTrustedStartAtStage: true)
            .Should().Be("BJ_MACH");
        PeggingOrchestrator.ResolveNextStageCode("BJ_MACH", "FIRST_STAGE_PENDING", hasTrustedStartAtStage: false)
            .Should().BeNull();
    }

    [Fact(DisplayName = "XC ⇒ 本段（真实物流事实，不看起点标志）")]
    public void Xc_ReturnsSelf()
    {
        PeggingOrchestrator.ResolveNextStageCode("CN_SURF", "XC", hasTrustedStartAtStage: false)
            .Should().Be("CN_SURF");
    }

    [Fact(DisplayName = "INTERPLANT_TRANSIT ⇒ 唯一 ToStageCode")]
    public void Transit_ReturnsUniqueTarget()
    {
        var edges = new List<CrossFactoryEdgeFact>
        {
            new() { FromStageCode = "CN_MACH", ToStageCode = "BJ_SURF" }
        };
        PeggingOrchestrator.ResolveNextStageCode("CN_MACH", "INTERPLANT_TRANSIT", hasTrustedStartAtStage: false, edges)
            .Should().Be("BJ_SURF");
    }

    [Fact(DisplayName = "INTERPLANT_TRANSIT 无边/多边 ⇒ NULL")]
    public void Transit_Ambiguous_ReturnsNull()
    {
        PeggingOrchestrator.ResolveNextStageCode("CN_MACH", "INTERPLANT_TRANSIT", hasTrustedStartAtStage: false, null)
            .Should().BeNull();

        var two = new List<CrossFactoryEdgeFact>
        {
            new() { FromStageCode = "CN_MACH", ToStageCode = "BJ_SURF" },
            new() { FromStageCode = "CN_MACH", ToStageCode = "TJ_SURF" }
        };
        PeggingOrchestrator.ResolveNextStageCode("CN_MACH", "INTERPLANT_TRANSIT", hasTrustedStartAtStage: false, two)
            .Should().BeNull();
    }

    [Fact(DisplayName = "UNLOCATED / 未知类型 ⇒ NULL")]
    public void UnknownTypes_ReturnNull()
    {
        PeggingOrchestrator.ResolveNextStageCode("BJ_MACH", "UNLOCATED", hasTrustedStartAtStage: true)
            .Should().BeNull();
    }

    [Fact(DisplayName = "空 StageCode ⇒ NULL")]
    public void EmptyStage_ReturnsNull()
    {
        PeggingOrchestrator.ResolveNextStageCode("", "STAGE_WAITING", hasTrustedStartAtStage: true)
            .Should().BeNull();
        PeggingOrchestrator.ResolveNextStageCode(null, "STAGE_WAITING", hasTrustedStartAtStage: true)
            .Should().BeNull();
    }
}
