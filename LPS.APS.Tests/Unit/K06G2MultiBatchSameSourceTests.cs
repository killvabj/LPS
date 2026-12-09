using System;
using System.Collections.Generic;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v2.24 §2.1 / v2.30 G2 点名的验收案例**：
///
/// <para>「S1=60@T1、S2=40@T2；B 已合法绑定 S2=40；A 合法两批 30+30，**两批都取 S1**，
/// 总 S1=60/S2=40，A 均可 T1 齐套（假定已有业务顺序允许且无其它限制）。」
/// 「A 真实绑定 S2=40@T2、S1 空 40@T1，不允许改配时 A 仍不得早于 T2。」</para>
///
/// <para>本组在 **P5 台账入口**（`ComputeLedgerReadyTimes`）钉三件事：</para>
/// <list type="number">
///   <item>A 的齐套时点由**本父件真实足迹所在来源**决定 ⇒ 绑 S1 就 T1，不被 B 占 S2 推后；</item>
///   <item>足迹跨两个来源/两个时点时，按**第二片的时间**累计到必要量 ⇒ T2（不拿池子里更早的空闲源提前）；</item>
///   <item>本父足迹不足必要量时**不给该边时点**（不是拿别家的量凑数）。</item>
/// </list>
///
/// <para>纯内存、不连库、不跑求解器。</para>
/// </summary>
public sealed class K06G2MultiBatchSameSourceTests
{
    private static readonly DateTime T1 = new(2026, 12, 5, 8, 0, 0);
    private static readonly DateTime T2 = new(2026, 12, 8, 8, 0, 0);
    private const string C = "C";
    private const string A = "A";
    private const string B = "B";
    private const string Src1 = "LINEAGE:1";   // S1 @ T1
    private const string Src2 = "LINEAGE:2";   // S2 @ T2

    private static DomainSolveRequest Request() => new()
    {
        PlanVersionId = 1,
        DomainKey = "D",
        PlanningStart = T1.AddDays(-1),
        PlanningEnd = T2.AddDays(30),
        LogicalProductionDemands = new List<LogicalProductionDemand>
        {
            new()
            {
                LogicalDemandKey = C, DemandKey = "C", AllocationSequence = 1, MaterialId = 901,
                FactoryId = 1, NetOutputQty = 100m, PlannedProcessQty = 100m, DemandSequence = 1,
                QuantityAuthority = QuantityAuthorityValues.None
            },
            new()
            {
                LogicalDemandKey = B, DemandKey = "B", AllocationSequence = 2, MaterialId = 903,
                FactoryId = 1, NetOutputQty = 40m, PlannedProcessQty = 40m, DemandSequence = 2,
                QuantityAuthority = QuantityAuthorityValues.None
            },
            new()
            {
                LogicalDemandKey = A, DemandKey = "A", AllocationSequence = 3, MaterialId = 902,
                FactoryId = 1, NetOutputQty = 60m, PlannedProcessQty = 60m, DemandSequence = 3,
                QuantityAuthority = QuantityAuthorityValues.None
            }
        },
        AllocationLineage = new List<AllocationLineage>
        {
            new()
            {
                AllocationSequence = 1, DemandKey = "C", MaterialId = 901,
                SupplyType = "INVENTORY", SupplyKey = "S1", Quantity = 60m, AvailableTime = T1
            },
            new()
            {
                AllocationSequence = 2, DemandKey = "C", MaterialId = 901,
                SupplyType = "INVENTORY", SupplyKey = "S2", Quantity = 40m, AvailableTime = T2
            }
        }
    };

    /// <summary>
    /// 场景一（v2.24 原例）：A 的两批 30+30 **都取 S1**，B 绑 S2 ⇒ A 在 T1 齐套、B 在 T2。
    /// </summary>
    [Fact]
    public void A两批均取S1_A在T1齐套_不被B占S2推后()
    {
        var constraints = new ConstraintContext();
        AddEdge(constraints, A, 60m);
        AddEdge(constraints, B, 40m);

        // 逐父 + 逐来源账：A 的 60 全在 S1；B 的 40 全在 S2
        constraints.SharedSupplyCommittedByEdge[(A, C)] = 60m;
        constraints.SharedSupplyCommittedByEdge[(B, C)] = 40m;
        constraints.SharedSupplyConsumedQty[C] = 100m;
        constraints.SharedSupplyConsumedBySource[(C, Src1)] = 60m;
        constraints.SharedSupplyConsumedBySource[(C, Src2)] = 40m;
        constraints.SharedSupplyCommittedByParentSource[(A, C, Src1)] = 60m;
        constraints.SharedSupplyCommittedByParentSource[(B, C, Src2)] = 40m;

        var ready = PhaseFiveCompression.ComputeLedgerReadyTimesForTest(
            Request(), new List<FinalTaskDraft>(), constraints);

        Assert.Equal(T1, ready[(A, C)]);
        Assert.Equal(T2, ready[(B, C)]);
    }

    /// <summary>
    /// 场景二（不得借空闲源提前）：A 的 60 跨两片（S1 30@T1 + S2 30@T2）⇒ 累计到 60 在 **T2**；
    /// 同时 B 只有 30@S1、不足必要 40 ⇒ **不给该边时点**（不拿 A 的份额凑数）。
    /// </summary>
    [Fact]
    public void A跨两来源_按第二片时间T2_足迹不足的边不给时点()
    {
        var constraints = new ConstraintContext();
        AddEdge(constraints, A, 60m);
        AddEdge(constraints, B, 40m);

        constraints.SharedSupplyCommittedByEdge[(A, C)] = 60m;
        constraints.SharedSupplyCommittedByEdge[(B, C)] = 30m;
        constraints.SharedSupplyConsumedQty[C] = 90m;
        constraints.SharedSupplyConsumedBySource[(C, Src1)] = 60m;   // A 30 + B 30
        constraints.SharedSupplyConsumedBySource[(C, Src2)] = 30m;   // A 30
        constraints.SharedSupplyCommittedByParentSource[(A, C, Src1)] = 30m;
        constraints.SharedSupplyCommittedByParentSource[(A, C, Src2)] = 30m;
        constraints.SharedSupplyCommittedByParentSource[(B, C, Src1)] = 30m;

        var ready = PhaseFiveCompression.ComputeLedgerReadyTimesForTest(
            Request(), new List<FinalTaskDraft>(), constraints);

        Assert.Equal(T2, ready[(A, C)]);                 // 按真实足迹累计，不按最早的 S1 提前
        Assert.DoesNotContain((B, C), ready.Keys);       // 足迹 30 < 必要 40 ⇒ 不给时点
    }

    private static void AddEdge(ConstraintContext constraints, string parent, decimal required)
        => constraints.CrossMaterialEdges[(parent, C)] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = parent, ChildKey = C, RequiredQty = required, LagMinutes = 0m }
        };
}
