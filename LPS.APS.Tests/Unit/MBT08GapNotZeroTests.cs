using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **模式B MB-T08（09 验收包 v2.5）**：零或部分承接 —— 真实需求、缺口不丢失，不把缺记录当零。
///
/// <para>两格夹具，需求都真实要 100：</para>
/// <list type="number">
///   <item>**零承接**：完全没有任何供给事实；</item>
///   <item>**部分承接**：只有库存 60。</item>
/// </list>
///
/// <para>钉：父边需求始终是 100；缺口不得被"没有记录=0"填平——
/// 零承接时缺口就是 100，部分承接时缺口 40 仍可算，绝不把需求改小。</para>
/// </summary>
public sealed class MBT08GapNotZeroTests
{
    private static DomainSolveRequest Request(decimal? inventory) => new()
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
        MaterialConstraints = inventory is decimal qty
            ? new List<MaterialAvailabilitySlice>
            {
                new() { AllocationSequence = 1, MaterialId = 200, FactoryId = 1, Quantity = qty, AvailableTime = new(2026, 12, 21, 8, 0, 0) }
            }
            : new List<MaterialAvailabilitySlice>()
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
    public void 零承接_需求仍100_不把缺记录当零()
    {
        var request = Request(inventory: null);
        var ctx = new PhaseOneConstraintBuilder().BuildConstraints(request);

        Assert.Equal(100m, ctx.CrossMaterialRequiredQty[("A", "X")]);
        Assert.Empty(request.MaterialConstraints);
        Assert.Empty(request.PiStageQuantityBaselines);
        Assert.Equal(100m, request.LogicalProductionDemands.Single(d => d.LogicalDemandKey == "A").NetOutputQty);
    }

    [Fact]
    public void 部分承接60_需求仍100_缺口40可算()
    {
        var request = Request(inventory: 60m);
        var ctx = new PhaseOneConstraintBuilder().BuildConstraints(request);

        Assert.Equal(100m, ctx.CrossMaterialRequiredQty[("A", "X")]);
        var supply = Assert.Single(request.MaterialConstraints);
        Assert.Equal(60m, supply.Quantity);
        Assert.Equal(40m, ctx.CrossMaterialRequiredQty[("A", "X")] - supply.Quantity);
    }
}
