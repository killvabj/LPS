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
    /// <summary>
    /// 后继改写记录（2026-12-12，0号位 v1.9 I-3-2/3）：只在实际替换成功后登记；
    /// 记录**真实原窗**与**真实写入窗**，回滚按逆序、按真值恢复，不再使用历史下标。
    /// </summary>
    private readonly List<(string FinalDraftId, FinalTaskDraft Original, TimeWindow OriginalWindow, TimeWindow WrittenWindow)>
        _successorRestores = new();

    /// <summary>占用窗与时间线登记的写集日志（复用既有按值身份撤回）。</summary>
    internal PhaseFourLocalRepair.RepairRollbackJournal Journal { get; } = new();

    /// <summary>本单元改写过的后继 Task 数（测试/诊断用）。</summary>
    internal int SuccessorRewriteCount => _successorRestores.Count;

    /// <summary>本单元改写过的后继 Task 键（提交前校验用）。</summary>
    internal IReadOnlyList<string> SuccessorRewriteIds =>
        _successorRestores.Select(r => r.FinalDraftId).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>
    /// 2026-12-12（0号位 v1.8 I-3）：本事务后继改写**写入窗的计数**（资源+区间 → 次数）。
    /// 提交前校验据此只排除本事务写入的那几次；别人同区间占用仍参与冲突判定。
    /// 不用下标：占用表是有序插入，下标会随插入移位。
    /// </summary>
    internal Dictionary<string, (int ResourceId, DateTime Start, DateTime End)> CurrentSuccessorWrittenWindows()
    {
        // 同一后继可能被多次改写 ⇒ 以**最后一次实际写入**为其当前有效窗；
        // 历史窗仅用于回滚逆序恢复，不参与校验排除（否则会吃掉别的候选/后继的同值窗）。
        var map = new Dictionary<string, (int ResourceId, DateTime Start, DateTime End)>(StringComparer.Ordinal);
        foreach (var (id, original, _, written) in _successorRestores)
        {
            if (original.ResourceId is not int rid) continue;
            if (written.End <= written.Start) continue;
            map[id] = (rid, written.Start, written.End);
        }

        return map;
    }

    /// <summary>
    /// 记录一次**后继 Setup 改写**（在真正替换对象/窗之前调用）。
    /// 回滚时按 `FinalDraftId` 找回位置，恢复**原对象**与原占用窗。
    /// </summary>
    internal void RecordSuccessorRewrite(
        string finalDraftId,
        FinalTaskDraft original,
        TimeWindow originalWindow,
        TimeWindow writtenWindow)
        => _successorRestores.Add((finalDraftId, original, originalWindow, writtenWindow));

    /// <summary>撤销本单元全部写入（占用 / 时间线 / 后继 Setup）。</summary>
    internal void Rollback(
        Dictionary<int, List<TimeWindow>> occupancy,
        ResourceProductTimeline timeline,
        List<FinalTaskDraft> scheduledTasks)
    {
        Journal.Rollback(occupancy, timeline);

        // 2026-12-12（0号位 v1.9 I-3-3）：**逆序按真值恢复**——
        //   先移除本事务实际写入的那个窗（按值一次），再把真实原窗按有序插入放回；
        //   不使用历史下标（列表有序插入/删除会移位），不覆盖不相关窗。
        for (var i = _successorRestores.Count - 1; i >= 0; i--)
        {
            var (id, original, originalWindow, writtenWindow) = _successorRestores[i];

            var index = scheduledTasks.FindIndex(t => string.Equals(t.FinalDraftId, id, StringComparison.Ordinal));
            if (index >= 0) scheduledTasks[index] = original;

            if (original.ResourceId is not int rid) continue;
            if (!occupancy.TryGetValue(rid, out var windows)) continue;

            if (writtenWindow.End > writtenWindow.Start)
            {
                for (var w = windows.Count - 1; w >= 0; w--)
                {
                    if (windows[w].Start == writtenWindow.Start && windows[w].End == writtenWindow.End)
                    {
                        windows.RemoveAt(w);
                        break;
                    }
                }
            }

            if (originalWindow.End > originalWindow.Start)
            {
                PhaseFourLocalRepair.AddOccupancyWindowSorted(occupancy, rid, originalWindow);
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

        // 2026-12-12（0号位 v1.8 I-3）：「排除本单元窗」必须用**真实写集身份**，不能按区间值一刀切。
        //   原实现用 HashSet（区间三元组）排除：同一区间若出现两次（本单元一次 + 别人的一次），
        //   会把别人的那次也一并排除 ⇒ 错误放行。改为**计数多重集**：本单元登记了几次，就只排除几次。
        var unitWindowCounts = new Dictionary<(int ResourceId, DateTime Start, DateTime End), int>();
        foreach (var (resourceId, window) in unitWindows)
        {
            var key = (resourceId, window.Start, window.End);
            unitWindowCounts[key] = unitWindowCounts.GetValueOrDefault(key) + 1;
        }

        // 占用窗的起点是「加工开始 − Setup」；Task 背书判据必须换算到同一口径，
        //   否则带 Setup 的 Task 永远“无背书” ⇒ 把自身/正常占用误判成残留窗。
        static DateTime OccupancyStart(FinalTaskDraft t)
            => t.PlannedStartTime.AddMinutes(-(double)t.SetupTime);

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
                // 本单元真实写集：只排除**与本候选自身区间相同**的那个窗（写集身份 + 区间归属），
                //   不得对本资源上其它候选的窗「顺带递减」——否则会把别的候选的自身窗吃掉，
                //   让后一个候选被自己的窗挡死（2026-12-12 实测：D1 四窗互偷）。
                var windowKey = (resourceId, window.Start, window.End);
                if (window.Start == start && window.End == end
                    && unitWindowCounts.TryGetValue(windowKey, out var unitCount) && unitCount > 0)
                {
                    unitWindowCounts[windowKey] = unitCount - 1;
                    continue;
                }

                if (start < window.End && window.Start < end)
                {
                    // 2026-12-12（0号位 v1.8 I-3）：**删除「无背书且同区间 ⇒ 跳过」的按值放行**。
                    //   区间相等不能证明写集身份：若另一真实占用（锁定/外部/无普通 Task 背书）恰与候选同区间，
                    //   旧规则会错误放行。残留窗必须在回滚时**实际撤销**；此处仍重叠 ⇒ 整单元拒绝（fail-closed）。
                    var twin = existing.Where(t => t.ResourceId == resourceId
                                                   && !string.Equals(t.FinalDraftId, task.FinalDraftId, StringComparison.Ordinal)
                                                   && OccupancyStart(t) == window.Start
                                                   && t.PlannedEndTime == window.End).ToList();
                    var backed = existing.Any(t => t.ResourceId == resourceId
                                                   && OccupancyStart(t) == window.Start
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

        var currentWritten = tx.CurrentSuccessorWrittenWindows();

        foreach (var id in tx.SuccessorRewriteIds)
        {
            var task = tasks.FirstOrDefault(t => string.Equals(t.FinalDraftId, id, StringComparison.Ordinal));
            if (task?.ResourceId is not int rid) continue;

            var start = task.PlannedStartTime.AddMinutes(-(double)task.SetupTime);
            var end = task.PlannedEndTime;
            if (end <= start) continue;
            if (!occupancy.TryGetValue(rid, out var windows)) continue;

            var ownWritten = currentWritten.TryGetValue(id, out var ownWindow)
                ? ownWindow
                : ((int ResourceId, DateTime Start, DateTime End)?)null;
            var ownSkipped = false;

            for (var i = 0; i < windows.Count; i++)
            {
                var window = windows[i];

                // 2026-12-12（0号位 v1.9 I-3-2）：只排除**当前后继自己**的实际写入窗一次；
                //   别的后继/候选/外部占用的同值窗仍参与互斥校验（旧实现全局计数会互吃）。
                if (!ownSkipped && ownWritten is { } own
                    && own.ResourceId == rid
                    && window.Start == own.Start && window.End == own.End)
                {
                    ownSkipped = true;
                    continue;
                }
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
