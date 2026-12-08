using System.Collections.Generic;
using LPS.APS.Application.Services;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// 2026-12-07：无 Routing Stage 的 time-only 判据。
/// 0号位 2026-09-29 §9.1/§9.2：无 Routing Stage 可形成 StageTimingNode（只占时间、不产 Task），
/// 禁止伪造 Operation/Task。r14030 只覆盖 FINAL/OUTS；本测试钉住「无工序即 time-only」的补齐。
/// </summary>
public class StageLeadTimeOnlyTests
{
    private static readonly IReadOnlySet<string> FinalOuts =
        new HashSet<string> { "BJ_FINAL", "CN_OUTS" };

    [Fact(DisplayName = "甲类 FINAL/OUTS ⇒ time-only（即使有工序）")]
    public void FinalOuts_IsTimeOnly()
        => Assert.True(PeggingOrchestrator.IsStageLeadTimeOnly("BJ_FINAL", hasRoutingOperations: true, FinalOuts));

    [Fact(DisplayName = "生产类 Stage 无工序 ⇒ time-only（乙/丙补齐）")]
    public void ProductionStage_NoOps_IsTimeOnly()
        => Assert.True(PeggingOrchestrator.IsStageLeadTimeOnly("CN_ASSY", hasRoutingOperations: false, FinalOuts));

    [Fact(DisplayName = "生产类 Stage 有工序 ⇒ 不是 time-only，正常产 Task")]
    public void ProductionStage_WithOps_IsNotTimeOnly()
        => Assert.False(PeggingOrchestrator.IsStageLeadTimeOnly("CN_ASSY", hasRoutingOperations: true, FinalOuts));

    [Fact(DisplayName = "StageCategory 集合为空：无工序仍 time-only，有工序仍正常")]
    public void NullSet_NoOpsTimeOnly()
    {
        Assert.True(PeggingOrchestrator.IsStageLeadTimeOnly("CN_MACH", hasRoutingOperations: false, null));
        Assert.False(PeggingOrchestrator.IsStageLeadTimeOnly("CN_MACH", hasRoutingOperations: true, null));
    }
}
