using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;

namespace LPS.APS.Scheduling.Solvers;

/// <summary>
/// **K06 跨父释放候选事务原型**（0号位 v2.22 §3.1）。
///
/// <para><b>批准边界（逐字）</b>：「允许把影响闭包识别、稀疏候选写集、完整合法性及四层比较
/// 接入隔离原型/内存实验，不需反复请示」；「**当前不批准通用跨父释放的生产接线或默认启用**」。
/// 本类因此**不接任何生产入口**，只由单测驱动。</para>
///
/// <para><b>本原型覆盖的写集</b>（如实声明，不多算）：</para>
/// <list type="number">
///   <item>`SharedSupplyCommittedByEdge` / `SharedSupplyConsumedQty` / `SharedSupplyConsumedBySource` /
///         `SharedSupplyCommittedByParentSource` —— 四本账**稀疏快照 + 按值恢复**；</item>
///   <item>影响闭包识别：共享子件、同子件上的其它父件、被释放父是否可移动（锁定/锚点）；</item>
///   <item>候选合法性事实：按**逐父 + 逐来源余额**算每个相关父件的可用量与该边最早齐套时点
///         （与 P5 同一实现 `SharedSupplyLedger.AvailableAfterOthers`，不另写公式）。</item>
/// </list>
///
/// <para><b>本原型**不覆盖**的写集</b>（如实声明，避免被读成已实现；这些须在生产接线前逐项接入）：</para>
/// <list type="bullet">
///   <item>Task 时间/资源占用/邻接 Setup 的实际重排 —— 复用 `BatchChangeTransaction` 的找槽与传播，
///         本类只做「账 + 合法性」，**不搬时间**；</item>
///   <item>PI/Stage 自由量、ATS/连续身份、索引与诊断重建 —— 分别在 Pegging 侧与 Phase5 侧，本类不触碰；</item>
///   <item>四层目标的**实际比较器** —— 本类只输出候选事实（各父的可用量/最早齐套时点），
///         比较必须走既有 `CompareBatchPlans`/`SelectBestRoutingCandidate`，不在这里另造评分。</item>
/// </list>
///
/// <para><b>不变量</b>：`commit: false` 或抛异常 ⇒ 四本账**逐值回到基线**；
/// 只有 `commit: true` 且合法性通过才保留。**不强制 A 胜** —— 本类不做胜负判定。</para>
/// </summary>
internal static class K06CrossParentReleasePrototype
{
    /// <summary>
    /// 影响闭包（v2.22 §3.1-1；v2.23 §3.2 补全：**递归下游**与**物理批共享成员**）。
    /// </summary>
    /// <param name="TransitiveConsumerKeys">
    /// 从共享子件出发、沿「谁消费它」递归展开的全部需求（含直接消费者，不含被释放父件自身）。
    /// 释放会改变这些需求的可用量与开工时点，候选事务必须把它们一并纳入写集。
    /// </param>
    /// <param name="SharedBatchMemberCount">
    /// 被释放父件的 Task 中，其 `ExecutionBatchDraftKey` **同时被其它需求使用**的条数（物理批共享成员）。
    /// 大于 0 ⇒ 该批不是本父件私有，移动/撤销会牵动别的需求。
    /// </param>
    internal sealed record ImpactClosure(
        string ReleasedParentKey,
        IReadOnlyList<string> SharedChildKeys,
        IReadOnlyList<string> OtherParentKeys,
        bool ReleasedParentMovable,
        string MovabilityReason,
        IReadOnlyList<string> TransitiveConsumerKeys,
        int SharedBatchMemberCount);

    /// <summary>
    /// **一条必要边**在候选中的事实（不做胜负判定，交给既有四层比较器）。
    ///
    /// <para>0号位 v2.23 §3.2：旧版把同一父件**多个不同物料**的必要量用 `max(RequiredQty)` /
    /// `min(AvailableQty)` 合成一条 —— 不同物料的件数不可比较，那个「最保守」既不成立，也会掩盖
    /// 「某一必要边根本齐不了」；单边 `readyAt=null` 时还用 `??` 拿另一边的日期顶替。
    /// 现在**逐边一条事实**，任一边为 <c>null</c> 即该父件不齐套，不做跨物料合并。</para>
    /// </summary>
    internal sealed record ParentShareFact(
        string ParentKey,
        string ChildKey,
        decimal RequiredQty,
        decimal AvailableQty,
        DateTime? EarliestReadyAt);

    /// <summary>
    /// 候选结果（0号位 v2.23 §3.2：「可评价」与「硬合法 / 可提交」必须分开）。
    ///
    /// <para><see cref="Evaluable"/>：事实算得出来（闭包、四账、各边余额都有），可用于四层比较；
    /// <see cref="Committable"/>：**能与真实 Task 落定放进同一事务**。本原型不搬 Task、不做 PI/Stage/ATS/索引，
    /// 所以恒为 <c>false</c>；<see cref="Committed"/> 也恒为 <c>false</c> ——
    /// **禁止只提交四账**形成「账上已承接、却没有任务」的幽灵承接。</para>
    /// </summary>
    internal sealed record CandidateOutcome(
        bool LegalityPassed,
        string RefusalReason,
        ImpactClosure Closure,
        IReadOnlyDictionary<string, decimal> ReleasedByChild,
        IReadOnlyList<ParentShareFact> Shares,
        bool Committed,
        bool Evaluable = true,
        bool Committable = false);

    /// <summary>
    /// 构建影响闭包：被释放父的共享子件、同子件上的其它父件、以及被释放父是否**可移动**。
    ///
    /// <para>不可移动判据（任一命中即拒绝，不猜）：<br/>
    /// ① 锁定事实（`ConstraintContext.LockedTasks` 含该需求的 DraftId）；<br/>
    /// ② 锚点/执行约束（`PhaseFourLocalRepair.IdentifyImmovableTasks` 命中该需求的 Task）。</para>
    /// </summary>
    internal static ImpactClosure BuildClosure(
        DomainSolveRequest request,
        ConstraintContext constraints,
        List<FinalTaskDraft> tasks,
        string releasedParentKey)
    {
        var children = constraints.CrossMaterialEdges
            .Where(kv => string.Equals(kv.Key.Parent, releasedParentKey, StringComparison.Ordinal))
            .Select(kv => kv.Key.Child)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var others = constraints.CrossMaterialEdges
            .Where(kv => children.Contains(kv.Key.Child, StringComparer.Ordinal)
                         && !string.Equals(kv.Key.Parent, releasedParentKey, StringComparison.Ordinal))
            .Select(kv => kv.Key.Parent)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var anchors = PhaseFourLocalRepair.IdentifyImmovableTasks(request, tasks);
        var hasLock = constraints.LockedTasks.Keys.Any(k =>
            string.Equals(k.DraftId, releasedParentKey, StringComparison.Ordinal));

        var hasAnchorTask = tasks.Any(t =>
            string.Equals(t.SourceDraftId, releasedParentKey, StringComparison.Ordinal)
            && anchors.Contains(t.FinalDraftId));

        var movable = !hasLock && !hasAnchorTask;
        var reason = hasLock ? "LOCKED" : hasAnchorTask ? "ANCHORED" : "MOVABLE";

        // ── v2.23 §3.2 补全 ①：**递归下游**（谁消费它，逐层展开）──
        //   旧实现只到「同子件上的其它父件」一层；释放会顺着 BOM 继续影响更上层需求的开工时点。
        //   BFS 起点 = 共享子件；边方向 = 子件 → 消费者（`CrossMaterialEdges[(Parent, Child)]` 的反向）。
        var transitive = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { releasedParentKey };
        var queue = new Queue<string>(children);
        var childSeen = new HashSet<string>(StringComparer.Ordinal);
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            if (!childSeen.Add(node)) continue;

            foreach (var kv in constraints.CrossMaterialEdges)
            {
                if (!string.Equals(kv.Key.Child, node, StringComparison.Ordinal)) continue;
                var consumer = kv.Key.Parent;
                if (!seen.Add(consumer)) continue;      // 已计过（含被释放父件）⇒ 不重复
                transitive.Add(consumer);
                queue.Enqueue(consumer);                // 继续向上展开
            }
        }

        // ── v2.23 §3.2 补全 ②：**物理批共享成员** ──
        //   同一 `ExecutionBatchDraftKey` 被其它需求的任务占用 ⇒ 该批不是本父件私有。
        var myBatchKeys = new HashSet<string>(
            tasks.Where(t => t is not null
                             && string.Equals(t.SourceDraftId, releasedParentKey, StringComparison.Ordinal)
                             && !string.IsNullOrEmpty(t.ExecutionBatchDraftKey))
                 .Select(t => t.ExecutionBatchDraftKey!),
            StringComparer.Ordinal);
        var sharedBatchMembers = myBatchKeys.Count == 0
            ? 0
            : tasks.Count(t => t is not null
                               && !string.IsNullOrEmpty(t.ExecutionBatchDraftKey)
                               && myBatchKeys.Contains(t.ExecutionBatchDraftKey!)
                               && !string.Equals(t.SourceDraftId, releasedParentKey, StringComparison.Ordinal));

        return new ImpactClosure(
            releasedParentKey, children, others, movable, reason, transitive, sharedBatchMembers);
    }

    /// <summary>
    /// 跑一次跨父释放候选。
    /// </summary>
    /// <param name="receivingParentKey">
    /// 候选打算接收释放份额的父件（§3.1-3 的 A）。候选会**真的**把它的必要量占用到账上，
    /// 这样被释放父件的「剩余可用量」才是分配后的真实结果（供给 60、A 取 40 ⇒ B 余 20），
    /// 而不是「谁都还没取」的毛可用量。传 <c>null</c> ⇒ 只算毛可用量，不做接收占用。
    /// </param>
    /// <param name="commit">
    /// <c>true</c> 且合法性通过 ⇒ 保留账上状态（调用方已按四层目标判定候选胜出）；
    /// <c>false</c> ⇒ 无论如何都恢复基线，只返回事实（用于「先评价、后决定」）。
    /// </param>
    internal static CandidateOutcome TryRun(
        DomainSolveRequest request,
        ConstraintContext constraints,
        List<FinalTaskDraft> tasks,
        string releasedParentKey,
        bool commit,
        string? receivingParentKey = null)
    {
        var closure = BuildClosure(request, constraints, tasks, releasedParentKey);
        if (!closure.ReleasedParentMovable)
        {
            return new CandidateOutcome(false, "PARENT_NOT_MOVABLE:" + closure.MovabilityReason,
                closure, new Dictionary<string, decimal>(), Array.Empty<ParentShareFact>(), false);
        }

        if (closure.SharedChildKeys.Count == 0)
        {
            return new CandidateOutcome(false, "NO_SHARED_CHILD",
                closure, new Dictionary<string, decimal>(), Array.Empty<ParentShareFact>(), false);
        }

        var snapshot = LedgerSnapshot.Capture(constraints, closure.SharedChildKeys);

        try
        {
            if (!SharedSupplyLedger.TryReleaseCommittedParent(
                    request, constraints, releasedParentKey, tasks, out var released, out var releaseFailure))
            {
                snapshot.Restore(constraints);
                return new CandidateOutcome(false, "RELEASE_FAILED:" + releaseFailure,
                    closure, new Dictionary<string, decimal>(), Array.Empty<ParentShareFact>(), false);
            }

            // ②' 接收父件**真的**占走它需要的份额 —— 只有这样，被释放父件的「剩余」才是
            //    §3.1-3 说的分配后结果（供给 60、A 取 40 ⇒ B 余 20），而不是谁都没取的毛量。
            if (receivingParentKey is { Length: > 0 }
                && !string.Equals(receivingParentKey, releasedParentKey, StringComparison.Ordinal))
            {
                TryAllocateRequiredForParent(request, constraints, tasks, receivingParentKey, closure.SharedChildKeys);
            }

            var facts = new List<ParentShareFact>();
            foreach (var parent in new[] { releasedParentKey }.Concat(closure.OtherParentKeys))
            {
                foreach (var child in closure.SharedChildKeys)
                {
                    if (!constraints.CrossMaterialEdges.TryGetValue((parent, child), out var edges) || edges.Count != 1)
                        continue;

                    var edge = edges[0];
                    if (edge.RequiredQty <= 0m) continue;

                    // 2026-12-09：与判定路径同源（传 constraints），否则原型的时间线缺
                //   「必要 Stage 无工序 ⇒ 前段产出 + 适用 LT」那批事件，与生产口径不一致。
                var timeline = SharedSupplyLedger.BuildTimelineForDemand(request, tasks, child, constraints);
                    var allParents = constraints.CrossMaterialEdges
                        .Where(kv => string.Equals(kv.Key.Child, child, StringComparison.Ordinal))
                        .Select(kv => kv.Key.Parent)
                        .Distinct(StringComparer.Ordinal)
                        .ToList();

                    var available = SharedSupplyLedger.AvailableAfterOthers(
                        constraints, child, parent, timeline, allParents);
                    var availableQty = available.Sum(e => e.Qty);
                    var readyAt = SharedSupplyLedger.EarliestReach(available, edge.RequiredQty);

                    // 逐边一条事实：不同物料件数不可比，绝不合并；某边 readyAt=null 由调用方判为「不齐套」。
                    facts.Add(new ParentShareFact(parent, child, edge.RequiredQty, availableQty, readyAt));
                }
            }

            // 0号位 v2.23 §3.2：**没有 Task 落定配对就没有可提交事务**。
            //   本原型不搬时间/不建任务 ⇒ 任何 commit 请求都只能是「评价」，绝不写字四账，
            //   否则产生「账上已承接、任务不存在」的幽灵承接。
            if (!commit)
            {
                snapshot.Restore(constraints);
                return new CandidateOutcome(true, string.Empty, closure, released, facts, false);
            }

            snapshot.Restore(constraints);
            return new CandidateOutcome(
                false,
                "COMMIT_REQUIRES_TASK_PAIRING",
                closure,
                released,
                facts,
                Committed: false,
                Evaluable: true,
                Committable: false);
        }
        catch
        {
            // 异常也必须回到基线：不留半成品候选。
            snapshot.Restore(constraints);
            throw;
        }
    }

    /// <summary>
    /// 让 <paramref name="parentKey"/> **按自己在该子件上的必要量**占用可用供给（候选内写入，非生产提交）。
    /// 只占用「扣掉其它父件后」的可用量；凑不够就占用实际能凑到的部分，不虚增。
    /// </summary>
    private static void TryAllocateRequiredForParent(
        DomainSolveRequest request,
        ConstraintContext constraints,
        List<FinalTaskDraft> tasks,
        string parentKey,
        IReadOnlyList<string> childKeys)
    {
        foreach (var child in childKeys)
        {
            if (!constraints.CrossMaterialEdges.TryGetValue((parentKey, child), out var edges) || edges.Count != 1)
                continue;
            var required = edges[0].RequiredQty;
            if (required <= 0m) continue;

            var timeline = SharedSupplyLedger.BuildTimelineForDemand(request, tasks, child);
            var allParents = constraints.CrossMaterialEdges
                .Where(kv => string.Equals(kv.Key.Child, child, StringComparison.Ordinal))
                .Select(kv => kv.Key.Parent)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var available = SharedSupplyLedger.AvailableAfterOthers(constraints, child, parentKey, timeline, allParents);

            // 0号位 v2.23 §3.2：接收父**已有本父提交**时按剩余必要量占用，不得把全量再加一遍（重复计数）。
            var alreadyCommitted = constraints.SharedSupplyCommittedByEdge
                .GetValueOrDefault((parentKey, child));
            var remaining = Math.Max(0m, required - alreadyCommitted);
            foreach (var supply in available)
            {
                if (remaining <= 0m) break;

                var take = supply.Qty < remaining ? supply.Qty : remaining;
                remaining -= take;

                constraints.SharedSupplyConsumedBySource[(child, supply.SourceId)] =
                    constraints.SharedSupplyConsumedBySource.GetValueOrDefault((child, supply.SourceId)) + take;
                constraints.SharedSupplyCommittedByParentSource[(parentKey, child, supply.SourceId)] =
                    constraints.SharedSupplyCommittedByParentSource.GetValueOrDefault((parentKey, child, supply.SourceId)) + take;
            }

            var allocated = required - remaining;
            if (allocated <= 0m) continue;

            constraints.SharedSupplyConsumedQty[child] =
                constraints.SharedSupplyConsumedQty.GetValueOrDefault(child) + allocated;
            constraints.SharedSupplyCommittedByEdge[(parentKey, child)] =
                constraints.SharedSupplyCommittedByEdge.GetValueOrDefault((parentKey, child)) + allocated;
        }
    }

    /// <summary>
    /// **四本账的稀疏快照**：只保存本次候选涉及子件的键，避免每候选复制整个账本。
    /// 恢复按值逐键写回（**不 `Clear()` 整表** —— 其它需求已合法提交的账不得被抹掉）。
    /// </summary>
    internal sealed class LedgerSnapshot
    {
        private readonly Dictionary<(string Parent, string Child), decimal> _committedEdge = new();
        private readonly Dictionary<string, decimal> _consumedQty = new();
        private readonly Dictionary<(string Child, string Source), decimal> _consumedBySource = new();
        private readonly Dictionary<(string Parent, string Child, string Source), decimal> _parentSource = new();
        private readonly HashSet<string> _children;

        private LedgerSnapshot(HashSet<string> children) => _children = children;

        internal static LedgerSnapshot Capture(ConstraintContext constraints, IReadOnlyList<string> children)
        {
            var set = new HashSet<string>(children, StringComparer.Ordinal);
            var snap = new LedgerSnapshot(set);

            foreach (var kv in constraints.SharedSupplyCommittedByEdge)
                if (set.Contains(kv.Key.Child)) snap._committedEdge[kv.Key] = kv.Value;

            foreach (var kv in constraints.SharedSupplyConsumedQty)
                if (set.Contains(kv.Key)) snap._consumedQty[kv.Key] = kv.Value;

            foreach (var kv in constraints.SharedSupplyConsumedBySource)
                if (set.Contains(kv.Key.ChildKey)) snap._consumedBySource[kv.Key] = kv.Value;

            foreach (var kv in constraints.SharedSupplyCommittedByParentSource)
                if (set.Contains(kv.Key.Child)) snap._parentSource[kv.Key] = kv.Value;

            return snap;
        }

        /// <summary>按值恢复：先清空本子件相关键，再写回快照里的值。</summary>
        internal void Restore(ConstraintContext constraints)
        {
            foreach (var key in constraints.SharedSupplyCommittedByEdge.Keys
                         .Where(k => _children.Contains(k.Child)).ToList())
                constraints.SharedSupplyCommittedByEdge.Remove(key);
            foreach (var kv in _committedEdge) constraints.SharedSupplyCommittedByEdge[kv.Key] = kv.Value;

            foreach (var key in constraints.SharedSupplyConsumedQty.Keys.Where(_children.Contains).ToList())
                constraints.SharedSupplyConsumedQty.Remove(key);
            foreach (var kv in _consumedQty) constraints.SharedSupplyConsumedQty[kv.Key] = kv.Value;

            foreach (var key in constraints.SharedSupplyConsumedBySource.Keys
                         .Where(k => _children.Contains(k.ChildKey)).ToList())
                constraints.SharedSupplyConsumedBySource.Remove(key);
            foreach (var kv in _consumedBySource) constraints.SharedSupplyConsumedBySource[kv.Key] = kv.Value;

            foreach (var key in constraints.SharedSupplyCommittedByParentSource.Keys
                         .Where(k => _children.Contains(k.Child)).ToList())
                constraints.SharedSupplyCommittedByParentSource.Remove(key);
            foreach (var kv in _parentSource) constraints.SharedSupplyCommittedByParentSource[kv.Key] = kv.Value;
        }
    }
}
