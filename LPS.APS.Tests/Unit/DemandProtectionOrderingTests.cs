using System.Collections.Generic;
using System.Linq;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// 需求保护＝**Round1 内最前置优先组**（0号位 2026-11-30 §1）。
/// 只验证“稳定分区”：受保护整体前置、组内保持原排序；不改任何其它字段。
/// </summary>
public class DemandProtectionOrderingTests
{
    private static UpstreamDemand D(string key, bool isProtected) => new()
    {
        DemandKey = key,
        ProtectionStatus = isProtected
            ? DemandProtectionTriggerEvaluator.ProtectedStatus
            : DemandProtectionTriggerEvaluator.UnprotectedStatus
    };

    [Fact(DisplayName = "无受保护 ⇒ 顺序原样")]
    public void NoneProtected_Unchanged()
    {
        var input = new List<UpstreamDemand> { D("A", false), D("B", false), D("C", false) };
        var output = DemandProtectionOrdering.ProtectedFirst(input);

        Assert.Equal(new[] { "A", "B", "C" }, output.Select(d => d.DemandKey));
    }

    [Fact(DisplayName = "混合 ⇒ 受保护整体前置，组内与普通组内顺序都不变")]
    public void Mixed_ProtectedFirst_StableWithinGroups()
    {
        var input = new List<UpstreamDemand>
        {
            D("U1", false), D("P1", true), D("U2", false), D("P2", true), D("U3", false)
        };
        var output = DemandProtectionOrdering.ProtectedFirst(input);

        Assert.Equal(new[] { "P1", "P2", "U1", "U2", "U3" }, output.Select(d => d.DemandKey));
    }

    [Fact(DisplayName = "全部受保护 ⇒ 顺序不变")]
    public void AllProtected_Unchanged()
    {
        var input = new List<UpstreamDemand> { D("A", true), D("B", true) };
        var output = DemandProtectionOrdering.ProtectedFirst(input);

        Assert.Equal(new[] { "A", "B" }, output.Select(d => d.DemandKey));
    }

    // ── 真实入口组合：排序器 + 保护前置（生产同一函数）────────────────────
    private static readonly DemandPriorityExecutor Executor =
        new(NullLogger<DemandPriorityExecutor>.Instance);

    private static PrioritySegmentConfig Segment()
        => new()
        {
            SegmentOrder = 1,
            IsEnabled = true,
            MatchConditions = Array.Empty<MatchCondition>(),
            SortFields = new List<SortField> { new() { FieldName = "DUEDATE", Direction = "ASC" } },
            StableTieBreakFields = new List<string>()
        };

    private static UpstreamDemand Ord(string key, long canonicalId, DateTime due, bool isProtected)
        => new()
        {
            DemandKey = key,
            OrderCanonicalId = canonicalId,
            DueDate = due,
            OrderType = "SALES_ORDER",
            ProtectionStatus = isProtected
                ? DemandProtectionTriggerEvaluator.ProtectedStatus
                : DemandProtectionTriggerEvaluator.UnprotectedStatus
        };

    [Fact(DisplayName = "Round1：未保护 EXPEDITE 先排，但保护 SO 仍整体前置")]
    public void Round1_ProtectedSoBeforeExpedite()
    {
        var demands = new List<UpstreamDemand>
        {
            Ord("A-PROTECTED", 1, new DateTime(2026, 12, 2), true),
            Ord("B-EXPEDITE", 2, new DateTime(2026, 12, 1), false)
        };
        var expedite = new HashSet<long> { 2 };

        var sorted = DemandProtectionOrdering.SortRoundWithProtection(
            Executor, demands, new DemandPriorityConfig { Segments = new[] { Segment() } },
            expedite, round: 1);

        Assert.Equal(new[] { "A-PROTECTED", "B-EXPEDITE" }, sorted.Select(d => d.DemandKey));
    }

    [Fact(DisplayName = "多个保护 SO：组内仍按原配置排序（交期升序）")]
    public void MultipleProtected_KeepOriginalOrderWithinGroup()
    {
        var demands = new List<UpstreamDemand>
        {
            Ord("P-LATE", 1, new DateTime(2027, 1, 2), true),
            Ord("U-MID", 2, new DateTime(2026, 12, 31), false),
            Ord("P-EARLY", 3, new DateTime(2027, 1, 1), true)
        };

        var sorted = DemandProtectionOrdering.SortRoundWithProtection(
            Executor, demands, new DemandPriorityConfig { Segments = new[] { Segment() } },
            null, round: 1);

        Assert.Equal(new[] { "P-EARLY", "P-LATE", "U-MID" }, sorted.Select(d => d.DemandKey));
    }

    [Fact(DisplayName = "Round3 不做保护分区（顺序完全按原配置）")]
    public void Round3_NoProtectionPartition()
    {
        var demands = new List<UpstreamDemand>
        {
            Ord("A-PROTECTED", 1, new DateTime(2026, 12, 2), true),
            Ord("B-UNPROTECTED", 2, new DateTime(2026, 12, 1), false)
        };

        var sorted = DemandProtectionOrdering.SortRoundWithProtection(
            Executor, demands, new DemandPriorityConfig { Segments = new[] { Segment() } },
            null, round: 3);

        Assert.Equal(new[] { "B-UNPROTECTED", "A-PROTECTED" }, sorted.Select(d => d.DemandKey));
    }
}
