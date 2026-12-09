using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **模式B MB-T02（09 验收包 v2.5）**：A 要 60、B 要 40，共用同一子件节点 X（节点 100）。
///
/// <para>必要结果：两条**真实父边**各自保留 60 / 40；节点供给合计只算一次（60+40=100），
/// 不因两个父而被计成 200，也不预先按父拆供给。</para>
///
/// <para>本用例先钉**约束层**（P1 建边与拓扑）；端到端（P2–P5 实际份额/资源）另补。</para>
/// </summary>
public sealed class MBT02SharedChildNodeTests
{
    private static DomainSolveRequest Request() => new()
    {
        LogicalProductionDemands = new List<LogicalProductionDemand>
        {
            Demand("A", 100, 60m, seq: 3),
            Demand("B", 101, 40m, seq: 4),
            Demand("X", 200, 100m, seq: 1)
        },
        MaterialRequirementLinks = new List<MaterialRequirementLink>
        {
            Link(consumer: "A", consumerMaterial: 100, qty: 60m),
            Link(consumer: "B", consumerMaterial: 101, qty: 40m)
        },
        MaterialConstraints = new List<MaterialAvailabilitySlice>
        {
            new() { AllocationSequence = 1, MaterialId = 200, FactoryId = 1, Quantity = 100m, AvailableTime = new(2026, 12, 21, 8, 0, 0) }
        }
    };

    private static LogicalProductionDemand Demand(string key, int materialId, decimal qty, int seq) => new()
    {
        LogicalDemandKey = key,
        DemandKey = "ORDER_" + key,
        AllocationSequence = seq,
        MaterialId = materialId,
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
    public void 两父共用一个子件节点_逐父边60与40保留_节点合计只算100()
    {
        var ctx = new PhaseOneConstraintBuilder().BuildConstraints(Request());

        // ① 两条真实父边各自保留，互不覆盖。
        Assert.Equal(60m, ctx.CrossMaterialRequiredQty[("A", "X")]);
        Assert.Equal(40m, ctx.CrossMaterialRequiredQty[("B", "X")]);

        // ② 节点合计只算一次：60+40=100，不是 200。
        Assert.Equal(100m, ctx.CrossMaterialRequiredQty[("A", "X")] + ctx.CrossMaterialRequiredQty[("B", "X")]);

        // ③ 拓扑：子件 X 必须排在两个父件之前（共享节点只出现一次）。
        var idxX = ctx.CrossMaterialOrder.IndexOf("X");
        Assert.True(idxX >= 0, "拓扑中缺子件 X：" + string.Join(",", ctx.CrossMaterialOrder));
        Assert.True(idxX < ctx.CrossMaterialOrder.IndexOf("A"));
        Assert.True(idxX < ctx.CrossMaterialOrder.IndexOf("B"));
        Assert.Equal(1, ctx.CrossMaterialOrder.Count(k => k == "X"));

        // ④ 不是"同父同子多边"的歧义场景（两个父各一条边）。
        Assert.DoesNotContain(("A", "X"), ctx.CrossMaterialEdgeAmbiguous);
        Assert.DoesNotContain(("B", "X"), ctx.CrossMaterialEdgeAmbiguous);
    }
}
