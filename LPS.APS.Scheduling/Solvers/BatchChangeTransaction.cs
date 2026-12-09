using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;

namespace LPS.APS.Scheduling.Solvers;

/// <summary>
/// **K06 最小事务原型**（0号位 执行函 v2.7 §3.1 有条件批准的首个可复核增量）。
///
/// <para><b>批准范围（逐字）</b>：「可立即建设可复用的真实批成员/反向边/增量占用/事件索引与事务接口、
/// 在开发分支实现隔离生产入口并跑小型夹具」。本类即该**隔离原型**：
/// **不接入** `PhaseFourLocalRepair` 主循环（接线须另行批准），当前只由单测经测试入口驱动。</para>
///
/// <para><b>按 0号位 强制更正实现</b>（v2.7 §3.1 第 1–3 条）：</para>
/// <list type="number">
///   <item>索引以**真实物理批**（`ExecutionBatchDraftKey`）为键，**不**按 `SourceDraftId`/`MaterialId` 折叠多边；
///         反向边取 `CrossMaterialParentToChildren` 的真实 (父, 子) 对。</item>
///   <item>试排从**已证合法基线**开事务：先拍快照，全部改动只落内存，**提交前不落定**；
///         真实成员与全部受影响消费者/祖先按真实依赖图入队去重，**不按 Task 开始时间单 cursor**。</item>
///   <item>**先校验整个试排视图，再提交**：硬约束（资源互斥、跨物料时序 floor、不可移动身份）
///         全部通过才提交；任一失败 ⇒ **整体回滚**（一处不改），**不自动回退到已知不安全旧路径**。</item>
/// </list>
///
/// <para><b>本原型**不做**的</b>（如实声明，避免被读成已实现）：不做完整 K06 的
/// 数量事件/份额事件/Stage 可用事件/写集版本化，也不改数量与未排判定；
/// 仅移动**时间**，且每次移动必须经既有合法找槽（`SetupOptimizer.FindSlotWithDynamicSetup`
/// → `PhaseFourLocalRepair.FindForwardSlot`），找不到槽即拒绝整次候选。</para>
/// </summary>
internal static class BatchChangeTransaction
{
    /// <summary>传播轮次上限（技术停止，不是业务不可行证明）。</summary>
    internal const int MaxPropagationRounds = 8;

    /// <summary>建**真实物理批成员索引**：`ExecutionBatchDraftKey` → 该批的全部 Task 下标。</summary>
    internal static Dictionary<string, List<int>> BuildBatchMembers(IReadOnlyList<FinalTaskDraft> tasks)
    {
        var map = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < tasks.Count; i++)
        {
            var key = tasks[i]?.ExecutionBatchDraftKey;
            if (string.IsNullOrEmpty(key)) continue;
            if (!map.TryGetValue(key, out var list)) map[key] = list = new List<int>();
            list.Add(i);
        }
        return map;
    }

    /// <summary>
    /// 事务化应用一次批变化（种子批整体移到 <paramref name="seedBatchNewStart"/> 之后）。
    /// <para>成功 ⇒ 任务表被就地更新并返回 <c>true</c>；失败 ⇒ **一处不改**并返回 <c>false</c>。</para>
    /// </summary>
    internal static bool TryApply(
        List<FinalTaskDraft> tasks,
        DomainSolveRequest request,
        ConstraintContext constraints,
        string seedBatchKey,
        DateTime seedBatchNewStart,
        out string refusal)
    {
        refusal = string.Empty;

        var members = BuildBatchMembers(tasks);
        if (!members.TryGetValue(seedBatchKey, out var seedIdx) || seedIdx.Count == 0)
        {
            refusal = $"K06_NO_SEED_MEMBERS：批 `{seedBatchKey}` 在本次任务表中没有成员";
            return false;
        }

        // ① 已证合法基线快照 —— **完整不可变**（对象引用；FinalTaskDraft 全属性 init-only）。
        //   v1.31 K06-2：旧快照只含 Start/End，Restore 从当前对象克隆 ⇒ 新 Setup/身份被留在原地。
        var baseline = tasks.ToList();
        var snapshot = SnapshotTimes(tasks);   // 仅用于不可移动任务的时间对比

        var immovable = PhaseFourLocalRepair.IdentifyImmovableTasks(request, tasks);

        // ② 种子批：整体按既有合法找槽重排到新起点之后
        if (!TryReplan(tasks, request, constraints, immovable, seedIdx, seedBatchNewStart, out refusal))
        {
            RestoreTasks(tasks, baseline);
            return false;
        }

        // ③ 传播：受影响消费者的父件下界 = max(子件完工 + lag)，按真实依赖图入队去重
        var byDemand = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < tasks.Count; i++)
        {
            var dk = tasks[i]?.SourceDraftId;
            if (string.IsNullOrEmpty(dk)) continue;
            if (!byDemand.TryGetValue(dk, out var l)) byDemand[dk] = l = new List<int>();
            l.Add(i);
        }

        var queue = new Queue<string>();
        var enqueued = new HashSet<string>(StringComparer.Ordinal);
        foreach (var i in seedIdx)
        {
            var dk = tasks[i]?.SourceDraftId;
            if (!string.IsNullOrEmpty(dk) && enqueued.Add(dk)) queue.Enqueue(dk);
        }

        var rounds = 0;
        while (queue.Count > 0)
        {
            if (++rounds > MaxPropagationRounds)
            {
                refusal = $"K06_PROPAGATION_CAPPED：传播超过 {MaxPropagationRounds} 轮，技术停止（非业务不可行证明）";
                RestoreTasks(tasks, baseline);
                return false;
            }

            var changedDemand = queue.Dequeue();
            foreach (var kv in constraints.CrossMaterialParentToChildren)
            {
                var parentKey = kv.Key;
                if (string.IsNullOrEmpty(parentKey)) continue;
                if (!kv.Value.Any(c => string.Equals(c, changedDemand, StringComparison.Ordinal))) continue;
                if (!byDemand.TryGetValue(parentKey, out var parentIdx) || parentIdx.Count == 0) continue;
                if (!byDemand.TryGetValue(changedDemand, out var childIdx) || childIdx.Count == 0) continue;

                var childEnd = childIdx.Max(i => tasks[i].PlannedEndTime);
                var lag = constraints.CrossMaterialLagMinutes.TryGetValue((parentKey, changedDemand), out var m)
                    ? TimeSpan.FromMinutes((double)m)
                    : TimeSpan.Zero;
                var requiredStart = childEnd + lag;

                var parentStart = parentIdx.Min(i => tasks[i].PlannedStartTime);
                if (parentStart >= requiredStart) continue;

                if (!TryReplan(tasks, request, constraints, immovable, parentIdx, requiredStart, out refusal))
                {
                    RestoreTasks(tasks, baseline);
                    return false;
                }

                if (enqueued.Add(parentKey)) queue.Enqueue(parentKey);
            }
        }

        // ④ **先校验整个试排视图，再提交**
        if (!ValidateAll(tasks, constraints, immovable, snapshot, out refusal))
        {
            RestoreTasks(tasks, baseline);
            return false;
        }

        return true;
    }

    /// <summary>
    /// 把一组 Task（同一需求/同一批）按**既有合法找槽**重排到 <paramref name="requiredStart"/> 之后。
    /// 任一 Task 不可移动或找不到合法槽 ⇒ 返回 false（调用方负责整体回滚）。
    /// </summary>
    private static bool TryReplan(
        List<FinalTaskDraft> tasks,
        DomainSolveRequest request,
        ConstraintContext constraints,
        HashSet<string> immovable,
        List<int> idx,
        DateTime requiredStart,
        out string refusal)
    {
        refusal = string.Empty;

        var ordered = idx.OrderBy(i => tasks[i].PlannedStartTime).ToList();

        // ── 0号位 v1.47 §3 第三项「资源占用/WORK/**两侧 Setup**」──
        //   前侧 Setup：本 Task 自己的换型由 `FindSlotWithDynamicSetup` 解析（既有）。
        //   后侧 Setup：本 Task 挪走后，同资源**紧邻后继**的前序物料变了 ⇒ 后继换型时间要重解析。
        //   两件事必须一起做，否则任务表与占用图不一致（后继仍按旧物料占资源）。
        //   这里先收集、全部成员落位后统一落值（`ApplySuccessorSetupRewrites` 对同一后继取最后一次）。
        var successorRewrites = new List<(string FinalDraftId, decimal SetupMinutes)>();

        // **边试边写隔离视图**（v1.31 K06-3）：每个成员落位后立即写回 `tasks`，
        // 后续成员建占用时能看到前一个的提案；失败由调用方整体回滚，不会提交半成品。
        foreach (var pos in ordered)
        {
            var task = tasks[pos];
            if (immovable.Contains(task.FinalDraftId))
            {
                refusal = $"K06_IMMOVABLE：Task `{task.FinalDraftId}` 属不可移动（锁定/锚点），整次变化撤销";
                return false;
            }

            var duration = task.EffectiveProcessMinutes is decimal eff
                ? TimeSpan.FromMinutes((double)eff)
                : task.PlannedEndTime - task.PlannedStartTime;

            if (task.ResourceId is not int rid)
            {
                tasks[pos] = CloneWithTimes(task, requiredStart, requiredStart + duration);
                continue;
            }

            var dept = SetupOptimizer.LookupDepartment(
                constraints.DepartmentByMaterialStage, task.MaterialId, task.StageCode);
            var occupancy = PhaseFourLocalRepair.BuildResourceOccupancy(tasks, constraints);

            var found = SetupOptimizer.FindSlotWithDynamicSetup(
                requiredStart, duration, rid, task.OperationCode, dept, task.StageCode, task.MaterialId,
                constraints.ProductTimeline, constraints.SetupExactRules, constraints.SetupDefaultRules,
                // 找槽即带**后继侧**校验：若插入后把后继的换型时间撑大、会顶到我，就跳过该后继继续往后找
                //   （`FindSlotAvoidingSuccessorSetup` 在无后继/无冲突时与 `FindForwardSlot` 逐位一致）。
                (f, total) => PhaseFourLocalRepair.FindSlotAvoidingSuccessorSetupForTest(
                    f, total, rid, task.MaterialId, constraints, occupancy, tasks, request.PlanningEnd));

            if (!found.HasValue)
            {
                refusal = $"K06_NO_LEGAL_SLOT：Task `{task.FinalDraftId}` 在 `{requiredStart:O}` 之后无合法日历槽，整次变化撤销";
                return false;
            }

            var setup = TimeSpan.FromMinutes((double)found.Value.SetupMinutes);
            tasks[pos] = CloneWithTimes(
                task, found.Value.Slot.Start + setup, found.Value.Slot.End,
                found.Value.SetupMinutes,
                SetupOptimizer.SetupOutcomeToSource(found.Value.Resolution.Outcome));

            // 后侧 Setup：本 Task 已成为该资源上的新前序 ⇒ 紧邻后继的换型按**新物料**重解析。
            //   先落位再判定，避免把「自己旧位置」当成后继；且排除自身。
            var (successorId, successorSetup) = PhaseFourLocalRepair.EvaluateSuccessorSetupForTest(
                rid, found.Value.Slot, task.MaterialId, constraints, tasks);
            if (successorId is not null
                && !string.Equals(successorId, task.FinalDraftId, StringComparison.Ordinal))
            {
                successorRewrites.Add((successorId, successorSetup));
            }
        }

        // 统一落值：一次性重建占用图（此时任务表已是本轮提案后的状态），
        //   后继 Setup 改动与其占用窗同步；失败由调用方整体回滚。
        if (successorRewrites.Count > 0)
        {
            var rewriteOccupancy = PhaseFourLocalRepair.BuildResourceOccupancy(tasks, constraints);
            PhaseFourLocalRepair.ApplySuccessorSetupRewritesForTest(
                tasks, rewriteOccupancy, successorRewrites);
        }

        return true;
    }

    /// <summary>提交前整体校验：不可移动身份 + 资源互斥 + 跨物料 floor。</summary>
    private static bool ValidateAll(
        List<FinalTaskDraft> tasks,
        ConstraintContext constraints,
        HashSet<string> immovable,
        Dictionary<int, (DateTime Start, DateTime End)> snapshot,
        out string refusal)
    {
        refusal = string.Empty;

        for (var i = 0; i < tasks.Count; i++)
        {
            if (!immovable.Contains(tasks[i].FinalDraftId)) continue;
            if (tasks[i].PlannedStartTime != snapshot[i].Start || tasks[i].PlannedEndTime != snapshot[i].End)
            {
                refusal = $"K06_IMMOVABLE_MOVED：不可移动 Task `{tasks[i].FinalDraftId}` 被改动";
                return false;
            }
        }

        var byResource = tasks
            .Where(t => t.ResourceId is int)
            .GroupBy(t => t.ResourceId!.Value);
        foreach (var g in byResource)
        {
            var windows = g
                .Select(t => (t.FinalDraftId,
                    Start: t.PlannedStartTime.AddMinutes(-(double)t.SetupTime),
                    End: t.PlannedEndTime))
                .Where(w => w.End > w.Start)
                .OrderBy(w => w.Start)
                .ToList();
            for (var i = 1; i < windows.Count; i++)
            {
                if (windows[i].Start < windows[i - 1].End)
                {
                    refusal = $"K06_RESOURCE_OVERLAP：资源 {g.Key} 上 `{windows[i - 1].FinalDraftId}` 与 "
                              + $"`{windows[i].FinalDraftId}` 重叠";
                    return false;
                }
            }
        }

        var byDemand = tasks
            .Where(t => !string.IsNullOrEmpty(t.SourceDraftId))
            .GroupBy(t => t.SourceDraftId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        foreach (var kv in constraints.CrossMaterialParentToChildren)
        {
            if (!byDemand.TryGetValue(kv.Key, out var parents) || parents.Count == 0) continue;
            var parentStart = parents.Min(t => t.PlannedStartTime);
            foreach (var childKey in kv.Value)
            {
                if (!byDemand.TryGetValue(childKey, out var children) || children.Count == 0) continue;
                var childEnd = children.Max(t => t.PlannedEndTime);
                var lag = constraints.CrossMaterialLagMinutes.TryGetValue((kv.Key, childKey), out var m)
                    ? TimeSpan.FromMinutes((double)m)
                    : TimeSpan.Zero;
                if (parentStart < childEnd + lag)
                {
                    refusal = $"K06_FLOOR_VIOLATED：父 `{kv.Key}` 开工 {parentStart:O} 早于子 `{childKey}` "
                              + $"完工+lag {(childEnd + lag):O}";
                    return false;
                }
            }
        }

        return true;
    }

    private static Dictionary<int, (DateTime Start, DateTime End)> SnapshotTimes(
        IReadOnlyList<FinalTaskDraft> tasks)
    {
        var map = new Dictionary<int, (DateTime, DateTime)>(tasks.Count);
        for (var i = 0; i < tasks.Count; i++)
        {
            map[i] = (tasks[i].PlannedStartTime, tasks[i].PlannedEndTime);
        }
        return map;
    }

    /// <summary>
    /// **整体恢复为基线对象**（含 Setup/优先级/虚拟/Stage 批量/MES 释放号等全部字段）。
    /// <para>v1.31 K06-2：不得「克隆当前对象再改时间」——那样会把新 Setup 留在原地，
    /// 且字段漏抄会让回滚后的状态不等于进入事务前的合法状态。</para>
    /// </summary>
    private static void RestoreTasks(List<FinalTaskDraft> tasks, IReadOnlyList<FinalTaskDraft> baseline)
    {
        var common = Math.Min(tasks.Count, baseline.Count);
        for (var i = 0; i < common; i++) tasks[i] = baseline[i];
        if (tasks.Count > common) tasks.RemoveRange(common, tasks.Count - common);
    }

    /// <summary>克隆并改时间（保留全部字段）。</summary>
    private static FinalTaskDraft CloneWithTimes(
        FinalTaskDraft t, DateTime start, DateTime end,
        decimal? setupMinutes = null, string? setupSource = null)
        => new()
        {
            FinalDraftId = t.FinalDraftId,
            SourceDraftId = t.SourceDraftId,
            MaterialId = t.MaterialId,
            FactoryId = t.FactoryId,
            StageCode = t.StageCode,
            OperationCode = t.OperationCode,
            // 全字段照抄（缺一个就是静默丢身份/丢状态）；只有时间与 Setup 由参数覆盖。
            OperationSeq = t.OperationSeq,
            TaskType = t.TaskType,
            IsCriticalPath = t.IsCriticalPath,
            ResourceId = t.ResourceId,
            ResourceCode = t.ResourceCode,
            RouteCode = t.RouteCode,
            PathId = t.PathId,
            Quantity = t.Quantity,
            PlannedProcessQty = t.PlannedProcessQty,
            UOM = t.UOM,
            PlannedStartTime = start,
            PlannedEndTime = end,
            SetupTime = setupMinutes ?? t.SetupTime,
            EffectiveProcessMinutes = t.EffectiveProcessMinutes,
            Duration = t.Duration,
            SetupSource = setupSource ?? t.SetupSource,
            Priority = t.Priority,
            IsVirtual = t.IsVirtual,
            ExecutionBatchDraftKey = t.ExecutionBatchDraftKey,
            ContinuationKey = t.ContinuationKey,
            StageExecutionBatchDraftKey = t.StageExecutionBatchDraftKey,
            StageExecutionBatchQty = t.StageExecutionBatchQty,
            ExistingMESPlanReleaseId = t.ExistingMESPlanReleaseId,
            ExecutionLockId = t.ExecutionLockId
        };
}
