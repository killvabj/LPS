using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **模式B MB-T09（09 验收包 v2.5）**：同物料、不同需求厂 ⇒ 不误并，需求厂/供给厂分开。
///
/// <para>夹具：两个父需求用**同一物料 100**，但 `FactoryId` 分别是 1 / 2，各要 60 / 40，
/// 共同消费子件节点 X（物料 200，供给在厂 1 100）。</para>
///
/// <para>必要结果：两条父边按**需求身份**分开保留，不因「同物料」被合成一个节点；
/// 子件供给片按自己的厂保留，不被需求厂覆盖。</para>
///
/// <para>本用例只钉**约束层**；跨厂供给资格/实际消费端到端另补。</para>
/// </summary>
public sealed class MBT09FactorySeparationTests
{
    private static DomainSolveRequest Request() => new()
    {
        LogicalProductionDemands = new List<LogicalProductionDemand>
        {
            Demand("P1", materialId: 100, factoryId: 1, qty: 60m, seq: 3),
            Demand("P2", materialId: 100, factoryId: 2, qty: 40m, seq: 4),
            Demand("X", materialId: 200, factoryId: 1, qty: 100m, seq: 1)
        },
        MaterialRequirementLinks = new List<MaterialRequirementLink>
        {
            Link(consumer: "P1", consumerMaterial: 100, qty: 60m),
            Link(consumer: "P2", consumerMaterial: 100, qty: 40m)
        },
        MaterialConstraints = new List<MaterialAvailabilitySlice>
        {
            new() { AllocationSequence = 1, MaterialId = 200, FactoryId = 1, Quantity = 100m, AvailableTime = new(2026, 12, 21, 8, 0, 0) }
        }
    };

    private static LogicalProductionDemand Demand(string key, int materialId, int factoryId, decimal qty, int seq) => new()
    {
        LogicalDemandKey = key,
        DemandKey = "ORDER_" + key,
        AllocationSequence = seq,
        MaterialId = materialId,
        FactoryId = factoryId,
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
    public void 同物料不同需求厂_两条父边分开保留_供给厂不被需求厂覆盖()
    {
        var request = Request();
        var ctx = new PhaseOneConstraintBuilder().BuildConstraints(request);

        // ① 两个父需求同物料 100，但厂不同 ⇒ 仍按需求身份分开，不合并。
        Assert.Equal(60m, ctx.CrossMaterialRequiredQty[("P1", "X")]);
        Assert.Equal(40m, ctx.CrossMaterialRequiredQty[("P2", "X")]);
        Assert.Equal(2, ctx.CrossMaterialEdges.Keys.Count(k => k.Child == "X"));

        // ② 需求厂各自保留在请求侧（不被合并成一个厂）。
        Assert.Equal(1, request.LogicalProductionDemands.Single(d => d.LogicalDemandKey == "P1").FactoryId);
        Assert.Equal(2, request.LogicalProductionDemands.Single(d => d.LogicalDemandKey == "P2").FactoryId);

        // ③ 子件供给片仍按供给厂 1（不被需求厂 P2=2 覆盖或复制）。
        var supply = Assert.Single(request.MaterialConstraints.Where(m => m.MaterialId == 200));
        Assert.Equal(1, supply.FactoryId);
        Assert.Equal(100m, supply.Quantity);

        // ④ 拓扑：子件 X 在两条边上都只有一份，两个父各自独立排在其后。
        Assert.Equal(1, ctx.CrossMaterialOrder.Count(k => k == "X"));
        Assert.True(ctx.CrossMaterialOrder.IndexOf("X") < ctx.CrossMaterialOrder.IndexOf("P1"));
        Assert.True(ctx.CrossMaterialOrder.IndexOf("X") < ctx.CrossMaterialOrder.IndexOf("P2"));
    }
}
