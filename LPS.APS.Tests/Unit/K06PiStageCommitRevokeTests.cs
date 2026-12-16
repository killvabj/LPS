using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// **2026-12-16 PI 累计账逐需求归属 + 局部撤销固定正反例（1号位 自建，不改他人测试）。**
///
/// <para>0号位 v1.9 §6.2 / H2 点名「释放/重建 … PiStageCommit …」。原障碍**不是审批**，
/// 而是**数据粒度**：`PiStageCommitted` 键 = `PI|物料|Stage`，同键上多需求的登记被**聚合**，
/// 撤一个需求时不知该扣多少 —— 按净量直接减会误扣同键其它需求、凭空放大可用量。</para>
///
/// <para>本次修法（选项②）：P2 登记时同时记**逐需求归属**（`PiStageCommitLedger.SnapshotByDemand`
/// → `InitialScheduleResult.PiStageCommittedByDemand`），P5 局部撤销时只扣该需求**自己那几笔**。
/// 本类分三层钉住：① 账本归属与对称回滚；② P5 精确扣回与两条「不猜」守卫；③ 端到端同键不误扣。</para>
///
/// <para>纯内存夹具，不连库、不跑 Solver、不落盘。</para>
/// </summary>
public sealed class K06PiStageCommitRevokeTests
{
    private const string Pi = "PI_X";
    private const string Stage = "CN_ASSY";
    private const string P1 = "P1";
    private const string P2 = "P2";
    private const int Mat = 200;

    private static string AggKey(string pi, int mat, string stage) => pi + "|" + mat + "|" + stage;

    private static FinalTaskDraft T(string id, string src)
        => new()
        {
            FinalDraftId = id, SourceDraftId = src, MaterialId = Mat, FactoryId = 1,
            StageCode = Stage, OperationCode = "M102", RouteCode = "R", PathId = 1,
            Quantity = 1m, PlannedProcessQty = 1m, UOM = "PCS",
            PlannedStartTime = new DateTime(2027, 1, 10, 8, 0, 0),
            PlannedEndTime = new DateTime(2027, 1, 10, 9, 0, 0)
        };

    /// <summary>P1 与 P2 **同一 (PI×物料×Stage) 键**：P1=1416、P2=5 ⇒ 聚合 1421。</summary>
    private static InitialScheduleResult SharedKeyResult()
    {
        var sr = new InitialScheduleResult();
        sr.PiStageCommitted[AggKey(Pi, Mat, Stage)] = 1421m;
        sr.PiStageCommittedByDemand[P1] = new List<(string Pi, int MaterialId, string Stage, decimal Qty)>
        {
            (Pi, Mat, Stage, 1416m)
        };
        sr.PiStageCommittedByDemand[P2] = new List<(string Pi, int MaterialId, string Stage, decimal Qty)>
        {
            (Pi, Mat, Stage, 5m)
        };
        return sr;
    }

    // ══════════════════════════════════════════════════════════
    // ① 账本：逐需求归属、对称回滚、克隆隔离、零回归
    // ══════════════════════════════════════════════════════════

    [Fact]
    public void 同键两需求_聚合为和_归属各记各的()
    {
        var ledger = new PhaseTwoInitialScheduler.PiStageCommitLedger();
        ledger.Commit(Pi, Mat, Stage, 1416m, P1);
        ledger.Commit(Pi, Mat, Stage, 5m, P2);

        Assert.Equal(1421m, ledger.Committed(Pi, Mat, Stage));

        var byDemand = ledger.SnapshotByDemand();
        Assert.Equal(1416m, Assert.Single(byDemand[P1]).Qty);
        Assert.Equal(5m, Assert.Single(byDemand[P2]).Qty);
    }

    /// <summary>**零回归**：不传需求身份（历史调用方 / 既有夹具）⇒ 归属表不写，聚合账逐字不变。</summary>
    [Fact]
    public void 不传需求身份_归属表为空_聚合账不变()
    {
        var ledger = new PhaseTwoInitialScheduler.PiStageCommitLedger();
        ledger.Commit(Pi, Mat, Stage, 40m);
        ledger.Commit(Pi, Mat, Stage, 60m);

        Assert.Equal(100m, ledger.Committed(Pi, Mat, Stage));
        Assert.Empty(ledger.SnapshotByDemand());
        Assert.Equal(2, ledger.JournalLength);
    }

    [Fact]
    public void 水位回滚_归属与聚合同笔对称扣回()
    {
        var ledger = new PhaseTwoInitialScheduler.PiStageCommitLedger();
        ledger.Commit(Pi, Mat, Stage, 1416m, P1);
        var mark = ledger.Mark();
        ledger.Commit(Pi, Mat, Stage, 5m, P2);

        ledger.RollbackTo(mark);

        Assert.Equal(1416m, ledger.Committed(Pi, Mat, Stage));
        var byDemand = ledger.SnapshotByDemand();
        Assert.False(byDemand.ContainsKey(P2));
        Assert.Equal(1416m, Assert.Single(byDemand[P1]).Qty);
    }

    /// <summary>同键同需求多笔：回滚只撤水位后那笔，前笔归属必须留着。</summary>
    [Fact]
    public void 同需求多笔_回滚只撤水位后那笔()
    {
        var ledger = new PhaseTwoInitialScheduler.PiStageCommitLedger();
        ledger.Commit(Pi, Mat, Stage, 100m, P1);
        var mark = ledger.Mark();
        ledger.Commit(Pi, Mat, Stage, 40m, P1);

        ledger.RollbackTo(mark);

        Assert.Equal(100m, ledger.Committed(Pi, Mat, Stage));
        Assert.Equal(100m, Assert.Single(ledger.SnapshotByDemand()[P1]).Qty);
    }

    [Fact]
    public void 克隆_归属深拷贝_改副本不污染原账()
    {
        var ledger = new PhaseTwoInitialScheduler.PiStageCommitLedger();
        ledger.Commit(Pi, Mat, Stage, 1416m, P1);

        var clone = ledger.Clone();
        clone.Commit(Pi, Mat, Stage, 5m, P2);
        clone.RollbackTo(0);

        Assert.Equal(1416m, ledger.Committed(Pi, Mat, Stage));
        Assert.Equal(1416m, Assert.Single(ledger.SnapshotByDemand()[P1]).Qty);
        Assert.False(ledger.SnapshotByDemand().ContainsKey(P2));
        Assert.Empty(clone.SnapshotByDemand());
    }

    [Fact]
    public void 非正量不登记_聚合与归属都不写()
    {
        var ledger = new PhaseTwoInitialScheduler.PiStageCommitLedger();
        ledger.Commit(Pi, Mat, Stage, 0m, P1);
        ledger.Commit(Pi, Mat, Stage, -3m, P1);

        Assert.Equal(0m, ledger.Committed(Pi, Mat, Stage));
        Assert.Empty(ledger.SnapshotByDemand());
        Assert.Equal(0, ledger.JournalLength);
    }

    /// <summary>**不变量**：逐需求归属求和 == 聚合账（多需求 × 多键 × 含回滚）。</summary>
    [Fact]
    public void 归属逐需求求和恒等于聚合账()
    {
        var ledger = new PhaseTwoInitialScheduler.PiStageCommitLedger();
        ledger.Commit(Pi, Mat, Stage, 1416m, P1);
        ledger.Commit(Pi, Mat, Stage, 5m, P2);
        ledger.Commit(Pi, Mat, "CN_MACH", 70m, P1);
        ledger.Commit("PI_Y", Mat, Stage, 11m, P2);
        var mark = ledger.Mark();
        ledger.Commit(Pi, Mat, Stage, 999m, P1);
        ledger.RollbackTo(mark);

        var sumByDemand = ledger.SnapshotByDemand()
            .SelectMany(kv => kv.Value)
            .GroupBy(r => AggKey(r.Pi, r.MaterialId, r.Stage))
            .ToDictionary(g => g.Key, g => g.Sum(r => r.Qty));
        var aggregate = ledger.Snapshot();

        Assert.Equal(aggregate.Count, sumByDemand.Count);
        foreach (var kv in aggregate)
        {
            Assert.True(sumByDemand.TryGetValue(kv.Key, out var s));
            Assert.Equal(kv.Value, s);
        }
    }

    // ══════════════════════════════════════════════════════════
    // ② P5 精确扣回 + 两条「不猜」守卫
    // ══════════════════════════════════════════════════════════

    /// <summary>**核心**：同键两需求，撤 P1 只扣 1416，P2 的 5 必须原样留下（不得整键清零）。</summary>
    [Fact]
    public void 撤一个需求_只扣它自己那笔_同键其它需求不动()
    {
        var sr = SharedKeyResult();
        var ctx = new ConstraintContext();

        PhaseFiveCompression.RevokePiStageCommitForParentsForTest(
            sr, ctx, new[] { P1 }, Array.Empty<FinalTaskDraft>());

        Assert.Equal(5m, sr.PiStageCommitted[AggKey(Pi, Mat, Stage)]);
        Assert.False(sr.PiStageCommittedByDemand.ContainsKey(P1));
        Assert.Equal(5m, Assert.Single(sr.PiStageCommittedByDemand[P2]).Qty);
    }

    [Fact]
    public void 全部需求撤销_扣到零即移除键不留残值()
    {
        var sr = SharedKeyResult();
        var ctx = new ConstraintContext();

        PhaseFiveCompression.RevokePiStageCommitForParentsForTest(
            sr, ctx, new[] { P1, P2 }, Array.Empty<FinalTaskDraft>());

        Assert.Empty(sr.PiStageCommitted);
        Assert.Empty(sr.PiStageCommittedByDemand);
    }

    /// <summary>
    /// **部分剔除不扣**：本账登记粒度到「需求级批形成」，拆不到 Task。
    /// 该需求还有 Task 存活 ⇒ 无法证明哪几笔属于被删的批 ⇒ 一笔不扣（保守上界），且**留痕不静默**。
    /// </summary>
    [Fact]
    public void 部分剔除_仍有存活Task_一笔不扣且留痕()
    {
        var sr = SharedKeyResult();
        var ctx = new ConstraintContext();

        PhaseFiveCompression.RevokePiStageCommitForParentsForTest(
            sr, ctx, new[] { P1 }, new[] { T("SURVIVE", P1) });

        Assert.Equal(1421m, sr.PiStageCommitted[AggKey(Pi, Mat, Stage)]);
        Assert.Equal(1416m, Assert.Single(sr.PiStageCommittedByDemand[P1]).Qty);
        Assert.Contains(ctx.TraceNotes, n => n.ReasonCode == "K06_PI_LEDGER_REVOKE_PARTIAL");
    }

    /// <summary>**无归属明细不猜**：聚合账非空但查不到该需求归属 ⇒ 不扣、留痕，绝不按净量瞎减。</summary>
    [Fact]
    public void 无逐需求归属_不猜不减且留痕()
    {
        var sr = new InitialScheduleResult();
        sr.PiStageCommitted[AggKey(Pi, Mat, Stage)] = 1421m;   // 只有聚合账（历史快照形态）
        var ctx = new ConstraintContext();

        PhaseFiveCompression.RevokePiStageCommitForParentsForTest(
            sr, ctx, new[] { P1 }, Array.Empty<FinalTaskDraft>());

        Assert.Equal(1421m, sr.PiStageCommitted[AggKey(Pi, Mat, Stage)]);
        Assert.Contains(ctx.TraceNotes, n => n.ReasonCode == "K06_PI_LEDGER_REVOKE_PARTIAL");
    }

    [Fact]
    public void 重复键去重_不会扣两次()
    {
        var sr = SharedKeyResult();
        var ctx = new ConstraintContext();

        PhaseFiveCompression.RevokePiStageCommitForParentsForTest(
            sr, ctx, new[] { P1, P1, P1 }, Array.Empty<FinalTaskDraft>());

        Assert.Equal(5m, sr.PiStageCommitted[AggKey(Pi, Mat, Stage)]);
    }

    [Fact]
    public void 空名单与空键与不存在需求_不改任何账()
    {
        var sr = SharedKeyResult();
        var ctx = new ConstraintContext();

        PhaseFiveCompression.RevokePiStageCommitForParentsForTest(sr, ctx, Array.Empty<string>(), Array.Empty<FinalTaskDraft>());
        PhaseFiveCompression.RevokePiStageCommitForParentsForTest(sr, ctx, new[] { string.Empty }, Array.Empty<FinalTaskDraft>());
        PhaseFiveCompression.RevokePiStageCommitForParentsForTest(sr, ctx, new[] { "NOT_EXIST" }, Array.Empty<FinalTaskDraft>());

        Assert.Equal(1421m, sr.PiStageCommitted[AggKey(Pi, Mat, Stage)]);
        Assert.Equal(2, sr.PiStageCommittedByDemand.Count);
        Assert.Empty(ctx.TraceNotes);
    }

    /// <summary>
    /// **区分两种「查不到归属」**：归属表非空、只是该需求没有 PI 登记（绝大多数需求如此）⇒ 正常，不留痕。
    /// 只有归属表**整体为空**而聚合账非空（历史快照形态）才是真缺口。
    /// </summary>
    [Fact]
    public void 有归属表但该需求无PI登记_属正常不留痕()
    {
        var sr = SharedKeyResult();
        var ctx = new ConstraintContext();

        PhaseFiveCompression.RevokePiStageCommitForParentsForTest(
            sr, ctx, new[] { "NO_PI_DEMAND" }, Array.Empty<FinalTaskDraft>());

        Assert.Equal(1421m, sr.PiStageCommitted[AggKey(Pi, Mat, Stage)]);
        Assert.Empty(ctx.TraceNotes);
    }

    [Fact]
    public void 重复撤销同一需求_幂等且不产生负值()
    {
        var sr = SharedKeyResult();
        var ctx = new ConstraintContext();

        PhaseFiveCompression.RevokePiStageCommitForParentsForTest(sr, ctx, new[] { P1 }, Array.Empty<FinalTaskDraft>());
        PhaseFiveCompression.RevokePiStageCommitForParentsForTest(sr, ctx, new[] { P1 }, Array.Empty<FinalTaskDraft>());

        Assert.Equal(5m, sr.PiStageCommitted[AggKey(Pi, Mat, Stage)]);
        Assert.All(sr.PiStageCommitted.Values, v => Assert.True(v >= 0m));
    }

    /// <summary>两本账全空 ⇒ 直接返回，不留任何痕（零开销、零行为变化）。</summary>
    [Fact]
    public void 两本账全空_不改不留痕()
    {
        var sr = new InitialScheduleResult();
        var ctx = new ConstraintContext();

        PhaseFiveCompression.RevokePiStageCommitForParentsForTest(sr, ctx, new[] { P1 }, Array.Empty<FinalTaskDraft>());

        Assert.Empty(sr.PiStageCommitted);
        Assert.Empty(ctx.TraceNotes);
    }

    // ══════════════════════════════════════════════════════════
    // ③ 端到端：硬闸局部撤销时 PI 账同事务扣回
    // ══════════════════════════════════════════════════════════

    private static readonly DateTime Day = new(2027, 1, 10, 8, 0, 0);
    private const string Child = "C";
    private const string Parent = "P";
    private const string Indep = "Q";
    private const string SameMat = "R";

    private static FinalTaskDraft TT(string id, string src, int mat, decimal qty, string stage, string op, int startHour)
        => new()
        {
            FinalDraftId = id, SourceDraftId = src, MaterialId = mat, FactoryId = 1,
            StageCode = stage, OperationCode = op, RouteCode = "R", PathId = 1,
            Quantity = qty, PlannedProcessQty = qty, UOM = "PCS",
            PlannedStartTime = Day.AddHours(startHour), PlannedEndTime = Day.AddHours(startHour + 1)
        };

    /// <summary>
    /// 与 <c>K06LocalRevokeEndToEndTests</c> 同一真实不足夹具（子件 C 可供 944 / 父件 P 必要 1416），
    /// 另加**与 P 同物料同 PI 同 Stage** 的独立需求 R=5 ⇒ PI 聚合键上 P 与 R 混在一起，
    /// 用来证明撤销 P **不会把 R 的 5 一并扣掉**。
    /// </summary>
    private static (DomainSolveRequest Req, ConstraintContext Ctx, List<FinalTaskDraft> Tasks,
        List<AllocationTaskShare> Shares, List<FinalTaskPeggingDraft> Deps, InitialScheduleResult Sr) PiFixture()
    {
        var req = new DomainSolveRequest
        {
            PlanningStart = Day,
            LogicalProductionDemands = new List<LogicalProductionDemand>
            {
                new() { LogicalDemandKey = Child, DemandKey = "O_C", AllocationSequence = 10, MaterialId = 100, DemandSequence = 10, NetOutputQty = 472m },
                new() { LogicalDemandKey = Parent, DemandKey = "O_P", AllocationSequence = 11, MaterialId = 200, DemandSequence = 11, NetOutputQty = 1416m },
                new() { LogicalDemandKey = Indep, DemandKey = "O_Q", AllocationSequence = 12, MaterialId = 300, DemandSequence = 12, NetOutputQty = 10m },
                new() { LogicalDemandKey = SameMat, DemandKey = "O_R", AllocationSequence = 14, MaterialId = 200, DemandSequence = 14, NetOutputQty = 5m }
            },
            AllocationLineage = new List<AllocationLineage>
            {
                new() { AllocationSequence = 10, DemandKey = "O_C", SupplyType = "INVENTORY", Quantity = 472m, AvailableTime = null },
                new() { AllocationSequence = 12, DemandKey = "O_Q", SupplyType = "INVENTORY", Quantity = 10m, AvailableTime = null },
                new() { AllocationSequence = 14, DemandKey = "O_R", SupplyType = "INVENTORY", Quantity = 5m, AvailableTime = null }
            }
        };

        var ctx = new ConstraintContext();
        ctx.CrossMaterialParentToChildren[Parent] = new List<string> { Child };
        ctx.CrossMaterialEdges[(Parent, Child)] = new List<ConstraintContext.CrossMaterialEdge>
        {
            new() { ParentKey = Parent, ChildKey = Child, RequiredQty = 1416m, LagMinutes = 0m }
        };
        ctx.SharedSupplyCommittedByEdge[(Parent, Child)] = 944m;
        ctx.SharedSupplyCommittedByParentSource[(Parent, Child, "LINEAGE:10")] = 472m;
        ctx.SharedSupplyCommittedByParentSource[(Parent, Child, "TASK:#UP")] = 472m;
        ctx.SharedSupplyConsumedBySource[(Child, "LINEAGE:10")] = 472m;
        ctx.SharedSupplyConsumedBySource[(Child, "TASK:#UP")] = 472m;
        ctx.SharedSupplyConsumedQty[Child] = 944m;

        var tasks = new List<FinalTaskDraft>
        {
            TT("UP", Child, 100, 472m, "CN_MACH", "J101", 1),
            TT("DOWN", Parent, 200, 1416m, "CN_ASSY", "M102", 5),
            TT("IND", Indep, 300, 10m, "CN_ASSY", "M201", 1),
            TT("RTASK", SameMat, 200, 5m, "CN_ASSY", "M401", 11)
        };
        var shares = new List<AllocationTaskShare>
        {
            new() { FinalDraftId = "UP", AllocationSequence = 10, ComponentQty = 472m },
            new() { FinalDraftId = "DOWN", AllocationSequence = 11, ComponentQty = 1416m },
            new() { FinalDraftId = "IND", AllocationSequence = 12, ComponentQty = 10m },
            new() { FinalDraftId = "RTASK", AllocationSequence = 14, ComponentQty = 5m }
        };
        var deps = new List<FinalTaskPeggingDraft>
        {
            new()
            {
                UpstreamFinalDraftId = "UP", DownstreamFinalDraftId = "DOWN",
                UpstreamMaterialId = 100, DownstreamMaterialId = 200,
                Quantity = 1416m, UOM = "PCS", InheritedPriority = 0, DependencyType = "ES", LagTime = 0m
            }
        };

        // PI 账：P 与 R **同键** (PI_X|200|CN_ASSY) = 1416 + 5；Q 另一键。
        var sr = new InitialScheduleResult();
        sr.PiStageCommitted[AggKey(Pi, 200, Stage)] = 1421m;
        sr.PiStageCommitted[AggKey("PI_Q", 300, Stage)] = 10m;
        sr.PiStageCommittedByDemand[Parent] = new List<(string Pi, int MaterialId, string Stage, decimal Qty)>
        {
            (Pi, 200, Stage, 1416m)
        };
        sr.PiStageCommittedByDemand[SameMat] = new List<(string Pi, int MaterialId, string Stage, decimal Qty)>
        {
            (Pi, 200, Stage, 5m)
        };
        sr.PiStageCommittedByDemand[Indep] = new List<(string Pi, int MaterialId, string Stage, decimal Qty)>
        {
            ("PI_Q", 300, Stage, 10m)
        };

        return (req, ctx, tasks, shares, deps, sr);
    }

    /// <summary>
    /// **端到端核心**：真实不足触发硬闸局部撤销后，PI 账必须同事务扣回 ——
    /// 同键上 R 的 5 原样保留、Q 的 10 不动，P 的归属整条移除；结果仍可发布。
    /// </summary>
    [Fact]
    public void 硬闸局部撤销_PI账同事务精确扣回_同键独立需求不误扣()
    {
        var (req, ctx, tasks, shares, deps, sr) = PiFixture();

        var (ok, err) = PhaseFiveCompression.ValidateHardResultForTest(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>(StringComparer.Ordinal),
            piLedgerSource: sr);

        Assert.DoesNotContain(tasks, t => t.SourceDraftId == Parent);
        Assert.Contains(tasks, t => t.SourceDraftId == SameMat);
        Assert.Contains(tasks, t => t.SourceDraftId == Indep);

        Assert.Equal(5m, sr.PiStageCommitted[AggKey(Pi, 200, Stage)]);
        Assert.Equal(10m, sr.PiStageCommitted[AggKey("PI_Q", 300, Stage)]);
        Assert.False(sr.PiStageCommittedByDemand.ContainsKey(Parent));
        Assert.Equal(5m, Assert.Single(sr.PiStageCommittedByDemand[SameMat]).Qty);
        Assert.True(ok, $"局部撤销后应可继续，实际 err={err}");
    }

    /// <summary>
    /// **反证（鉴别力）**：不带 PI 载体（旧入口形态）⇒ PI 账一笔不动。
    /// 证明上一条的扣回确实来自本次接线，而不是夹具自己改的。
    /// </summary>
    [Fact]
    public void 不带PI载体_账一笔不动_证明扣回来自接线()
    {
        var (req, ctx, tasks, shares, deps, sr) = PiFixture();

        PhaseFiveCompression.ValidateHardResultForTest(
            tasks, shares, deps, req, ctx,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, List<(string DemandKey, decimal ShareQty)>>());

        Assert.DoesNotContain(tasks, t => t.SourceDraftId == Parent);   // 四账撤销照旧发生
        Assert.Equal(1421m, sr.PiStageCommitted[AggKey(Pi, 200, Stage)]);
        Assert.Equal(1416m, Assert.Single(sr.PiStageCommittedByDemand[Parent]).Qty);
    }
}
