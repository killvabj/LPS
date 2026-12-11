using FluentAssertions;
using LPS.APS.Application.Services;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **Setup 分钟 → Setup 小时**（`ToSetupHours`）——2026-12-11，5号位《计划 Setup 小时落成持久列》。
///
/// <para>三态语义必须逐条钉死，尤其是 <b>NULL ≠ 0</b>：</para>
/// <list type="bullet">
/// <item>有来源 + 时长 &gt; 0 ⇒ 换算成小时；</item>
/// <item>有来源 + 时长 = 0 ⇒ **0**（算出来就是零，含 MISSING_Z 兜底）；</item>
/// <item>无来源 ⇒ **NULL**（未做判定，不得写 0 冒充）。</item>
/// </list>
/// </summary>
public class SetupHoursConversionTests
{
    [Fact(DisplayName = "命中规则 90 分钟 ⇒ 1.5 小时")]
    public void WithSource_ConvertsToHours()
    {
        PeggingOrchestrator.ToSetupHours(90m, "EXACT").Should().Be(1.5m);
    }

    [Fact(DisplayName = "MISSING_Z 兜底 0 分钟 ⇒ 0（不是 NULL）")]
    public void MissingZeroFallback_IsZeroNotNull()
    {
        PeggingOrchestrator.ToSetupHours(0m, "SETUP_RULE_MISSING_ZERO_FALLBACK").Should().Be(0m,
            "兜底 0 是排产事实：该切换按 0 计时；与真规则 0 靠 SetupSource 区分");
    }

    [Fact(DisplayName = "无来源 ⇒ NULL（未计算，不得当 0）")]
    public void WithoutSource_ReturnsNull()
    {
        PeggingOrchestrator.ToSetupHours(0m, null).Should().BeNull();
        PeggingOrchestrator.ToSetupHours(30m, "").Should().BeNull();
        PeggingOrchestrator.ToSetupHours(30m, "   ").Should().BeNull();
    }

    [Fact(DisplayName = "精度：1 分钟 ⇒ 0.016666… 不截断")]
    public void Precision_KeepsFraction()
    {
        var hours = PeggingOrchestrator.ToSetupHours(1m, "EXACT");
        hours.Should().NotBeNull();
        hours!.Value.Should().BeApproximately(1m / 60m, 0.0000001m);
    }

    [Fact(DisplayName = "INITIAL_SETUP_STATE（无前产品）0 分钟 ⇒ 0")]
    public void InitialState_IsZero()
    {
        PeggingOrchestrator.ToSetupHours(0m, "INITIAL_SETUP_STATE").Should().Be(0m);
    }
}
