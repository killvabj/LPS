using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **模式B MB-T06（09 验收包 v2.5）**：同需求多 LPD / 来源 —— 父边、节点及供给不重复累计，真实份额可追。
///
/// <para>夹具：消费者 A 同时承接两个生产者 LPD：X1（物料 200，40）与 X2（物料 201，60）。</para>
///
/// <para>本用例钉：两条边按生产者身份分开保留；合计 100 不被写成 200；
/// 消费者侧不做"取首个 LPD"的坍缩。</para>
/// </summary>
public sealed class MBT06MultiLpdSameDemandTests
{
    private static DomainSolveRequest Request() => new()
    {
        LogicalProductionDemands = new List<LogicalProductionDemand>
        {
            Demand("A", 100, 100m, 3),
            Demand("X1", 200, 40m, 1),
            Demand("X2", 201, 60m, 2)
        },
        MaterialRequirementLinks = new List<MaterialRequirementLink>
        {
            Link("X1", producerMaterial: 200, qty: 40m, allocSeq: 1),
            Link("X2", producerMaterial: 201, qty: 60m, allocSeq: 2)
        }
    };

    private static LogicalProductionDemand Demand(string key, int materialId, decimal qty, int seq) => new()
    {
        LogicalDemandKey = key,
        DemandKey = "ORDER_" + key,
        AllocationSequence = seq,
        MaterialId = materialId,
        FactoryId = 1,
        NetOutputQty = qty,
        PlannedProcessQty = qty,
        DemandSequence = seq
    };

    private static MaterialRequirementLink Link(string producer, int producerMaterial, decimal qty, long allocSeq) => new()
    {
        ConsumerLogicalDemandKey = "A",
        ProducerLogicalDemandKey = producer,
        ChildDemandKey = "ORDER_" + producer,
        ConsumerMaterialId = 100,
        ProducerMaterialId = producerMaterial,
        RequiredQty = qty,
        ProducerAllocationSequence = allocSeq,
        LagMinutes = 0m
    };

    [Fact]
    public void 同需求多LPD_两条边分开保留_合计100不被写成200()
    {
        var ctx = new PhaseOneConstraintBuilder().BuildConstraints(Request());

        // ① 两个生产者各自一条边。
        Assert.Equal(40m, ctx.CrossMaterialRequiredQty[("A", "X1")]);
        Assert.Equal(60m, ctx.CrossMaterialRequiredQty[("A", "X2")]);
        Assert.Equal(2, ctx.CrossMaterialEdges.Keys.Count(k => k.Parent == "A"));

        // ② 合计 100（不重复累计成 200）。
        Assert.Equal(100m, ctx.CrossMaterialRequiredQty[("A", "X1")]
                          + ctx.CrossMaterialRequiredQty[("A", "X2")]);

        // ③ 拓扑保留两个生产者，且都在消费者之前。
        Assert.Contains("X1", ctx.CrossMaterialOrder);
        Assert.Contains("X2", ctx.CrossMaterialOrder);
        Assert.True(ctx.CrossMaterialOrder.IndexOf("X1") < ctx.CrossMaterialOrder.IndexOf("A"));
        Assert.True(ctx.CrossMaterialOrder.IndexOf("X2") < ctx.CrossMaterialOrder.IndexOf("A"));
    }
}
