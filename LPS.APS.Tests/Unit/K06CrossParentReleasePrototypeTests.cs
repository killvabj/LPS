using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v2.22 §3.1：跨父释放候选的可执行验证**（隔离原型，不接生产）。
///
/// <para>基线（§3.1-3 原例）：供给 60；B 已提交 40；A 需 40 但因供给不足未落定。</para>
/// <list type="bullet">
///   <item>候选：撤销 B ⇒ A 可取 40；B 的可用量剩 20（对应「合法拆分可余 20，否则 U」）；</item>
///   <item>**不强制 A 胜**：本原型只输出事实，胜负由既有四层比较器判定；</item>
///   <item>候选不提交（`commit:false`）或失败 ⇒ 四本账**逐值回到基线**，不留半成品。</item>
/// </list>
/// <para>纯内存、合成夹具，不连库。</para>
/// </summary>
public sealed class K06CrossParentReleasePrototypeTests
{
    private static readonly DateTime D0 = new(2026, 12, 30, 8, 0, 0);
    private static readonly DateTime T1 = D0.AddHours(1);
    private const string Stage = "STAGE1";

    [Fact]
    public void 撤B后_A可取40_B剩20_且不自动提交()
    {
        var request = Request();
        var constraints = Baseline(out var tasks);
        var before = Snapshot(constraints);

        var outcome = K06CrossParentReleasePrototype.TryRun(
            request, constraints, tasks, "B", commit: false, receivingParentKey: "A");

        Assert.True(outcome.LegalityPassed, outcome.RefusalReason);
        Assert.False(outcome.Committed);           // 评价模式下绝不提交
        Assert.Equal(40m, outcome.ReleasedByChild["C"]);

        // A：撤 B 后可取到 40（T1）。
        var a = Assert.Single(outcome.Shares, s => s.ParentKey == "A");
        Assert.True(a.AvailableQty >= 40m, "A 可用量=" + a.AvailableQty);
        Assert.Equal(T1, a.EarliestReadyAt);

        // B：让出 40 后只剩 20 —— 对应「合法拆分可余 20」；不在这里替它决定 U。
        var b = Assert.Single(outcome.Shares, s => s.ParentKey == "B");
        Assert.Equal(20m, b.AvailableQty);

        // 评价模式结束后，四本账必须逐值回到基线（不污染调用方）。
        AssertLedgerEquals(before, Snapshot(constraints));
    }

    /// <summary>
    /// **0号位 v2.23 §3.2**：本原型不搬 Task、不做 PI/Stage/ATS/索引 ⇒ **没有可提交事务**。
    /// `commit:true` 必须被拒绝（`COMMIT_REQUIRES_TASK_PAIRING`）且四账逐值不变，
    /// 不得留下「账上已承接、任务不存在」的幽灵承接。
    /// </summary>
    [Fact]
    public void commit为true时_因缺Task配对被拒_四账不变()
    {
        var request = Request();
        var constraints = Baseline(out var tasks);
        var before = Snapshot(constraints);

        var outcome = K06CrossParentReleasePrototype.TryRun(request, constraints, tasks, "B", commit: true);

        Assert.False(outcome.LegalityPassed);
        Assert.Equal("COMMIT_REQUIRES_TASK_PAIRING", outcome.RefusalReason);
        Assert.False(outcome.Committed);
        Assert.True(outcome.Evaluable);        // 事实仍可评价
        Assert.False(outcome.Committable);     // 但不能提交
        AssertLedgerEquals(before, Snapshot(constraints));
    }

    [Fact]
    public void 锁定父件不可释放_拒绝且账不变()
    {
        var request = Request(lockParentB: true);
        var constraints = Baseline(out var tasks);
        var before = Snapshot(constraints);

        var outcome = K06CrossParentReleasePrototype.TryRun(request, constraints, tasks, "B", commit: true);

        Assert.False(outcome.LegalityPassed);
        Assert.Contains("PARENT_NOT_MOVABLE", outcome.RefusalReason);
        Assert.False(outcome.Committed);
        AssertLedgerEquals(before, Snapshot(constraints));
    }

    [Fact]
    public void 被释放父无已提交量_拒绝且账不变()
    {
        var request = Request();
        var constraints = Baseline(out var tasks);
        constraints.SharedSupplyCommittedByEdge.Remove(("B", "C"));
        constraints.SharedSupplyConsumedQty["C"] = 0m;
        constraints.SharedSupplyConsumedBySource.Clear();
        constraints.SharedSupplyCommittedByParentSource.Remove(("B", "C", "LINEAGE:1"));
        var before = Snapshot(constraints);

        var outcome = K06CrossParentReleasePrototype.TryRun(request, constraints, tasks, "B", commit: true);

        Assert.False(outcome.LegalityPassed);
        Assert.Contains("RELEASE_FAILED", outcome.RefusalReason);
        AssertLedgerEquals(before, Snapshot(constraints));
    }

    /// <summary>
    /// 接收父凑不够（另一父件 E 已合法占用 30，且不在本次释放范围）⇒ 候选只把 A 的可用量报出来，
    /// **不虚增、不硬塞**；这就是「不优/不可行」的事实依据，交给四层比较器否决。
    /// </summary>
    [Fact]
    public void 接收父凑不够时_如实报可用量不虚增()
    {
        var request = Request(includeE: true);
        var constraints = Baseline(out var tasks);

        // E 另占 30（不在本次释放范围）。
        constraints.CrossMaterialEdges[("E", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "E", ChildKey = "C", RequiredQty = 30m, LagMinutes = 0m }
        };
        constraints.SharedSupplyCommittedByEdge[("E", "C")] = 30m;
        constraints.SharedSupplyConsumedQty["C"] = 70m;              // B40 + E30
        constraints.SharedSupplyConsumedBySource[("C", "LINEAGE:1")] = 70m;
        constraints.SharedSupplyCommittedByParentSource[("E", "C", "LINEAGE:1")] = 30m;

        var before = Snapshot(constraints);

        var outcome = K06CrossParentReleasePrototype.TryRun(
            request, constraints, tasks, "B", commit: false, receivingParentKey: "A");

        Assert.True(outcome.LegalityPassed, outcome.RefusalReason);

        // 撤 B 后总可用 60，但 E 占 30 ⇒ A 只有 30 < 需要的 40。
        var a = Assert.Single(outcome.Shares, s => s.ParentKey == "A");
        Assert.Equal(30m, a.AvailableQty);
        Assert.True(a.EarliestReadyAt is null, "A 凑不够时不应给出齐套时点");

        AssertLedgerEquals(before, Snapshot(constraints));
    }

    // ── 夹具 ─────────────────────────────────────────────────────────────

    /// <summary>基线：A、B 各需 40，C 供给 60；**B 已提交 40**，A 未落定。</summary>
    private static ConstraintContext Baseline(out List<FinalTaskDraft> tasks)
    {
        var constraints = new ConstraintContext();
        foreach (var parent in new[] { "A", "B" })
        {
            constraints.CrossMaterialEdges[(parent, "C")] = new List<ConstraintContext.CrossMaterialEdge>
            {
                new() { ParentKey = parent, ChildKey = "C", RequiredQty = 40m, LagMinutes = 0m }
            };
        }
        constraints.CrossMaterialParentToChildren["A"] = new List<string> { "C" };
        constraints.CrossMaterialParentToChildren["B"] = new List<string> { "C" };

        constraints.SharedSupplyCommittedByEdge[("B", "C")] = 40m;
        constraints.SharedSupplyConsumedQty["C"] = 40m;
        constraints.SharedSupplyConsumedBySource[("C", "LINEAGE:1")] = 40m;
        constraints.SharedSupplyCommittedByParentSource[("B", "C", "LINEAGE:1")] = 40m;

        tasks = new List<FinalTaskDraft>
        {
            new()
            {
                FinalDraftId = "TB", SourceDraftId = "B", MaterialId = 902, StageCode = Stage, OperationCode = "OP10",
                PlannedStartTime = T1, PlannedEndTime = T1.AddHours(1), Quantity = 40m
            }
        };

        return constraints;
    }

    private static DomainSolveRequest Request(bool lockParentB = false, bool includeE = false)
    {
        var demands = new List<LogicalProductionDemand>
        {
            Demand("C", 901, 1, 60m, 1),
            Demand("A", 902, 2, 40m, 2),
            Demand("B", 903, 3, 40m, 3)
        };
        if (includeE) demands.Add(Demand("E", 904, 4, 30m, 4));

        return new()
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D0.AddDays(30),
            ExecutionConstraints = lockParentB
                ? new List<ExecutionConstraint>
                {
                    new() { DraftId = "B", ResourceId = 2, LockedStart = T1, LockedEnd = T1.AddHours(1) }
                }
                : new List<ExecutionConstraint>(),
            LogicalProductionDemands = demands,
            AllocationLineage = new List<AllocationLineage>
            {
                new()
                {
                    AllocationSequence = 1, DemandKey = "C", MaterialId = 901,
                    SupplyType = "INVENTORY", SupplyKey = "T1", Quantity = 60m, AvailableTime = T1
                }
            }
        };
    }

    private static LogicalProductionDemand Demand(string key, int materialId, long allocSeq, decimal qty, int seq)
        => new()
        {
            LogicalDemandKey = key, PlanVersionId = 1, DomainKey = "DOMAIN",
            AllocationSequence = allocSeq, DemandKey = key, MaterialId = materialId, FactoryId = 1,
            StartStageCode = Stage, NetOutputQty = qty, PlannedProcessQty = qty,
            DemandSequence = seq, RequiredAvailableTime = D0.AddDays(30),
            QuantityAuthority = QuantityAuthorityValues.None
        };

    private sealed record LedgerState(
        Dictionary<(string, string), decimal> CommittedEdge,
        Dictionary<string, decimal> ConsumedQty,
        Dictionary<(string, string), decimal> ConsumedBySource,
        Dictionary<(string, string, string), decimal> ParentSource);

    private static LedgerState Snapshot(ConstraintContext c)
        => new(
            new Dictionary<(string, string), decimal>(c.SharedSupplyCommittedByEdge),
            new Dictionary<string, decimal>(c.SharedSupplyConsumedQty),
            new Dictionary<(string, string), decimal>(c.SharedSupplyConsumedBySource),
            new Dictionary<(string, string, string), decimal>(c.SharedSupplyCommittedByParentSource));

    private static void AssertLedgerEquals(LedgerState expected, LedgerState actual)
    {
        Assert.Equal(
            expected.CommittedEdge.OrderBy(kv => kv.Key.Item1 + "|" + kv.Key.Item2).ToList(),
            actual.CommittedEdge.OrderBy(kv => kv.Key.Item1 + "|" + kv.Key.Item2).ToList());
        Assert.Equal(
            expected.ConsumedQty.OrderBy(kv => kv.Key).ToList(),
            actual.ConsumedQty.OrderBy(kv => kv.Key).ToList());
        Assert.Equal(
            expected.ConsumedBySource.OrderBy(kv => kv.Key.Item1 + "|" + kv.Key.Item2).ToList(),
            actual.ConsumedBySource.OrderBy(kv => kv.Key.Item1 + "|" + kv.Key.Item2).ToList());
        Assert.Equal(
            expected.ParentSource.OrderBy(kv => kv.Key.Item1 + "|" + kv.Key.Item2 + "|" + kv.Key.Item3).ToList(),
            actual.ParentSource.OrderBy(kv => kv.Key.Item1 + "|" + kv.Key.Item2 + "|" + kv.Key.Item3).ToList());
    }
}
