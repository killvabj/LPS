using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LPS.APS.Application.Services;
using LPS.APS.Core.Dto;
using LPS.APS.Core.Entities.APS;
using Xunit;

namespace LPS.APS.Tests.Position2;

/// <summary>
/// 0号位 2026-11-29 两处推翻的回归锁：
///
/// <para>**§6.1／§6.2（E-08）** —— 真 PI 身份**不得**以「5号位 是否产出过 Position」判断。
/// 权威判据＝`PiRemainingFacts`（已过 B-01 身份闸门的事实集）。本类钉死：
/// ① `BuildAuthoritativePiSet` 只认事实集、与 Position 无关；
/// ② PI 在事实集但无任何 Position 时，Routing **仍不得**抢走起点（否则就是 PM 点出的误判）。</para>
///
/// <para>**§6.3（E-09）** —— 同一 PI 多个合法执行片**分别保留**真实起点，
/// **不因不同片起点不一致而全部丢弃**。本类钉死：
/// ③ A/B 片按自己的 `/WO:{工单}` 取本片起点（同 PI 另一片起点不同也不受影响）；
/// ④ 带 `#S{n}` 后缀时取该序号 Slice 的起点；
/// ⑤ **无片身份**的需求仍不得借用他片起点（原 Q3/Q5 的「不猜」不被放宽）。</para>
/// </summary>
public class StartStagePerSliceAndPiIdentityTests
{
    // ── E-08：真 PI 身份判据 ──────────────────────────────────────────

    private static PiRemainingFact Fact(string pi) => new()
    {
        ProductionInstructionNo = pi,
        MaterialId = 1,
        MaterialCode = "M1",
        FactoryId = 1,
        FactoryCode = "CN",
        PiQuantity = 10m,
        PiRemainingQty = 10m
    };

    [Fact(DisplayName = "E-08：权威 PI 集合取自事实集，与是否产出 Position 无关")]
    public void BuildAuthoritativePiSet_UsesFactsOnly()
    {
        var set = PeggingOrchestrator.BuildAuthoritativePiSet(new[] { Fact("PI_A"), Fact(" PI_B "), Fact("") });

        set.Should().BeEquivalentTo(new[] { "PI_A", "PI_B" },
            "去空白、去空值；事实集里有的 PI 就是真 PI —— 不需要、也不应该看它有没有 Position");
    }

    [Fact(DisplayName = "E-08：PI 在事实集但无 Position ⇒ Routing 仍不得抢起点")]
    public void PiInFactSetButNoPosition_RoutingMustNotFill()
    {
        var demand = new LogicalProductionDemand
        {
            LogicalDemandKey = "K1",
            PlanVersionId = 1,
            DomainKey = "D",
            MaterialId = 7,
            NetOutputQty = 1m,
            PlannedProcessQty = 1m,
            ProductionInstructionNo = "PI_NO_POSITION",
            StartStageCode = string.Empty
        };
        var voucher = new PeggingResultVoucher { PlanVersionId = 1, DomainKey = "D" };
        voucher.LogicalProductionDemands.Add(demand);

        // 该物料在 Routing 里有一个「无入边源结点」（会被当成起点候选）
        var ops = new List<RoutingOperation>
        {
            new() { MaterialId = 7, OperationCode = "OP1", StageCode = "ROUTING_STAGE", PathId = 1, RouteCode = "R" }
        };
        var deps = new List<RoutingDependency>();

        PeggingOrchestrator.FillStartStageCodes(
            voucher, ops, deps,
            PeggingOrchestrator.BuildAuthoritativePiSet(new[] { Fact("PI_NO_POSITION") }));

        demand.StartStageCode.Should().BeEmpty(
            "PI 在权威事实集内 ⇒ 它是真 PI ⇒ Routing 不得占位；即使它一张 Position 都没有");
    }

    [Fact(DisplayName = "E-08 反例：PI 不在事实集（如 SH 出荷号）⇒ 仍走 Routing")]
    public void PiNotInFactSet_RoutingStillFills()
    {
        var demand = new LogicalProductionDemand
        {
            LogicalDemandKey = "K1",
            PlanVersionId = 1,
            DomainKey = "D",
            MaterialId = 7,
            NetOutputQty = 1m,
            PlannedProcessQty = 1m,
            ProductionInstructionNo = "17381237",   // SH 出荷指示号，不是生产指示
            StartStageCode = string.Empty
        };
        var voucher = new PeggingResultVoucher { PlanVersionId = 1, DomainKey = "D" };
                voucher.LogicalProductionDemands.Add(demand);

        var ops = new List<RoutingOperation>
        {
            new() { MaterialId = 7, OperationCode = "OP1", StageCode = "ROUTING_STAGE", PathId = 1, RouteCode = "R" }
        };
        var deps = new List<RoutingDependency>();

        PeggingOrchestrator.FillStartStageCodes(
            voucher, ops, deps,
            PeggingOrchestrator.BuildAuthoritativePiSet(new[] { Fact("PI_OTHER") }));

        demand.StartStageCode.Should().Be("ROUTING_STAGE",
            "不在 PI 事实集内的号（SH 出荷号）不是生产指示 ⇒ 仍按 Routing／BOM 链首展开");
    }

    // ── E-09：多片起点逐片保留 ────────────────────────────────────────

    private static LogicalProductionDemand DemandWithKey(string pi, string key) => new()
    {
        LogicalDemandKey = key,
        PlanVersionId = 1,
        DomainKey = "D",
        MaterialId = 1,
        NetOutputQty = 1m,
        PlannedProcessQty = 1m,
        ProductionInstructionNo = pi,
        StartStageCode = string.Empty
    };

    private static ProductionInstructionPositionResult Pos(string pi, params ExistingExecutionContextDto[] ctxs)
        => new()
        {
            ProductionInstructionNo = pi,
            NextOperationContexts = ctxs
                .Select(c => new NextOperationContextDto { StartStageCode = c.StartStageCode })
                .ToList(),
            ExistingExecutionContexts = ctxs
        };

    private static ExistingExecutionContextDto Ctx(string wo, string startStage, params string[] sliceStages)
        => new()
        {
            ProductionInstructionNo = "PI1",
            MESWorkOrderNo = wo,
            WorkOrderStatus = "IN_PROGRESS",
            StartStageCode = startStage,
            Slices = sliceStages
                .Select(s => new ExistingExecutionSliceDto { StartStageCode = s, SliceQty = 1m })
                .ToList()
        };

    private static void Run(IReadOnlyList<LogicalProductionDemand> ds, params ProductionInstructionPositionResult[] pos)
    {
        var map = pos.ToDictionary(p => p.ProductionInstructionNo, StringComparer.Ordinal);
        PeggingOrchestrator.FillPiStartStageCodesFromPositions(ds, map);
    }

    [Fact(DisplayName = "E-09：同 PI 两片起点不同 ⇒ 各自取自己那片，不再整批丢弃")]
    public void DistinctSlices_EachKeepsOwnStart()
    {
        var a = DemandWithKey("PI1", "K1/WO:WO1");
        var b = DemandWithKey("PI1", "K1/WO:WO2");

        Run(new[] { a, b }, Pos("PI1", Ctx("WO1", "STAGE_A"), Ctx("WO2", "STAGE_B")));

        a.StartStageCode.Should().Be("STAGE_A", "A 片取它自己工单的起点");
        b.StartStageCode.Should().Be("STAGE_B", "B 片取它自己工单的起点；不同片起点不一致不再是丢弃理由");
    }

    [Fact(DisplayName = "E-09：带 #S{n} 后缀 ⇒ 取该序号 Slice 的起点")]
    public void MultiSliceSuffix_TakesOwnSliceStart()
    {
        var s1 = DemandWithKey("PI1", "K1/WO:WO1#S1");
        var s2 = DemandWithKey("PI1", "K1/WO:WO1#S2");

        Run(new[] { s1, s2 }, Pos("PI1", Ctx("WO1", "WO_LEVEL", "SLICE_1_STAGE", "SLICE_2_STAGE")));

        s1.StartStageCode.Should().Be("SLICE_1_STAGE");
        s2.StartStageCode.Should().Be("SLICE_2_STAGE");
    }

    [Fact(DisplayName = "E-09：无片身份的需求仍不得借用他片起点（不猜不被放宽）")]
    public void NoSliceIdentity_StillNotFilled()
    {
        var d = DemandWithKey("PI1", "K1");   // 自由片/普通需求，无 /WO:

        Run(new[] { d }, Pos("PI1", Ctx("WO1", "STAGE_A"), Ctx("WO2", "STAGE_B")));

        d.StartStageCode.Should().BeEmpty(
            "没有片身份就无法判断它属于哪一片 ⇒ 不借用同 PI 其他片的起点，留空交 Fail-Closed");
    }

    [Fact(DisplayName = "E-09：片身份存在但该工单无起点 ⇒ 留空，不回退他片")]
    public void OwnSliceHasNoStart_NotFilled()
    {
        var d = DemandWithKey("PI1", "K1/WO:WO3");

        Run(new[] { d }, Pos("PI1", Ctx("WO1", "STAGE_A"), Ctx("WO3", "")));

        d.StartStageCode.Should().BeEmpty("本片自己没给起点 ⇒ 留空，不去借 WO1 的");
    }

    [Fact(DisplayName = "ExtractContinuationSliceIndex：解析 #S{n}，无后缀为 null")]
    public void SliceIndexParsing()
    {
        PeggingOrchestrator.ExtractContinuationSliceIndex("K1/WO:W#S2").Should().Be(2);
        PeggingOrchestrator.ExtractContinuationSliceIndex("K1/WO:W").Should().BeNull();
        PeggingOrchestrator.ExtractContinuationSliceIndex("K1/FREE").Should().BeNull();
    }
}
