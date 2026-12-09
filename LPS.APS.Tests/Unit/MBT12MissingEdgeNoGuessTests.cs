using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **模式B MB-T12（09 验收包 v2.5）**：缺父边或真实 Qty —— 明示未提供/未保留，禁止猜。
///
/// <para>两格：</para>
/// <list type="number">
///   <item>**没有父边**：不得凭空造边、造需求量；</item>
///   <item>**父边在但 Qty=0（缺真实量）**：保留边与 0，不得用生产者净量顶替。</item>
/// </list>
/// </summary>
public sealed class MBT12MissingEdgeNoGuessTests
{
    private static DomainSolveRequest Request(bool withLink) => new()
    {
        LogicalProductionDemands = new List<LogicalProductionDemand>
        {
            Demand("A", 100, 100m, 2),
            Demand("X", 200, 100m, 1)
        },
        MaterialRequirementLinks = withLink
            ? new List<MaterialRequirementLink>
            {
                new()
                {
                    ConsumerLogicalDemandKey = "A",
                    ProducerLogicalDemandKey = "X",
                    ChildDemandKey = "ORDER_X",
                    ConsumerMaterialId = 100,
                    ProducerMaterialId = 200,
                    RequiredQty = 0m,          // 缺真实 Qty
                    ProducerAllocationSequence = 1,
                    LagMinutes = 0m
                }
            }
            : new List<MaterialRequirementLink>()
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

    [Fact]
    public void 缺父边_不凭空造边与需求量()
    {
        var ctx = new PhaseOneConstraintBuilder().BuildConstraints(Request(withLink: false));

        Assert.Empty(ctx.CrossMaterialEdges);
        Assert.False(ctx.CrossMaterialRequiredQty.ContainsKey(("A", "X")));
        Assert.False(ctx.CrossMaterialHasCycle);
    }

    [Fact]
    public void 父边在但Qty为零_保留零_不用生产者净量顶替()
    {
        var ctx = new PhaseOneConstraintBuilder().BuildConstraints(Request(withLink: true));

        // 边保留，但需求量为真实的 0（缺量），不得猜成生产者净量 100。
        Assert.True(ctx.CrossMaterialRequiredQty.ContainsKey(("A", "X")));
        Assert.Equal(0m, ctx.CrossMaterialRequiredQty[("A", "X")]);
        Assert.NotEqual(100m, ctx.CrossMaterialRequiredQty[("A", "X")]);
    }
}
