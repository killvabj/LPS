using System;
using System.Collections.Generic;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v2.24 §2.3：`KnownZero` 与未知正量不得混成「确定为零」。**
///
/// <para>五类事实必须互斥且保守：</para>
/// <list type="bullet">
///   <item>显式 0 行 ⇒ `KnownZero`（数量事实已可判不足）；</item>
///   <item>0 行 + 时间未知的正量 ⇒ `UnknownTime`（**不能**当确定零）；</item>
///   <item>合法正量可入账 ⇒ `Usable`；</item>
///   <item>负数量行混入 ⇒ `InvalidNegative`（不据此放大可承诺量，也不冒充已足量）；</item>
///   <item>一行供给都没有 ⇒ `None`。</item>
/// </list>
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public sealed class K06SupplyFactKindMixTests
{
    private static readonly DateTime D0 = new(2026, 12, 20, 8, 0, 0);
    private const string Stage = "STAGE1";

    private static DomainSolveRequest Request(params (decimal Qty, DateTime? At, string Type)[] rows)
    {
        var lineage = new List<AllocationLineage>();
        for (var i = 0; i < rows.Length; i++)
        {
            lineage.Add(new AllocationLineage
            {
                AllocationSequence = i + 1,
                DemandKey = "C",
                MaterialId = 901,
                SupplyType = rows[i].Type,
                SupplyKey = "S" + (i + 1),
                Quantity = rows[i].Qty,
                AvailableTime = rows[i].At
            });
        }

        return new DomainSolveRequest
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D0.AddDays(30),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = "C", DemandKey = "C", AllocationSequence = 1, MaterialId = 901,
                    FactoryId = 1, StartStageCode = Stage, NetOutputQty = 100m,
                    PlannedProcessQty = 100m, DemandSequence = 1,
                    RequiredAvailableTime = D0.AddDays(30), QuantityAuthority = QuantityAuthorityValues.None
                }
            },
            AllocationLineage = lineage
        };
    }

    [Fact]
    public void 只有显式零行_判KnownZero()
    {
        var kind = SharedSupplyLedger.ClassifySupplyFacts(Request((0m, D0, "INVENTORY")), null, "C");
        Assert.Equal(SharedSupplyLedger.SupplyFactKind.KnownZero, kind);
    }

    /// <summary>0 行 + 时间未知的非库存正量 ⇒ **不得**判 KnownZero，只能判 UnknownTime。</summary>
    [Fact]
    public void 零行加未知时间正量_不得混成KnownZero()
    {
        var kind = SharedSupplyLedger.ClassifySupplyFacts(
            Request((0m, D0, "INVENTORY"), (50m, null, "PURCHASE")), null, "C");
        Assert.Equal(SharedSupplyLedger.SupplyFactKind.UnknownTime, kind);
    }

    [Fact]
    public void 有时间正量_判Usable()
    {
        var kind = SharedSupplyLedger.ClassifySupplyFacts(
            Request((50m, D0.AddHours(1), "PURCHASE")), null, "C");
        Assert.Equal(SharedSupplyLedger.SupplyFactKind.Usable, kind);
    }

    /// <summary>负数量混入 ⇒ InvalidNegative：既不冒充已足量，也不当确定不足。</summary>
    [Fact]
    public void 负数量混入_判InvalidNegative_不放大可承诺量()
    {
        var kind = SharedSupplyLedger.ClassifySupplyFacts(
            Request((100m, D0.AddHours(1), "PURCHASE"), (-5m, D0, "INVENTORY")), null, "C");
        Assert.Equal(SharedSupplyLedger.SupplyFactKind.InvalidNegative, kind);
    }

    [Fact]
    public void 没有任何供给行_判None()
    {
        var kind = SharedSupplyLedger.ClassifySupplyFacts(Request(), null, "C");
        Assert.Equal(SharedSupplyLedger.SupplyFactKind.None, kind);
    }
}
