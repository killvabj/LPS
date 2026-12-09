using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **模式B MB-T03（09 验收包 v2.5）**：库存 30 ＋ PI 70，节点共享供给 100 **只计一次**，
/// **不预先拆父**；来源按真实资格。
///
/// <para>夹具：父 A 要 60、父 B 要 40，共用子件节点 X（库存 30 ＋ PI Stage 自由 70 ＝ 100）。</para>
///
/// <para>本用例钉：P1 建约束后**四本共享供给账一笔都没有**（= 没有按父预拆），
/// 供给仍以「库存片 30 + PI 基线 70」两份真实事实存在，合计 100 不被写成 200。
/// 端到端（P2–P5 实际消费 60/40）另补。</para>
/// </summary>
public sealed class MBT03SharedSupplyNotPresplitTests
{
    private const string Pi = "17288733";

    private static DomainSolveRequest Request() => new()
    {
        LogicalProductionDemands = new List<LogicalProductionDemand>
        {
            Demand("A", 100, 60m, 3),
            Demand("B", 101, 40m, 4),
            Demand("X", 200, 100m, 1)
        },
        MaterialRequirementLinks = new List<MaterialRequirementLink>
        {
            Link("A", 100, 60m),
            Link("B", 101, 40m)
        },
        // 库存 30（厂 1 现成可用）
        MaterialConstraints = new List<MaterialAvailabilitySlice>
        {
            new() { AllocationSequence = 1, MaterialId = 200, FactoryId = 1, Quantity = 30m, AvailableTime = new(2026, 12, 21, 8, 0, 0) }
        },
        // PI 70（Stage 自由量 70、入口已占 0）
        PiRemainingFacts = new List<PiRemainingFact>
        {
            new()
            {
                ProductionInstructionNo = Pi, MaterialId = 200, FactoryId = 1,
                OrderType = "PRODUCTION_INSTRUCTION",
                PiQuantity = 70m, PiReceivedQty = 0m, PiRemainingQty = 70m
            }
        },
        PiStageQuantityBaselines = new List<PiStageQuantityBaseline>
        {
            new()
            {
                ProductionInstructionNo = Pi, MaterialId = 200, StageCode = "S1",
                StageFreeEligibleQty = 70m, AlreadyCommittedQty = 0m
            }
        }
    };

    private static LogicalProductionDemand Demand(string key, int materialId, decimal qty, int seq) => new()
    {
        LogicalDemandKey = key,
        DemandKey = "ORDER_" + key,
        AllocationSequence = seq,
        MaterialId = materialId,
        FactoryId = 1,
        StartStageCode = materialId == 200 ? "S1" : null,
        NetOutputQty = qty,
        PlannedProcessQty = qty,
        DemandSequence = seq
    };

    private static MaterialRequirementLink Link(string consumer, int consumerMaterial, decimal qty) => new()
    {
        ConsumerLogicalDemandKey = consumer,
        ProducerLogicalDemandKey = "X",
        ChildDemandKey = "ORDER_X",
        ConsumerMaterialId = consumerMaterial,
        ProducerMaterialId = 200,
        RequiredQty = qty,
        ProducerAllocationSequence = 1,
        LagMinutes = 0m
    };

    [Fact]
    public void 库存30加PI70_建约束后不按父预拆_合计只算100()
    {
        var request = Request();
        var ctx = new PhaseOneConstraintBuilder().BuildConstraints(request);

        // ① 四本账在 P1 后必须全空 —— 没有「先按父拆好」的预分配。
        Assert.Empty(ctx.SharedSupplyCommittedByEdge);
        Assert.Empty(ctx.SharedSupplyConsumedQty);
        Assert.Empty(ctx.SharedSupplyConsumedBySource);
        Assert.Empty(ctx.SharedSupplyCommittedByParentSource);

        // ② 供给仍是两笔真实事实：库存 30 + PI 自由 70。
        var inventory = Assert.Single(request.MaterialConstraints.Where(m => m.MaterialId == 200));
        Assert.Equal(30m, inventory.Quantity);
        var baseline = Assert.Single(request.PiStageQuantityBaselines);
        Assert.Equal(70m, baseline.StageFreeEligibleQty);
        Assert.Equal(0m, baseline.AlreadyCommittedQty);

        // ③ 节点合计 100，不是 200。
        Assert.Equal(100m, inventory.Quantity + baseline.StageFreeEligibleQty);

        // ④ 两条父边各自保留 60 / 40（拆父与否只能在求解时按真实竞争发生）。
        Assert.Equal(60m, ctx.CrossMaterialRequiredQty[("A", "X")]);
        Assert.Equal(40m, ctx.CrossMaterialRequiredQty[("B", "X")]);
        Assert.Equal(2, ctx.CrossMaterialEdges.Keys.Count(k => k.Child == "X"));
    }
}
