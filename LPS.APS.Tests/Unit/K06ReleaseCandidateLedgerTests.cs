using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **v2.21 §3.2 候选覆盖层原型（只到账本层，不接生产 P4）**：
/// 后序 B 已提交 40、前序 A 需 40、供给 60。
/// <list type="bullet">
///   <item>撤销 B 的提交后，A 可在 T1 取 40；</item>
///   <item>此时再评 B，业务前缀 = A40 + B40 = 80 &gt; 供给 60 ⇒ B 不得再提交 40；</item>
///   <item>候选失败时恢复原账：B=40、A=0、消费 40，完全回到基线。</item>
/// </list>
/// <para>不涉及 Task/占用/时间线的释放；生产接线需 0号位 批准。</para>
/// </summary>
public sealed class K06ReleaseCandidateLedgerTests
{
    private static readonly DateTime Day = new(2026, 12, 22, 8, 0, 0);
    private const string Stage = "STAGE1";

    [Fact]
    public void 释放后序B_A可取40_再评B不得再交40_失败恢复原账()
    {
        var request = Request();
        var constraints = new ConstraintContext();
        foreach (var parent in new[] { "A", "B" })
        {
            constraints.CrossMaterialEdges[(parent, "C")] = new List<ConstraintContext.CrossMaterialEdge>
            {
                new() { ParentKey = parent, ChildKey = "C", RequiredQty = 40m, LagMinutes = 0m }
            };
        }

        var cTask = new FinalTaskDraft
        {
            FinalDraftId = "B1", SourceDraftId = "C", MaterialId = 901,
            StageCode = Stage, OperationCode = "OP10",
            // v2.23 §3.1：来源键必须与 `BuildTimeline` 的批键一致（缺批键时 timeline 会是 `TASK:#B1`，
            // 台账写成 `TASK:` ⇒ 释放时「来源不存在」被正确拒绝，但那是夹具问题，不是被测行为）。
            ExecutionBatchDraftKey = "EB|C|001",
            PlannedStartTime = Day, PlannedEndTime = Day.AddHours(1), Quantity = 60m
        };
        var tasks = new List<FinalTaskDraft> { cTask };

        // 基线（B 已先提交 40）。
        constraints.SharedSupplyCommittedByEdge[("B", "C")] = 40m;
        constraints.SharedSupplyConsumedQty["C"] = 40m;
        var bSourceId = "TASK:" + K06BatchLedger.StageBatchKeyOf(cTask);
        constraints.SharedSupplyConsumedBySource[("C", bSourceId)] = 40m;
        // 0号位 v2.23 §3.1：释放只认真实逐父来源足迹。
        constraints.SharedSupplyCommittedByParentSource[("B", "C", bSourceId)] = 40m;

        // 快照（候选失败要恢复的四本账）。
        var committedSnapshot = new Dictionary<(string, string), decimal>(constraints.SharedSupplyCommittedByEdge);
        var consumedSnapshot = new Dictionary<string, decimal>(constraints.SharedSupplyConsumedQty);
        var sourceSnapshot = new Dictionary<(string, string), decimal>(constraints.SharedSupplyConsumedBySource);
        var parentSourceSnapshot = new Dictionary<(string, string, string), decimal>(
            constraints.SharedSupplyCommittedByParentSource);

        // ── 候选：撤销 B ──
        Assert.True(SharedSupplyLedger.TryReleaseCommittedParent(
            request, constraints, "B", tasks, out var released, out var releaseFailure), releaseFailure);
        Assert.Equal(40m, released["C"]);
        Assert.Equal(0m, constraints.SharedSupplyConsumedQty.GetValueOrDefault("C"));
        Assert.False(constraints.SharedSupplyCommittedByEdge.ContainsKey(("B", "C")));

        // A 现在可取 40（T1）。
        var aEdges = new[] { ("C", 40m, 0m) };
        var okA = SharedSupplyLedger.TryComputeEdgeFloors(
            aEdges, _ => SharedSupplyLedger.BuildTimelineForDemand(request, tasks, "C"),
            constraints.SharedSupplyConsumedQty, out var aFloor, out var aReservations, out var aFailures,
            businessPrefixByChild: new Dictionary<string, decimal> { ["C"] = 40m },
            ownCommittedByChild: new Dictionary<string, decimal> { ["C"] = 0m },
            requestedQtyByChild: new Dictionary<string, decimal> { ["C"] = 40m });
        Assert.True(okA, string.Join("；", aFailures));
        Assert.Equal(Day.AddHours(1), aFloor);   // T1 = C 批完工
        Assert.Equal(40m, aReservations["C"]);

        // 模拟 A 成功提交 40（只动账，用于证明 A40+B40 不可同时成立）。
        constraints.SharedSupplyCommittedByEdge[("A", "C")] = 40m;
        constraints.SharedSupplyConsumedQty["C"] = 40m;

        // 再评 B：业务前缀 = A40 + B40 = 80 > 供给 60 ⇒ 不得再提交 40。
        var bEdges = new[] { ("C", 40m, 0m) };
        var okB = SharedSupplyLedger.TryComputeEdgeFloors(
            bEdges, _ => SharedSupplyLedger.BuildTimelineForDemand(request, tasks, "C"),
            constraints.SharedSupplyConsumedQty, out _, out _, out var bFailures,
            businessPrefixByChild: new Dictionary<string, decimal> { ["C"] = 80m },
            ownCommittedByChild: new Dictionary<string, decimal> { ["C"] = 0m },
            requestedQtyByChild: new Dictionary<string, decimal> { ["C"] = 40m });
        Assert.False(okB);
        Assert.Contains(bFailures, f => f.Contains("K06_SHARED_SUPPLY_UNREACHED", StringComparison.Ordinal));

        // ── 候选被拒：恢复快照（B=40、A=0、消费 40）──
        constraints.SharedSupplyCommittedByEdge.Clear();
        foreach (var kv in committedSnapshot) constraints.SharedSupplyCommittedByEdge[kv.Key] = kv.Value;
        constraints.SharedSupplyConsumedQty.Clear();
        foreach (var kv in consumedSnapshot) constraints.SharedSupplyConsumedQty[kv.Key] = kv.Value;
        constraints.SharedSupplyConsumedBySource.Clear();
        foreach (var kv in sourceSnapshot) constraints.SharedSupplyConsumedBySource[kv.Key] = kv.Value;
        constraints.SharedSupplyCommittedByParentSource.Clear();
        foreach (var kv in parentSourceSnapshot) constraints.SharedSupplyCommittedByParentSource[kv.Key] = kv.Value;

        Assert.Equal(40m, constraints.SharedSupplyCommittedByEdge[("B", "C")]);
        Assert.False(constraints.SharedSupplyCommittedByEdge.ContainsKey(("A", "C")));
        Assert.Equal(40m, constraints.SharedSupplyConsumedQty["C"]);
        Assert.Equal(40m, constraints.SharedSupplyCommittedByParentSource[("B", "C", bSourceId)]);
        Assert.Equal(40m, constraints.SharedSupplyConsumedBySource
            .Where(kv => kv.Key.ChildKey == "C").Sum(kv => kv.Value));
    }

    /// <summary>
    /// v2.21 §3.1-1 原文最小例：同一共享池 T1=60、T2 再 40；B 已实际承接 T1 的 40；
    /// A 后修复需 40 ⇒ T1 只剩 20，A 必须等 T2（不是只看总量 100 足够）。
    /// </summary>
    [Fact]
    public void 无真实足迹_足迹不完整_来源已消失_负足迹_全部拒绝且四账不变()
    {
        var t1 = Day.AddHours(1);
        var request = RequestWithT1T2(t1, Day.AddHours(3));
        var tasks = new List<FinalTaskDraft>();

        static ConstraintContext Fixture()
        {
            var c = new ConstraintContext();
            c.CrossMaterialEdges[("A", "C")] = new List<ConstraintContext.CrossMaterialEdge>
            {
                new() { ParentKey = "A", ChildKey = "C", RequiredQty = 40m, LagMinutes = 0m }
            };
            c.SharedSupplyCommittedByEdge[("A", "C")] = 40m;
            c.SharedSupplyConsumedQty["C"] = 40m;
            c.SharedSupplyConsumedBySource[("C", "LINEAGE:1")] = 40m;
            c.SharedSupplyCommittedByParentSource[("A", "C", "LINEAGE:1")] = 40m;
            return c;
        }

        // 拒绝时**四本账逐键**都必须与调用前完全一致（连输入里的异常足迹也不得被「顺手修正」）。
        static Dictionary<string, decimal> Snapshot(ConstraintContext c)
        {
            var snap = new Dictionary<string, decimal>(StringComparer.Ordinal);
            foreach (var kv in c.SharedSupplyCommittedByEdge)
                snap["edge|" + kv.Key.Item1 + "|" + kv.Key.Item2] = kv.Value;
            foreach (var kv in c.SharedSupplyConsumedQty)
                snap["qty|" + kv.Key] = kv.Value;
            foreach (var kv in c.SharedSupplyConsumedBySource)
                snap["src|" + kv.Key.Item1 + "|" + kv.Key.Item2] = kv.Value;
            foreach (var kv in c.SharedSupplyCommittedByParentSource)
                snap["ps|" + kv.Key.Item1 + "|" + kv.Key.Item2 + "|" + kv.Key.Item3] = kv.Value;
            return snap;
        }

        static void AssertUnchanged(Dictionary<string, decimal> before, ConstraintContext c)
        {
            var after = Snapshot(c);
            Assert.Equal(before.Count, after.Count);
            foreach (var kv in before)
            {
                Assert.True(after.TryGetValue(kv.Key, out var v), "拒绝后丢了键：" + kv.Key);
                Assert.Equal(kv.Value, v);
            }
        }

        // ① 没有逐父来源足迹 ⇒ 拒绝（不得用旧 FIFO 填补）。
        var noFootprint = Fixture();
        noFootprint.SharedSupplyCommittedByParentSource.Clear();
        var s1 = Snapshot(noFootprint);
        Assert.False(SharedSupplyLedger.TryReleaseCommittedParent(request, noFootprint, "A", tasks, out _, out var f1));
        Assert.StartsWith("SOURCE_FOOTPRINT_MISSING", f1, StringComparison.Ordinal);
        AssertUnchanged(s1, noFootprint);

        // ② 足迹合计 ≠ 逐父边提交量 ⇒ 拒绝（不能只判 >0）。
        var mismatch = Fixture();
        mismatch.SharedSupplyCommittedByParentSource[("A", "C", "LINEAGE:1")] = 20m;
        var s2 = Snapshot(mismatch);
        Assert.False(SharedSupplyLedger.TryReleaseCommittedParent(request, mismatch, "A", tasks, out _, out var f2));
        Assert.StartsWith("SOURCE_FOOTPRINT_MISMATCH", f2, StringComparison.Ordinal);
        AssertUnchanged(s2, mismatch);

        // ③ 负足迹 ⇒ 拒绝。
        var negative = Fixture();
        negative.SharedSupplyCommittedByParentSource[("A", "C", "LINEAGE:1")] = -40m;
        negative.SharedSupplyCommittedByParentSource[("A", "C", "LINEAGE:2")] = 80m;
        var s3 = Snapshot(negative);
        Assert.False(SharedSupplyLedger.TryReleaseCommittedParent(request, negative, "A", tasks, out _, out var f3));
        Assert.StartsWith("SOURCE_FOOTPRINT_NEGATIVE", f3, StringComparison.Ordinal);
        AssertUnchanged(s3, negative);

        // ④ 足迹指向的来源已不在当前 timeline ⇒ 拒绝。
        var stale = Fixture();
        stale.SharedSupplyCommittedByParentSource.Clear();
        stale.SharedSupplyCommittedByParentSource[("A", "C", "LINEAGE:99")] = 40m;
        stale.SharedSupplyConsumedBySource.Remove(("C", "LINEAGE:1"));
        stale.SharedSupplyConsumedBySource[("C", "LINEAGE:99")] = 40m;
        var s4 = Snapshot(stale);
        Assert.False(SharedSupplyLedger.TryReleaseCommittedParent(request, stale, "A", tasks, out _, out var f4));
        Assert.StartsWith("SOURCE_NOT_LIVE", f4, StringComparison.Ordinal);
        AssertUnchanged(s4, stale);
    }

    /// <summary>
    /// A 后修复需 40 ⇒ T1 只剩 20，A 必须等 T2（不是只看总量 100 足够）。
    /// </summary>
    [Fact]
    public void T1只有60_后序B占40_A需40_必须等T2()
    {
        var t1 = Day.AddHours(1);
        var t2 = Day.AddHours(3);
        var timeline = new List<SupplyEvent>
        {
            new(t1, 60m, "LINEAGE:1"),
            new(t2, 40m, "LINEAGE:2")
        };
        var edges = new[] { ("C", 40m, 0m) };

        // B 未占时：A 的 40 可在 T1 满足。
        Assert.True(SharedSupplyLedger.TryComputeEdgeFloors(
            edges, _ => timeline,
            new Dictionary<string, decimal> { ["C"] = 0m },
            out var floorFree, out _, out var failFree,
            businessPrefixByChild: new Dictionary<string, decimal> { ["C"] = 40m },
            ownCommittedByChild: new Dictionary<string, decimal> { ["C"] = 0m },
            requestedQtyByChild: new Dictionary<string, decimal> { ["C"] = 40m }), string.Join("；", failFree));
        Assert.Equal(t1, floorFree);

        // B 已实际承接 T1 的 40 后：T1 只剩 20，A 的 40 必须等到 T2。
        Assert.True(SharedSupplyLedger.TryComputeEdgeFloors(
            edges, _ => timeline,
            new Dictionary<string, decimal> { ["C"] = 40m },
            out var floorAfterB, out _, out var failAfterB,
            businessPrefixByChild: new Dictionary<string, decimal> { ["C"] = 40m },
            ownCommittedByChild: new Dictionary<string, decimal> { ["C"] = 0m },
            requestedQtyByChild: new Dictionary<string, decimal> { ["C"] = 40m }), string.Join("；", failAfterB));
        Assert.Equal(t2, floorAfterB);

        // A 在 T2 提交 40 时，逐来源必须是「T1 余 20 + T2 20」；不能把 T1 的 60 再算一遍。
        var allocated = SharedSupplyLedger.AllocateRange(timeline, skipQty: 40m, takeQty: 40m);
        Assert.Equal(new[] { 20m, 20m }, allocated.Select(a => a.Qty).ToArray());
        Assert.Equal(new[] { "LINEAGE:1", "LINEAGE:2" }, allocated.Select(a => a.SourceId).ToArray());
    }

    /// <summary>
    /// v2.22 §2.1：**释放只扣被释放父件的来源足迹**，不得把后序 B 的来源重放成「独占 T1」。
    /// 原 A 占 T1 40；B 占 T1 20 + T2 20；释放 A 后 T1 实际余 40 ⇒ C 需 40 应可在 T1 取到，
    /// 不能因「B 总提交 40、40+40=80」被机械推到 T2。
    /// </summary>
    [Fact]
    public void 释放A保持B来源足迹_T1空洞40_C可在T1取40_总量前缀会误推T2()
    {
        var t1 = Day.AddHours(1);
        var t2 = Day.AddHours(3);
        var request = RequestWithT1T2(t1, t2);
        var constraints = new ConstraintContext();
        foreach (var parent in new[] { "A", "B" })
        {
            constraints.CrossMaterialEdges[(parent, "C")] = new List<ConstraintContext.CrossMaterialEdge>
            {
                new() { ParentKey = parent, ChildKey = "C", RequiredQty = 40m, LagMinutes = 0m }
            };
        }
        constraints.SharedSupplyCommittedByEdge[("A", "C")] = 40m;
        constraints.SharedSupplyCommittedByEdge[("B", "C")] = 40m;
        constraints.SharedSupplyConsumedQty["C"] = 80m;
        constraints.SharedSupplyConsumedBySource[("C", "LINEAGE:1")] = 60m;  // A40 + B20
        constraints.SharedSupplyConsumedBySource[("C", "LINEAGE:2")] = 20m;  // B20
        // 0号位 v2.23 §3.1：**真实逐父来源足迹**是释放的唯一依据（旧测试只填三本账）。
        constraints.SharedSupplyCommittedByParentSource[("A", "C", "LINEAGE:1")] = 40m;
        constraints.SharedSupplyCommittedByParentSource[("B", "C", "LINEAGE:1")] = 20m;
        constraints.SharedSupplyCommittedByParentSource[("B", "C", "LINEAGE:2")] = 20m;

        Assert.True(SharedSupplyLedger.TryReleaseCommittedParent(
            request, constraints, "A", Array.Empty<FinalTaskDraft>(), out var released, out var failure), failure);
        Assert.Equal(40m, released["C"]);

        // ── 四账逐键断言（0号位 v2.23 §3.1 要求：TRX 通过不足以证明释放正确）──
        // ① 逐父边：只删被释放父件。
        Assert.False(constraints.SharedSupplyCommittedByEdge.ContainsKey(("A", "C")));
        Assert.Equal(40m, constraints.SharedSupplyCommittedByEdge[("B", "C")]);
        // ② 子件总量：80 − 40 = 40。
        Assert.Equal(40m, constraints.SharedSupplyConsumedQty["C"]);
        // ③ 逐来源总量：撤 A 只扣 A 的 S1 40 ⇒ S1 60−40=20；S2 不动 20。B 的承接未被重放成「独占 T1」。
        Assert.Equal(20m, constraints.SharedSupplyConsumedBySource[("C", "LINEAGE:1")]);
        Assert.Equal(20m, constraints.SharedSupplyConsumedBySource[("C", "LINEAGE:2")]);
        // ④ 逐父来源：A 的足迹清空，B 的两条原样保留。
        Assert.DoesNotContain(constraints.SharedSupplyCommittedByParentSource.Keys,
            k => k.Parent == "A" && k.Child == "C");
        Assert.Equal(20m, constraints.SharedSupplyCommittedByParentSource[("B", "C", "LINEAGE:1")]);
        Assert.Equal(20m, constraints.SharedSupplyCommittedByParentSource[("B", "C", "LINEAGE:2")]);
        // 不变量：三本来源账合计一致（40 = 40 = 40）。
        Assert.Equal(40m, constraints.SharedSupplyConsumedBySource
            .Where(kv => kv.Key.ChildKey == "C").Sum(kv => kv.Value));
        Assert.Equal(40m, constraints.SharedSupplyCommittedByParentSource
            .Where(kv => kv.Key.Child == "C").Sum(kv => kv.Value));

        var timeline = SharedSupplyLedger.BuildTimelineForDemand(request, null, "C");
        var edges = new[] { ("C", 40m, 0m) };

        // 逐来源余额：T1 60 − B20 = 40 ⇒ C 的 40 在 T1 齐套。
        Assert.True(SharedSupplyLedger.TryComputeEdgeFloors(
            edges, _ => timeline, constraints.SharedSupplyConsumedQty,
            out var floorBySource, out _, out var failBySource,
            businessPrefixByChild: new Dictionary<string, decimal> { ["C"] = 40m },
            ownCommittedByChild: new Dictionary<string, decimal> { ["C"] = 0m },
            requestedQtyByChild: new Dictionary<string, decimal> { ["C"] = 40m },
            supplyFactKindForChild: _ => SharedSupplyLedger.SupplyFactKind.Usable,
            committedBySource: constraints.SharedSupplyConsumedBySource), string.Join("；", failBySource));
        Assert.Equal(t1, floorBySource);

        // 对照：只按总量 skip（旧口径）会得到 80，被误推到 T2。
        Assert.True(SharedSupplyLedger.TryComputeEdgeFloors(
            edges, _ => timeline, constraints.SharedSupplyConsumedQty,
            out var floorByTotal, out _, out var failByTotal,
            businessPrefixByChild: new Dictionary<string, decimal> { ["C"] = 40m },
            ownCommittedByChild: new Dictionary<string, decimal> { ["C"] = 0m },
            requestedQtyByChild: new Dictionary<string, decimal> { ["C"] = 40m },
            supplyFactKindForChild: _ => SharedSupplyLedger.SupplyFactKind.Usable), string.Join("；", failByTotal));
        Assert.Equal(t2, floorByTotal);
    }

    /// <summary>v2.22 §2.2：明确 0 供给 vs 时间未知 vs 合法 LT-only vs 已耗尽。</summary>
    [Fact]
    public void 零值语义_明确0判UNREACHED_时间未知判UNKNOWN()
    {
        var edges = new[] { ("C", 10m, 0m) };
        var empty = new List<SupplyEvent>();
        var none = new Dictionary<string, decimal>();

        // ① 明确合法可用量 0 ⇒ UNREACHED（不是 UNKNOWN）。
        Assert.False(SharedSupplyLedger.TryComputeEdgeFloors(
            edges, _ => empty, none, out _, out _, out var zeroFailures,
            businessPrefixByChild: new Dictionary<string, decimal> { ["C"] = 10m },
            supplyFactKindForChild: _ => SharedSupplyLedger.SupplyFactKind.KnownZero));
        Assert.Contains(zeroFailures, f => f.Contains("K06_SHARED_SUPPLY_UNREACHED", StringComparison.Ordinal));
        Assert.DoesNotContain(zeroFailures, f => f.Contains("K06_SHARED_SUPPLY_UNKNOWN", StringComparison.Ordinal));

        // ② 供给时间未知 ⇒ UNKNOWN（不可判，不是确定不足）。
        Assert.False(SharedSupplyLedger.TryComputeEdgeFloors(
            edges, _ => empty, none, out _, out _, out var unknownFailures,
            businessPrefixByChild: new Dictionary<string, decimal> { ["C"] = 10m },
            supplyFactKindForChild: _ => SharedSupplyLedger.SupplyFactKind.UnknownTime));
        Assert.Contains(unknownFailures, f => f.Contains("K06_SHARED_SUPPLY_UNKNOWN", StringComparison.Ordinal));
        Assert.DoesNotContain(unknownFailures, f => f.Contains("K06_SHARED_SUPPLY_UNREACHED", StringComparison.Ordinal));

        // ③ 合法 LT-only（无供给事实）⇒ 仍 UNKNOWN，由调用方走保守下界。
        Assert.False(SharedSupplyLedger.TryComputeEdgeFloors(
            edges, _ => empty, none, out _, out _, out var ltOnlyFailures,
            businessPrefixByChild: new Dictionary<string, decimal> { ["C"] = 10m },
            supplyFactKindForChild: _ => SharedSupplyLedger.SupplyFactKind.None));
        Assert.Contains(ltOnlyFailures, f => f.Contains("K06_SHARED_SUPPLY_UNKNOWN", StringComparison.Ordinal));

        // ④ 真有合格供给 10、已耗尽 0 ⇒ 后续不得再消费。
        var used = new List<SupplyEvent> { new(Day.AddHours(1), 10m, "LINEAGE:1") };
        Assert.False(SharedSupplyLedger.TryComputeEdgeFloors(
            edges, _ => used, new Dictionary<string, decimal> { ["C"] = 10m }, out _, out _, out var exhaustedFailures,
            businessPrefixByChild: new Dictionary<string, decimal> { ["C"] = 10m },
            supplyFactKindForChild: _ => SharedSupplyLedger.SupplyFactKind.Usable,
            committedBySource: new Dictionary<(string ChildKey, string SourceId), decimal>
            {
                [("C", "LINEAGE:1")] = 10m
            }));
        Assert.Contains(exhaustedFailures, f => f.Contains("K06_SHARED_SUPPLY_UNREACHED", StringComparison.Ordinal));
    }

    /// <summary>
    /// **0号位 v2.23 §2.4**：负数量行属**非法输入**，不是合法零。
    /// 分类必须给出 <c>InvalidNegative</c>，台账只按「不可判」处理（UNKNOWN），
    /// 既不得当确定不足（UNREACHED），也不得静默当 0。
    /// </summary>
    [Fact]
    public void 负数量行_判非法输入_台账按不可判且留痕()
    {
        var negative = RequestWithSupplyRow(-5m, Day, "PURCHASE");
        Assert.Equal(SharedSupplyLedger.SupplyFactKind.InvalidNegative,
            SharedSupplyLedger.ClassifySupplyFacts(negative, null, "C"));

        var edges = new[] { ("C", 10m, 0m) };
        var ok = SharedSupplyLedger.TryComputeEdgeFloors(
            edges, _ => SharedSupplyLedger.BuildTimelineForDemand(negative, null, "C"),
            new Dictionary<string, decimal>(),
            out _, out _, out var failures,
            businessPrefixByChild: new Dictionary<string, decimal> { ["C"] = 10m },
            supplyFactKindForChild: _ => SharedSupplyLedger.SupplyFactKind.InvalidNegative);

        Assert.False(ok);
        Assert.Contains(failures, f => f.Contains("K06_SHARED_SUPPLY_UNKNOWN", StringComparison.Ordinal));
        Assert.DoesNotContain(failures, f => f.Contains("K06_SHARED_SUPPLY_UNREACHED", StringComparison.Ordinal));
        Assert.Contains(failures, f => f.Contains("非法负数量行", StringComparison.Ordinal));
    }

    /// <summary>
    /// **0号位 v2.23 §2.4**：分类必须与 `BuildTimeline` 用同一份已校验事件集 ——
    /// 「任意 `SourceDraftId` 相同的 Task 即 Usable」不成立：必要 Stage 之外的 Task 不构成该子件的可用供给。
    /// </summary>
    [Fact]
    public void 非必要Stage的Task不算可用供给()
    {
        var request = RequestWithSupplyRow(0m, Day, "PURCHASE");   // 只有显式 0 行
        request.LogicalProductionDemands[0].RequiredStageCode = Stage;   // 必要 Stage = STAGE1

        var otherStage = new FinalTaskDraft
        {
            FinalDraftId = "T2", SourceDraftId = "C", MaterialId = 901,
            StageCode = "STAGE2", OperationCode = "OP20",
            ExecutionBatchDraftKey = "EB|C|002",
            PlannedStartTime = Day, PlannedEndTime = Day.AddHours(1), Quantity = 60m
        };
        Assert.Equal(SharedSupplyLedger.SupplyFactKind.KnownZero,
            SharedSupplyLedger.ClassifySupplyFacts(request, new[] { otherStage }, "C"));

        var requiredStage = new FinalTaskDraft
        {
            FinalDraftId = "T1", SourceDraftId = "C", MaterialId = 901,
            StageCode = Stage, OperationCode = "OP10",
            ExecutionBatchDraftKey = "EB|C|001",
            PlannedStartTime = Day, PlannedEndTime = Day.AddHours(1), Quantity = 60m
        };
        Assert.Equal(SharedSupplyLedger.SupplyFactKind.Usable,
            SharedSupplyLedger.ClassifySupplyFacts(request, new[] { requiredStage }, "C"));
    }

    [Fact]
    public void 供给事实分类_零行_未知时间_库存无时间()
    {
        var zero = RequestWithSupplyRow(0m, Day, "PURCHASE");
        Assert.Equal(SharedSupplyLedger.SupplyFactKind.KnownZero,
            SharedSupplyLedger.ClassifySupplyFacts(zero, null, "C"));

        var unknown = RequestWithSupplyRow(10m, null, "PURCHASE");
        Assert.Equal(SharedSupplyLedger.SupplyFactKind.UnknownTime,
            SharedSupplyLedger.ClassifySupplyFacts(unknown, null, "C"));

        var inventory = RequestWithSupplyRow(10m, null, "INVENTORY");
        Assert.Equal(SharedSupplyLedger.SupplyFactKind.Usable,
            SharedSupplyLedger.ClassifySupplyFacts(inventory, null, "C"));
    }

    /// <summary>
    /// v2.22 §2.3：P 原净 50、边总必要量 100、合法父批 20/30 ⇒ 首批折算 40、第二批 60；
    /// 供给不足时第二批失败，只允许保留首批 40，不得提交 60/100。
    /// </summary>
    [Fact]
    public void 逐批比例_首批20折40_第二批60不足只保留40()
    {
        var t1 = Day.AddHours(1);
        var request = RequestWithT1T2(t1, Day.AddHours(3));
        var constraints = new ConstraintContext();
        constraints.CrossMaterialEdges[("P", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "P", ChildKey = "C", RequiredQty = 100m, LagMinutes = 0m }
        };
        var timeline = SharedSupplyLedger.BuildTimelineForDemand(request, null, "C");
        var edges = new[] { ("C", 100m, 0m) };

        // 首批 20/50 ⇒ 40；T1 供给 60 足以满足。
        Assert.True(SharedSupplyLedger.TryComputeEdgeFloors(
            edges, _ => timeline, new Dictionary<string, decimal>(),
            out var firstFloor, out var firstReservations, out var firstFailures,
            businessPrefixByChild: new Dictionary<string, decimal> { ["C"] = 100m },
            ownCommittedByChild: new Dictionary<string, decimal> { ["C"] = 0m },
            requestedQtyByChild: new Dictionary<string, decimal> { ["C"] = 40m },
            committedBySource: new Dictionary<(string ChildKey, string SourceId), decimal>()), string.Join("；", firstFailures));
        Assert.Equal(t1, firstFloor);
        Assert.Equal(40m, firstReservations["C"]);

        // 首批落定：只提交 40（不是 100、也不是 60）。
        constraints.SharedSupplyConsumedQty["C"] = 40m;
        constraints.SharedSupplyCommittedByEdge[("P", "C")] = 40m;
        constraints.SharedSupplyConsumedBySource[("C", "LINEAGE:1")] = 40m;

        // 第二批 30/50 ⇒ 60；把可用供给收窄为 80（T1 60 + T2 20）⇒ 100 > 80，第二批不足。
        var tight = new List<SupplyEvent>
        {
            new(t1, 60m, "LINEAGE:1"),
            new(Day.AddHours(3), 20m, "LINEAGE:2")
        };
        Assert.False(SharedSupplyLedger.TryComputeEdgeFloors(
            edges, _ => tight, constraints.SharedSupplyConsumedQty,
            out _, out _, out var secondFailures,
            businessPrefixByChild: new Dictionary<string, decimal> { ["C"] = 100m },
            ownCommittedByChild: new Dictionary<string, decimal> { ["C"] = 40m },
            requestedQtyByChild: new Dictionary<string, decimal> { ["C"] = 60m },
            committedBySource: constraints.SharedSupplyConsumedBySource));
        Assert.Contains(secondFailures, f => f.Contains("K06_SHARED_SUPPLY_UNREACHED", StringComparison.Ordinal));

        // 失败批不提交：账上仍是 40，不是 60/100。
        Assert.Equal(40m, constraints.SharedSupplyConsumedQty["C"]);
        Assert.Equal(40m, constraints.SharedSupplyCommittedByEdge[("P", "C")]);
    }

    private static DomainSolveRequest RequestWithT1T2(DateTime t1, DateTime t2)
        => Request(new List<AllocationLineage>
        {
            new()
            {
                AllocationSequence = 1, DemandKey = "C", MaterialId = 901,
                SupplyType = "INVENTORY", SupplyKey = "T1", Quantity = 60m, AvailableTime = t1
            },
            new()
            {
                AllocationSequence = 2, DemandKey = "C", MaterialId = 901,
                SupplyType = "INVENTORY", SupplyKey = "T2", Quantity = 40m, AvailableTime = t2
            }
        });

    private static DomainSolveRequest RequestWithSupplyRow(decimal qty, DateTime? availableAt, string supplyType)
        => Request(new List<AllocationLineage>
        {
            new()
            {
                AllocationSequence = 1, DemandKey = "C", MaterialId = 901,
                SupplyType = supplyType, SupplyKey = "S1", Quantity = qty, AvailableTime = availableAt
            }
        });

    private static DomainSolveRequest Request(IReadOnlyList<AllocationLineage>? allocationLineage = null)
        => new()
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = Day,
            AllocationLineage = allocationLineage?.ToList() ?? new List<AllocationLineage>(),
            PlanningEnd = Day.AddDays(30),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new()
                {
                    LogicalDemandKey = "C", DemandKey = "C", AllocationSequence = 1, MaterialId = 901,
                    FactoryId = 1, StartStageCode = Stage, NetOutputQty = 60m,
                    PlannedProcessQty = 60m, DemandSequence = 1,
                    RequiredAvailableTime = Day.AddDays(30), QuantityAuthority = QuantityAuthorityValues.None
                },
                new()
                {
                    LogicalDemandKey = "A", DemandKey = "A", AllocationSequence = 2, MaterialId = 902,
                    FactoryId = 1, StartStageCode = Stage, NetOutputQty = 40m,
                    PlannedProcessQty = 40m, DemandSequence = 2,
                    RequiredAvailableTime = Day.AddDays(30), QuantityAuthority = QuantityAuthorityValues.None
                },
                new()
                {
                    LogicalDemandKey = "B", DemandKey = "B", AllocationSequence = 3, MaterialId = 903,
                    FactoryId = 1, StartStageCode = Stage, NetOutputQty = 40m,
                    PlannedProcessQty = 40m, DemandSequence = 3,
                    RequiredAvailableTime = Day.AddDays(30), QuantityAuthority = QuantityAuthorityValues.None
                }
            }
        };
}
