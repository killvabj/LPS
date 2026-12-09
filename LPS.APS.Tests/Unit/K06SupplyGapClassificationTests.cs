using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v2.23 §2.2：P5 必须把「已知不足」与「不可判」分开**，不得一律静默跳过。
///
/// <list type="bullet">
///   <item>**已知不足**：台账里有可入账供给事件，但扣掉其它父件后合计 &lt; 本边必要量
///     ⇒ 数量事实已可判不足（应局部拒绝 / 计真实 U）；</item>
///   <item>**不可判**：台账里没有任何可用供给事件（LT-only / 时间未知）⇒ 只能保守下界。</item>
/// </list>
///
/// <para>本用例钉：①两类都能被识别并分别计数；②只产出**一条**汇总诊断（不逐边刷屏）；
/// ③不改变时点结果（`ready` 只含可达边）。</para>
/// <para>纯内存，不连库。</para>
/// </summary>
public sealed class K06SupplyGapClassificationTests
{
    private static readonly DateTime D0 = new(2026, 12, 20, 8, 0, 0);
    private const string Stage = "STAGE1";
    private const string S1 = "LINEAGE:1";

    /// <summary>
    /// A 零提交、B 已占 20；子件总量 30 ⇒ A 的可用只剩 10、而全边必要 40 ⇒ **已知不足**。
    /// B 自己仍可达（30 − 0 ≥ 20），故 `ready` 里应只有 B。
    /// </summary>
    [Fact]
    public void 已知不足与可达边并存_分别计数且只记一条诊断()
    {
        var request = RequestWithSupply(30m, D0.AddHours(1));
        var constraints = new ConstraintContext();
        constraints.CrossMaterialEdges[("A", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "A", ChildKey = "C", RequiredQty = 40m, LagMinutes = 0m }
        };
        constraints.CrossMaterialEdges[("B", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "B", ChildKey = "C", RequiredQty = 20m, LagMinutes = 0m }
        };

        // B 已提交 20（A 零提交）
        constraints.SharedSupplyCommittedByEdge[("B", "C")] = 20m;
        constraints.SharedSupplyConsumedQty["C"] = 20m;
        constraints.SharedSupplyConsumedBySource[("C", S1)] = 20m;
        constraints.SharedSupplyCommittedByParentSource[("B", "C", S1)] = 20m;

        var ready = PhaseFiveCompression.ComputeLedgerReadyTimesForTest(
            request, new List<FinalTaskDraft>(), constraints, reportSupplyGaps: true);

        // 结果不变：只有可达的 B 被注记
        Assert.True(ready.ContainsKey(("B", "C")), "B 应可达；实际键=" + string.Join(",", ready.Keys));
        Assert.False(ready.ContainsKey(("A", "C")), "A 已知不足，不应注记时点");

        // 诊断只有一条，且两类分别计数
        var notes = constraints.TraceNotes
            .Where(n => n.ReasonCode == "K06_SHARED_SUPPLY_GAP_CLASSIFIED")
            .ToList();
        var note = Assert.Single(notes);
        Assert.Contains("已知不足 1 条边", note.Message, StringComparison.Ordinal);
        Assert.Contains("不可判 0 条边", note.Message, StringComparison.Ordinal);
        Assert.Contains("A→C", note.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// 台账里一个可用供给事件都没有 ⇒ **时间未知**（0号位 v2.29 §2.4 要求独立区分的四类之一）：
    /// 不给任何时点、**不退前缀**；诊断只按「时间未知」计数，不得误报成已知不足或不可判。
    /// </summary>
    [Fact]
    public void 无任何可用供给事件_时间未知_只按时间未知计数()
    {
        var request = RequestWithSupply(0m, D0.AddHours(1));   // 显式 0 行 ⇒ 时间表为空
        var constraints = new ConstraintContext();
        constraints.CrossMaterialEdges[("A", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "A", ChildKey = "C", RequiredQty = 10m, LagMinutes = 0m }
        };

        var ready = PhaseFiveCompression.ComputeLedgerReadyTimesForTest(
            request, new List<FinalTaskDraft>(), constraints, reportSupplyGaps: true);

        Assert.Empty(ready);

        var note = Assert.Single(constraints.TraceNotes
            .Where(n => n.ReasonCode == "K06_SHARED_SUPPLY_GAP_CLASSIFIED"));
        Assert.Contains("已知不足 0 条边", note.Message, StringComparison.Ordinal);
        Assert.Contains("时间未知 1 个", note.Message, StringComparison.Ordinal);
    }

    private static DomainSolveRequest RequestWithSupply(decimal qty, DateTime at)
        => new()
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
            AllocationLineage = new List<AllocationLineage>
            {
                new()
                {
                    AllocationSequence = 1, DemandKey = "C", MaterialId = 901,
                    SupplyType = "INVENTORY", SupplyKey = "S1", Quantity = qty, AvailableTime = at
                }
            }
        };
}
