using FluentAssertions;
using LPS.APS.Application.Services;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **O 与 G 的矛盾判定**（`ResolveCommittedOrBlock`）——0号位 v1.2 §5：
/// 「O&gt;G/来源矛盾要 Issue/阻断不可信部分，**不能用 clamp 掩盖**，不能以未知作真实 0」。
///
/// <para>本组钉死三件事：①O≤G 原样透传（不裁剪）；②O&gt;G **阻断**而不是压成 G；③负数阻断。</para>
/// </summary>
public class CommittedVsEligibleTests
{
    [Fact(DisplayName = "O<G：原样透传，不裁剪")]
    public void Committed_LessThanG_PassesThrough()
    {
        var (blocked, o, reason) = PeggingOrchestrator.ResolveCommittedOrBlock(400m, 591m);
        blocked.Should().BeFalse();
        o.Should().Be(400m);
        reason.Should().BeNull();
    }

    [Fact(DisplayName = "O=G：原样透传（刚好占满，不阻断）")]
    public void Committed_EqualsG_PassesThrough()
    {
        var (blocked, o, _) = PeggingOrchestrator.ResolveCommittedOrBlock(84m, 84m);
        blocked.Should().BeFalse();
        o.Should().Be(84m);
    }

    [Fact(DisplayName = "O>G：**阻断**，不 clamp 成 G")]
    public void Committed_GreaterThanG_BlockedNotClamped()
    {
        var (blocked, o, reason) = PeggingOrchestrator.ResolveCommittedOrBlock(933m, 67m);
        blocked.Should().BeTrue("O>G 说明 G 少算或 O 多算，压成 G 就是把矛盾伪装成占满");
        o.Should().Be(0m);
        reason.Should().Contain("933").And.Contain("67");
    }

    [Fact(DisplayName = "O=0：合法（G 内无既有占用）")]
    public void ZeroCommitted_IsValid()
    {
        var (blocked, o, _) = PeggingOrchestrator.ResolveCommittedOrBlock(0m, 100m);
        blocked.Should().BeFalse();
        o.Should().Be(0m);
    }

    [Fact(DisplayName = "负数 O：阻断（事实异常）")]
    public void NegativeCommitted_Blocked()
    {
        var (blocked, _, reason) = PeggingOrchestrator.ResolveCommittedOrBlock(-5m, 100m);
        blocked.Should().BeTrue();
        reason.Should().Contain("负");
    }
}
