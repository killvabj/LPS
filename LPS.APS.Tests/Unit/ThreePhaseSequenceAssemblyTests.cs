using System.Linq;
using FluentAssertions;
using LPS.APS.Application.Services;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **三段竞争顺序拼装**（PM 2026-11-29 §十 ③④ 取证；AE-001「三轮互不混池」）。
///
/// 锁死两条硬规则：
///   · 段间顺序 = Round1 → Round2 → Round3，Round2 接在 Round1 之后、Round3 接在 Round2 之后；
///   · **Round3 内部：合法孤儿 SH 一律排在孤儿 MTS 之前**，与任何排序配置无关。
///
/// 纯内存，不触库。
/// </summary>
public class ThreePhaseSequenceAssemblyTests
{
    [Fact]
    public void 三段按序编号_R1_R2_R3连续()
    {
        var seq = PeggingOrchestrator.BuildThreePhaseSequence(
            round1OrderIdsInSequence: new long[] { 11, 12 },
            round2OrderIds: new long[] { 21 },
            orphanShOrderIds: new long[] { 31 },
            round3MtsOrderIdsInSequence: new long[] { 32, 33 });

        seq[11].Should().Be(1);
        seq[12].Should().Be(2);
        seq[21].Should().Be(3);
        seq[31].Should().Be(4);
        seq[32].Should().Be(5);
        seq[33].Should().Be(6);
    }

    [Fact]
    public void 孤儿SH一律先于孤儿MTS()
    {
        var seq = PeggingOrchestrator.BuildThreePhaseSequence(
            round1OrderIdsInSequence: new long[] { 11 },
            round2OrderIds: System.Array.Empty<long>(),
            orphanShOrderIds: new long[] { 91, 92 },
            round3MtsOrderIdsInSequence: new long[] { 81, 82, 83 });

        seq[91].Should().BeLessThan(seq[81], "孤儿 SH 必须在孤儿 MTS 之前（AE-001）");
        seq[92].Should().BeLessThan(seq[81], "多个孤儿 SH 也全部先于任何一个孤儿 MTS");
        seq.Keys.Should().HaveCount(6);
        seq.Values.Should().BeEquivalentTo(new[] { 1, 2, 3, 4, 5, 6 }, o => o.WithStrictOrdering());
    }

    [Fact]
    public void Round1内部顺序保持传入次序()
    {
        var seq = PeggingOrchestrator.BuildThreePhaseSequence(
            round1OrderIdsInSequence: new long[] { 103, 101, 102 },
            round2OrderIds: System.Array.Empty<long>(),
            orphanShOrderIds: System.Array.Empty<long>(),
            round3MtsOrderIdsInSequence: System.Array.Empty<long>());

        seq[103].Should().Be(1, "调用方已按 DemandSequence 预排序，本函数不得重排");
        seq[101].Should().Be(2);
        seq[102].Should().Be(3);
    }

    [Fact]
    public void 空段不影响后续编号连续性()
    {
        var seq = PeggingOrchestrator.BuildThreePhaseSequence(
            round1OrderIdsInSequence: new long[] { 1 },
            round2OrderIds: System.Array.Empty<long>(),
            orphanShOrderIds: System.Array.Empty<long>(),
            round3MtsOrderIdsInSequence: new long[] { 2 });

        seq[1].Should().Be(1);
        seq[2].Should().Be(2, "R2／孤儿SH 为空时不得留空号");
    }

    [Fact]
    public void 同输入两趟结果一致()
    {
        var first = PeggingOrchestrator.BuildThreePhaseSequence(
            new long[] { 1, 2 }, new long[] { 3 }, new long[] { 4 }, new long[] { 5, 6 });
        var second = PeggingOrchestrator.BuildThreePhaseSequence(
            new long[] { 1, 2 }, new long[] { 3 }, new long[] { 4 }, new long[] { 5, 6 });

        second.Should().BeEquivalentTo(first);
    }
}
