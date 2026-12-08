using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LPS.APS.Core.Dto;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **「仅计时」不得记为「未排」**（0号位 2026-11-24 三桶互斥闭合；E-12 的 SEF 侧漏口）。
///
/// <para><b>为什么必须钉</b>：PV999692 实查发现 `RECONCILIATION_REMAINDER` 7,702 条里
/// **6,531 条其实是合法 `TIMING_ONLY`**（无 Task、按 Stage LT 只出时间）。旧算法 `U = NetOutputQty − ΣATS`，
/// 而仅计时需求 `ΣATS = 0` ⇒ 被算成整单未排、写成 `Severity=ERROR`，与 A34 的 `TimingOnlyQty` **重复记账**。
/// 逐条硬证据：这 6,531 条的 SEF `U` 与同需求 A34 `TimingOnlyQty` **6,531/6,531 完全相等**。</para>
///
/// <para><b>本类只测判据本身</b>（与生产同一套条件），不连库、不建 DTO 全链路：</para>
/// <list type="bullet">
/// <item>有 Task ⇒ 不是仅计时（即使给了时间）；</item>
/// <item>无 Task + 有合法段 ⇒ 仅计时 ⇒ 排除；</item>
/// <item>无 Task + **无段** ⇒ A34 不产行 ⇒ **不算仅计时**，仍留在对账残差里；</item>
/// <item>无时间事实 ⇒ 不算仅计时。</item>
/// </list>
/// </summary>
public class TimingOnlyNotCountedAsUnscheduledTests
{
    private static DemandCompletionFact Fact(string key, bool withSegments, bool? certain = true)
        => new()
        {
            LogicalDemandKey = key,
            MaterialId = 1,
            CompletionTime = new DateTime(2026, 12, 1, 8, 0, 0),
            AvailableTime = new DateTime(2026, 12, 1, 8, 0, 0),
            CompletionTimeCertain = certain,
            StageTimings = withSegments
                ? new[]
                {
                    new StageTimingSegmentFact
                    {
                        StageCode = "CN_MACH",
                        StartTime = new DateTime(2026, 12, 1, 8, 0, 0),
                        EndTime = new DateTime(2026, 12, 1, 10, 0, 0),
                        LeadTimeHours = 2m,
                        MatchLevel = "DEPT_EXACT"
                    }
                }
                : Array.Empty<StageTimingSegmentFact>()
        };

    /// <summary>与生产同一判据（`PeggingOrchestrator.remainderRows` 的 `timingOnlyKeys`）。</summary>
    private static HashSet<string> TimingOnlyKeys(
        IEnumerable<string> taskDemandKeys, IEnumerable<DemandCompletionFact> completions)
    {
        var taskSet = taskDemandKeys.Where(k => !string.IsNullOrEmpty(k))
                                    .ToHashSet(StringComparer.Ordinal);
        return completions
            .Where(c => !string.IsNullOrEmpty(c.LogicalDemandKey)
                        && !taskSet.Contains(c.LogicalDemandKey)
                        && c.StageTimings is { Count: > 0 }
                        // 2026-12-03（1号位 §四）：时间必须可信，否则不是合法仅计时。
                        && c.CompletionTimeCertain == true)
            .Select(c => c.LogicalDemandKey)
            .ToHashSet(StringComparer.Ordinal);
    }

    [Fact]
    public void 无Task且有段_计为仅计时_不进未排()
    {
        var keys = TimingOnlyKeys(Array.Empty<string>(), new[] { Fact("K1", withSegments: true) });

        keys.Should().Contain("K1", "无 Task + 有合法段 ⇒ A34 会判 TIMING_ONLY，未排账必须让位");
    }

    [Fact]
    public void 有Task_即使给了时间也不算仅计时()
    {
        var keys = TimingOnlyKeys(new[] { "K1" }, new[] { Fact("K1", withSegments: true) });

        keys.Should().BeEmpty("有真实 Task ⇒ A34 判 TASK_WITH_TIMING，其量由 ATS 承载");
    }

    [Fact]
    public void 无Task但无段_不算仅计时_仍留对账残差()
    {
        var keys = TimingOnlyKeys(Array.Empty<string>(), new[] { Fact("K1", withSegments: false) });

        keys.Should().BeEmpty("无段 ⇒ A34 不产行 ⇒ 不是合法仅计时，否则会把这笔量从两边都抹掉");
    }

    [Fact]
    public void 无任何时间事实_不算仅计时()
    {
        var keys = TimingOnlyKeys(Array.Empty<string>(), Array.Empty<DemandCompletionFact>());

        keys.Should().BeEmpty();
    }

    [Fact]
    public void 有段但时间不可信_不算仅计时_仍记未排()
    {
        var keys = TimingOnlyKeys(
            Array.Empty<string>(), new[] { Fact("K1", withSegments: true, certain: false) });

        keys.Should().BeEmpty(
            "有段但 CompletionTimeCertain=false（缺 LT／缺合法 WORK 窗）⇒ S-008 不可作确定可用，"
            + "1号位 I-06 按真未排带 U 出口；当成仅计时会把这笔量静默抹掉");
    }

    [Fact]
    public void 有段但时间未标注_按现状不算合法仅计时()
    {
        var keys = TimingOnlyKeys(
            Array.Empty<string>(), new[] { Fact("K1", withSegments: true, certain: null) });

        keys.Should().BeEmpty("null 只服务旧载荷兼容；未标注 ≠ 可信，不得据此少记未排");
    }

    [Fact]
    public void 混合场景_只剔仅计时那一条()
    {
        var keys = TimingOnlyKeys(
            new[] { "K_task" },
            new[] { Fact("K_task", true), Fact("K_only", true), Fact("K_noseg", false) });

        keys.Should().Equal(new[] { "K_only" },
            "有 Task 的归 ATS、无段的归真残差，只有『无 Task 且有段』才让位给 A34 TimingOnlyQty");
    }
}
