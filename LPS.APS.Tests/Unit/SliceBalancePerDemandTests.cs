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
/// **逐 Slice 余额／原片身份**（0号位《逐Slice独立核证最小整改执行函 v1.2》§1/§3）。
///
/// <para>同一 PI/WO 被多个相容需求承接时，各原片只能扣「自身 SliceQty − 已消费」，
/// 累计分布须等于各原片真实量（NC60/精修40、Q30+70 ⇒ 60/40，**不是 90/10**）；
/// 原片身份（#S 稳定序号）、ContinuationKey、资源软偏好回填不裂、不错位。</para>
/// </summary>
public class SliceBalancePerDemandTests
{
    private static LogicalProductionDemand Demand(string key, decimal netQty, string pi = "PI1")
        => new()
        {
            LogicalDemandKey = key,
            PlanVersionId = 999,
            DomainKey = "D",
            AllocationSequence = 1,
            DemandKey = "D1",
            MaterialId = 1001,
            FactoryId = 3,
            FactoryCode = "BJ",
            StartStageCode = "CN_MACH",
            NetOutputQty = netQty,
            PlannedProcessQty = netQty,
            ProductionInstructionNo = pi,
            IsContinuation = false
        };

    private static ExistingExecutionSliceDto Slice(string op, decimal qty, string? resource = null, string? issue = null)
        => new()
        {
            StartStageCode = "CN_MACH",
            StartOperationCode = op,
            StartOperationName = op,
            SliceQty = qty,
            LastReportResourceCode = resource,
            IssueCode = issue
        };

    private static ExistingExecutionContextDto Ctx(string wo, IReadOnlyList<ExistingExecutionSliceDto> slices, string? route = "R01", int? path = 1)
        => new()
        {
            ProductionInstructionNo = "PI1",
            MESWorkOrderNo = wo,
            WorkOrderStatus = "IN_PROGRESS",
            StartStageCode = "CN_MACH",
            RouteCode = route,
            PathId = path,
            DerivedRemainingQty = slices.Sum(s => s.SliceQty),
            Slices = slices
        };

    private static Dictionary<string, IReadOnlyList<ExistingExecutionContextDto>> ByPi(ExistingExecutionContextDto ctx)
        => new(StringComparer.Ordinal) { ["PI1"] = new[] { ctx } };

    private static Dictionary<string, decimal> Root(decimal v)
        => new(StringComparer.Ordinal) { ["PI1"] = v };

    /// <summary>按原片序号（#S{n}，单片裸键记 0）累计各片净量；数组按工单片数定长（无需求的片记 0）。</summary>
    private static decimal[] PerSliceCumulative(List<LogicalProductionDemand> demands, int sliceCount)
    {
        var sums = new decimal[Math.Max(sliceCount, 1)];
        foreach (var d in demands.Where(d => d.IsContinuation))
            sums[SliceIndexOf(d.LogicalDemandKey)] += d.NetOutputQty;
        return sums;
    }

    private static int SliceIndexOf(string key)
    {
        var h = key.LastIndexOf("#S", StringComparison.Ordinal);
        return h >= 0 && int.TryParse(key[(h + 2)..], out var n) && n >= 1 ? n - 1 : 0;
    }

    [Fact(DisplayName = "NC60/精修40，Q30+70 ⇒ 逐片累计 60/40（不是 90/10）")]
    public void TwoSlices_Q30Plus70_Cumulative60_40()
    {
        var ctx = Ctx("WO1", new[] { Slice("J101", 60m), Slice("J102", 40m) });
        var r = PeggingOrchestrator.BucketContinuityShares(
            new List<LogicalProductionDemand> { Demand("D1", 30m), Demand("D2", 70m) },
            ByPi(ctx), piRemainingByPi: Root(200m));

        PerSliceCumulative(r, 2).Should().Equal(new[] { 60m, 40m }, "各原片扣量一次，后需求不得重复回前工序");
        r.Where(d => d.IsContinuation).Sum(d => d.NetOutputQty).Should().Be(100m);
    }

    [Fact(DisplayName = "NC60/精修40，单需求100 ⇒ 60/40")]
    public void TwoSlices_SingleDemand100_60_40()
    {
        var ctx = Ctx("WO1", new[] { Slice("J101", 60m), Slice("J102", 40m) });
        var r = PeggingOrchestrator.BucketContinuityShares(
            new List<LogicalProductionDemand> { Demand("D1", 100m) }, ByPi(ctx), piRemainingByPi: Root(200m));
        PerSliceCumulative(r, 2).Should().Equal(new[] { 60m, 40m });
    }

    [Fact(DisplayName = "NC60/精修40，Q30+20 ⇒ 50/0（第二需求只补片1剩余）")]
    public void TwoSlices_Q30Plus20_50_0()
    {
        var ctx = Ctx("WO1", new[] { Slice("J101", 60m), Slice("J102", 40m) });
        var r = PeggingOrchestrator.BucketContinuityShares(
            new List<LogicalProductionDemand> { Demand("D1", 30m), Demand("D2", 20m) },
            ByPi(ctx), piRemainingByPi: Root(200m));
        PerSliceCumulative(r, 2).Should().Equal(new[] { 50m, 0m });
    }

    [Fact(DisplayName = "NC60/精修40，Q60+40 ⇒ 60/40（首需求满片1，次需求满片2）")]
    public void TwoSlices_Q60Plus40_60_40()
    {
        var ctx = Ctx("WO1", new[] { Slice("J101", 60m), Slice("J102", 40m) });
        var r = PeggingOrchestrator.BucketContinuityShares(
            new List<LogicalProductionDemand> { Demand("D1", 60m), Demand("D2", 40m) },
            ByPi(ctx), piRemainingByPi: Root(200m));
        PerSliceCumulative(r, 2).Should().Equal(new[] { 60m, 40m });
    }

    [Fact(DisplayName = "三片20/30/50，Q10+25+65 ⇒ 20/30/50")]
    public void ThreeSlices_Q10Plus25Plus65_20_30_50()
    {
        var ctx = Ctx("WO1", new[] { Slice("J101", 20m), Slice("J102", 30m), Slice("J103", 50m) });
        var r = PeggingOrchestrator.BucketContinuityShares(
            new List<LogicalProductionDemand> { Demand("D1", 10m), Demand("D2", 25m), Demand("D3", 65m) },
            ByPi(ctx), piRemainingByPi: Root(300m));
        PerSliceCumulative(r, 3).Should().Equal(new[] { 20m, 30m, 50m });
    }

    [Fact(DisplayName = "单原片100 ⇒ 正常（裸键、量100、不回归）")]
    public void SingleSlice100_Normal()
    {
        var ctx = Ctx("WO1", new[] { Slice("J101", 100m) });
        var r = PeggingOrchestrator.BucketContinuityShares(
            new List<LogicalProductionDemand> { Demand("D1", 100m) }, ByPi(ctx), piRemainingByPi: Root(200m))
            .Where(d => d.IsContinuation).ToList();
        r.Should().ContainSingle();
        r[0].LogicalDemandKey.Should().Be("D1/WO:WO1", "单片工单沿用裸键");
        r[0].NetOutputQty.Should().Be(100m);
    }

    [Fact(DisplayName = "部分承接：同一原片跨需求 #S 身份稳定、ContinuationKey 不裂")]
    public void PartialConsumption_StableSliceIdentity_And_OneContinuationKey()
    {
        var ctx = Ctx("WO1", new[] { Slice("J101", 60m), Slice("J102", 40m) });
        var r = PeggingOrchestrator.BucketContinuityShares(
            new List<LogicalProductionDemand> { Demand("D1", 30m), Demand("D2", 70m) },
            ByPi(ctx), piRemainingByPi: Root(200m))
            .Where(d => d.IsContinuation).ToList();

        // 片1 被 D1(30) 与 D2(30) 部分承接 ⇒ 两条都带稳定 #S1；片2 由 D2(40) 承接 ⇒ #S2。
        r.Where(d => SliceIndexOf(d.LogicalDemandKey) == 0).Should().HaveCount(2);
        r.Where(d => SliceIndexOf(d.LogicalDemandKey) == 0)
            .Should().OnlyContain(d => d.LogicalDemandKey.EndsWith("#S1", StringComparison.Ordinal));
        r.Select(d => d.ContinuationKey).Distinct().Should().HaveCount(1, "同 WO 唯一 ContinuationKey");
        r.Select(d => d.ContinuationKey).Should().OnlyContain(k => k == "CK-999-WO1");
    }

    [Fact(DisplayName = "多Slice本片资源缺失 ⇒ 留空，不得借工单级末片资源（0号位补正函 §1.4 反例）")]
    public void MultiSlice_MissingOwnResource_DoesNotBorrowLastSliceResource()
    {
        // #S1 J101 本片资源 null；#S2 J102 本片资源 EQ-999；工单级兼容投影 = 末片 EQ-999。
        var slices = new[] { Slice("J101", 60m, resource: null), Slice("J102", 40m, resource: "EQ-999") };
        var ctx = new ExistingExecutionContextDto
        {
            ProductionInstructionNo = "PI1",
            MESWorkOrderNo = "WO1",
            WorkOrderStatus = "IN_PROGRESS",
            StartStageCode = "CN_MACH",
            RouteCode = "R01",
            PathId = 1,
            DerivedRemainingQty = 100m,
            LastReportResourceCode = "EQ-999",   // 5号位多Slice工单级 = slices.LastOrDefault()
            Slices = slices
        };
        var positions = new Dictionary<string, ProductionInstructionPositionResult>(StringComparer.Ordinal)
        {
            ["PI1"] = new() { ProductionInstructionNo = "PI1", TotalRemainingQty = 100m, ExistingExecutionContexts = new[] { ctx } }
        };
        // EQ-999 对 J101、J102 均 Active ⇒ 若回退工单级会把 EQ-999 错填到 #S1。
        var eligibility = new[]
        {
            new OperationResourceEligibility { MaterialId = 1001, RouteCode = "R01", PathId = 1, OperationCode = "J101", ResourceId = 999, IsActive = true },
            new OperationResourceEligibility { MaterialId = 1001, RouteCode = "R01", PathId = 1, OperationCode = "J102", ResourceId = 999, IsActive = true }
        };
        var resources = new[] { new ResourceDefinition { ResourceId = 999, ResourceCode = "EQ-999", FactoryCode = "BJ", Capacity = 1m } };

        LogicalProductionDemand Cont(string key) => new()
        {
            LogicalDemandKey = key, PlanVersionId = 999, DomainKey = "D", AllocationSequence = 1, DemandKey = "D1",
            MaterialId = 1001, FactoryId = 3, StartStageCode = "CN_MACH", NetOutputQty = 30m, PlannedProcessQty = 30m,
            ProductionInstructionNo = "PI1", IsContinuation = true, ContinuationKey = "CK-999-WO1",
            RouteCode = "R01", PathId = 1, NoSplitMerge = true
        };
        var demands = new List<LogicalProductionDemand> { Cont("D1/WO:WO1#S1"), Cont("D1/WO:WO1#S2") };

        PeggingOrchestrator.FillPreferredResourceCodesFromExisting(
            demands, positions, eligibility, resources, out _, out _, out _, out _, out _);

        demands[0].PreferredResourceCode.Should().BeNull("#S1 本片资源缺失 ⇒ 留空，不借工单级末片 EQ-999");
        demands[1].PreferredResourceCode.Should().Be("EQ-999", "#S2 按本片资源＋本片 Operation Eligibility 回填");
    }

    [Fact(DisplayName = "截片后原片资源偏好按本片 Eligibility 回填；不命中留空（不猜、不硬锁）")]
    public void PartialConsumption_ResourcePreference_PerSliceEligibility()
    {
        // 片1 J101 带设备 EQ-501（资格命中）；片2 J102 带设备 EQ-999（资格不命中）。
        var ctx = Ctx("WO1", new[] { Slice("J101", 60m, "EQ-501"), Slice("J102", 40m, "EQ-999") });
        var positions = new Dictionary<string, ProductionInstructionPositionResult>(StringComparer.Ordinal)
        {
            ["PI1"] = new() { ProductionInstructionNo = "PI1", TotalRemainingQty = 100m, ExistingExecutionContexts = new[] { ctx } }
        };
        var eligibility = new[]
        {
            new OperationResourceEligibility { MaterialId = 1001, RouteCode = "R01", PathId = 1, OperationCode = "J101", ResourceId = 501, IsActive = true }
            // J102/EQ-999 无资格行
        };
        var resources = new[] { new ResourceDefinition { ResourceId = 501, ResourceCode = "EQ-501", FactoryCode = "BJ", Capacity = 1m },
                                new ResourceDefinition { ResourceId = 999, ResourceCode = "EQ-999", FactoryCode = "BJ", Capacity = 1m } };

        var r = PeggingOrchestrator.BucketContinuityShares(
            new List<LogicalProductionDemand> { Demand("D1", 30m), Demand("D2", 70m) },
            ByPi(ctx), piRemainingByPi: Root(200m));

        PeggingOrchestrator.FillPreferredResourceCodesFromExisting(
            r, positions, eligibility, resources, out _, out _, out _, out _, out _);

        var cont = r.Where(d => d.IsContinuation).ToList();
        // 片1（#S1，两条部分承接）资源偏好回填 EQ-501；片2（#S2）资格不命中 ⇒ 留空。
        cont.Where(d => SliceIndexOf(d.LogicalDemandKey) == 0)
            .Should().OnlyContain(d => d.PreferredResourceCode == "EQ-501");
        cont.Where(d => SliceIndexOf(d.LogicalDemandKey) == 1)
            .Should().OnlyContain(d => d.PreferredResourceCode == null);
    }
}
