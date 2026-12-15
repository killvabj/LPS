using System;
using System.Collections.Generic;
using FluentAssertions;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Entities.APS;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **A/B 资源连续性软偏好回填**（2026-12-14 5→2 消费合同 §2.3／指导 §4.2）：
/// 5号位 `LastReportResourceCode` 只是事实；2号位 校验当前 Operation Eligibility 后才可形成
/// `PreferredResourceCode`；未命中保持空，不得当 Hard Lock。
/// 另钉合同 §3.3：C（自由份额）不得继承/指定 RouteCode、PathId。
/// </summary>
public class PreferredResourceCodeFillTests
{
    private const string Pi = "PI-1";
    private const string Wo = "WO-1";
    private const int MaterialId = 1001;

    private static LogicalProductionDemand ContinuationDemand(string key, string routeCode = "R01", int? pathId = 1)
        => new()
        {
            LogicalDemandKey = key,
            PlanVersionId = 999,
            DomainKey = "D",
            AllocationSequence = 1,
            DemandKey = "D1",
            MaterialId = MaterialId,
            FactoryId = 3,
            StartStageCode = "CN_MACH",
            NetOutputQty = 40m,
            PlannedProcessQty = 40m,
            ProductionInstructionNo = Pi,
            IsContinuation = true,
            ContinuationKey = "CK-999-" + Wo,
            RouteCode = routeCode,
            PathId = pathId,
            NoSplitMerge = true
        };

    private static ProductionInstructionPositionResult Position(ExistingExecutionContextDto ctx) => new()
    {
        ProductionInstructionNo = Pi,
        TotalRemainingQty = 100m,
        ExistingExecutionContexts = new[] { ctx }
    };

    private static ExistingExecutionContextDto Ctx(IReadOnlyList<ExistingExecutionSliceDto> slices) => new()
    {
        ProductionInstructionNo = Pi,
        MESWorkOrderNo = Wo,
        WorkOrderStatus = "IN_PROGRESS",
        StartStageCode = "CN_MACH",
        RouteCode = "R01",
        PathId = 1,
        DerivedRemainingQty = 40m,
        Slices = slices
    };

    private static ExistingExecutionSliceDto Slice(string op, decimal qty, string? resourceCode) => new()
    {
        StartStageCode = "CN_MACH",
        StartOperationCode = op,
        SliceQty = qty,
        LastReportResourceCode = resourceCode
    };

    private static OperationResourceEligibility Eligibility(string op, int resourceId) => new()
    {
        MaterialId = MaterialId,
        RouteCode = "R01",
        PathId = 1,
        OperationCode = op,
        ResourceId = resourceId,
        IsActive = true
    };

    private static IReadOnlyList<ResourceDefinition> Resources() => new[]
    {
        new ResourceDefinition { ResourceId = 501, ResourceCode = "EQ-501", FactoryCode = "CN", Capacity = 1m }
    };

    [Fact(DisplayName = "片带设备码且 Eligibility 命中 ⇒ 回填 PreferredResourceCode")]
    public void Fill_Hit()
    {
        var demand = ContinuationDemand("SRC/WO:" + Wo);
        var positions = new Dictionary<string, ProductionInstructionPositionResult>(StringComparer.Ordinal)
        {
            [Pi] = Position(Ctx(new[] { Slice("J101", 40m, "EQ-501") }))
        };

        var filled = PeggingOrchestrator.FillPreferredResourceCodesFromExisting(
            new[] { demand }, positions, new[] { Eligibility("J101", 501) }, Resources(),
            out var noCtx, out var noRes, out var noOp, out var noPath, out var notElig);

        filled.Should().Be(1);
        demand.PreferredResourceCode.Should().Be("EQ-501");
        (noCtx + noRes + noOp + noPath + notElig).Should().Be(0);
    }

    [Fact(DisplayName = "设备码不在本工序 Eligibility ⇒ 不回填（保持空，不当 Hard Lock）")]
    public void Fill_EligibilityMiss_LeavesNull()
    {
        var demand = ContinuationDemand("SRC/WO:" + Wo);
        var positions = new Dictionary<string, ProductionInstructionPositionResult>(StringComparer.Ordinal)
        {
            // 设备 502 未在 J101 的资格行里
            [Pi] = Position(Ctx(new[] { Slice("J101", 40m, "EQ-501") }))
        };

        var filled = PeggingOrchestrator.FillPreferredResourceCodesFromExisting(
            new[] { demand }, positions, new[] { Eligibility("J101", 502) }, Resources(),
            out _, out _, out _, out _, out var notElig);

        filled.Should().Be(0);
        demand.PreferredResourceCode.Should().BeNull();
        notElig.Should().Be(1);
    }

    [Fact(DisplayName = "A/B 片无设备码 ⇒ 不回填并计数（不猜）")]
    public void Fill_NoResourceCode()
    {
        var demand = ContinuationDemand("SRC/WO:" + Wo);
        var positions = new Dictionary<string, ProductionInstructionPositionResult>(StringComparer.Ordinal)
        {
            [Pi] = Position(Ctx(new[] { Slice("J101", 40m, null) }))
        };

        var filled = PeggingOrchestrator.FillPreferredResourceCodesFromExisting(
            new[] { demand }, positions, new[] { Eligibility("J101", 501) }, Resources(),
            out _, out var noRes, out _, out _, out _);

        filled.Should().Be(0);
        demand.PreferredResourceCode.Should().BeNull();
        noRes.Should().Be(1);
    }

    [Fact(DisplayName = "C（自由份额）不得继承/指定 RouteCode、PathId（合同 §3.3）")]
    public void FreeSlice_ClearsPathIdentity()
    {
        var source = ContinuationDemand("SRC", routeCode: "R01", pathId: 1);

        var free = PeggingOrchestrator.CloneDemandSlice(
            source, "SRC/FREE", 60m, 60m, isContinuation: false,
            startStageCode: "CN_MACH", startOperationCode: null,
            inheritPathIdentity: false);

        free.RouteCode.Should().BeNull("C 由 1号位 从该 Stage 合法候选中选路");
        free.PathId.Should().BeNull();
        free.StartOperationCode.Should().BeNull();
        free.IsContinuation.Should().BeFalse();
    }

    [Fact(DisplayName = "A/B 克隆仍保真继承真实 RouteCode/PathId（默认口径不变）")]
    public void ContinuationClone_KeepsPathIdentity()
    {
        var source = ContinuationDemand("SRC");

        var slice = PeggingOrchestrator.CloneDemandSlice(
            source, "SRC/WO:" + Wo, 40m, 40m, isContinuation: true,
            startStageCode: "CN_MACH", startOperationCode: "J101",
            continuationKey: "CK-999-" + Wo, routeCode: null, pathId: null);

        slice.RouteCode.Should().Be("R01");
        slice.PathId.Should().Be(1);
    }
}
