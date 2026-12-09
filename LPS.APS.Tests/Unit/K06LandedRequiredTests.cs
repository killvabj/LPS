using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v2.24 §2.2 反例①：已落 50、账 20，必须发现漏扣。**
///
/// <para>旧口径 `required = 已提交 &lt; 整边 ? 已提交 : 整边` 把**账上记的量**当成了「真实必要量」：
/// 父件实际落了 50 件、按边单耗应耗 50，但四账只提交了 20 ⇒ required=20 ⇒ **按 20 通过**。</para>
///
/// <para>本组用例钉住：必要量必须由「合法已落批的原始需求份额（ATS）× 边单耗」独立推导；
/// 足迹不足即是**账本漏扣**，如实上报，不得含糊成「不可判」或拿别家的可用量凑数。</para>
///
/// <para>纯内存、合成夹具，不连库、不跑求解器。</para>
/// </summary>
public sealed class K06LandedRequiredTests
{
    private static readonly DateTime D0 = new(2026, 12, 20, 8, 0, 0);
    private const string Stage = "STAGE1";
    private const string S1 = "LINEAGE:1";
    private const string Parent = "P";
    private const string Child = "C";

    /// <summary>父件净量 50、边必要量 50（1:1）；子件供给 100@T1 足够。</summary>
    private static DomainSolveRequest Request()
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
                    LogicalDemandKey = Child, DemandKey = "C", AllocationSequence = 1, MaterialId = 901,
                    FactoryId = 1, StartStageCode = Stage, NetOutputQty = 100m,
                    PlannedProcessQty = 100m, DemandSequence = 1,
                    RequiredAvailableTime = D0.AddDays(30), QuantityAuthority = QuantityAuthorityValues.None
                },
                new()
                {
                    LogicalDemandKey = Parent, DemandKey = "P", AllocationSequence = 2, MaterialId = 902,
                    FactoryId = 1, StartStageCode = Stage, NetOutputQty = 50m,
                    PlannedProcessQty = 50m, DemandSequence = 2,
                    RequiredAvailableTime = D0.AddDays(30), QuantityAuthority = QuantityAuthorityValues.None
                }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new()
                {
                    AllocationSequence = 1, DemandKey = "C", MaterialId = 901,
                    SupplyType = "INVENTORY", SupplyKey = "S1", Quantity = 100m, AvailableTime = D0.AddHours(1)
                }
            }
        };

    /// <summary>台账只记了 20（父件实际应消费 50）。</summary>
    private static ConstraintContext LedgerRecorded20()
    {
        var constraints = new ConstraintContext();
        constraints.CrossMaterialEdges[(Parent, Child)] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = Parent, ChildKey = Child, RequiredQty = 50m, LagMinutes = 0m }
        };
        constraints.SharedSupplyCommittedByEdge[(Parent, Child)] = 20m;
        constraints.SharedSupplyConsumedQty[Child] = 20m;
        constraints.SharedSupplyConsumedBySource[(Child, S1)] = 20m;
        constraints.SharedSupplyCommittedByParentSource[(Parent, Child, S1)] = 20m;
        return constraints;
    }

    [Fact]
    public void 已落50而账上20_必须发现漏扣_不得按20通过()
    {
        var constraints = LedgerRecorded20();

        var ready = PhaseFiveCompression.ComputeLedgerReadyTimesForTest(
            Request(), new List<FinalTaskDraft>(), constraints, reportSupplyGaps: true,
            landedOriginalShareByDemand: new Dictionary<string, decimal> { [Parent] = 50m });

        // 不得给出「T1 齐套」这种基于 20 的结论。
        Assert.False(ready.ContainsKey((Parent, Child)),
            "账上 20、实际应耗 50，却被判为 T1 齐套 —— 漏扣没有被发现");

        // 必须如实上报：必要 50 / 足迹 20。
        var note = constraints.TraceNotes.Single(n => n.ReasonCode == "K06_SHARED_SUPPLY_GAP_CLASSIFIED");
        Assert.Contains("必要50", note.Message, StringComparison.Ordinal);
        Assert.Contains("可用20", note.Message, StringComparison.Ordinal);
    }

    /// <summary>两笔供给：20@T1 + 30@T5（合计 50），用来区分「按 20 判」还是「按 50 判」。</summary>
    private static DomainSolveRequest RequestSplitSupply()
    {
        var request = Request();
        var rows = (List<AllocationLineage>)request.AllocationLineage;
        rows.Clear();
        rows.Add(new AllocationLineage
        {
            AllocationSequence = 1, DemandKey = "C", MaterialId = 901,
            SupplyType = "INVENTORY", SupplyKey = "S1", Quantity = 20m, AvailableTime = D0.AddHours(1)
        });
        rows.Add(new AllocationLineage
        {
            AllocationSequence = 2, DemandKey = "C", MaterialId = 901,
            SupplyType = "INVENTORY", SupplyKey = "S2", Quantity = 30m, AvailableTime = D0.AddHours(5)
        });
        return request;
    }

    /// <summary>四账都记 50（自洽：20+30），但 ATS 显示父件只合法落下 20、余 30 是 U。</summary>
    private static ConstraintContext LedgerFullyCommitted50()
    {
        var constraints = new ConstraintContext();
        constraints.CrossMaterialEdges[(Parent, Child)] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = Parent, ChildKey = Child, RequiredQty = 50m, LagMinutes = 0m }
        };
        constraints.SharedSupplyCommittedByEdge[(Parent, Child)] = 50m;
        constraints.SharedSupplyConsumedQty[Child] = 50m;
        constraints.SharedSupplyConsumedBySource[(Child, S1)] = 20m;
        constraints.SharedSupplyConsumedBySource[(Child, "LINEAGE:2")] = 30m;
        constraints.SharedSupplyCommittedByParentSource[(Parent, Child, S1)] = 20m;
        constraints.SharedSupplyCommittedByParentSource[(Parent, Child, "LINEAGE:2")] = 30m;
        return constraints;
    }

    /// <summary>
    /// **0号位 v1.47 §2.2 原文方向**：「**合法只落 20/U30 时才需要 20，而不是账上记 20 就算合法**」。
    ///
    /// <para>反向同理：四账记满 50，但 ATS 只说父件合法落了 20（余 30 是 U）⇒ 必要量必须是 **20**，
    /// 不得用台账把它抬回 50。旧写法 `max(台账口径, landed)` 会取 50 ⇒ 齐套被推到 T5；
    /// 按原文取 landed=20 ⇒ T1 齐套。</para>
    /// </summary>
    [Fact]
    public void 账上记满50而ATS只落20_按20判T1齐套_不得按台账抬到50()
    {
        var constraints = LedgerFullyCommitted50();

        var ready = PhaseFiveCompression.ComputeLedgerReadyTimesForTest(
            RequestSplitSupply(), new List<FinalTaskDraft>(), constraints, reportSupplyGaps: true,
            landedOriginalShareByDemand: new Dictionary<string, decimal> { [Parent] = 20m });

        Assert.True(ready.ContainsKey((Parent, Child)));
        Assert.Equal(D0.AddHours(1), ready[(Parent, Child)]);   // T1（20 已齐），不是 T5（50 才齐）
    }

    /// <summary>对照：父件确实只落了 20 ⇒ 必要量就是 20，足迹 20 齐套于 T1（不误伤）。</summary>
    [Fact]
    public void 已落20且账上20_按20判_T1齐套()
    {
        var constraints = LedgerRecorded20();

        var ready = PhaseFiveCompression.ComputeLedgerReadyTimesForTest(
            Request(), new List<FinalTaskDraft>(), constraints, reportSupplyGaps: true,
            landedOriginalShareByDemand: new Dictionary<string, decimal> { [Parent] = 20m });

        Assert.True(ready.ContainsKey((Parent, Child)), "实际只落 20 时不应误判为漏扣");
        Assert.Equal(D0.AddHours(1), ready[(Parent, Child)]);
        Assert.DoesNotContain(constraints.TraceNotes,
            n => n.ReasonCode == "K06_SHARED_SUPPLY_GAP_CLASSIFIED");
    }

    /// <summary>
    /// **0号位 v1.47 §2.2 鉴别反例③**：明确供给不足 / 时间未知 / **账本错位**三类
    /// 必须走不同出口，不能混成一个 false。
    ///
    /// <para>本用例构造「四账自洽、但引用的来源不在时间线上」⇒ 账本错位：
    /// 必须被**独立计数**（账本错位 1 / 不可判 0 / 已知不足 0），
    /// 而不是被当成「不可判」或被静默判成可达成。</para>
    /// </summary>
    [Fact]
    public void 账本错位_走独立出口_不与不可判混算()
    {
        var constraints = new ConstraintContext();
        constraints.CrossMaterialEdges[(Parent, Child)] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = Parent, ChildKey = Child, RequiredQty = 50m, LagMinutes = 0m }
        };

        // 四账互相自洽（总数 20 = 逐父 20 = 逐来源 20），但来源 LINEAGE:99 不存在于 timeline
        //   （timeline 只有 LEDGER 的 LINEAGE:1）⇒ 账本错位，不得据此算时点。
        const string Ghost = "LINEAGE:99";
        constraints.SharedSupplyCommittedByEdge[(Parent, Child)] = 20m;
        constraints.SharedSupplyConsumedQty[Child] = 20m;
        constraints.SharedSupplyConsumedBySource[(Child, Ghost)] = 20m;
        constraints.SharedSupplyCommittedByParentSource[(Parent, Child, Ghost)] = 20m;

        var ready = PhaseFiveCompression.ComputeLedgerReadyTimesForTest(
            Request(), new List<FinalTaskDraft>(), constraints, reportSupplyGaps: true);

        // 出口是「退回落前缀口径」（保守、仍可能算出时点），但**必须留痕**，
        //   且不得被混成「不可判」或「已知不足」——那才是 0号位 要的三类分离。
        _ = ready;

        var note = Assert.Single(constraints.TraceNotes,
            n => n.ReasonCode == "K06_SHARED_SUPPLY_GAP_CLASSIFIED");
        Assert.Contains("账本错位 1 条边", note.Message, StringComparison.Ordinal);
        Assert.Contains("不可判 0 条边", note.Message, StringComparison.Ordinal);
        Assert.Contains("已知不足 0 条边", note.Message, StringComparison.Ordinal);
    }
}
