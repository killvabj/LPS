using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **0号位 v1.47 §3 第三项**（隔离原型）：跨父释放候选接**真实物理搬批**。
///
/// <para>原文：「资源占用/WORK/两侧Setup｜批准隔离原型｜复用已有合法找槽及事务原语，
/// 真实物理移动/拆合，前后 Setup/占用合法且原子」。</para>
///
/// <para><b>本文件证明</b>：</para>
/// <list type="number">
///   <item>给出搬批计划且提交 ⇒ Task **真的**被搬（时间改变）、四账**同事务**保留；</item>
///   <item>搬批失败（找不到合法日历槽）⇒ 整次候选拒绝，**账与任务都回到基线**（原子，不留半成品）；</item>
///   <item>评价模式（`commit:false`）也会搬（否则报出的可行性是「不搬也成立」的假象），但返回前**逐值还原**。</item>
/// </list>
///
/// <para><b>本文件不证明</b>：拆合（只支持整批移动）、PI/Stage 自由量、ATS/连续身份。</para>
/// </summary>
public sealed class K06CrossParentReleaseTaskMoveTests
{
    private static readonly DateTime D0 = new(2026, 12, 30, 8, 0, 0);
    private static readonly DateTime T1 = D0.AddHours(1);
    private const string Stage = "STAGE1";
    private const int Resource = 900;

    /// <summary>正例：搬 B 的物理批到 T1+2h ⇒ B 让出供给，A 取到 40，任务**真的**移动，四账保留。</summary>
    [Fact]
    public void 给出搬批计划且提交_任务真实移动且四账同事务保留()
    {
        var request = Request();
        var constraints = Baseline(out var tasks, withCalendar: true);

        var outcome = K06CrossParentReleasePrototype.TryRun(
            request, constraints, tasks, "B",
            commit: true,
            receivingParentKey: "A",
            movePlan: new[]
            {
                new K06CrossParentReleasePrototype.BatchMovePlan("EB|B|1", T1.AddHours(2))
            });

        Assert.True(outcome.LegalityPassed, outcome.RefusalReason);
        Assert.True(outcome.Committed, "搬批 + 四账应一起提交");
        Assert.True(outcome.Committable);

        var move = Assert.Single(outcome.TaskMoves!);
        Assert.Equal("TB", move.FinalDraftId);
        Assert.True(move.NewStart >= T1.AddHours(2), $"新开工 {move.NewStart:O} 早于计划下界");

        // v1.47 §3 第四项：身份逐字段保持（批键/Stage 批键/连续身份/MES 发布/执行锁/工艺与数量）
        Assert.True(outcome.IdentityPreserved);
        var tbAfter = tasks.Single(t => t.FinalDraftId == "TB");
        Assert.Equal("EB|B|1", tbAfter.ExecutionBatchDraftKey);
        Assert.Equal(903, tbAfter.MaterialId);
        Assert.Equal(Stage, tbAfter.StageCode);
        Assert.Equal("OP10", tbAfter.OperationCode);
        Assert.Equal(40m, tbAfter.Quantity);

        // 调用方的任务表被真实改写（= 提交语义，不是只返回事实）
        var tb = tasks.Single(t => t.FinalDraftId == "TB");
        Assert.Equal(move.NewStart, tb.PlannedStartTime);

        // 四账保留：B 的已提交量被释放，A 拿到 40
        Assert.Equal(0m, constraints.SharedSupplyCommittedByEdge.GetValueOrDefault(("B", "C")));
        Assert.Equal(40m, constraints.SharedSupplyCommittedByEdge.GetValueOrDefault(("A", "C")));
        Assert.Equal(40m, constraints.SharedSupplyConsumedQty.GetValueOrDefault("C"));
    }

    /// <summary>
    /// 反例：目标资源没有 WORK 日历 ⇒ 既有找槽原语找不到合法槽 ⇒ **整次候选拒绝**，
    /// 四账与任务**逐值回到基线**（不得出现「任务没动、账却已释放」或相反的半成品）。
    /// </summary>
    [Fact]
    public void 搬批找不到合法槽_整次拒绝_账与任务都不变()
    {
        var request = Request();
        var constraints = Baseline(out var tasks, withCalendar: false);
        var ledgerBefore = Snapshot(constraints);
        var tasksBefore = tasks
            .Select(t => (t.FinalDraftId, t.PlannedStartTime, t.PlannedEndTime, t.SetupTime))
            .ToList();

        var outcome = K06CrossParentReleasePrototype.TryRun(
            request, constraints, tasks, "B",
            commit: true,
            receivingParentKey: "A",
            movePlan: new[]
            {
                new K06CrossParentReleasePrototype.BatchMovePlan("EB|B|1", T1.AddHours(2))
            });

        Assert.False(outcome.LegalityPassed);
        Assert.StartsWith("TASK_MOVE_FAILED", outcome.RefusalReason);
        Assert.False(outcome.Committed);
        Assert.False(outcome.Committable);

        AssertLedgerEquals(ledgerBefore, Snapshot(constraints));
        Assert.Equal(
            tasksBefore,
            tasks.Select(t => (t.FinalDraftId, t.PlannedStartTime, t.PlannedEndTime, t.SetupTime)).ToList());
    }

    /// <summary>
    /// 评价模式同样要搬 —— 否则「搬完 A 能不能齐套」这个事实是按旧排程算的假象；
    /// 但返回前必须**逐值还原**，调用方看不到任何改动。
    /// </summary>
    [Fact]
    public void 评价模式也搬_但返回前账与任务逐值还原()
    {
        var request = Request();
        var constraints = Baseline(out var tasks, withCalendar: true);
        var ledgerBefore = Snapshot(constraints);
        var tasksBefore = tasks
            .Select(t => (t.FinalDraftId, t.PlannedStartTime, t.PlannedEndTime, t.SetupTime))
            .ToList();

        var outcome = K06CrossParentReleasePrototype.TryRun(
            request, constraints, tasks, "B",
            commit: false,
            receivingParentKey: "A",
            movePlan: new[]
            {
                new K06CrossParentReleasePrototype.BatchMovePlan("EB|B|1", T1.AddHours(2))
            });

        Assert.True(outcome.LegalityPassed, outcome.RefusalReason);
        Assert.False(outcome.Committed);
        Assert.Single(outcome.TaskMoves!);        // 搬过（事实算得真）

        AssertLedgerEquals(ledgerBefore, Snapshot(constraints));
        Assert.Equal(
            tasksBefore,
            tasks.Select(t => (t.FinalDraftId, t.PlannedStartTime, t.PlannedEndTime, t.SetupTime)).ToList());
    }

    /// <summary>
    /// **v1.47 §3 第四项 PI/Stage 自由量**：上游没给该 (PI × 物料 × Stage) 行 ⇒ 只能标 `UNKNOWN`，
    /// **不当充足**（默认放行）也**不默认 0**（默认拒绝）；事实本身仍然算得出来、可以评价。
    /// </summary>
    [Fact]
    public void 上游未给Stage自由量_标UNKNOWN_不当充足也不拒绝()
    {
        var request = Request();
        var constraints = Baseline(out var tasks, withCalendar: true);

        var outcome = K06CrossParentReleasePrototype.TryRun(
            request, constraints, tasks, "B", commit: false, receivingParentKey: "A");

        Assert.True(outcome.LegalityPassed, outcome.RefusalReason);
        Assert.Equal("UNKNOWN", outcome.PiStageFreeStatus);
    }

    /// <summary>
    /// **v1.47 §3 第四项**：明确超量（本父批量 40 &gt; Stage 自由量 10）⇒ **整次候选拒绝**，
    /// 账与任务逐值不变。不得把超合法量的批搬进一个「看起来合法」的事务。
    /// </summary>
    [Fact]
    public void 本父批量超Stage自由量_整次拒绝_账与任务都不变()
    {
        var request = Request(
            piBaselines: new List<PiStageQuantityBaseline>
            {
                new()
                {
                    ProductionInstructionNo = "PI_B",
                    MaterialId = 903,
                    StageCode = Stage,
                    StageFreeEligibleQty = 10m,
                    AlreadyCommittedQty = 0m
                }
            });
        var constraints = Baseline(out var tasks, withCalendar: true);
        var ledgerBefore = Snapshot(constraints);
        var tasksBefore = tasks
            .Select(t => (t.FinalDraftId, t.PlannedStartTime, t.PlannedEndTime, t.SetupTime))
            .ToList();

        var outcome = K06CrossParentReleasePrototype.TryRun(
            request, constraints, tasks, "B", commit: false, receivingParentKey: "A");

        Assert.False(outcome.LegalityPassed);
        Assert.StartsWith("PI_STAGE_FREE_EXCEEDED", outcome.RefusalReason);
        Assert.Equal("EXCEEDED", outcome.PiStageFreeStatus);

        AssertLedgerEquals(ledgerBefore, Snapshot(constraints));
        Assert.Equal(
            tasksBefore,
            tasks.Select(t => (t.FinalDraftId, t.PlannedStartTime, t.PlannedEndTime, t.SetupTime)).ToList());
    }

    /// <summary>
    /// **v1.47 §3 第五项 U 及诊断**：接收父凑不够时，出口要能直接指出**是哪个父件**凑不齐，
    /// 而不是只给一个总量。
    /// </summary>
    [Fact]
    public void 接收父凑不够_诊断直接给出凑不齐的父件()
    {
        var request = Request();
        var constraints = Baseline(out var tasks, withCalendar: true);

        // B 的 40 让出来后，A 只要 40；但把 B 的需求量抬到 100，A 就凑不够。
        constraints.CrossMaterialEdges[("A", "C")][0] =
            new ConstraintContext.CrossMaterialEdge { ParentKey = "A", ChildKey = "C", RequiredQty = 100m, LagMinutes = 0m };

        var outcome = K06CrossParentReleasePrototype.TryRun(
            request, constraints, tasks, "B", commit: false, receivingParentKey: "A");

        Assert.True(outcome.LegalityPassed, outcome.RefusalReason);
        Assert.Contains("A", outcome.UnsatisfiedParentKeys!);
    }

    /// <summary>
    /// **v1.47 §3 第三项「拆合」+ `:3191`「B 合法拆 20」**：只撤 B 已提交的 20（不是整父 40）。
    /// 撤后 C 的占用量 40 → 20、可用 20 → 40 ⇒ A 凑够 40；B 名下仍保有 20。
    /// 评价模式必须逐值还原。
    /// </summary>
    [Fact]
    public void 按量部分释放20_B仍保20_A可取40_评价模式还原()
    {
        var request = Request();
        var constraints = Baseline(out var tasks, withCalendar: true);
        var ledgerBefore = Snapshot(constraints);

        var outcome = K06CrossParentReleasePrototype.TryRun(
            request, constraints, tasks, "B",
            commit: false,
            receivingParentKey: "A",
            releaseQtyByChild: new Dictionary<string, decimal> { ["C"] = 20m });

        Assert.True(outcome.LegalityPassed, outcome.RefusalReason);
        Assert.Equal(20m, outcome.ReleasedByChild["C"]);          // 只撤 20

        var a = Assert.Single(outcome.Shares, s => s.ParentKey == "A");
        Assert.True(a.AvailableQty >= 40m, "A 可用量=" + a.AvailableQty);
        Assert.DoesNotContain("A", outcome.UnsatisfiedParentKeys ?? new List<string>());

        // B 名下仍保 20
        var b = Assert.Single(outcome.Shares, s => s.ParentKey == "B");
        Assert.Equal(20m, b.AvailableQty);

        AssertLedgerEquals(ledgerBefore, Snapshot(constraints));
    }

    /// <summary>
    /// **`:3191`「若 B 不可拆则按真实未排 40/剩余 20，不强拆」**：部分释放**不得提交** ——
    /// 账上撤了 20，物理上 B 仍产 40、仍吃 40 ⇒ 账实不符。
    /// 真实拆分要重算工时/Stage 批量/下游份额（生产数量链），本原型拿不到 ⇒ 明确拒绝，且账与任务都不变。
    /// </summary>
    [Fact]
    public void 部分释放不得提交_拒绝且账与任务都不变()
    {
        var request = Request();
        var constraints = Baseline(out var tasks, withCalendar: true);
        var ledgerBefore = Snapshot(constraints);
        var tasksBefore = tasks
            .Select(t => (t.FinalDraftId, t.PlannedStartTime, t.PlannedEndTime, t.SetupTime))
            .ToList();

        var outcome = K06CrossParentReleasePrototype.TryRun(
            request, constraints, tasks, "B",
            commit: true,
            receivingParentKey: "A",
            releaseQtyByChild: new Dictionary<string, decimal> { ["C"] = 20m });

        Assert.False(outcome.LegalityPassed);
        Assert.Equal("PARTIAL_RELEASE_REQUIRES_QUANTITY_SPLIT", outcome.RefusalReason);
        Assert.True(outcome.Evaluable);
        Assert.False(outcome.Committable);
        Assert.False(outcome.Committed);

        AssertLedgerEquals(ledgerBefore, Snapshot(constraints));
        Assert.Equal(
            tasksBefore,
            tasks.Select(t => (t.FinalDraftId, t.PlannedStartTime, t.PlannedEndTime, t.SetupTime)).ToList());
    }

    /// <summary>
    /// **v1.47 `:3191`「B 合法拆 20」的完整正例**：B 的 40 缩到 20（工时按冻结 P0-02 口径逐份重算，
    /// **不得均分**），让出 20 给 A；A 取满 40，B 名下留 20。搬批 + 拆分 + 四账**同一事务**提交。
    /// </summary>
    [Fact]
    public void 真实数量拆分_B缩到20让出20_工时按份量重算_同事务提交()
    {
        var request = Request();
        var constraints = Baseline(out var tasks, withCalendar: true);

        var outcome = K06CrossParentReleasePrototype.TryRun(
            request, constraints, tasks, "B",
            commit: true,
            receivingParentKey: "A",
            releaseQtyByChild: new Dictionary<string, decimal> { ["C"] = 20m },
            keepQtyByParent: new Dictionary<string, decimal> { ["B"] = 20m });

        Assert.True(outcome.LegalityPassed, outcome.RefusalReason);
        Assert.True(outcome.Committed);
        Assert.True(outcome.Committable);

        // B 的 Task 由 40 缩到 20；有效加工按份量线性（40→60min ⇒ 20→30min），**不是**按份数均分
        var tb = tasks.Single(t => t.FinalDraftId == "TB");
        Assert.Equal(20m, tb.Quantity);
        Assert.Equal(20m, tb.PlannedProcessQty);
        Assert.Equal(30m, tb.EffectiveProcessMinutes);

        // 四账：B 保留 20、A 拿满 40、总消费 60
        Assert.Equal(20m, constraints.SharedSupplyCommittedByEdge.GetValueOrDefault(("B", "C")));
        Assert.Equal(40m, constraints.SharedSupplyCommittedByEdge.GetValueOrDefault(("A", "C")));
        Assert.Equal(60m, constraints.SharedSupplyConsumedQty.GetValueOrDefault("C"));

        // 身份未被拆分破坏（批键/Stage/工序）
        Assert.Equal("EB|B|1", tb.ExecutionBatchDraftKey);
        Assert.Equal("OP10", tb.OperationCode);
        Assert.True(outcome.IdentityPreserved);
    }

    /// <summary>
    /// **`:3191`「合法 U20」的证据**：B 只保留 20、自己需要 40 ⇒ B 必有 20 凑不齐，
    /// 出口必须直接点名 B（不是只给总量）。
    /// </summary>
    [Fact]
    public void 拆到20后_B自身凑不齐_U点名B()
    {
        var request = Request();
        var constraints = Baseline(out var tasks, withCalendar: true);

        var outcome = K06CrossParentReleasePrototype.TryRun(
            request, constraints, tasks, "B",
            commit: false,
            receivingParentKey: "A",
            releaseQtyByChild: new Dictionary<string, decimal> { ["C"] = 20m },
            keepQtyByParent: new Dictionary<string, decimal> { ["B"] = 20m });

        Assert.True(outcome.LegalityPassed, outcome.RefusalReason);

        var b = Assert.Single(outcome.Shares, s => s.ParentKey == "B");
        Assert.Equal(40m, b.RequiredQty);
        Assert.Equal(20m, b.AvailableQty);
        Assert.True(b.EarliestReadyAt is null, "B 只拿到 20/40，不得给出齐套时点");
        Assert.Contains("B", outcome.UnsatisfiedParentKeys!);
    }

    /// <summary>反例：保留量不小于原量 ⇒ 根本没让出量，不是拆分 ⇒ 整次拒绝且账与任务不变。</summary>
    [Fact]
    public void 保留量不小于原量_拒绝为拆分且账与任务不变()
    {
        var request = Request();
        var constraints = Baseline(out var tasks, withCalendar: true);
        var ledgerBefore = Snapshot(constraints);
        var tasksBefore = tasks
            .Select(t => (t.FinalDraftId, t.Quantity, t.EffectiveProcessMinutes))
            .ToList();

        var outcome = K06CrossParentReleasePrototype.TryRun(
            request, constraints, tasks, "B",
            commit: true,
            receivingParentKey: "A",
            releaseQtyByChild: new Dictionary<string, decimal> { ["C"] = 20m },
            keepQtyByParent: new Dictionary<string, decimal> { ["B"] = 40m });

        Assert.False(outcome.LegalityPassed);
        Assert.StartsWith("QUANTITY_SPLIT_FAILED", outcome.RefusalReason);

        AssertLedgerEquals(ledgerBefore, Snapshot(constraints));
        Assert.Equal(
            tasksBefore,
            tasks.Select(t => (t.FinalDraftId, t.Quantity, t.EffectiveProcessMinutes)).ToList());
    }

    /// <summary>
    /// **v1.47 `:3191`「重新排两父及真实祖先/共享占用」的下游份额守恒**：
    /// 下游 D 已承诺消费 B 的 30，B 若缩到 20 ⇒ **承诺 &gt; 产出** ⇒ 整次拒绝。
    /// 不得让下游拿着账上的量却拿不到货（这是静默的账实不符）。
    /// </summary>
    [Fact]
    public void 缩量后下游承诺超过产出_整次拒绝_账与任务不变()
    {
        var request = Request();
        var constraints = Baseline(out var tasks, withCalendar: true);

        // 下游 D 已承诺消费 B 的 30
        constraints.CrossMaterialEdges[("D", "B")] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = "D", ChildKey = "B", RequiredQty = 30m, LagMinutes = 0m }
        };
        constraints.SharedSupplyCommittedByEdge[("D", "B")] = 30m;
        constraints.SharedSupplyConsumedQty["B"] = 30m;

        var ledgerBefore = Snapshot(constraints);
        var tasksBefore = tasks
            .Select(t => (t.FinalDraftId, t.Quantity, t.EffectiveProcessMinutes))
            .ToList();

        var outcome = K06CrossParentReleasePrototype.TryRun(
            request, constraints, tasks, "B",
            commit: true,
            receivingParentKey: "A",
            releaseQtyByChild: new Dictionary<string, decimal> { ["C"] = 20m },
            keepQtyByParent: new Dictionary<string, decimal> { ["B"] = 20m });

        Assert.False(outcome.LegalityPassed);
        Assert.StartsWith("DOWNSTREAM_QUANTITY_BREACH", outcome.RefusalReason);

        AssertLedgerEquals(ledgerBefore, Snapshot(constraints));
        Assert.Equal(
            tasksBefore,
            tasks.Select(t => (t.FinalDraftId, t.Quantity, t.EffectiveProcessMinutes)).ToList());
    }

    /// <summary>反例：释放量超过已提交量 ⇒ 整体拒绝，账不动（不按 max(0) 吞差）。</summary>
    [Fact]
    public void 释放量超过已提交_拒绝且账不变()
    {
        var request = Request();
        var constraints = Baseline(out var tasks, withCalendar: true);
        var ledgerBefore = Snapshot(constraints);

        var outcome = K06CrossParentReleasePrototype.TryRun(
            request, constraints, tasks, "B",
            commit: false,
            receivingParentKey: "A",
            releaseQtyByChild: new Dictionary<string, decimal> { ["C"] = 50m });

        Assert.False(outcome.LegalityPassed);
        Assert.Contains("RELEASE_EXCEEDS_COMMITTED", outcome.RefusalReason);
        AssertLedgerEquals(ledgerBefore, Snapshot(constraints));
    }

    // ── 夹具 ─────────────────────────────────────────────────────────────

    /// <summary>基线：A、B 各需 40，C 供给 60；**B 已提交 40**（并有一条物理批任务），A 未落定。</summary>
    private static ConstraintContext Baseline(out List<FinalTaskDraft> tasks, bool withCalendar)
    {
        var constraints = new ConstraintContext();
        foreach (var parent in new[] { "A", "B" })
        {
            constraints.CrossMaterialEdges[(parent, "C")] = new List<ConstraintContext.CrossMaterialEdge>
            {
                new() { ParentKey = parent, ChildKey = "C", RequiredQty = 40m, LagMinutes = 0m }
            };
            constraints.CrossMaterialParentToChildren[parent] = new List<string> { "C" };
        }

        constraints.SharedSupplyCommittedByEdge[("B", "C")] = 40m;
        constraints.SharedSupplyConsumedQty["C"] = 40m;
        constraints.SharedSupplyConsumedBySource[("C", "LINEAGE:1")] = 40m;
        constraints.SharedSupplyCommittedByParentSource[("B", "C", "LINEAGE:1")] = 40m;

        if (withCalendar)
        {
            constraints.ResourceCalendars[Resource] =
                new List<TimeWindow> { new(D0, D0.AddDays(30)) };
        }

        tasks = new List<FinalTaskDraft>
        {
            new()
            {
                FinalDraftId = "TB",
                SourceDraftId = "B",
                MaterialId = 903,
                FactoryId = 1,
                StageCode = Stage,
                OperationCode = "OP10",
                ResourceId = Resource,
                RouteCode = "R",
                PathId = 1,
                Quantity = 40m,
                PlannedProcessQty = 40m,
                UOM = "PS",
                PlannedStartTime = T1,
                PlannedEndTime = T1.AddHours(1),
                SetupTime = 0m,
                IsCriticalPath = true,
                Duration = 60m,
                EffectiveProcessMinutes = 60m,
                ExecutionBatchDraftKey = "EB|B|1"
            }
        };

        return constraints;
    }

    private static DomainSolveRequest Request(IReadOnlyList<PiStageQuantityBaseline>? piBaselines = null)
        => new()
        {
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            PlanningStart = D0,
            PlanningEnd = D0.AddDays(30),
            PiStageQuantityBaselines = piBaselines,
            ExecutionConstraints = new List<ExecutionConstraint>(),
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                Demand("C", 901, 1, 60m, 1),
                Demand("A", 902, 2, 40m, 2),
                Demand("B", 903, 3, 40m, 3)
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new()
                {
                    AllocationSequence = 1,
                    DemandKey = "C",
                    MaterialId = 901,
                    SupplyType = "INVENTORY",
                    SupplyKey = "T1",
                    Quantity = 60m,
                    AvailableTime = T1
                }
            }
        };

    private static LogicalProductionDemand Demand(string key, int materialId, long allocSeq, decimal qty, int seq)
        => new()
        {
            LogicalDemandKey = key,
            PlanVersionId = 1,
            DomainKey = "DOMAIN",
            AllocationSequence = allocSeq,
            DemandKey = key,
            ProductionInstructionNo = "PI_" + key,
            MaterialId = materialId,
            FactoryId = 1,
            StartStageCode = Stage,
            NetOutputQty = qty,
            PlannedProcessQty = qty,
            DemandSequence = seq,
            RequiredAvailableTime = D0.AddDays(30),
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
