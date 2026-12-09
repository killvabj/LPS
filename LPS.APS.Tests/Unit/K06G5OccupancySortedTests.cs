using System;
using System.Collections.Generic;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **G5 优化护栏（r14899）**：占用表「有序自检改增量」后，无序表仍必须得到与有序表**相同**的槽。
///
/// <para>背景：`FindForwardSlot` 原来每次调用都对整条占用列表做 O(窗口数) 的有序自检；
/// 现改为按列表实例记「已核水位 + 末元素指纹」的增量核验。若增量逻辑把无序表误判为有序，
/// 二分定位会落在错误位置 ⇒ **安静排错槽**。本组用「同一组窗口、两种写入顺序」钉死等价性。</para>
///
/// <para>纯内存、不连库。</para>
/// </summary>
public sealed class K06G5OccupancySortedTests
{
    private const int ResourceId = 9001;
    private static readonly DateTime Base = new(2026, 12, 10, 8, 0, 0);

    private static ConstraintContext Constraints()
    {
        var constraints = new ConstraintContext
        {
            // 资源定义校验不启用（旧夹具形态），专测找槽本体。
            ResourcesPayloadPresent = false
        };
        constraints.ResourceCalendars[ResourceId] = new List<TimeWindow>
        {
            new(Base, Base.AddDays(30))
        };
        return constraints;
    }

    private static List<TimeWindow> Windows()
        => new()
        {
            new(Base.AddHours(1), Base.AddHours(2)),
            new(Base.AddHours(3), Base.AddHours(4)),
            new(Base.AddHours(5), Base.AddHours(6)),
            new(Base.AddHours(7), Base.AddHours(8))
        };

    /// <summary>
    /// 同一组窗口：**升序写入** vs **乱序写入**，找槽结果必须一致（1 小时时长从 8:00 起应落在 8:00–9:00）。
    /// 反证性：若增量自检把乱序表当有序，二分会落到错误位置，本断言红。
    /// </summary>
    [Fact]
    public void 同一组窗口_升序与乱序写入_找槽结果一致()
    {
        var sorted = new Dictionary<int, List<TimeWindow>> { [ResourceId] = Windows() };

        var shuffledWindows = Windows();
        shuffledWindows.Reverse();
        var shuffled = new Dictionary<int, List<TimeWindow>> { [ResourceId] = shuffledWindows };

        var fromSorted = PhaseFourLocalRepair.FindForwardSlot(
            Base, TimeSpan.FromHours(1), ResourceId, Constraints(), sorted, Base.AddDays(30));
        var fromShuffled = PhaseFourLocalRepair.FindForwardSlot(
            Base, TimeSpan.FromHours(1), ResourceId, Constraints(), shuffled, Base.AddDays(30));

        Assert.NotNull(fromSorted);
        Assert.NotNull(fromShuffled);
        Assert.Equal(fromSorted!.Value.Start, fromShuffled!.Value.Start);
        Assert.Equal(fromSorted.Value.End, fromShuffled.Value.End);
        Assert.Equal(Base, fromSorted.Value.Start);   // 8:00–9:00 空闲

        // 乱序表被**原地重排**为升序（增量自检发现无序后的原路径不变）。
        var after = shuffled[ResourceId];
        for (var i = 1; i < after.Count; i++)
        {
            Assert.True(after[i].Start >= after[i - 1].Start);
        }
    }

    /// <summary>
    /// 增量水位路径：先查一次建立水位，**插入一个更晚的占用窗**后再查，
    /// 结果必须按新表重算（不能因为「已核过前缀」而漏掉新插入的占用）。
    /// </summary>
    [Fact]
    public void 已核水位后再插入窗口_结果按新表重算()
    {
        var occupancy = new Dictionary<int, List<TimeWindow>> { [ResourceId] = Windows() };
        var constraints = Constraints();

        var first = PhaseFourLocalRepair.FindForwardSlot(
            Base.AddHours(7.5), TimeSpan.FromHours(1), ResourceId, constraints, occupancy, Base.AddDays(30));
        Assert.Equal(Base.AddHours(8), first!.Value.Start);

        // 插入一个 8:30–10:00 的占用窗（落在原空闲段中间）。
        PhaseTwoInitialScheduler.AddOccupancyWindow(
            occupancy, null, ResourceId, new TimeWindow(Base.AddHours(8.5), Base.AddHours(10)));

        var second = PhaseFourLocalRepair.FindForwardSlot(
            Base.AddHours(7.5), TimeSpan.FromHours(1), ResourceId, constraints, occupancy, Base.AddDays(30));

        Assert.Equal(Base.AddHours(10), second!.Value.Start);
    }
}
