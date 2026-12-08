using System;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **K07 P2 接入：占用窗 → 产品身份**（<see cref="ResourceProductTimeline.TryGetMaterialAtEnd"/>）。
///
/// <para>P2 的占用表只存 <c>TimeWindow</c>（无产品），而统一原语做两侧 Setup 需要**真实前/后邻居的产品**。
/// 身份来源 = 产品时间线里 `(PlannedEndTime, MaterialId)`：同一 Task 的占用窗 `End` 就是它的 `PlannedEndTime`。</para>
///
/// <para>钉住四条：</para>
/// <list type="number">
///   <item>End 全等命中；End 对不上 ⇒ 取不到（不拿「更早那条」冒充，那是 <c>GetPrevMaterial</c> 的语义）；</item>
///   <item>同一 End 上有**多个不同产品** ⇒ 判歧义、返回 false（调用方置 null ⇒ 原语判 SetupUnverified）；</item>
///   <item>同 End 同产品的多条登记：删一条仍算在场，删光才算不在；</item>
///   <item>基线登记的墓碑（>256 次写入后压缩进基线）同样生效。</item>
/// </list>
/// <para>纯内存，不连库。</para>
/// </summary>
public class ResourceProductTimelineEndLookupTests
{
    private static readonly DateTime T0 = new(2026, 12, 4, 8, 0, 0);

    [Fact]
    public void End全等_取到产品身份()
    {
        var timeline = new ResourceProductTimeline();
        timeline.Place(1, T0.AddHours(1), 10);

        Assert.True(timeline.TryGetMaterialAtEnd(1, T0.AddHours(1), out var material));
        Assert.Equal(10, material);
    }

    [Fact]
    public void End对不上_取不到_不拿更早那条冒充()
    {
        var timeline = new ResourceProductTimeline();
        timeline.Place(1, T0.AddHours(1), 10);

        Assert.False(timeline.TryGetMaterialAtEnd(1, T0.AddHours(2), out _));
        Assert.False(timeline.TryGetMaterialAtEnd(2, T0.AddHours(1), out _));   // 别的资源
    }

    [Fact]
    public void 同End多产品_判歧义()
    {
        var timeline = new ResourceProductTimeline();
        timeline.Place(1, T0.AddHours(1), 10);
        timeline.Place(1, T0.AddHours(1), 11);

        Assert.False(timeline.TryGetMaterialAtEnd(1, T0.AddHours(1), out _));
    }

    [Fact]
    public void 同End同产品_删一条仍算在场_删光才不在()
    {
        var timeline = new ResourceProductTimeline();
        timeline.Place(1, T0.AddHours(1), 10);
        timeline.Place(1, T0.AddHours(1), 10);

        timeline.Remove(1, T0.AddHours(1), 10);
        Assert.True(timeline.TryGetMaterialAtEnd(1, T0.AddHours(1), out var material));
        Assert.Equal(10, material);

        timeline.Remove(1, T0.AddHours(1), 10);
        Assert.False(timeline.TryGetMaterialAtEnd(1, T0.AddHours(1), out _));
    }

    [Fact]
    public void 压缩进基线后的墓碑_同样生效()
    {
        var timeline = new ResourceProductTimeline();
        // 超过 CompactThreshold(256) ⇒ 增量被压回只读基线；此后的删除只能走墓碑分支。
        for (var i = 0; i < 300; i++)
        {
            timeline.Place(1, T0.AddMinutes(i), 10);
        }

        Assert.True(timeline.TryGetMaterialAtEnd(1, T0.AddMinutes(5), out var material));
        Assert.Equal(10, material);

        timeline.Remove(1, T0.AddMinutes(5), 10);

        Assert.False(timeline.TryGetMaterialAtEnd(1, T0.AddMinutes(5), out _));
    }
}
