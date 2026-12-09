using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **模式B MB-T04（09 验收包 v2.5）**：生产来源承接 70 **不得代替**父边总需 100。
///
/// <para>夹具：父 A 对子件 X 的真实父边需求 = **100**；供给侧是库存 30 + PI 70（承接 70）。</para>
///
/// <para>本用例钉：P1 建约束后父边需求仍是 **100**，不被"承接量 70"或"PI 70"覆盖/缩小；
/// 供给侧的 70 是来源事实，不是父边总需。端到端按 100 消费另补。</para>
/// </summary>
public sealed class MBT04CarryNotParentEdgeTests
{
    private const string Pi = "17288734";

    private static DomainSolveRequest Request() => new()
    {
        LogicalProductionDemands = new List<LogicalProductionDemand>
        {
            Demand("A", 100, 100m, 3),
            Demand("X", 200, 100m, 1)
        },
        MaterialRequirementLinks = new List<MaterialRequirementLink>
        {
            new()
            {
                ConsumerLogicalDemandKey = "A",
                ProducerLogicalDemandKey = "X",
                ChildDemandKey = "ORDER_X",
                ConsumerMaterialId = 100,
                ProducerMaterialId = 200,
                RequiredQty = 100m,
                ProducerAllocationSequence = 1,
                LagMinutes = 0m
            }
        },
        MaterialConstraints = new List<MaterialAvailabilitySlice>
        {
            new() { AllocationSequence = 1, MaterialId = 200, FactoryId = 1, Quantity = 30m, AvailableTime = new(2026, 12, 21, 8, 0, 0) }
        },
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

    [Fact]
    public void 承接70不得代替父边总需100_建约束后父边仍是100()
    {
        var request = Request();
        var ctx = new PhaseOneConstraintBuilder().BuildConstraints(request);

        // ① 父边总需 = 100（真实边），不被承接量 70 覆盖。
        Assert.Equal(100m, ctx.CrossMaterialRequiredQty[("A", "X")]);

        // ② 供给侧 70 是真实来源事实，单独存在，不被当成父边需求。
        var baseline = Assert.Single(request.PiStageQuantityBaselines);
        Assert.Equal(70m, baseline.StageFreeEligibleQty);
        Assert.NotEqual(baseline.StageFreeEligibleQty, ctx.CrossMaterialRequiredQty[("A", "X")]);

        // ③ 父需求自身净量仍是 100（不因承接 70 被缩小）。
        Assert.Equal(100m, request.LogicalProductionDemands.Single(d => d.LogicalDemandKey == "A").NetOutputQty);
    }
}
