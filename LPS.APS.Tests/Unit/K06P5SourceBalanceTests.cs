using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v2.22 §2.1：P5 压缩/修复/最终硬校验不许再用「未扣的完整 timeline」推日期**。
///
/// <para>判别场景：T1 供 60、T2 供 40；业务顺序是 **B 在前、A 在后**，
/// 但实际承接是 **A 拿走 T1 的 40、B 拿 T1 剩 20 + T2 的 20**。</para>
///
/// <list type="bullet">
///   <item>旧「按业务顺序累加必要量」口径：B 前缀 40 ⇒ T1、A 前缀 80 ⇒ **T2**（错：A 的 40 全在 T1）；</item>
///   <item>逐父 + 逐来源余额：A 扣掉 B 的 T1 20 后 T1 余 40 ⇒ **T1**；B 扣掉 A 的 T1 40 后
///     需 T1 20 + T2 20 ⇒ **T2**（与实际承接一致）。</item>
/// </list>
///
/// <para>同时钉住保守方向（0号位 v2.29 §2.4）：**只有「真实无账」才许可退回业务顺序连续前缀**；
/// 错账（与总量对不上 / 等总错位）、边身份未知（歧义/多边）、时间未知（无可用事件）
/// 一律**不给时点**——错账不得 prefix、退 upEnd 或借空闲源。</para>
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public sealed class K06P5SourceBalanceTests
{
    private static readonly DateTime D0 = new(2026, 12, 27, 8, 0, 0);
    private const string Stage = "STAGE1";

    /// <summary>业务顺序 B 在前、A 在后；实际承接 A 拿 T1 40，B 拿 T1 20 + T2 20。</summary>
    private static ConstraintContext Baseline()
    {
        var constraints = Edges("A", "B");
        constraints.SharedSupplyCommittedByEdge[("A", "C")] = 40m;
        constraints.SharedSupplyCommittedByEdge[("B", "C")] = 40m;
        constraints.SharedSupplyConsumedQty["C"] = 80m;
        constraints.SharedSupplyConsumedBySource[("C", "LINEAGE:1")] = 60m;   // A40 + B20
        constraints.SharedSupplyConsumedBySource[("C", "LINEAGE:2")] = 20m;   // B20
        constraints.SharedSupplyCommittedByParentSource[("A", "C", "LINEAGE:1")] = 40m;
        constraints.SharedSupplyCommittedByParentSource[("B", "C", "LINEAGE:1")] = 20m;
        constraints.SharedSupplyCommittedByParentSource[("B", "C", "LINEAGE:2")] = 20m;
        return constraints;
    }

    [Fact]
    public void 后序A实际占T1_逐来源口径_A在T1_B在T2()
    {
        var t1 = D0.AddHours(1);
        var t2 = D0.AddHours(3);
        var request = RequestWithT1T2(t1, t2);
        var constraints = Baseline();

        var ready = PhaseFiveCompression.ComputeLedgerReadyTimesForTest(
            request, new List<FinalTaskDraft>(), constraints);

        // A：T1 60 − B 的 20 = 40 ⇒ A 的 40 在 T1 齐套。
        Assert.True(ready.ContainsKey(("A", "C")), "A 应拿到台账下界；实际键=" + string.Join(",", ready.Keys));
        Assert.Equal(t1, ready[("A", "C")]);

        // B：T1 60 − A 的 40 = 20，再叠 T2 的 40 ⇒ B 的 40 在 T2 齐套。
        Assert.True(ready.ContainsKey(("B", "C")), "B 应拿到台账下界；实际键=" + string.Join(",", ready.Keys));
        Assert.Equal(t2, ready[("B", "C")]);
    }

    /// <summary>
    /// **真实无账**（三本账全空）⇒ 允许退回业务顺序前缀：B 前缀 40 ⇒ T1、A 前缀 80 ⇒ T2。
    /// 与上一条成对，证明差异来自逐父来源账。
    ///
    /// <para>v2.29 §2.4：只有「真实无账」才许可前缀；若只是**缺一本账**（总量有量、逐父明细为空），
    /// 属错账，见下一条。</para>
    /// </summary>
    [Fact]
    public void 三本账全空_退回业务顺序前缀()
    {
        var t1 = D0.AddHours(1);
        var t2 = D0.AddHours(3);
        var request = RequestWithT1T2(t1, t2);
        var constraints = Baseline();
        constraints.SharedSupplyCommittedByParentSource.Clear();
        constraints.SharedSupplyCommittedByEdge.Clear();
        constraints.SharedSupplyConsumedQty.Clear();
        constraints.SharedSupplyConsumedBySource.Clear();

        var ready = PhaseFiveCompression.ComputeLedgerReadyTimesForTest(
            request, new List<FinalTaskDraft>(), constraints);

        Assert.Equal(t1, ready[("B", "C")]);
        Assert.Equal(t2, ready[("A", "C")]);
    }

    /// <summary>
    /// **四账集合不对称**（0号位 v2.29 §2.4）：只缺逐父明细、总量与来源账还在
    /// ⇒ 这是**缺一本账**（错账），不是「真实无账」⇒ 不注记任何时点，也不退前缀。
    /// </summary>
    [Fact]
    public void 缺逐父明细但总量非零_错账_不注记()
    {
        var t1 = D0.AddHours(1);
        var t2 = D0.AddHours(3);
        var request = RequestWithT1T2(t1, t2);
        var constraints = Baseline();
        constraints.SharedSupplyCommittedByParentSource.Clear();

        var ready = PhaseFiveCompression.ComputeLedgerReadyTimesForTest(
            request, new List<FinalTaskDraft>(), constraints);

        Assert.DoesNotContain(("A", "C"), ready.Keys);
        Assert.DoesNotContain(("B", "C"), ready.Keys);
    }

    /// <summary>释放后序 B：B 的逐来源足迹清空，A 仍只剩自己的 T1 40（不虚增）。</summary>
    [Fact]
    public void 释放B后_A仍在T1_B回落到可用下界()
    {
        var t1 = D0.AddHours(1);
        var t2 = D0.AddHours(3);
        var request = RequestWithT1T2(t1, t2);
        var constraints = Baseline();

        Assert.True(SharedSupplyLedger.TryReleaseCommittedParent(
            request, constraints, "B", Array.Empty<FinalTaskDraft>(), out var released, out var failure), failure);
        Assert.Equal(40m, released["C"]);
        Assert.False(constraints.SharedSupplyCommittedByParentSource
            .Any(kv => string.Equals(kv.Key.Parent, "B", StringComparison.Ordinal)));

        var ready = PhaseFiveCompression.ComputeLedgerReadyTimesForTest(
            request, new List<FinalTaskDraft>(), constraints);

        // 账上只剩 A 的 T1 40；A 仍 T1（自己的承接不扣自身）。
        Assert.Equal(t1, ready[("A", "C")]);
        // ── 0号位 v2.24 §2.2（2026-12-08 改判）──
        //   时点改为按**本父件真实足迹**求，不再「从池子里挑最早可用」。
        //   释放后 B 的逐来源承接已清零 ⇒ 没有可证明的足迹 ⇒ 不注记时点，
        //   由调用方退回 `max(子件完工)+lag` 保守处理。
        //   （旧口径会按「A 占着 T1 ⇒ B 顺延到 T2」，那是**用池子推**，与 B 的真实承接无关。）
        Assert.DoesNotContain(("B", "C"), ready.Keys);
    }

    /// <summary>
    /// **0号位 v2.24 §2.2 反例②**：A 真实绑定 S2=40@T2，而 S1 还有 40 空着 @T1。
    /// 禁止「按 S1 把 A 提前到 T1、账上仍是 S2」—— 时点必须按真实足迹落在 T2。
    /// </summary>
    [Fact]
    public void A绑S2而S1空闲_不得提前到T1()
    {
        var t1 = D0.AddHours(1);
        var t2 = D0.AddHours(3);
        var request = RequestWithT1T2(t1, t2);

        var constraints = Edges("A");
        constraints.SharedSupplyCommittedByEdge[("A", "C")] = 40m;
        constraints.SharedSupplyConsumedQty["C"] = 40m;
        constraints.SharedSupplyConsumedBySource[("C", "LINEAGE:2")] = 40m;
        constraints.SharedSupplyCommittedByParentSource[("A", "C", "LINEAGE:2")] = 40m;   // 只绑 T2

        var ready = PhaseFiveCompression.ComputeLedgerReadyTimesForTest(
            request, new List<FinalTaskDraft>(), constraints);

        Assert.True(ready.ContainsKey(("A", "C")), "A 应拿到台账下界；实际键=" + string.Join(",", ready.Keys));
        // 池子里 S1 还空着 40，但那是别人的可用量；A 的 40 在 S2 ⇒ T2。
        Assert.Equal(t2, ready[("A", "C")]);
    }

    /// <summary>
    /// 逐父来源账与两个总量账对不上 ⇒ **错账**（0号位 v2.29 §2.4）：
    /// 「错账不得 prefix、退 upEnd 或借空闲源」⇒ 本子件**一个时点都不注记**，
    /// 也不拿前缀把 A 推到 T2（那仍然是用错位的账推出来的日期）。
    /// </summary>
    [Fact]
    public void 逐父来源账与总量对不上_错账_不得退回前缀()
    {
        var t1 = D0.AddHours(1);
        var t2 = D0.AddHours(3);
        var request = RequestWithT1T2(t1, t2);
        var constraints = Baseline();
        // 抹掉 A 的一半（模拟写入点遗漏）⇒ 与总量对不上。
        constraints.SharedSupplyCommittedByParentSource[("A", "C", "LINEAGE:1")] = 20m;

        var ready = PhaseFiveCompression.ComputeLedgerReadyTimesForTest(
            request, new List<FinalTaskDraft>(), constraints);

        Assert.DoesNotContain(("A", "C"), ready.Keys);
        Assert.DoesNotContain(("B", "C"), ready.Keys);   // 错账 ⇒ 不再按前缀给合法父件猜一个时点
    }

    /// <summary>
    /// 歧义边 ⇒ **边身份未知**（0号位 v2.29 §2.4）：不能证明哪条边消费了哪些来源，
    /// 因此**整个子件**都不注记 —— 不再给「合法父件」按前缀猜一个时点。
    /// </summary>
    [Fact]
    public void 多义边_边身份未知_整子件不注记()
    {
        var t1 = D0.AddHours(1);
        var t2 = D0.AddHours(3);
        var request = RequestWithT1T2(t1, t2);
        var constraints = Baseline();
        constraints.CrossMaterialEdgeAmbiguous.Add(("A", "C"));

        var ready = PhaseFiveCompression.ComputeLedgerReadyTimesForTest(
            request, new List<FinalTaskDraft>(), constraints);

        Assert.DoesNotContain(("A", "C"), ready.Keys);
        Assert.DoesNotContain(("B", "C"), ready.Keys);
    }

    /// <summary>
    /// 0号位 v2.23 §2.2 + v2.29 §2.4：**总数全相等但来源错位**必须被拒。
    /// 把 A/B 的 T1 明细互换后，来源总账仍是 60/20、子件总 80、逐父边 40/40 —— 只看总数完全一致，
    /// 但 A 的边提交 40 ≠ A 的来源明细 20 ⇒ 属**错账**，不得退回前缀（前缀会替错账圆场）。
    /// </summary>
    [Fact]
    public void 等总错位_逐父明细与边不对应_错账_不得退回前缀()
    {
        var t1 = D0.AddHours(1);
        var t2 = D0.AddHours(3);
        var request = RequestWithT1T2(t1, t2);
        var constraints = Baseline();
        constraints.SharedSupplyCommittedByParentSource.Clear();
        constraints.SharedSupplyCommittedByParentSource[("A", "C", "LINEAGE:1")] = 20m;   // 真实应为 40
        constraints.SharedSupplyCommittedByParentSource[("B", "C", "LINEAGE:1")] = 40m;   // 20 + 20

        var ready = PhaseFiveCompression.ComputeLedgerReadyTimesForTest(
            request, new List<FinalTaskDraft>(), constraints);

        Assert.DoesNotContain(("A", "C"), ready.Keys);
        Assert.DoesNotContain(("B", "C"), ready.Keys);
    }

    /// <summary>
    /// 0号位 v2.23 §2.2：父件本次只合法承接 20（边总 40、另一批 U20）⇒ 按**已落批必要量**检查，
    /// 不能被全边 40 推到 T2。供给 T1=20、T2=40。
    /// </summary>
    [Fact]
    public void 部分落定20_按已提交必要量检查_T1即可_不被全边40推翻()
    {
        var t1 = D0.AddHours(1);
        var t2 = D0.AddHours(3);
        var request = RequestWithSupply(20m, t1, 40m, t2);
        var constraints = new ConstraintContext();
        constraints.CrossMaterialEdges[("A", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "A", ChildKey = "C", RequiredQty = 40m, LagMinutes = 0m }
        };
        constraints.SharedSupplyCommittedByEdge[("A", "C")] = 20m;
        constraints.SharedSupplyConsumedQty["C"] = 20m;
        constraints.SharedSupplyConsumedBySource[("C", "LINEAGE:1")] = 20m;
        constraints.SharedSupplyCommittedByParentSource[("A", "C", "LINEAGE:1")] = 20m;

        // v2.29 §2.4：必要量必须由**合法已落需求份额**推导，不能拿台账已提交量调小。
        //   父件 A 净量 40、本次只落 20 ⇒ fraction 0.5 ⇒ 边需求 40 × 0.5 = 20。
        var ready = PhaseFiveCompression.ComputeLedgerReadyTimesForTest(
            request, new List<FinalTaskDraft>(), constraints,
            landedOriginalShareByDemand: new Dictionary<string, decimal> { ["A"] = 20m });

        Assert.True(ready.ContainsKey(("A", "C")),
            "应按已落份额推导的 20 给出时点；实际键=" + string.Join(",", ready.Keys));
        Assert.Equal(t1, ready[("A", "C")]);
    }

    private static ConstraintContext Edges(params string[] parents)
    {
        var constraints = new ConstraintContext();
        foreach (var parent in parents)
        {
            constraints.CrossMaterialEdges[(parent, "C")] = new List<ConstraintContext.CrossMaterialEdge>
            {
                new() { ParentKey = parent, ChildKey = "C", RequiredQty = 40m, LagMinutes = 0m }
            };
        }
        return constraints;
    }

    /// <summary>业务顺序：C(1) → B(2) → A(3)，即 B 在 A 之前。</summary>
    private static DomainSolveRequest RequestWithT1T2(DateTime t1, DateTime t2)
        => RequestWithSupply(60m, t1, 40m, t2);

    /// <summary>同上，两笔供给的数量可配（用于「部分落定」类判别例）。</summary>
    private static DomainSolveRequest RequestWithSupply(decimal s1, DateTime t1, decimal s2, DateTime t2)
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
                },
                new()
                {
                    LogicalDemandKey = "B", DemandKey = "B", AllocationSequence = 3, MaterialId = 903,
                    FactoryId = 1, StartStageCode = Stage, NetOutputQty = 40m,
                    PlannedProcessQty = 40m, DemandSequence = 2,
                    RequiredAvailableTime = D0.AddDays(30), QuantityAuthority = QuantityAuthorityValues.None
                },
                new()
                {
                    LogicalDemandKey = "A", DemandKey = "A", AllocationSequence = 2, MaterialId = 902,
                    FactoryId = 1, StartStageCode = Stage, NetOutputQty = 40m,
                    PlannedProcessQty = 40m, DemandSequence = 3,
                    RequiredAvailableTime = D0.AddDays(30), QuantityAuthority = QuantityAuthorityValues.None
                }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new()
                {
                    AllocationSequence = 1, DemandKey = "C", MaterialId = 901,
                    SupplyType = "INVENTORY", SupplyKey = "T1", Quantity = s1, AvailableTime = t1
                },
                new()
                {
                    AllocationSequence = 2, DemandKey = "C", MaterialId = 901,
                    SupplyType = "INVENTORY", SupplyKey = "T2", Quantity = s2, AvailableTime = t2
                }
            }
        };
}
