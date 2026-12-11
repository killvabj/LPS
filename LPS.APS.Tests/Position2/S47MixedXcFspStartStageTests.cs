using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Enum;
using Xunit;

namespace LPS.APS.Tests.Position2;

/// <summary>
/// **S4-7 混合 XC/FSP 无 Context**（0号位 v1.4 §6.1；5号位 夹具 `S4_7_MixedXcAndFspWithoutContext`，r14958）。
///
/// <para>夹具形状（SYNTHETIC）：R=300＝XC 200@CN_MACH ＋ Stage 计划 300/完工 0（无工序报工、无可派生后继）；
/// 计算器输出两条分立位置 XC 200 与 FSP/SW 100。</para>
///
/// <para>我方正式入口的验收点：`FillPiStartStageCodesFromPositions` 的 **XC-only 补起点规则**
/// 只在「全部 Position 都是 XC 且 XC Stage 唯一」时生效；
/// 混合形态必须**留空**——不得把 XC 的 Stage 借给待产片当起点。</para>
/// </summary>
public class S47MixedXcFspStartStageTests
{
    private static LogicalProductionDemand Demand() => new()
    {
        LogicalDemandKey = "S47_1",
        PlanVersionId = 1,
        DomainKey = "D",
        MaterialId = 7,
        NetOutputQty = 300m,
        PlannedProcessQty = 300m,
        ProductionInstructionNo = "FT_W",
        StartStageCode = string.Empty
    };

    private static ProductionInstructionPositionResult Result(IReadOnlyList<PositionSlice> slices) => new()
    {
        ProductionInstructionNo = "FT_W",
        TotalRemainingQty = 300m,
        IsSuccess = true,
        Positions = slices,
        NextOperationContexts = Array.Empty<NextOperationContextDto>(),   // 无 Context（夹具前提）
        ExistingExecutionContexts = Array.Empty<ExistingExecutionContextDto>()
    };

    private static Dictionary<string, ProductionInstructionPositionResult> Map(
        IReadOnlyList<PositionSlice> slices) =>
        new(StringComparer.Ordinal) { ["FT_W"] = Result(slices) };

    [Fact(DisplayName = "S4-7 混合 XC+FSP 无 Context ⇒ 起点留空，不借 XC 的 Stage")]
    public void MixedXcFsp_NoContext_StartStageStaysEmpty()
    {
        var demand = Demand();
        var slices = new List<PositionSlice>
        {
            new() { PositionType = PositionType.XC, StageCode = "CN_MACH", Quantity = 200m },
            new() { PositionType = PositionType.FIRST_STAGE_PENDING, StageCode = "CN_MACH", Quantity = 100m }
        };

        PeggingOrchestrator.FillPiStartStageCodesFromPositions(new[] { demand }, Map(slices));

        demand.StartStageCode.Should().BeEmpty(
            "混合形态存在“哪片先做”的歧义；XC 的 Stage 不得借给待产片当起点");
    }

    [Fact(DisplayName = "累计段 Context（STAGE_CUMULATIVE_UNPROVEN）⇒ 不得当起点填本段")]
    public void CumulativeUnproven_NotUsedAsStart()
    {
        var demand = Demand();
        var result = new ProductionInstructionPositionResult
        {
            ProductionInstructionNo = "FT_W",
            TotalRemainingQty = 300m,
            IsSuccess = true,
            Positions = new[]
            {
                new PositionSlice { PositionType = PositionType.STAGE_WAITING, StageCode = "CN_MACH", Quantity = 300m }
            },
            NextOperationContexts = new[]
            {
                new NextOperationContextDto
                {
                    ProductionInstructionNo = "FT_W",
                    MaterialId = 7,
                    StartStageCode = "CN_MACH",
                    SliceQty = 300m,
                    IssueCode = "STAGE_CUMULATIVE_UNPROVEN"
                }
            },
            ExistingExecutionContexts = Array.Empty<ExistingExecutionContextDto>()
        };
        PeggingOrchestrator.FillPiStartStageCodesFromPositions(
            new[] { demand },
            new Dictionary<string, ProductionInstructionPositionResult>(StringComparer.Ordinal) { ["FT_W"] = result });

        demand.StartStageCode.Should().BeEmpty(
            "累计段完成未证，给本段起点会让 1号 重排已干完的活");
    }

    [Fact(DisplayName = "S4-7 对照：XC-only（全 Position 都是 XC、Stage 唯一）⇒ 仍按本段补起点")]
    public void XcOnly_StillFillsOwnStage()
    {
        var demand = Demand();
        var slices = new List<PositionSlice>
        {
            new() { PositionType = PositionType.XC, StageCode = "CN_MACH", Quantity = 300m }
        };

        PeggingOrchestrator.FillPiStartStageCodesFromPositions(new[] { demand }, Map(slices));

        demand.StartStageCode.Should().Be("CN_MACH",
            "全 XC 且 Stage 唯一是既有合法形态，不得因 S4-7 收紧而误伤");
    }

    [Fact(DisplayName = "S4-7 对照：两条 XC 不同 Stage ⇒ 也不猜")]
    public void XcOnly_MultipleStages_StaysEmpty()
    {
        var demand = Demand();
        var slices = new List<PositionSlice>
        {
            new() { PositionType = PositionType.XC, StageCode = "CN_MACH", Quantity = 150m },
            new() { PositionType = PositionType.XC, StageCode = "CN_SURF", Quantity = 150m }
        };

        PeggingOrchestrator.FillPiStartStageCodesFromPositions(new[] { demand }, Map(slices));

        demand.StartStageCode.Should().BeEmpty();
    }
}
