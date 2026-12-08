using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// 跨物料**逐真实边**保留（0号位 v2.14 §3 / v2.15 §3）。
///
/// <para>反例口径：同一 `(父,子)` 两条不同边 30/Lag120 与 20/Lag0。
/// 旧实现后写覆盖 ⇒ 只剩 20/Lag0，父件会比真实边下界**早开工**（不安全方向）。
/// 现要求：两条边都在、Lag 聚合取 max=120、Qty 聚合取 sum=50，并标记多边。</para>
/// </summary>
public sealed class K06CrossMaterialEdgeTests
{
    private static DomainSolveRequest Request(params MaterialRequirementLink[] links) => new()
    {
        LogicalProductionDemands = new List<LogicalProductionDemand>
        {
            new()
            {
                LogicalDemandKey = "P", DemandKey = "ORDER_P", AllocationSequence = 1,
                MaterialId = 100, NetOutputQty = 50m, PlannedProcessQty = 50m, DemandSequence = 2
            },
            new()
            {
                LogicalDemandKey = "C", DemandKey = "ORDER_C", AllocationSequence = 2,
                MaterialId = 200, NetOutputQty = 50m, PlannedProcessQty = 50m, DemandSequence = 1
            }
        },
        MaterialRequirementLinks = links.ToList()
    };

    private static MaterialRequirementLink Link(decimal qty, decimal lagMinutes) => new()
    {
        ConsumerLogicalDemandKey = "P",
        ProducerLogicalDemandKey = "C",
        ChildDemandKey = "ORDER_C",
        ConsumerMaterialId = 100,
        ProducerMaterialId = 200,
        RequiredQty = qty,
        ProducerAllocationSequence = 2,
        LagMinutes = lagMinutes
    };

    [Fact]
    public void 同父同子两条不同边_逐边保留_聚合取maxLag与sumQty()
    {
        // 顺序刻意把「小 Lag」放后面：旧的后写覆盖会留下 Lag=0（父件过早）。
        var ctx = new PhaseOneConstraintBuilder().BuildConstraints(
            Request(Link(30m, 120m), Link(20m, 0m)));

        var edges = ctx.CrossMaterialEdges[("P", "C")];
        Assert.Equal(2, edges.Count);
        Assert.Contains(edges, e => e.RequiredQty == 30m && e.LagMinutes == 120m);
        Assert.Contains(edges, e => e.RequiredQty == 20m && e.LagMinutes == 0m);

        Assert.True(ctx.CrossMaterialEdgeAmbiguous.Contains(("P", "C")));
        Assert.Equal(120m, ctx.CrossMaterialLagMinutes[("P", "C")]);   // 覆盖版会是 0
        Assert.Equal(50m, ctx.CrossMaterialRequiredQty[("P", "C")]);   // 覆盖版会是 20
    }

    [Fact]
    public void 完全同字段重复传输_去重为一条边且不标多边()
    {
        var ctx = new PhaseOneConstraintBuilder().BuildConstraints(
            Request(Link(30m, 0m), Link(30m, 0m)));

        Assert.Single(ctx.CrossMaterialEdges[("P", "C")]);
        Assert.DoesNotContain(("P", "C"), ctx.CrossMaterialEdgeAmbiguous);
        Assert.Equal(0m, ctx.CrossMaterialLagMinutes[("P", "C")]);
        Assert.Equal(30m, ctx.CrossMaterialRequiredQty[("P", "C")]);       // 不去重会变 60
    }

    [Fact]
    public void 同父同子多条边_拓扑按不同子件计_父件仍排在子件之后()
    {
        var ctx = new PhaseOneConstraintBuilder().BuildConstraints(
            Request(Link(30m, 0m), Link(20m, 0m)));

        Assert.False(ctx.CrossMaterialHasCycle);
        var idxChild = ctx.CrossMaterialOrder.IndexOf("C");
        var idxParent = ctx.CrossMaterialOrder.IndexOf("P");
        Assert.True(idxChild >= 0 && idxParent > idxChild,
            "子件必须排在父件之前；实际=" + string.Join(",", ctx.CrossMaterialOrder));
    }
}
