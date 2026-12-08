using LPS.APS.BusinessRules.Services;
using Xunit;

namespace LPS.APS.Tests.Position5.Contracts;

/// <summary>
/// PV 可见性门（Owner 2026-12-02 裁定：跑批中半成品 PV 不允许展示）的状态映射护栏。
/// 只测纯函数（<see cref="PlanVersionVisibilityGate.IsReadableStatus"/> /
/// <see cref="PlanVersionVisibilityGate.BlockReasonFor"/>），不连库。
/// </summary>
public class PlanVersionVisibilityGateTests
{
    [Theory]
    [InlineData("ACTIVE")]
    [InlineData("active")]
    [InlineData("ARCHIVED")]
    [InlineData("Archived")]
    public void ReadableStatuses(string status)
        => Assert.True(PlanVersionVisibilityGate.IsReadableStatus(status));

    [Theory]
    [InlineData("BUILDING")]
    [InlineData("Computing")]
    [InlineData("CANDIDATE")]   // 授权合同未定前 fail-closed
    [InlineData("FAILED")]
    [InlineData("UNKNOWN_X")]
    [InlineData("")]
    public void BlockedStatuses(string status)
        => Assert.False(PlanVersionVisibilityGate.IsReadableStatus(status));

    [Fact]
    public void NullStatus_IsNotReadable()
        => Assert.False(PlanVersionVisibilityGate.IsReadableStatus(null));

    [Fact]
    public void BlockReason_IsNonEmpty_AndMentionsStatus()
    {
        foreach (var status in new[] { "BUILDING", "Computing", "CANDIDATE", "FAILED", "WEIRD" })
        {
            var reason = PlanVersionVisibilityGate.BlockReasonFor(status);
            Assert.False(string.IsNullOrWhiteSpace(reason));
            Assert.Contains(status, reason, StringComparison.OrdinalIgnoreCase);
        }
    }
}
