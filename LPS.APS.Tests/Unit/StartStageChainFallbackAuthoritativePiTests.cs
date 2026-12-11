using System;
using System.Collections.Generic;
using FluentAssertions;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Entities.APS;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// PM v2.0 §1 第 2 条：**真实 PI 不得被链首兜底填起点**。
///
/// <para>权威 PI 集 = `BuildAuthoritativePiSet`（E-08 同口径，与“有没有 Position”无关）。
/// 命中者即使有合法绑定、起点为空，也必须保持空、交原门禁 Fail Closed；
/// 无 PI 的真实新需求（工艺卡别厂等已裁形态）仍按链首补齐。</para>
/// </summary>
public class StartStageChainFallbackAuthoritativePiTests
{
    private static StageSequenceStep Step(string code, int seq) => new() { StageCode = code, StageSeq = seq };

    private static IReadOnlyList<StageSequenceChain> Chains() => new[]
    {
        new StageSequenceChain
        {
            MaterialId = 7,
            Stages = new[] { Step("BJ_MACH", 10), Step("BJ_SURF", 20) }
        }
    };

    private static IReadOnlyList<StageChainDefinition> Definitions() => new[]
    {
        new StageChainDefinition
        {
            ChainRefId = "ROOT:10:BJ_MACH|20:BJ_SURF",
            StageScopeType = "ROOT",
            ChainSignature = "10:BJ_MACH|20:BJ_SURF",
            Stages = new[] { Step("BJ_MACH", 10), Step("BJ_SURF", 20) }
        }
    };

    private static IReadOnlyList<DemandStageChainBinding> Binding(string demandKey) => new[]
    {
        new DemandStageChainBinding
        {
            LogicalDemandKey = demandKey,
            ChainRefId = "ROOT:10:BJ_MACH|20:BJ_SURF"
        }
    };

    private static LogicalProductionDemand Demand(string key, string? pi) => new()
    {
        LogicalDemandKey = key,
        PlanVersionId = 1,
        DomainKey = "D",
        MaterialId = 7,
        NetOutputQty = 1m,
        PlannedProcessQty = 1m,
        ProductionInstructionNo = pi,
        StartStageCode = string.Empty
    };

    private static int Run(
        LogicalProductionDemand d,
        IReadOnlySet<string>? authoritativePiNos,
        out int skipped)
        => PeggingOrchestrator.FillStartStageCodesFromStageChains(
            new[] { d }, Chains(), Binding(d.LogicalDemandKey), Definitions(), authoritativePiNos, out skipped);

    [Fact(DisplayName = "真实 PI + 起点空 + 有绑定 ⇒ 不填链首、留空")]
    public void AuthoritativePi_NotFilledByChainHead()
    {
        var d = Demand("K1", "PI_REAL");
        var filled = Run(d, new HashSet<string>(new[] { "PI_REAL" }), out var skipped);

        d.StartStageCode.Should().BeEmpty("真实 PI 起点不得按 BOM 链首猜，留空交 Fail Closed");
        filled.Should().Be(0);
        skipped.Should().Be(1, "跳过条数必须留痕");
    }

    [Fact(DisplayName = "无 PI 的真实新需求 ⇒ 仍按链首补齐（2026-11-21 已裁形态）")]
    public void NoPiDemand_StillFilled()
    {
        var d = Demand("K1", null);
        var filled = Run(d, new HashSet<string>(new[] { "PI_REAL" }), out var skipped);

        d.StartStageCode.Should().Be("BJ_MACH", "无 PI 新需求按链首补齐，不能因本次整改误伤");
        filled.Should().Be(1);
        skipped.Should().Be(0);
    }

    [Fact(DisplayName = "PI 号不在权威事实集（如出货号）⇒ 仍按链首补齐")]
    public void NonAuthoritativePiNumber_StillFilled()
    {
        var d = Demand("K1", "17381237");
        var filled = Run(d, new HashSet<string>(new[] { "PI_REAL" }), out var skipped);

        d.StartStageCode.Should().Be("BJ_MACH", "不在权威 PI 集的号不是生产 PI，仍走链首");
        filled.Should().Be(1);
        skipped.Should().Be(0);
    }

    [Fact(DisplayName = "起点已有值 ⇒ 不覆盖、也不计入跳过")]
    public void AlreadyFilled_Untouched()
    {
        var d = Demand("K1", "PI_REAL");
        d.StartStageCode = "CN_MACH";
        var filled = Run(d, new HashSet<string>(new[] { "PI_REAL" }), out var skipped);

        d.StartStageCode.Should().Be("CN_MACH");
        filled.Should().Be(0);
        skipped.Should().Be(0);
    }
}
