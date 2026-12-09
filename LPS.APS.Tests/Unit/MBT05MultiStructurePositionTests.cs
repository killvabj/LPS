using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **模式B MB-T05（09 验收包 v2.5）**：同父物料多个结构位置 —— 不按物料反查首个 LPD，保留真实边。
///
/// <para>夹具：父 A（物料 100）在 BOM 上有**两个结构位置**都用子件物料 200：
/// 位置一（X1）40、位置二（X2）60，各走自己的生产者需求。</para>
///
/// <para>本用例钉：两条边按**生产者需求身份**分开保留（40 / 60），
/// 不被"按物料找回第一条 LPD"合掉，也不把两份合成一条 100。</para>
/// </summary>
public sealed class MBT05MultiStructurePositionTests
{
    private static DomainSolveRequest Request() => new()
    {
        LogicalProductionDemands = new List<LogicalProductionDemand>
        {
            Demand("A", 100, 100m, 3),
            Demand("X1", 200, 40m, 1),
            Demand("X2", 200, 60m, 2)
        },
        MaterialRequirementLinks = new List<MaterialRequirementLink>
        {
            Link("A", "X1", "ORDER_X1", qty: 40m),
            Link("A", "X2", "ORDER_X2", qty: 60m)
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

    private static MaterialRequirementLink Link(string parent, string childKey, string childDemandKey, decimal qty) => new()
    {
        ConsumerLogicalDemandKey = parent,
        ProducerLogicalDemandKey = childKey,
        ChildDemandKey = childDemandKey,
        ConsumerMaterialId = 100,
        ProducerMaterialId = 200,
        RequiredQty = qty,
        ProducerAllocationSequence = childKey == "X1" ? 1 : 2,
        LagMinutes = 0m
    };

    [Fact]
    public void 同父两个结构位置_按生产者需求分开保留_不按物料合掉()
    {
        var ctx = new PhaseOneConstraintBuilder().BuildConstraints(Request());

        // ① 两个位置都在（按生产者需求身份），不被"按物料取首个 LPD"合掉。
        Assert.Equal(40m, ctx.CrossMaterialRequiredQty[("A", "X1")]);
        Assert.Equal(60m, ctx.CrossMaterialRequiredQty[("A", "X2")]);

        // ② 子件物料相同（200），但边不是一条。
        Assert.Equal(2, ctx.CrossMaterialEdges.Keys.Count(k => k.Parent == "A"));

        // ③ 拓扑里两个生产者都保留。
        Assert.Contains("X1", ctx.CrossMaterialOrder);
        Assert.Contains("X2", ctx.CrossMaterialOrder);
        Assert.True(ctx.CrossMaterialOrder.IndexOf("X1") < ctx.CrossMaterialOrder.IndexOf("A"));
        Assert.True(ctx.CrossMaterialOrder.IndexOf("X2") < ctx.CrossMaterialOrder.IndexOf("A"));
    }
}
