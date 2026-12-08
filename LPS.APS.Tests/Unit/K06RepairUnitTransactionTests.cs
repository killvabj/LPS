using System;
using System.Collections.Generic;
using LPS.APS.Core.Dto;
using LPS.APS.Scheduling.Solvers;
using LPS.APS.Shared.Models;
using Xunit;

namespace LPS.APS.Tests.Unit;

/// <summary>
/// P4 修复单元事务（0号位 v2.14 §2 Q2/Q3）：
/// 提交前硬校验（身份/不可移动/批键/资源互斥）与后继 Setup 改写的精确回滚。
/// </summary>
public sealed class K06RepairUnitTransactionTests
{
    private static readonly DateTime T0 = new(2026, 12, 7, 9, 0, 0, DateTimeKind.Unspecified);

    private static FinalTaskDraft Task(
        string id,
        int resourceId,
        DateTime start,
        DateTime end,
        decimal setup = 0m,
        string? execBatch = "EB1",
        string? stageBatch = null)
        => new()
        {
            FinalDraftId = id,
            SourceDraftId = "D1",
            MaterialId = 10,
            FactoryId = 1,
            StageCode = "S1",
            OperationCode = "OP10",
            ResourceId = resourceId,
            ResourceCode = "R" + resourceId,
            Quantity = 10m,
            PlannedProcessQty = 10m,
            UOM = "PCS",
            PlannedStartTime = start,
            PlannedEndTime = end,
            SetupTime = setup,
            Duration = (decimal)(end - start).TotalMinutes,
            ExecutionBatchDraftKey = execBatch,
            StageExecutionBatchDraftKey = stageBatch
        };

    [Fact]
    public void 候选与既有占用重叠_拒绝()
    {
        var existing = new[] { Task("E1", 1, T0.AddHours(1), T0.AddHours(2)) };
        var occupancy = new Dictionary<int, List<TimeWindow>>
        {
            [1] = new() { new TimeWindow(T0.AddHours(1), T0.AddHours(2)) }
        };
        var candidate = Task("C1", 1, T0.AddHours(1.5), T0.AddHours(2.5));

        Assert.False(K06RepairUnitTransaction.ValidateBeforeCommit(
            new[] { candidate }, existing, new HashSet<string>(), occupancy,
            new List<(int, TimeWindow)>(), out var refusal));
        Assert.Contains("K06_UNIT_OVERLAP", refusal);
    }

    [Fact]
    public void 本单元自己写入的窗_不算冲突()
    {
        var occupancy = new Dictionary<int, List<TimeWindow>>
        {
            [1] = new() { new TimeWindow(T0.AddHours(1), T0.AddHours(2)) }
        };
        var unitWindows = new List<(int, TimeWindow)>
        {
            (1, new TimeWindow(T0.AddHours(1), T0.AddHours(2)))
        };
        var candidate = Task("C1", 1, T0.AddHours(1), T0.AddHours(2));

        Assert.True(K06RepairUnitTransaction.ValidateBeforeCommit(
            new[] { candidate }, Array.Empty<FinalTaskDraft>(), new HashSet<string>(), occupancy,
            unitWindows, out var refusal), refusal);
    }

    [Fact]
    public void 与已落定Task撞键_拒绝()
    {
        var existing = new[] { Task("DUP", 1, T0, T0.AddHours(1)) };
        var candidate = Task("DUP", 2, T0.AddHours(2), T0.AddHours(3));

        Assert.False(K06RepairUnitTransaction.ValidateBeforeCommit(
            new[] { candidate }, existing, new HashSet<string>(),
            new Dictionary<int, List<TimeWindow>>(), new List<(int, TimeWindow)>(), out var refusal));
        Assert.Contains("K06_UNIT_DUPLICATE", refusal);
    }

    [Fact]
    public void 候选含不可移动Task_拒绝()
    {
        var candidate = Task("LOCKED", 1, T0, T0.AddHours(1));

        Assert.False(K06RepairUnitTransaction.ValidateBeforeCommit(
            new[] { candidate }, Array.Empty<FinalTaskDraft>(), new HashSet<string> { "LOCKED" },
            new Dictionary<int, List<TimeWindow>>(), new List<(int, TimeWindow)>(), out var refusal));
        Assert.Contains("K06_UNIT_IMMOVABLE", refusal);
    }

    [Fact]
    public void 候选无任何批键_拒绝()
    {
        var candidate = Task("NOBATCH", 1, T0, T0.AddHours(1), execBatch: null, stageBatch: null);

        Assert.False(K06RepairUnitTransaction.ValidateBeforeCommit(
            new[] { candidate }, Array.Empty<FinalTaskDraft>(), new HashSet<string>(),
            new Dictionary<int, List<TimeWindow>>(), new List<(int, TimeWindow)>(), out var refusal));
        Assert.Contains("K06_UNIT_BATCH_KEY_MISSING", refusal);
    }

    // ── 共享批：一个父件被锁定 ⇒ 整个提案拒绝（不得只跳过锁定件、把其余兄弟照落）──
    [Fact]
    public void 共享批_一父锁定_整体拒绝()
    {
        var a = Task("A", 1, T0, T0.AddHours(1), stageBatch: "SB1");
        var b = Task("B", 2, T0, T0.AddHours(1), stageBatch: "SB1");

        Assert.False(K06RepairUnitTransaction.ValidateBeforeCommit(
            new[] { a, b }, Array.Empty<FinalTaskDraft>(), new HashSet<string> { "B" },
            new Dictionary<int, List<TimeWindow>>(), new List<(int, TimeWindow)>(), out var refusal));
        Assert.Contains("K06_UNIT_IMMOVABLE", refusal);

        // 同一提案（解除锁定）必须通过 ⇒ 拒绝的原因只能是锁定件，不是共享批本身。
        Assert.True(K06RepairUnitTransaction.ValidateBeforeCommit(
            new[] { a, b }, Array.Empty<FinalTaskDraft>(), new HashSet<string>(),
            new Dictionary<int, List<TimeWindow>>(), new List<(int, TimeWindow)>(), out var ok), ok);
    }

    /// <summary>
    /// v2.19 §3 最小反例 1（事务级）：共享批改动同时写了 A/B 两个候选，
    /// 但 B 锁定 ⇒ 整体拒绝；回滚后**两父**的 Task 对象与占用窗都恢复基线。
    /// </summary>
    [Fact]
    public void 共享批一父锁定_候选写入后整体回滚_两父恢复基线()
    {
        var a = Task("A", 1, T0, T0.AddHours(1), stageBatch: "SB1");
        var b = Task("B", 1, T0.AddHours(1), T0.AddHours(2), stageBatch: "SB1");
        var tasks = new List<FinalTaskDraft> { a, b };
        var occupancy = new Dictionary<int, List<TimeWindow>>
        {
            [1] = new()
            {
                new TimeWindow(T0, T0.AddHours(1)),
                new TimeWindow(T0.AddHours(1), T0.AddHours(2))
            }
        };
        var timeline = ResourceProductTimeline.FromTasks(tasks);
        var baselineWindows = occupancy[1].Select(w => (w.Start, w.End)).ToList();

        // 模拟候选已写入：A→12:00-13:00、B→13:00-14:00（两者同属 SB1）。
        var tx = new K06RepairUnitTransaction();
        foreach (var window in new[]
                 {
                     new TimeWindow(T0.AddHours(12), T0.AddHours(13)),
                     new TimeWindow(T0.AddHours(13), T0.AddHours(14))
                 })
        {
            occupancy[1].Add(window);
            tx.Journal.AddedOccupancy(1, window);
            tx.Journal.Placed(1, window.End, 10);
            timeline.Place(1, window.End, 10);
        }

        var candidateA = Task("A", 1, T0.AddHours(12), T0.AddHours(13), stageBatch: "SB1");
        var candidateB = Task("B", 1, T0.AddHours(13), T0.AddHours(14), stageBatch: "SB1");

        Assert.False(K06RepairUnitTransaction.ValidateBeforeCommit(
            new[] { candidateA, candidateB }, Array.Empty<FinalTaskDraft>(), new HashSet<string> { "B" }, occupancy,
            tx.Journal.AddedWindows, out var refusal));
        Assert.Contains("K06_UNIT_IMMOVABLE", refusal);

        tx.Rollback(occupancy, timeline, tasks);

        Assert.Equal(baselineWindows, occupancy[1].Select(w => (w.Start, w.End)).ToList());
        Assert.Same(a, tasks[0]);
        Assert.Same(b, tasks[1]);
    }

    // ── 两个失败单元：各自回滚只撤自己的写集，互不干扰 ──
    [Fact]
    public void 两个失败单元_回滚互不干扰()
    {
        var keep = Task("KEEP", 1, T0, T0.AddHours(1));
        var tasks = new List<FinalTaskDraft> { keep };
        var occupancy = new Dictionary<int, List<TimeWindow>>
        {
            [1] = new() { new TimeWindow(T0, T0.AddHours(1)) },
            [2] = new()
        };
        var timeline = ResourceProductTimeline.FromTasks(tasks);

        var txA = new K06RepairUnitTransaction();
        var windowA = new TimeWindow(T0.AddHours(2), T0.AddHours(3));
        occupancy[1].Add(windowA);
        txA.Journal.AddedOccupancy(1, windowA);
        txA.Journal.Placed(1, windowA.End, 10);
        timeline.Place(1, windowA.End, 10);

        var txB = new K06RepairUnitTransaction();
        var windowB = new TimeWindow(T0.AddHours(2), T0.AddHours(3));
        occupancy[2].Add(windowB);
        txB.Journal.AddedOccupancy(2, windowB);
        txB.Journal.Placed(2, windowB.End, 10);
        timeline.Place(2, windowB.End, 10);

        txA.Rollback(occupancy, timeline, tasks);

        Assert.DoesNotContain(occupancy[1], w => w.Start == windowA.Start && w.End == windowA.End);
        Assert.Contains(occupancy[1], w => w.Start == T0 && w.End == T0.AddHours(1));   // 他人窗原样
        Assert.Contains(occupancy[2], w => w.Start == windowB.Start && w.End == windowB.End);
        Assert.False(timeline.TryGetMaterialAtEnd(1, windowA.End, out _));
        Assert.True(timeline.TryGetMaterialAtEnd(2, windowB.End, out _));

        // 幂等：再回滚一次不得动到别的单元的写集。
        txA.Rollback(occupancy, timeline, tasks);
        Assert.Contains(occupancy[2], w => w.Start == windowB.Start && w.End == windowB.End);
        Assert.True(timeline.TryGetMaterialAtEnd(2, windowB.End, out _));

        // B 自己的回滚仍然有效。
        txB.Rollback(occupancy, timeline, tasks);
        Assert.Empty(occupancy[2]);
        Assert.False(timeline.TryGetMaterialAtEnd(2, windowB.End, out _));
    }

    // ── v2.19 §3/§4：锁定后继可重算 Setup，但**不得被挤动到与既有占用重叠** ──
    [Fact]
    public void 锁定后继_Setup重算未重叠_放行_重叠则整体拒绝并回滚()
    {
        var successor = Task("LOCKED_S", 1, T0.AddHours(1), T0.AddHours(2), setup: 10m);
        var tasks = new List<FinalTaskDraft> { successor };
        var occupancy = new Dictionary<int, List<TimeWindow>>
        {
            [1] = new() { new TimeWindow(T0.AddMinutes(50), T0.AddHours(2)) }
        };
        var timeline = ResourceProductTimeline.FromTasks(tasks);

        // ① 未重叠：Setup 10→30，占用起点从 50 分前移到 30 分前；此时图上无别的占用 ⇒ 放行。
        var txOk = new K06RepairUnitTransaction();
        PhaseFourLocalRepair.ApplySuccessorSetupRewritesForTest(
            tasks, occupancy, new List<(string FinalDraftId, decimal SetupMinutes)> { ("LOCKED_S", 30m) }, txOk);
        Assert.Equal(30m, tasks[0].SetupTime);
        Assert.True(K06RepairUnitTransaction.ValidateSuccessorRewrites(
            txOk, new HashSet<string> { "LOCKED_S" }, tasks, occupancy, out var ok), ok);
        txOk.Rollback(occupancy, timeline, tasks);
        Assert.Same(successor, tasks[0]);
        Assert.Equal(10m, tasks[0].SetupTime);

        // ② 重叠：图上已有 [T0+40m, T0+50m)；Setup 改 30 ⇒ 占用 [T0+30m, T0+2h) 撞上 ⇒ 整体拒绝。
        occupancy[1].Insert(0, new TimeWindow(T0.AddMinutes(40), T0.AddMinutes(50)));
        var txBad = new K06RepairUnitTransaction();
        PhaseFourLocalRepair.ApplySuccessorSetupRewritesForTest(
            tasks, occupancy, new List<(string FinalDraftId, decimal SetupMinutes)> { ("LOCKED_S", 30m) }, txBad);

        Assert.False(K06RepairUnitTransaction.ValidateSuccessorRewrites(
            txBad, new HashSet<string> { "LOCKED_S" }, tasks, occupancy, out var refusal));
        Assert.Contains("K06_UNIT_SUCCESSOR_OVERLAP", refusal);

        txBad.Rollback(occupancy, timeline, tasks);
        Assert.Same(successor, tasks[0]);
        Assert.Equal(10m, tasks[0].SetupTime);
    }

    /// <summary>写入中取消：回滚后与候选前基线逐项一致（占用/时间线/后继对象）。</summary>
    [Fact]
    public void 写入中取消_回滚后与基线逐项一致()
    {
        var keep = Task("KEEP", 1, T0, T0.AddHours(1));
        var successor = Task("S", 1, T0.AddHours(1), T0.AddHours(2), setup: 10m);
        var tasks = new List<FinalTaskDraft> { keep, successor };
        var occupancy = new Dictionary<int, List<TimeWindow>>
        {
            [1] = new()
            {
                new TimeWindow(T0, T0.AddHours(1)),
                new TimeWindow(T0.AddMinutes(50), T0.AddHours(2))
            }
        };
        var timeline = ResourceProductTimeline.FromTasks(tasks);

        // 基线快照（逐项）。
        var baselineWindows = occupancy[1].Select(w => (w.Start, w.End)).ToList();
        var baselineHasMaterial = timeline.TryGetMaterialAtEnd(1, T0.AddHours(2), out _);

        var tx = new K06RepairUnitTransaction();
        var added = new TimeWindow(T0.AddHours(3), T0.AddHours(4));
        occupancy[1].Add(added);
        tx.Journal.AddedOccupancy(1, added);
        tx.Journal.Placed(1, added.End, 10);
        timeline.Place(1, added.End, 10);
        PhaseFourLocalRepair.ApplySuccessorSetupRewritesForTest(
            tasks, occupancy, new List<(string FinalDraftId, decimal SetupMinutes)> { ("S", 30m) }, tx);

        tx.Rollback(occupancy, timeline, tasks);   // 取消/异常等价路径

        Assert.Equal(baselineWindows, occupancy[1].Select(w => (w.Start, w.End)).ToList());
        Assert.Equal(baselineHasMaterial, timeline.TryGetMaterialAtEnd(1, T0.AddHours(2), out _));
        Assert.False(timeline.TryGetMaterialAtEnd(1, added.End, out _));
        Assert.Same(keep, tasks[0]);
        Assert.Equal(10m, tasks[1].SetupTime);
        Assert.Equal(0, tx.SuccessorRewriteCount);
    }

    [Fact]
    public void 后继Setup改写_回滚恢复原对象与原占用窗()
    {
        var successor = Task("S1", 1, T0.AddHours(1), T0.AddHours(2), setup: 10m);
        var tasks = new List<FinalTaskDraft> { successor };
        var occupancy = new Dictionary<int, List<TimeWindow>>
        {
            [1] = new() { new TimeWindow(T0.AddMinutes(50), T0.AddHours(2)) }
        };
        var timeline = ResourceProductTimeline.FromTasks(tasks);

        var tx = new K06RepairUnitTransaction();
        PhaseFourLocalRepair.ApplySuccessorSetupRewritesForTest(
            tasks, occupancy, new List<(string FinalDraftId, decimal SetupMinutes)> { ("S1", 30m) }, tx);

        Assert.Equal(30m, tasks[0].SetupTime);
        Assert.Equal(T0.AddMinutes(30), occupancy[1][0].Start);
        Assert.Equal(1, tx.SuccessorRewriteCount);

        tx.Rollback(occupancy, timeline, tasks);

        Assert.Same(successor, tasks[0]);                    // 恢复**原对象**（引用相等）
        Assert.Equal(10m, tasks[0].SetupTime);
        Assert.Equal(T0.AddMinutes(50), occupancy[1][0].Start);
        Assert.Equal(0, tx.SuccessorRewriteCount);
    }
}
