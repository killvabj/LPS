using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Entities.APS;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **冲刺 v1.9 CAL-1/2/3 固定例补缺**（2号位主责：合成/投影侧）。
///
/// 既有覆盖（ResourceCalendarResolverTests 76 例／DepartmentWorkWindowProjectorTests／
/// CrossFactoryWorkWindowTests／DepartmentWorkWindowScopeTests，96/96 过）已钉死三级继承、
/// OFF 不复活、授权例外、同层冲突、跨厂实际 Stage 厂等主体语义。本文件只补 v1.9 点名而既有
/// 用例未显式覆盖的缺口：
///   CAL-1：人工槽（合成运行时键）与设备**同样**走三级继承；0.1/1.95 分钟级微小窗口合法可用；
///   CAL-2：人工槽归属不可靠不解析上级、自身 OFF 硬排除；
///   CAL-3：软边界 +180 两载体同常量，G-2 投影在 planningEnd 之后至 +180 仍出窗口（不截断）。
/// 纯函数、不触库。失败即最小修；通过则「已正确不改」。
/// </summary>
public class CalSprintFixedCaseTests
{
    private static readonly DateTime D = new(2026, 10, 13); // 周二
    private const int FactoryId = 3;
    private const int DeptId = 30;
    private const string ManualKey = "1000000042"; // 1e9 + ManualSlotId(42) 合成运行时键

    private static ResourceCalendarResolver.LevelWindow Work(DateTime s, DateTime e)
        => new() { Start = s, End = e, IsAvailable = true };

    private static ResourceCalendarResolver.LevelWindow Off(DateTime s, DateTime e)
        => new() { Start = s, End = e, IsAvailable = false };

    private static ResourceCalendarResolver.ResourceCalendarInput Res(
        string key, int? factory, int? dept,
        params ResourceCalendarResolver.LevelWindow[] own)
        => new() { Key = key, FactoryId = factory, DepartmentId = dept, OwnWindows = own };

    private static ProductionWorkCalendarSlot Upper(
        string scopeType, int factoryId, int? deptId, byte? weekdayIso, DateTime? workDate,
        string state, TimeSpan? startAt, TimeSpan? endAt,
        bool allowLowerOverride = false, bool isAuthorizedOverride = false)
        => new()
        {
            ScopeType = scopeType,
            FactoryId = factoryId,
            ProductionDepartmentId = deptId,
            WeekdayIso = weekdayIso,
            WorkDate = workDate,
            WorkState = state,
            StartAt = startAt,
            EndAt = endAt,
            AllowLowerOverride = allowLowerOverride,
            IsAuthorizedOverride = isAuthorizedOverride,
            EffectiveFrom = new DateTime(2020, 1, 1),
            EffectiveTo = null,
            IsActive = true
        };

    private static ProductionWorkCalendarSlot FactoryWork(byte weekdayIso, int fromHour, int toHour)
        => Upper("FACTORY", FactoryId, null, weekdayIso, null, "WORK",
                 TimeSpan.FromHours(fromHour), TimeSpan.FromHours(toHour));

    private static ProductionWorkCalendarSlot DeptWork(byte weekdayIso, int fromHour, int toHour)
        => Upper("DEPARTMENT", FactoryId, DeptId, weekdayIso, null, "WORK",
                 TimeSpan.FromHours(fromHour), TimeSpan.FromHours(toHour));

    // ── CAL-1：人工槽同样走三级继承 ─────────────────────────────────────

    [Fact]
    public void CAL1_人工槽本级MISSING_继承部门WORK()
    {
        var r = ResourceCalendarResolver.Resolve(
            new[] { FactoryWork(2, 0, 24), DeptWork(2, 8, 17) },
            new[] { Res(ManualKey, FactoryId, DeptId) }, D, D);

        r.Calendars.Should().ContainKey(ManualKey);
        var w = r.Calendars[ManualKey].Should().ContainSingle().Subject;
        w.Start.Should().Be(D.AddHours(8));
        w.End.Should().Be(D.AddHours(17));
        w.Source.Should().Be(ResourceCalendarResolver.CalendarLevel.Department);
        r.ResourcesWithInheritedWindow.Should().Be(1);
    }

    [Fact]
    public void CAL1_人工槽本级与部门均MISSING_继承工厂WORK()
    {
        var r = ResourceCalendarResolver.Resolve(
            new[] { FactoryWork(2, 6, 22) },
            new[] { Res(ManualKey, FactoryId, DeptId) }, D, D);

        var w = r.Calendars[ManualKey].Should().ContainSingle().Subject;
        w.Start.Should().Be(D.AddHours(6));
        w.End.Should().Be(D.AddHours(22));
        w.Source.Should().Be(ResourceCalendarResolver.CalendarLevel.Factory);
    }

    [Fact]
    public void CAL1_人工槽与设备同输入同结果_合成键不改变语义()
    {
        var upper = new[] { FactoryWork(2, 0, 24), DeptWork(2, 8, 17) };
        var device = ResourceCalendarResolver.Resolve(upper, new[] { Res("12406", FactoryId, DeptId) }, D, D);
        var manual = ResourceCalendarResolver.Resolve(upper, new[] { Res(ManualKey, FactoryId, DeptId) }, D, D);

        manual.Calendars[ManualKey].Select(w => (w.Start, w.End, w.Source))
            .Should().Equal(device.Calendars["12406"].Select(w => (w.Start, w.End, w.Source)));
    }

    // ── CAL-1：分钟级微小窗口合法可用（0.1 / 1.95 分钟）─────────────────

    [Fact]
    public void CAL1_本级01分钟与195分钟窗口_原样保留不被抹零()
    {
        var tiny1 = Work(D.AddHours(9), D.AddHours(9).AddMinutes(0.1));
        var tiny2 = Work(D.AddHours(10), D.AddHours(10).AddMinutes(1.95));
        var r = ResourceCalendarResolver.Resolve(
            new[] { FactoryWork(2, 8, 17) },
            new[] { Res("12406", FactoryId, DeptId, tiny1, tiny2) }, D, D);

        var wins = r.Calendars["12406"];
        wins.Should().HaveCount(2);
        wins[0].End.Should().Be(D.AddHours(9).AddMinutes(0.1));
        wins[1].End.Should().Be(D.AddHours(10).AddMinutes(1.95));
        wins.Should().OnlyContain(w => w.End > w.Start, "微小窗口仍是合法可用时间，不得抹零或丢弃");
    }

    // ── CAL-2：人工槽 OFF 硬排除 / 归属不可靠 ───────────────────────────

    [Fact]
    public void CAL2_人工槽自身OFF_上级WORK不得复活()
    {
        var r = ResourceCalendarResolver.Resolve(
            new[] { FactoryWork(2, 0, 24), DeptWork(2, 8, 17) },
            new[] { Res(ManualKey, FactoryId, DeptId, Off(D, D.AddDays(1))) }, D, D);

        r.Calendars.Should().NotContainKey(ManualKey, "人工槽自身 OFF 是硬排除，与设备同口径");
        r.ResourcesWithoutAnyWindow.Should().Be(1);
    }

    [Fact]
    public void CAL2_人工槽归属不可靠_不解析上级_按本级出窗口并计诊断()
    {
        var r = ResourceCalendarResolver.Resolve(
            new[] { FactoryWork(2, 0, 24) },
            new[] { Res(ManualKey, null, null, Work(D.AddHours(8), D.AddHours(12))) }, D, D);

        var w = r.Calendars[ManualKey].Should().ContainSingle().Subject;
        w.Start.Should().Be(D.AddHours(8));
        w.Source.Should().Be(ResourceCalendarResolver.CalendarLevel.Resource);
        r.ResourcesWithUnreliableOwnership.Should().Be(1);
    }

    // ── CAL-3：软边界 +180 两载体同口径、G-2 投影不截断 ─────────────────

    [Fact]
    public void CAL3_软边界常量180_G2投影在计划期后仍出窗口()
    {
        SchedulingHorizonPolicy.SoftBoundaryCalendarBufferDays.Should().Be(180);

        var planningEnd = D.AddDays(90);
        var horizonEnd = planningEnd.AddDays(SchedulingHorizonPolicy.SoftBoundaryCalendarBufferDays);

        // 工厂周重复 WORK（周一~周五 8-17）；投影到 planningEnd+180
        var rows = Enumerable.Range(1, 5).Select(i =>
            Upper("FACTORY", FactoryId, null, (byte)i, null, "WORK",
                  TimeSpan.FromHours(8), TimeSpan.FromHours(17))).ToList();

        var proj = DepartmentWorkWindowProjector.Project(
            rows,
            new Dictionary<int, int> { [DeptId] = FactoryId },
            new[] { DeptId }, new[] { FactoryId },
            D, horizonEnd);

        proj.HorizonInvalid.Should().BeFalse();
        var beyond = proj.Windows.Where(w => w.Start.Date > planningEnd).ToList();
        beyond.Should().NotBeEmpty("软边界 +180 内的日期必须投影，G-2 与资源日历同常量不得短少");
        beyond.Max(w => w.Start.Date).Should().BeOnOrAfter(horizonEnd.AddDays(-7));
        // 计划期外窗口与期内同形（8-17），不因越界被裁
        beyond.Should().OnlyContain(w => w.Start.TimeOfDay == TimeSpan.FromHours(8) && w.End.TimeOfDay == TimeSpan.FromHours(17));
    }

    [Fact]
    public void CAL3_资源日历同horizon_周重复展开到加180()
    {
        var planningEnd = D.AddDays(90);
        var horizonEnd = planningEnd.AddDays(SchedulingHorizonPolicy.SoftBoundaryCalendarBufferDays);
        var r = ResourceCalendarResolver.Resolve(
            new[] { FactoryWork(2, 8, 17) }, // 每周二
            new[] { Res("12406", FactoryId, DeptId) }, D, horizonEnd);

        var wins = r.Calendars["12406"];
        wins.Max(w => w.Start.Date).Should().BeOnOrAfter(horizonEnd.AddDays(-7));
        wins.Should().OnlyContain(w => w.Start.Hour == 8 && w.End.Hour == 17);
    }
}