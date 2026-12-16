using System;
using System.Collections.Generic;
using FluentAssertions;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Enum;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// 起点赋值的**粒度**（0号位 2026-11-27 统一审核回复 §3 Q2／Q3／Q5）。
///
/// <para>裁决：有 PI 以 5号位 权威 `NextOperationContext`／切片为准；
/// 多位置多切片时**不得取首**，取不到/不一致就留空交 Fail-Closed。</para>
///
/// <para>本类钉死三件事：①起点取自 NextContext 而非 `Position.StageCode`（物理所在≠下一执行）；
/// ②同一 PI 多片起点不一致 ⇒ 不填；③恰好一个起点才填。</para>
/// </summary>
public class StartStageAuthorityGranularityTests
{
    private static LogicalProductionDemand Demand(string pi) => new()
    {
        LogicalDemandKey = "K1",
        PlanVersionId = 1,
        DomainKey = "D",
        MaterialId = 1,
        NetOutputQty = 1m,
        PlannedProcessQty = 1m,
        ProductionInstructionNo = pi,
        StartStageCode = string.Empty
    };

    // 2026-12-15 冲刺 v1.1 §3.2：自由起点资格与 C 闸同口径（Stage 级＋正数量＋无 Issue，12-14 §2.2.1/r15040）。
    // 旧夹具 SliceQty 缺省 0 属 incidental（本类断言的是来源权威/唯一性/不回退，非零量语义），补正量保持原意。
    private static NextOperationContextDto Ctx(string? stage) => new() { StartStageCode = stage, SliceQty = 1m };

    private static void Run(LogicalProductionDemand d, params NextOperationContextDto[] ctxs)
    {
        var pos = new Dictionary<string, ProductionInstructionPositionResult>(StringComparer.Ordinal)
        {
            ["PI1"] = new()
            {
                ProductionInstructionNo = "PI1",
                NextOperationContexts = ctxs,
                Positions = new List<PositionSlice>
                {
                    // 物理所在 Stage：故意放一个与 NextContext 不同的值，用来证明"没拿它当起点"
                    new() { PositionType = PositionType.STAGE_WAITING, StageCode = "PHYSICAL_STAGE", Quantity = 1m }
                }
            }
        };
        PeggingOrchestrator.FillPiStartStageCodesFromPositions(new[] { d }, pos);
    }

    [Fact(DisplayName = "Q2：起点取 NextOperationContext，不取物理所在 StageCode")]
    public void UsesNextContextStage_NotPhysicalStage()
    {
        var d = Demand("PI1");
        Run(d, Ctx("NEXT_STAGE"));

        d.StartStageCode.Should().Be("NEXT_STAGE",
            "物理所在 Stage 不等于下一执行 Stage；权威起点只能取 NextOperationContext");
    }

    [Fact(DisplayName = "Q3/Q5：同一 PI 多片起点不一致 ⇒ 不填（不得取首）")]
    public void MultipleDistinctSlices_NotFilled()
    {
        var d = Demand("PI1");
        Run(d, Ctx("STAGE_A"), Ctx("STAGE_B"));

        d.StartStageCode.Should().BeEmpty("多片起点不一致时不得取首，留空交 Fail-Closed");
    }

    [Fact(DisplayName = "多片但起点一致 ⇒ 视为唯一，可填")]
    public void MultipleSlices_SameStage_Filled()
    {
        var d = Demand("PI1");
        Run(d, Ctx("STAGE_A"), Ctx("STAGE_A"));

        d.StartStageCode.Should().Be("STAGE_A", "去重后唯一 ⇒ 内容一致，可视为同一起点");
    }

    [Fact(DisplayName = "Q2：Position 有物理 Stage 但无 NextContext ⇒ 仍留空，不得回退")]
    public void NoNextContext_NotFilledEvenIfPositionHasStage()
    {
        var d = Demand("PI1");
        Run(d);   // 无 NextContext

        d.StartStageCode.Should().BeEmpty("没有权威下一执行 Stage 就不能拿物理 Stage 顶上");
    }

    // ── 2026-12-09 PM v1.5 两 PI 事实链：XC-only 的起点例外 ──────────────

    private static void RunWithPositions(LogicalProductionDemand d, params PositionSlice[] positions)
    {
        var pos = new Dictionary<string, ProductionInstructionPositionResult>(StringComparer.Ordinal)
        {
            ["PI1"] = new()
            {
                ProductionInstructionNo = "PI1",
                NextOperationContexts = Array.Empty<NextOperationContextDto>(),
                Positions = positions
            }
        };
        PeggingOrchestrator.FillPiStartStageCodesFromPositions(new[] { d }, pos);
    }

    [Fact(DisplayName = "XC-only 且无 NextContext ⇒ 取 XC 所在本段（5号位 12-04 定案）")]
    public void XcOnly_NoNextContext_FillsXcStage()
    {
        var d = Demand("PI1");
        RunWithPositions(d, new PositionSlice
        {
            PositionType = PositionType.XC,
            StageCode = "BJ_SURF",
            Quantity = 1m
        });

        d.StartStageCode.Should().Be("BJ_SURF",
            "XC 是线边仓的货，下一执行阶段就是本段；若留空会落到 BOM 链首 BJ_MACH，重复上游生产");
    }

    [Fact(DisplayName = "XC 多段且无 NextContext ⇒ 仍留空（不猜）")]
    public void XcMultipleStages_NoNextContext_NotFilled()
    {
        var d = Demand("PI1");
        RunWithPositions(d,
            new PositionSlice { PositionType = PositionType.XC, StageCode = "BJ_SURF", Quantity = 1m },
            new PositionSlice { PositionType = PositionType.XC, StageCode = "BJ_MACH", Quantity = 1m });

        d.StartStageCode.Should().BeEmpty("多个 XC Stage 无法判定本段，留空交 Fail-Closed");
    }

    [Fact(DisplayName = "非 XC 物理位置（STAGE_WAITING）无 NextContext ⇒ 不受 XC 例外影响")]
    public void StageWaitingWithoutNextContext_StillNotFilled()
    {
        var d = Demand("PI1");
        RunWithPositions(d, new PositionSlice
        {
            PositionType = PositionType.STAGE_WAITING,
            StageCode = "PHYSICAL_STAGE",
            Quantity = 1m
        });

        d.StartStageCode.Should().BeEmpty("XC 例外只放开 XC；STAGE_WAITING 仍须权威 NextContext");
    }

    [Fact(DisplayName = "真未开工首 Stage（FSP）无 NextContext ⇒ 不猜，留空")]
    public void FirstStagePendingWithoutNextContext_NotFilled()
    {
        var d = Demand("PI1");
        RunWithPositions(d, new PositionSlice
        {
            PositionType = PositionType.FIRST_STAGE_PENDING,
            StageCode = "FIRST_STAGE",
            Quantity = 1m
        });

        d.StartStageCode.Should().BeEmpty("NextContext 为空不等于未开工；不得把 FSP 物理段猜成起点");
    }

    [Fact(DisplayName = "真实 UNLOCATED 无 NextContext ⇒ 不猜，留空")]
    public void UnlocatedWithoutNextContext_NotFilled()
    {
        var d = Demand("PI1");
        RunWithPositions(d, new PositionSlice
        {
            PositionType = PositionType.UNLOCATED,
            StageCode = null,
            Quantity = 1m
        });

        d.StartStageCode.Should().BeEmpty("UNLOCATED 位置不可信，不得当起点");
    }

    [Fact(DisplayName = "XC + UNLOCATED 混合且无 NextContext ⇒ 不猜，留空")]
    public void XcPlusUnlocatedWithoutNextContext_NotFilled()
    {
        var d = Demand("PI1");
        RunWithPositions(d,
            new PositionSlice { PositionType = PositionType.XC, StageCode = "BJ_SURF", Quantity = 1m },
            new PositionSlice { PositionType = PositionType.UNLOCATED, StageCode = null, Quantity = 1m });

        d.StartStageCode.Should().BeEmpty("XC 与 UNLOCATED 混合时无法唯一确定起点，不得只看 XC 就填");
    }

    [Fact(DisplayName = "XC + STAGE_WAITING 混合且无 NextContext ⇒ 不猜，留空")]
    public void XcPlusStageWaitingWithoutNextContext_NotFilled()
    {
        var d = Demand("PI1");
        RunWithPositions(d,
            new PositionSlice { PositionType = PositionType.XC, StageCode = "BJ_SURF", Quantity = 1m },
            new PositionSlice { PositionType = PositionType.STAGE_WAITING, StageCode = "BJ_MACH", Quantity = 1m });

        d.StartStageCode.Should().BeEmpty("混合位置无法唯一确定起点，XC 本段规则只在 XC-only 时适用");
    }
}
