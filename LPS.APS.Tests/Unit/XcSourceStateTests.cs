using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **XC 源状态三态**（`LoadXcFactsSafeAsync`）——0号位 v1.2 §6：
/// 「真实零与源不可用必须区别」「优先接通既有字段和 Issue」「不得把空表当真零」。
///
/// <para>本组用 **SYNTHETIC 委托**注入故障（不连库、不写任何表），钉子三件事：</para>
/// <list type="number">
/// <item>成功（含 0 行）⇒ `SourceUnavailable=false` —— 那是**真实零**，不是不可用；</item>
/// <item>传输层故障（`SqlException`/`TimeoutException`）⇒ `SourceUnavailable=true` 且回调被调用；</item>
/// <item>业务异常、以及调用方已请求取消 ⇒ **照旧上抛**，不得被当成源不可用吞掉。</item>
/// </list>
/// </summary>
public class XcSourceStateTests
{
    private static IReadOnlyDictionary<string, List<XcFact>> Empty() =>
        new Dictionary<string, List<XcFact>>(StringComparer.Ordinal);

    [Fact(DisplayName = "成功且 0 行 ⇒ 真实零（SourceUnavailable=false）")]
    public async Task SuccessWithZeroRows_IsRealZero()
    {
        var flagged = false;
        var (facts, unavailable) = await PeggingOrchestrator.LoadXcFactsSafeAsync(
            () => Task.FromResult(Empty()), CancellationToken.None, _ => flagged = true);

        facts.Should().BeEmpty();
        unavailable.Should().BeFalse("查询成功但没有余额＝真实零，不能标成源不可用");
        flagged.Should().BeFalse();
    }

    [Fact(DisplayName = "传输层超时 ⇒ SourceUnavailable=true 且回调被调用")]
    public async Task Timeout_DegradesToUnavailable()
    {
        var flagged = false;
        var (facts, unavailable) = await PeggingOrchestrator.LoadXcFactsSafeAsync(
            () => throw new TimeoutException("simulated"),
            CancellationToken.None, _ => flagged = true);

        facts.Should().BeEmpty();
        unavailable.Should().BeTrue();
        flagged.Should().BeTrue();
    }

    [Fact(DisplayName = "业务异常（非传输层）⇒ 上抛，不降级")]
    public async Task BusinessException_Rethrows()
    {
        var flagged = false;
        var act = async () => await PeggingOrchestrator.LoadXcFactsSafeAsync(
            () => throw new InvalidOperationException("batch identity mismatch"),
            CancellationToken.None, _ => flagged = true);

        await act.Should().ThrowAsync<InvalidOperationException>();
        flagged.Should().BeFalse("业务一致性失败不是源不可用，不能降级");
    }

    [Fact(DisplayName = "调用方已取消 ⇒ 上抛取消，不降级")]
    public async Task Cancelled_Rethrows()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var flagged = false;

        var act = async () => await PeggingOrchestrator.LoadXcFactsSafeAsync(
            () => throw new OperationCanceledException(cts.Token),
            cts.Token, _ => flagged = true);

        await act.Should().ThrowAsync<OperationCanceledException>();
        flagged.Should().BeFalse();
    }

    [Fact(DisplayName = "成功且有正余额 ⇒ 事实原样返回、不降级")]
    public async Task SuccessWithRows_PassesFactsThrough()
    {
        var map = new Dictionary<string, List<XcFact>>(StringComparer.Ordinal)
        {
            ["PI-1"] = new() { new XcFact { ProductionInstructionNo = "PI-1", Quantity = 200m } }
        };

        var (facts, unavailable) = await PeggingOrchestrator.LoadXcFactsSafeAsync(
            () => Task.FromResult<IReadOnlyDictionary<string, List<XcFact>>>(map),
            CancellationToken.None, _ => { });

        unavailable.Should().BeFalse();
        facts["PI-1"].Should().ContainSingle();
        facts["PI-1"][0].Quantity.Should().Be(200m);
    }
}
