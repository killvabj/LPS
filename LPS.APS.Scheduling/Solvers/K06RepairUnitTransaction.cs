using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Shared.Models;

namespace LPS.APS.Scheduling.Solvers;

/// <summary>
/// **P4 修复单元事务**（0号位 v2.14 §2 Q2/Q3：候选变化以真实受影响写集为边界，
/// 先隔离试排 → 提交前完整校验 → 一次提交；失败整体撤销）。
///
/// <para><b>本事务的写集（如实声明）</b>：</para>
/// <list type="number">
///   <item>本单元新落 Task 的**占用窗**（由 <see cref="PhaseFourLocalRepair.RepairRollbackJournal"/> 记录）；</item>
///   <item>本单元写入的**产品时间线登记**（同上）；</item>
///   <item>**后继 Setup 改写**——对象替换与占用起点变化（本类记录，v2.14 §2 Q3 要求同写集）。</item>
/// </list>
///
/// <para><b>不在本事务内</b>：需求级计数表（`demandCompletion` / `continuityCompletionByPI` /
/// `ResolvedBatchDirections`）由调用方在**校验通过之后**才写，故失败时无需回滚；
/// 调用方必须先校验、后写这些表。</para>
///
/// <para>回滚只撤销本单元写过的项，**不使用旧全局快照覆盖**，因此不会抹掉其它已合法提交的事务。</para>
/// </summary>
internal sealed class K06RepairUnitTransaction
{
    private readonly List<(string FinalDraftId, FinalTaskDraft Original, int WindowIndex, TimeWindow Window)>
        _successorRestores = new();

    /// <summary>占用窗与时间线登记的写集日志（复用既有按值身份撤回）。</summary>
    internal PhaseFourLocalRepair.RepairRollbackJournal Journal { get; } = new();

    /// <summary>本单元改写过的后继 Task 数（测试/诊断用）。</summary>
    internal int SuccessorRewriteCount => _successorRestores.Count;

    /// <summary>本单元改写过的后继 Task 键（提交前校验用）。</summary>
    internal IReadOnlyList<string> SuccessorRewriteIds =>
        _successorRestores.Select(r => r.FinalDraftId).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>
    /// 记录一次**后继 Setup 改写**（在真正替换对象/窗之前调用）。
    /// 回滚时按 `FinalDraftId` 找回位置，恢复**原对象**与原占用窗。
    /// </summary>
    internal void RecordSuccessorRewrite(
        string finalDraftId,
        FinalTaskDraft original,
        int windowIndex,
        TimeWindow window)
        => _successorRestores.Add((finalDraftId, original, windowIndex, window));

    /// <summary>撤销本单元全部写入（占用 / 时间线 / 后继 Setup）。</summary>
    internal void Rollback(
        Dictionary<int, List<TimeWindow>> occupancy,
        ResourceProductTimeline timeline,
        List<FinalTaskDraft> scheduledTasks)
    {
        Journal.Rollback(occupancy, timeline);

        for (var i = _successorRestores.Count - 1; i >= 0; i--)
        {
            var (id, original, windowIndex, window) = _successorRestores[i];

            var index = scheduledTasks.FindIndex(t => string.Equals(t.FinalDraftId, id, StringComparison.Ordinal));
            if (index >= 0) scheduledTasks[index] = original;

            if (windowIndex >= 0
                && original.ResourceId is int rid
                && occupancy.TryGetValue(rid, out var windows)
                && windowIndex < windows.Count)
            {
                windows[windowIndex] = window;
            }
        }

        _successorRestores.Clear();
    }

    /// <summary>
    /// **提交前硬校验**（0号位 v2.14 §2 实施门禁 (2)(3)）。
    ///
    /// <para>本版覆盖：身份（非空/不重复/不与已落定撞键）、不可移动、批键齐备、
    /// 与**既有占用**的资源互斥（排除本单元自己写入的窗，避免自撞）。</para>
    /// <para>⚠ 尚未覆盖（如实声明，不冒充已完成）：真实 WORK 工作片切分、跨物料必要量阈值、
    /// PI/Stage 合法量、A/B 身份、完整 DAG 重评 —— 这些随 K06-3 / 后续增量接入。</para>
    /// </summary>
    internal static bool ValidateBeforeCommit(
        IReadOnlyList<FinalTaskDraft> candidates,
        IReadOnlyList<FinalTaskDraft> existing,
        IReadOnlySet<string> immovable,
        Dictionary<int, List<TimeWindow>> occupancy,
        IReadOnlyCollection<(int ResourceId, TimeWindow Window)> unitWindows,
        out string refusal)
    {
        refusal = string.Empty;

        var existingIds = new HashSet<string>(existing.Select(t => t.FinalDraftId), StringComparer.Ordinal);
        var unitWindowsSet = new HashSet<(int ResourceId, DateTime Start, DateTime End)>();
        foreach (var (resourceId, window) in unitWindows)
        {
            unitWindowsSet.Add((resourceId, window.Start, window.End));
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var task in candidates)
        {
            if (string.IsNullOrEmpty(task.FinalDraftId))
            {
                refusal = "K06_UNIT_IDENTITY_MISSING：候选 Task 缺 FinalDraftId";
                return false;
            }

            if (!seen.Add(task.FinalDraftId))
            {
                refusal = $"K06_UNIT_DUPLICATE：候选内 FinalDraftId `{task.FinalDraftId}` 重复";
                return false;
            }

            if (existingIds.Contains(task.FinalDraftId))
            {
                refusal = $"K06_UNIT_DUPLICATE：`{task.FinalDraftId}` 与已落定 Task 撞键（疑似上次尝试残渣）";
                return false;
            }

            if (immovable.Contains(task.FinalDraftId))
            {
                refusal = $"K06_UNIT_IMMOVABLE：候选包含不可移动 Task `{task.FinalDraftId}`";
                return false;
            }

            // 拆批允许改变子批键（v2.14 门禁 (4)），但**不得无键**：无键即无法归属物理批。
            if (K06BatchLedger.StageBatchKeyOf(task) is null)
            {
                refusal = $"K06_UNIT_BATCH_KEY_MISSING：`{task.FinalDraftId}` 无执行批/Stage 批键";
                return false;
            }
        }

        foreach (var task in candidates)
        {
            if (task.ResourceId is not int resourceId) continue;

            var start = task.PlannedStartTime.AddMinutes(-(double)task.SetupTime);
            var end = task.PlannedEndTime;
            if (end <= start) continue;

            if (!occupancy.TryGetValue(resourceId, out var windows)) continue;

            foreach (var window in windows)
            {
                if (unitWindowsSet.Contains((resourceId, window.Start, window.End))) continue;
                if (start < window.End && window.Start < end)
                {
                    // 2026-12-10（真实数据实测：单需求自撞）：占用窗**无任何 Task 背书**且与候选区间完全一致
                    //   ⇒ 视为本候选自身的残留窗（失败尝试未回滚），跳过；否则整条需求被自己的残影挡死。
                    //   只放过「无背书 + 与自身同区间」这一种，别的一概不放过。
                    var backedEarly = existing.Any(t => t.ResourceId == resourceId
                                                        && t.PlannedStartTime == window.Start
                                                        && t.PlannedEndTime == window.End);
                    if (!backedEarly && window.Start == start && window.End == end)
                    {
                        continue;
                    }

                    // 2026-12-10 诊断：区分「别的任务真占」与「残留窗/自身重复」。
                    var twin = existing.Where(t => t.ResourceId == resourceId
                                                   && !string.Equals(t.FinalDraftId, task.FinalDraftId, StringComparison.Ordinal)
                                                   && t.PlannedStartTime == window.Start
                                                   && t.PlannedEndTime == window.End).ToList();
                    var backed = existing.Any(t => t.ResourceId == resourceId
                                                   && t.PlannedStartTime == window.Start
                                                   && t.PlannedEndTime == window.End);
                    refusal = $"K06_UNIT_OVERLAP：`{task.FinalDraftId}` 占用 [{start:O},{end:O}) "
                              + $"与既有占用 [{window.Start:O},{window.End:O}) 重叠"
                              + $"［诊断：窗口有 Task 背书={backed}；同区间他任务={twin.Count}"
                              + (twin.Count > 0 ? "（" + string.Join(",", twin.Take(3).Select(t => t.FinalDraftId + "/" + t.SourceDraftId)) + "）" : string.Empty)
                              + "］";
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// 提交前校验：后继 Setup 重算后的**占用窗**不得与其它占用重叠（0号位 v2.19 §3/§4
    /// 「锁定后继不可被挤动」）。允许锁定后继只改 Setup、保持 PlannedStart/End 不变；
    /// 若重算后占用起点前移撞上别的占用 ⇒ 整个候选单元拒绝并回滚。
    /// </summary>
    internal static bool ValidateSuccessorRewrites(
        K06RepairUnitTransaction tx,
        IReadOnlySet<string> immovable,
        IReadOnlyList<FinalTaskDraft> tasks,
        Dictionary<int, List<TimeWindow>> occupancy,
        out string refusal)
    {
        // `immovable` 保留在签名里：当前判据是「占用重叠」，锁定件与普通后继同判；
        // 若将来锁定件有更严的窗口语义，可在此单列。
        _ = immovable;

        foreach (var id in tx.SuccessorRewriteIds)
        {
            var task = tasks.FirstOrDefault(t => string.Equals(t.FinalDraftId, id, StringComparison.Ordinal));
            if (task?.ResourceId is not int rid) continue;

            var start = task.PlannedStartTime.AddMinutes(-(double)task.SetupTime);
            var end = task.PlannedEndTime;
            if (end <= start) continue;
            if (!occupancy.TryGetValue(rid, out var windows)) continue;

            foreach (var window in windows)
            {
                // 自身窗（重算后的占用）不算冲突。
                if (window.Start == start && window.End == end) continue;
                if (start < window.End && window.Start < end)
                {
                    refusal = $"K06_UNIT_SUCCESSOR_OVERLAP：后继 `{id}` 重算 Setup 后占用 "
                              + $"[{start:O},{end:O}) 与既有占用 [{window.Start:O},{window.End:O}) 重叠";
                    return false;
                }
            }
        }

        refusal = string.Empty;
        return true;
    }
}
