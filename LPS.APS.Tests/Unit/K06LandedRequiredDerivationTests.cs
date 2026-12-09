using System;
using System.Collections.Generic;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v2.29 §2.4：实际必要量由「合法已落原始份额 / 实际真实边」推导**——
/// 本组把推导的四个可验证面钉住（原文要求「仍核……圆整/非线性/多批和真实边」）：
///
/// <list type="number">
///   <item><b>线性折算</b>：`required = 边需求 × (已落份额 ÷ 父件净量)`；</item>
///   <item><b>多批汇总</b>：入参是**该父件已落份额的合计**（多批/多 Share 由调用方先汇总，
///         本函数只认合计，不会把同一父件按批重复计）；</item>
///   <item><b>多边回退</b>：同父同子有多条边 ⇒ **不入表**，调用方回退整条边需求（不猜哪条边）；</item>
///   <item><b>超额封顶</b>：已落 ≥ 父件净量 ⇒ 比例取 1，required = 整条边需求（不放大）。</item>
/// </list>
///
/// <para><b>非线性（如实声明）</b>：契约 `CrossMaterialEdge.RequiredQty` 只给「整条边的需求量」，
/// 没有「是否线性」的载体 ⇒ 本推导**假设线性**（单位耗量恒定）。真实非线性 BOM 无法由此证明，
/// 属已知边界，不在本函数内伪装成已覆盖。</para>
///
/// <para>纯内存、不连库、不跑求解器。</para>
/// </summary>
public sealed class K06LandedRequiredDerivationTests
{
    private const string Parent = "P";
    private const string Child = "C";

    private static DomainSolveRequest Request(decimal parentNet) => new()
    {
        PlanVersionId = 1,
        DomainKey = "D",
        LogicalProductionDemands = new List<LogicalProductionDemand>
        {
            new()
            {
                LogicalDemandKey = Parent, DemandKey = "DP", AllocationSequence = 1, MaterialId = 1,
                FactoryId = 1, StartStageCode = "S1", NetOutputQty = parentNet,
                PlannedProcessQty = parentNet, DemandSequence = 1,
                RequiredAvailableTime = new DateTime(2026, 12, 30),
                QuantityAuthority = QuantityAuthorityValues.None
            }
        }
    };

    /// <summary>`edges` 条同父同子边，每条需求 `requiredEach`。</summary>
    private static ConstraintContext Constraints(int edges, decimal requiredEach)
    {
        var constraints = new ConstraintContext();
        var list = new List<ConstraintContext.CrossMaterialEdge>();
        for (var i = 0; i < edges; i++)
        {
            list.Add(new ConstraintContext.CrossMaterialEdge
            {
                ParentKey = Parent, ChildKey = Child, RequiredQty = requiredEach, LagMinutes = 0m
            });
        }
        constraints.CrossMaterialEdges[(Parent, Child)] = list;
        return constraints;
    }

    /// <summary>父件净量 50、落 20、边需求 40 ⇒ 40 × (20/50) = 16。</summary>
    [Fact]
    public void 线性折算_按已落份额比例()
    {
        var map = PhaseFiveCompression.BuildLandedRequiredByEdgeForTest(
            Request(50m), Constraints(1, 40m),
            new Dictionary<string, decimal> { [Parent] = 20m });

        Assert.Equal(16m, map[(Parent, Child)]);
    }

    /// <summary>
    /// **多批**：入参是已落份额的**合计**（10 + 10）。同一父件多批不得重复放大 ——
    /// 合计 20 ⇒ 与「单笔 20」同值（16）。
    /// </summary>
    [Fact]
    public void 多批汇总_只认合计()
    {
        var twoBatchesSummed = 10m + 10m;
        var map = PhaseFiveCompression.BuildLandedRequiredByEdgeForTest(
            Request(50m), Constraints(1, 40m),
            new Dictionary<string, decimal> { [Parent] = twoBatchesSummed });

        Assert.Equal(16m, map[(Parent, Child)]);
    }

    /// <summary>**同父同子多条边** ⇒ 无法证明哪条边被消费 ⇒ 不入表（调用方回退整条边需求）。</summary>
    [Fact]
    public void 多边_不入表_回退整条边()
    {
        var map = PhaseFiveCompression.BuildLandedRequiredByEdgeForTest(
            Request(50m), Constraints(2, 40m),
            new Dictionary<string, decimal> { [Parent] = 20m });

        Assert.False(map.ContainsKey((Parent, Child)));
    }

    /// <summary>已落 ≥ 父件净量 ⇒ 比例取 1，required = 整条边（不放大）。</summary>
    [Fact]
    public void 超额落定_封顶到整条边()
    {
        var map = PhaseFiveCompression.BuildLandedRequiredByEdgeForTest(
            Request(50m), Constraints(1, 40m),
            new Dictionary<string, decimal> { [Parent] = 80m });

        Assert.Equal(40m, map[(Parent, Child)]);
    }

    /// <summary>
    /// **小数折算**：父件净量 3、落 1、边需求 100 ⇒ 100 × (1/3) = 33.333…
    /// 只要求「正数、且在合理误差内」，不假装是整数（圆整口径未由冻结文档规定）。
    /// </summary>
    [Fact]
    public void 小数折算_不伪造整数()
    {
        var map = PhaseFiveCompression.BuildLandedRequiredByEdgeForTest(
            Request(3m), Constraints(1, 100m),
            new Dictionary<string, decimal> { [Parent] = 1m });

        var value = map[(Parent, Child)];
        Assert.True(value > 0m);
        Assert.InRange(value, 33.3333m, 33.3334m);
    }

    /// <summary>没有已落份额 ⇒ 不入表（调用方用整条边需求，不是台账已提交量）。</summary>
    [Fact]
    public void 无已落份额_不入表()
    {
        var map = PhaseFiveCompression.BuildLandedRequiredByEdgeForTest(
            Request(50m), Constraints(1, 40m),
            new Dictionary<string, decimal>());

        Assert.Empty(map);
    }
}
