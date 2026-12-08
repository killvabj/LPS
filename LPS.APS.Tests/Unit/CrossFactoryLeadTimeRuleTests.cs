using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// 3号位 2026-11-16 准入的 `$.CrossFactoryLeadTimeRules` 消费匹配。
/// 只测纯解析：工厂对精确、产品族细化优先、IsActive、合法 0 与“无规则”分开。
/// </summary>
public class CrossFactoryLeadTimeRuleTests
{
    private static CrossFactoryLeadTimeRule Rule(
        string from, string to, int hours, string? family = null, bool? active = true)
        => new()
        {
            FromFactoryCode = from,
            ToFactoryCode = to,
            ProductFamilyCode = family,
            CrossFactoryLeadTimeHours = hours,
            IsActive = active
        };

    [Fact(DisplayName = "跨厂LT：工厂对精确命中，小时×60 成分钟")]
    public void ExactFactoryPair_Matches()
    {
        var rules = new[] { Rule("BJ", "CN", 24) };

        Assert.True(PeggingOrchestrator.TryResolveCrossFactoryLagMinutes(rules, "BJ", "CN", null, out var lag));
        Assert.Equal(1440m, lag);
    }

    [Fact(DisplayName = "跨厂LT：产品族精确规则优先于全族规则")]
    public void ExactFamily_WinsOverGeneric()
    {
        var rules = new[]
        {
            Rule("BJ", "CN", 24),
            Rule("BJ", "CN", 48, "PF-A")
        };

        Assert.True(PeggingOrchestrator.TryResolveCrossFactoryLagMinutes(rules, "BJ", "CN", "PF-A", out var lag));
        Assert.Equal(2880m, lag);
    }

    [Fact(DisplayName = "跨厂LT：无精确族规则时回落全族规则")]
    public void NoExactFamily_FallsBackToGeneric()
    {
        var rules = new[]
        {
            Rule("BJ", "CN", 24),
            Rule("BJ", "CN", 48, "PF-A")
        };

        Assert.True(PeggingOrchestrator.TryResolveCrossFactoryLagMinutes(rules, "BJ", "CN", "PF-B", out var lag));
        Assert.Equal(1440m, lag);
    }

    [Fact(DisplayName = "跨厂LT：IsActive 非 true 不参与匹配")]
    public void Inactive_IsIgnored()
    {
        var rules = new[] { Rule("BJ", "CN", 24, active: null) };

        Assert.False(PeggingOrchestrator.TryResolveCrossFactoryLagMinutes(rules, "BJ", "CN", null, out _));
    }

    [Fact(DisplayName = "跨厂LT：方向反了不命中")]
    public void ReversedDirection_DoesNotMatch()
    {
        var rules = new[] { Rule("BJ", "CN", 24) };

        Assert.False(PeggingOrchestrator.TryResolveCrossFactoryLagMinutes(rules, "CN", "BJ", null, out _));
    }

    [Fact(DisplayName = "跨厂LT：合法 0 返回 true、lag=0，与无规则严格分开")]
    public void LegalZero_ReturnsTrueZero()
    {
        var rules = new[] { Rule("BJ", "CN", 0) };

        Assert.True(PeggingOrchestrator.TryResolveCrossFactoryLagMinutes(rules, "BJ", "CN", null, out var lag));
        Assert.Equal(0m, lag);

        Assert.False(PeggingOrchestrator.TryResolveCrossFactoryLagMinutes(
            Array.Empty<CrossFactoryLeadTimeRule>(), "BJ", "CN", null, out _));
    }

    [Fact(DisplayName = "跨厂LT：只有族规则、但族码为空时不猜全族")]
    public void FamilyOnlyRule_WithNullFamily_DoesNotMatch()
    {
        var rules = new[] { Rule("BJ", "CN", 48, "PF-A") };

        Assert.False(PeggingOrchestrator.TryResolveCrossFactoryLagMinutes(rules, "BJ", "CN", null, out _));
    }

    // ── 2026-12-07：SH 目标厂必须取「需求厂」，不得取供给厂 ──────────────────

    private static SupplyAllocationItem ShAlloc(string sourceCode = "BJ")
        => new()
        {
            FactoryId = 3,          // 供给厂 = 发货厂 BJ
            FactoryCode = "BJ",
            SourceFactoryId = 3,
            SourceFactoryCode = sourceCode
        };

    private static LogicalProductionDemand Consumer(int factoryId, string factoryCode)
        => new()
        {
            FactoryId = factoryId,
            FactoryCode = factoryCode
        };

    [Fact(DisplayName = "SH跨厂LT：供给厂BJ、需求厂CN ⇒ 取需求厂，命中 BJ→CN 24h（不是 0）")]
    public void ShLag_TargetIsDemandFactory_NotSupplyFactory()
    {
        var rules = new[] { Rule("BJ", "CN", 24) };

        Assert.True(PeggingOrchestrator.TryResolveShLagMinutes(
            ShAlloc("BJ"), Consumer(2, "CN"), 3, rules, null, out var lag));
        Assert.Equal(1440m, lag);
    }

    [Fact(DisplayName = "SH跨厂LT：源厂=需求厂（都BJ）⇒ 结构性 0")]
    public void ShLag_SameFactory_ReturnsZero()
    {
        var rules = new[] { Rule("BJ", "CN", 24) };

        Assert.True(PeggingOrchestrator.TryResolveShLagMinutes(
            ShAlloc("BJ"), Consumer(3, "BJ"), 3, rules, null, out var lag));
        Assert.Equal(0m, lag);
    }

    [Fact(DisplayName = "SH跨厂LT：需求厂CN但无 BJ→CN 规则 ⇒ false，不默认 0")]
    public void ShLag_CrossWithoutRule_ReturnsFalse()
    {
        var rules = new[] { Rule("CN", "BJ", 24) };

        Assert.False(PeggingOrchestrator.TryResolveShLagMinutes(
            ShAlloc("BJ"), Consumer(2, "CN"), 3, rules, null, out _));
    }

    [Fact(DisplayName = "SH跨厂LT：需求厂码为空 ⇒ false，不猜")]
    public void ShLag_MissingDemandCode_ReturnsFalse()
    {
        var rules = new[] { Rule("BJ", "CN", 24) };

        Assert.False(PeggingOrchestrator.TryResolveShLagMinutes(
            ShAlloc("BJ"), Consumer(2, ""), 3, rules, null, out _));
    }
}