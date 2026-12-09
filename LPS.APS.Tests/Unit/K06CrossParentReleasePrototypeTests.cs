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

    /// <summary>
    /// **v2.23 §3.2 补全 ①**：闭包必须**递归展开下游消费者**，不能只到「同子件的其它父件」一层。
    /// 关系：B→C、A→C、D→A ⇒ 释放 B 的影响面 = A（直接）+ D（A 的消费者）。
    /// </summary>
    [Fact]
    public void 闭包递归展开下游_不止直接父件()
    {
        var request = Request();
        var constraints = new ConstraintContext();
        constraints.CrossMaterialEdges[("B", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "B", ChildKey = "C", RequiredQty = 40m, LagMinutes = 0m }
        };
        constraints.CrossMaterialEdges[("A", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "A", ChildKey = "C", RequiredQty = 40m, LagMinutes = 0m }
        };
        constraints.CrossMaterialEdges[("D", "A")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "D", ChildKey = "A", RequiredQty = 10m, LagMinutes = 0m }
        };

        var closure = K06CrossParentReleasePrototype.BuildClosure(
            request, constraints, new List<FinalTaskDraft>(), "B");

        Assert.Contains("A", closure.TransitiveConsumerKeys);
        Assert.Contains("D", closure.TransitiveConsumerKeys);          // 第二层
        Assert.DoesNotContain("B", closure.TransitiveConsumerKeys);    // 被释放父件自身不计

        // 0号位 v1.47 §3「去重、停止预算、防振荡」：正常 DAG 不得被预算截断。
        //   （截断分支需要 >8192 节点夹具，此处只钉「未截断」与字段接线；
        //     真实超长链触发截断时的标记由 `ClosureTruncated` 承载。）
        Assert.False(closure.ClosureTruncated);
    }

    /// <summary>
    /// **v2.23 §3.2 补全 ②**：同一执行批键被其它需求占用 ⇒ 该批不是本父件私有，
    /// 必须计入 `SharedBatchMemberCount`（移动/撤销会牵动别的需求）。
    /// </summary>
    [Fact]
    public void 物理批共享成员_同批键被其它需求占用时计数()
    {
        var request = Request();
        var constraints = new ConstraintContext();
        constraints.CrossMaterialEdges[("B", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "B", ChildKey = "C", RequiredQty = 40m, LagMinutes = 0m }
        };
        constraints.CrossMaterialEdges[("A", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "A", ChildKey = "C", RequiredQty = 40m, LagMinutes = 0m }
        };

        var tasks = new List<FinalTaskDraft>
        {
            new()
            {
                FinalDraftId = "TB1", SourceDraftId = "B", MaterialId = 902,
                StageCode = Stage, OperationCode = "OP10", ExecutionBatchDraftKey = "EB|SH|1",
                PlannedStartTime = T1, PlannedEndTime = T1.AddHours(1), Quantity = 20m
            },
            new()
            {
                // 别的需求占了同一物理批键 ⇒ 共享成员
                FinalDraftId = "TA1", SourceDraftId = "A", MaterialId = 903,
                StageCode = Stage, OperationCode = "OP10", ExecutionBatchDraftKey = "EB|SH|1",
                PlannedStartTime = T1, PlannedEndTime = T1.AddHours(1), Quantity = 20m
            },
            new()
            {
                // B 的另一批是私有批，不计
                FinalDraftId = "TB2", SourceDraftId = "B", MaterialId = 902,
                StageCode = Stage, OperationCode = "OP10", ExecutionBatchDraftKey = "EB|B|2",
                PlannedStartTime = T1, PlannedEndTime = T1.AddHours(1), Quantity = 20m
            }
        };

        var closure = K06CrossParentReleasePrototype.BuildClosure(request, constraints, tasks, "B");

        Assert.Equal(1, closure.SharedBatchMemberCount);

        // 0号位 v1.47 §3 第二项：**保留身份**，不只是一个计数 ——
        //   要能指出「谁」占了「哪一批」，后续搬批时才谈得上逐身份保留。
        Assert.NotNull(closure.SharedBatchDemandKeys);
        Assert.Contains("A", closure.SharedBatchDemandKeys!);          // 占用方身份
        Assert.DoesNotContain("B", closure.SharedBatchDemandKeys!);    // 被释放父自身不算
        Assert.Contains("EB|SH|1", closure.SharedBatchKeys!);          // 被共享的物理批键
        Assert.DoesNotContain("EB|B|2", closure.SharedBatchKeys!);     // B 的私有批不算
    }

    /// <summary>
    /// **0号位 v1.47 §3 第二项**：「锁定或**外 Domain 阻挡一律不侵入**」。
    ///
    /// <para>占用同一物理批的需求若**不在本 request 的需求集**内 ⇒ 它是别的 Domain/Run 的需求，
    /// 本号位拿不到它的份额/锁定/四账 ⇒ 一律不可侵入。判定只按「请求里有没有这个需求」，
    /// 不猜它属于哪个域（域身份归 2号位）。</para>
    /// </summary>
    [Fact]
    public void 占用方不在本域需求集_判外部域不侵入()
    {
        var request = Request();          // 需求集 = A / B / C
        var constraints = new ConstraintContext();
        constraints.CrossMaterialEdges[("B", "C")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "B", ChildKey = "C", RequiredQty = 40m, LagMinutes = 0m }
        };

        var tasks = new List<FinalTaskDraft>
        {
            new()
            {
                FinalDraftId = "TB1", SourceDraftId = "B", MaterialId = 902,
                StageCode = Stage, OperationCode = "OP10", ExecutionBatchDraftKey = "EB|SH|1",
                PlannedStartTime = T1, PlannedEndTime = T1.AddHours(1), Quantity = 20m
            },
            new()
            {
                // 占用方 OUTSIDE 不在 request.LogicalProductionDemands 里 ⇒ 外部域
                FinalDraftId = "TZ1", SourceDraftId = "OUTSIDE", MaterialId = 999,
                StageCode = Stage, OperationCode = "OP10", ExecutionBatchDraftKey = "EB|SH|1",
                PlannedStartTime = T1, PlannedEndTime = T1.AddHours(1), Quantity = 20m
            }
        };

        var closure = K06CrossParentReleasePrototype.BuildClosure(request, constraints, tasks, "B");

        Assert.False(closure.ReleasedParentMovable, "外部域占着同一物理批，不得判可移动");
        Assert.Equal("FOREIGN_DOMAIN_BATCH", closure.MovabilityReason);
        Assert.Contains("OUTSIDE", closure.SharedBatchDemandKeys!);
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
