using System;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **P4 跨资源择优：四层次序**（0号位 v2.16 §K07「既有合法候选跨资源比较及四层目标
/// 不能以 K01/K03 待批为由不做」）。
///
/// <para><see cref="PhaseFourLocalRepair.PickPreferredCandidateIndex"/> 是纯函数，
/// 这里直接打正反例，不依赖资源占用/日历夹具：</para>
/// <list type="number">
///   <item>按期 &gt; 不按期（哪怕不按期的完成更早）；</item>
///   <item>同为按期：显式偏好/锚点 &gt; 普通 → Priority 层 → 完成更早；</item>
///   <item>都不按期：完成更早 → 显式偏好/锚点 → Priority 层；</item>
///   <item>各项完全相同 ⇒ 保留原序靠前者（原序 = 偏好顺序）。</item>
/// </list>
/// <para>纯内存，不连库。</para>
/// </summary>
public class K07CrossResourceSelectionTests
{
    private static readonly DateTime T = new(2026, 12, 4, 8, 0, 0);

    private static (DateTime End, bool OnTime, bool Explicit, int Tier) C(
        double hour, bool onTime, bool isExplicit = false, int tier = 100)
        => (T.AddHours(hour), onTime, isExplicit, tier);

    [Fact]
    public void 空集_无胜者()
    {
        Assert.Equal(-1, PhaseFourLocalRepair.PickPreferredCandidateIndex(
            Array.Empty<(DateTime, bool, bool, int)>()));
    }

    [Fact]
    public void 按期优先_压过完成更早的不按期候选()
    {
        var winner = PhaseFourLocalRepair.PickPreferredCandidateIndex(new[]
        {
            C(1, onTime: false),    // 09:00 完成但不按期
            C(4, onTime: true)      // 12:00 完成且按期
        });

        Assert.Equal(1, winner);
    }

    [Fact]
    public void 同为按期_显式偏好压过完成更早()
    {
        var winner = PhaseFourLocalRepair.PickPreferredCandidateIndex(new[]
        {
            C(1, onTime: true, isExplicit: false, tier: 1),
            C(3, onTime: true, isExplicit: true, tier: 9)
        });

        Assert.Equal(1, winner);
    }

    [Fact]
    public void 同为按期且同类_Priority层小者优先_再比完成()
    {
        var byTier = PhaseFourLocalRepair.PickPreferredCandidateIndex(new[]
        {
            C(1, onTime: true, tier: 5),
            C(3, onTime: true, tier: 2)
        });
        Assert.Equal(1, byTier);

        var byEnd = PhaseFourLocalRepair.PickPreferredCandidateIndex(new[]
        {
            C(3, onTime: true, tier: 2),
            C(1, onTime: true, tier: 2)
        });
        Assert.Equal(1, byEnd);
    }

    [Fact]
    public void 都不按期_完成更早优先_显式偏好不再压过()
    {
        var winner = PhaseFourLocalRepair.PickPreferredCandidateIndex(new[]
        {
            C(9, onTime: false, isExplicit: true, tier: 1),
            C(5, onTime: false, isExplicit: false, tier: 7)
        });

        Assert.Equal(1, winner);
    }

    [Fact]
    public void 各项相同_保留原序靠前者()
    {
        var winner = PhaseFourLocalRepair.PickPreferredCandidateIndex(new[]
        {
            C(2, onTime: true, isExplicit: false, tier: 3),
            C(2, onTime: true, isExplicit: false, tier: 3)
        });

        Assert.Equal(0, winner);
    }
}
