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
/// <para><b>Task 时间的实际重排</b>（0号位 v1.47 §3 第三项）：给出 <see cref="BatchMovePlan"/> 时，
/// 本类**真的**把指定物理批整体挪位 —— 找槽、WORK 日历、资源占用、**两侧 Setup**、传播与整体校验
/// 全部复用 `BatchChangeTransaction.TryApply`，**不另写一套**；搬批与四账**同一事务**，
/// 任一步失败 ⇒ 两者一起回到基线。不给移动计划 ⇒ 仍拒绝提交（`COMMIT_REQUIRES_TASK_PAIRING`）。</para>
///
/// <para><b>本原型**不覆盖**的写集</b>（如实声明，避免被读成已实现；这些须在生产接线前逐项接入）：</para>
/// <list type="bullet">
///   <item>PI/Stage 自由量、ATS/连续身份、索引与诊断重建 —— 分别在 Pegging 侧与 Phase5 侧，本类不触碰；</item>
///   <item>四层目标的**实际比较器** —— 本类只输出候选事实（各父的可用量/最早齐套时点），
///         比较必须走既有 `CompareBatchPlans`/`SelectBestRoutingCandidate`，不在这里另造评分；</item>
///   <item>批的**拆合**（只支持整批移动）—— 拆分/合并涉及份额重算与身份派生，不在本原型内。</item>
/// </list>
///
/// <para><b>不变量</b>：`commit: false` 或抛异常 ⇒ 四本账**逐值回到基线**；
/// 只有 `commit: true` 且合法性通过才保留。**不强制 A 胜** —— 本类不做胜负判定。</para>
/// </summary>
internal static class K06CrossParentReleasePrototype
{
    /// <summary>
    /// 闭包 BFS 的**访问节点上限**（0号位 v1.47 §3「递归祖先/真实父边闭包：去重、停止预算、防振荡」）。
    /// 打满即停并在 <see cref="ImpactClosure.ClosureTruncated"/> 如实标记，不谎称闭包完整。
    /// </summary>
    private const int MaxClosureNodes = 8192;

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
        int SharedBatchMemberCount,
        // 0号位 v1.47 §3「递归祖先/真实父边闭包」要求：**去重、停止预算、防振荡**。
        //   预算打满 ⇒ 闭包可能不完整，本字段如实标记，调用方不得把截断的闭包当完整证据。
        bool ClosureTruncated = false,
        // ── 0号位 v1.47 §3 第二项「物理共享批成员与**身份**」──
        //   原文：「保留 Stage/ExecutionBatch/Allocation/ATS/A-B连续身份，锁定或外Domain阻挡一律不侵入」。
        //   旧版只有 `SharedBatchMemberCount` 一个数，看不出**是谁**占了同一物理批；
        //   这里给出占用方的需求键与批键，供后续「搬批」时逐身份保留/阻断。
        IReadOnlyList<string>? SharedBatchDemandKeys = null,
        IReadOnlyList<string>? SharedBatchKeys = null);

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
    /// 一次**真实物理移动**的计划（0号位 v1.47 §3 第三项）。
    ///
    /// <para><paramref name="SeedBatchKey"/> 是**真实物理批键**（`ExecutionBatchDraftKey`），
    /// 不是 per-Stage 派生键 —— 移动以批为单位，同批成员整体挪、不拆散。</para>
    /// <para><paramref name="NewStart"/> 是移动后**该批允许的最早开工**；实际落位仍由既有合法找槽
    /// （WORK 日历 + 资源占用 + 两侧 Setup）决定，**不硬塞**成这个时刻。</para>
    /// </summary>
    internal sealed record BatchMovePlan(string SeedBatchKey, DateTime NewStart);

    /// <summary>
    /// 一条 Task 在本次候选中的实际移动事实（搬前 / 搬后），用于诊断与回滚核对。
    /// </summary>
    internal sealed record TaskMoveFact(
        string FinalDraftId,
        DateTime OldStart,
        DateTime OldEnd,
        DateTime NewStart,
        DateTime NewEnd,
        decimal OldSetup,
        decimal NewSetup);

    /// <summary>
    /// 候选结果（0号位 v2.23 §3.2：「可评价」与「硬合法 / 可提交」必须分开）。
    ///
    /// <para><see cref="Evaluable"/>：事实算得出来（闭包、四账、各边余额都有），可用于四层比较；
    /// <see cref="Committable"/>：**能与真实 Task 落定放进同一事务**。只有在给出
    /// <see cref="BatchMovePlan"/> 且搬批整体合法时才是 <c>true</c>；不给移动计划就恒为
    /// <c>false</c> —— **禁止只提交四账**形成「账上已承接、却没有任务」的幽灵承接。</para>
    /// </summary>
    internal sealed record CandidateOutcome(
        bool LegalityPassed,
        string RefusalReason,
        ImpactClosure Closure,
        IReadOnlyDictionary<string, decimal> ReleasedByChild,
        IReadOnlyList<ParentShareFact> Shares,
        bool Committed,
        bool Evaluable = true,
        bool Committable = false,
        // 0号位 v1.47 §3 第三项：真实搬了哪些 Task（空 = 没有物理移动）。
        IReadOnlyList<TaskMoveFact>? TaskMoves = null,
        // ── 0号位 v1.47 §3 第四项 / 第五项（隔离原型内可核部分）──
        //   身份保持：移动后 A/B/ExecutionBatch/Stage 批/连续/MES 发布/执行锁身份逐字段不得变。
        bool IdentityPreserved = true,
        //   PI/Stage 自由量：`OK` / `UNKNOWN`（上游没给该 × Stage 行，**不当充足**，只如实标注）。
        string PiStageFreeStatus = "UNKNOWN",
        //   U 及诊断：本次候选**凑不齐**的父件（任一条必要边 `EarliestReadyAt is null`）。
        IReadOnlyList<string>? UnsatisfiedParentKeys = null);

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
        // ── 0号位 v1.47 §3「索引」──
        //   改前：BFS 每弹出一个节点都 `foreach (constraints.CrossMaterialEdges)` 全表扫一遍
        //     ⇒ O(节点 × 边)。真实域边表可达上万条、闭包节点上千 ⇒ 千万级无谓比较。
        //   改后：一次建「子件 → 消费者列表」索引，闭包内按节点 O(1) 取邻居 ⇒ O(边 + 节点)。
        //   ⚠ 只改变**遍历方式**，不改变可达集合；`seen`/`childSeen` 去重语义逐字不变。
        var childToParents = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var kv in constraints.CrossMaterialEdges)
        {
            if (!childToParents.TryGetValue(kv.Key.Child, out var consumers))
                childToParents[kv.Key.Child] = consumers = new List<string>();
            consumers.Add(kv.Key.Parent);
        }
        // 0号位 v1.47 §3：**停止预算**。BFS 本身靠 `seen`/`childSeen` 去重、天然防环（防振荡），
        //   但真实 DAG 若被错误输入连成超长链仍可能耗尽内存/时间 ⇒ 设硬上限，
        //   打满即停并**标记截断**（不谎称闭包完整）。
        var closureTruncated = false;
        var visited = 0;
        while (queue.Count > 0)
        {
            if (++visited > MaxClosureNodes)
            {
                closureTruncated = true;
                break;
            }

            var node = queue.Dequeue();
            if (!childSeen.Add(node)) continue;

            if (!childToParents.TryGetValue(node, out var nodeConsumers)) continue;
            foreach (var consumer in nodeConsumers)
            {
                if (!seen.Add(consumer)) continue;      // 已计过（含被释放父件）⇒ 不重复
                transitive.Add(consumer);
                // 「**变化重新入队**」即此：每发现一个新的受影响消费者就入队、由其继续向上展开，
                //   直到队列空（= 闭包收敛）。配合 `seen` 去重 ⇒ 既不会重复处理、也不会成环。
                queue.Enqueue(consumer);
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

        // 0号位 v1.47 §3 第二项：**保留身份**（谁、哪一批），不只是计数。
        var sharedBatchDemandKeys = new List<string>();
        var sharedBatchKeys = new List<string>();
        if (myBatchKeys.Count > 0)
        {
            foreach (var t in tasks)
            {
                if (t is null) continue;
                if (string.IsNullOrEmpty(t.ExecutionBatchDraftKey)) continue;
                if (!myBatchKeys.Contains(t.ExecutionBatchDraftKey!)) continue;
                if (string.Equals(t.SourceDraftId, releasedParentKey, StringComparison.Ordinal)) continue;

                if (!sharedBatchDemandKeys.Contains(t.SourceDraftId, StringComparer.Ordinal))
                    sharedBatchDemandKeys.Add(t.SourceDraftId);
                if (!sharedBatchKeys.Contains(t.ExecutionBatchDraftKey!, StringComparer.Ordinal))
                    sharedBatchKeys.Add(t.ExecutionBatchDraftKey!);
            }
        }

        // ── 0号位 v1.47 §3 第二项：「**锁定或外 Domain 阻挡一律不侵入**」 ──
        //   判定口径：占用同一物理批的需求键，若**不在本 request 的需求集内** ⇒ 它属于
        //   别的 Domain/Run（本号位拿不到它的份额、锁定与四账）⇒ 一律不可侵入。
        //   只按「请求里有没有这个需求」判，不猜它属于哪个域（域身份归 2号位）。
        if (movable && sharedBatchDemandKeys.Count > 0)
        {
            var localDemandKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var d in request.LogicalProductionDemands)
            {
                if (d?.LogicalDemandKey is string k) localDemandKeys.Add(k);
            }

            foreach (var key in sharedBatchDemandKeys)
            {
                if (localDemandKeys.Contains(key)) continue;
                movable = false;
                reason = "FOREIGN_DOMAIN_BATCH";
                break;
            }
        }

        return new ImpactClosure(
            releasedParentKey, children, others, movable, reason, transitive, sharedBatchMembers,
            closureTruncated, sharedBatchDemandKeys, sharedBatchKeys);
    }

    /// <summary>
    /// **仅供测试**：搬批后注入一次 Task 改写（默认 null ⇒ 零影响）。
    /// 用途：验证「身份被改坏 ⇒ `IDENTITY_LOST` 拒绝 + 整体回滚」的反例。
    /// </summary>
    internal static Func<FinalTaskDraft, FinalTaskDraft>? TaskMutationForTest;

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
        string? receivingParentKey = null,
        IReadOnlyList<BatchMovePlan>? movePlan = null,
        // ── 0号位 v1.47 §3 第三项「拆合」与 `:3191`「B 合法拆 20」──
        //   给出 ⇒ **按量部分释放**（只撤指定量，其余留在原父名下）；不给 ⇒ 整父释放（既有行为）。
        IReadOnlyDictionary<string, decimal>? releaseQtyByChild = null,
        // ── 真实数量拆分（0号位 v1.47 `:3191`「B 合法拆 20 … 合法 U20」）──
        //   给出 ⇒ 被释放父件的**保留量**；其 Task 由 40 缩到 20（工时按冻结 P0-02 口径逐份重算），
        //   其余 20 由 `releaseQtyByChild` 让出。**只有两者同时给出且自洽才允许提交。**
        IReadOnlyDictionary<string, decimal>? keepQtyByParent = null)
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
        // 0号位 v1.47 §3 第三项：搬批必须**原子**。`FinalTaskDraft` 全字段 init-only ⇒ 整体恢复对象引用即可
        //   逐值回到基线（含 Setup/身份/批键，不会留半改状态）。
        var taskBaseline = tasks.ToList();
        var taskMoves = new List<TaskMoveFact>();

        try
        {
            // ── ① 真实物理移动（先于账）──
            //   为什么先搬：释放路径的 timeline 由 `tasks` 重建（`BuildTimelineForDemand`），
            //   必须先看到新位置，否则「释放后可取多少」是按旧排程算的假事实。
            //   评价模式（commit:false）同样要搬 —— 否则报出的可行性是「不搬也成立」的假象；
            //   但返回前会逐值还原（见下方分支）。
            if (movePlan is { Count: > 0 })
            {
                if (!TryApplyMoves(request, constraints, tasks, movePlan, out var moveFailure))
                {
                    RestoreTasks(tasks, taskBaseline);
                    snapshot.Restore(constraints);
                    return new CandidateOutcome(false, "TASK_MOVE_FAILED:" + moveFailure,
                        closure, new Dictionary<string, decimal>(), Array.Empty<ParentShareFact>(), false);
                }

                // 2026-12-09（v1.53 §3.2「A/B 与 ATS/身份」）：**仅供测试**的注入点。
                //   构造「搬批后身份被改坏」的形态，验证 `IDENTITY_LOST` 必须拒绝且整体回滚。
                //   默认 null ⇒ 正常路径零影响（本类为隔离原型，无生产接线）。
                if (TaskMutationForTest is { } mutate)
                {
                    for (var i = 0; i < tasks.Count; i++)
                    {
                        tasks[i] = mutate(tasks[i]);
                    }
                }

                taskMoves = CollectTaskMoves(taskBaseline, tasks);
            }

            var isPartialRelease = releaseQtyByChild is { Count: > 0 };
            var releasedOk = isPartialRelease
                ? SharedSupplyLedger.TryReleaseCommittedParentPartial(
                    request, constraints, releasedParentKey, tasks, releaseQtyByChild!,
                    out var releasedPartial, out var releaseFailurePartial)
                : SharedSupplyLedger.TryReleaseCommittedParent(
                    request, constraints, releasedParentKey, tasks,
                    out releasedPartial, out releaseFailurePartial);

            var released = releasedPartial;
            var releaseFailure = releaseFailurePartial;

            if (!releasedOk)
            {
                RestoreTasks(tasks, taskBaseline);
                snapshot.Restore(constraints);
                return new CandidateOutcome(false, "RELEASE_FAILED:" + releaseFailure,
                    closure, new Dictionary<string, decimal>(), Array.Empty<ParentShareFact>(), false);
            }

            // ── 0号位 v1.47 `:3191`：**真实数量拆分**（B 40 → 保留 20、让出 20，B 记 U20）──
            //   工时按冻结 P0-02 口径逐份重算：`StandardDuration × 份量 ÷ CapacityFactor`；
            //   同一工序同一资源下 StandardDuration/CapacityFactor 相同 ⇒ 等价于
            //   「原有效加工分钟 × 份量 ÷ 原量」，**不得均分**（P0-02 原话）。
            var shrinkApplied = false;
            if (keepQtyByParent is { Count: > 0 }
                && keepQtyByParent.TryGetValue(releasedParentKey, out var keptQty))
            {
                if (!TryShrinkToKeptQty(tasks, releasedParentKey, keptQty, out var shrinkFailure))
                {
                    RestoreTasks(tasks, taskBaseline);
                    snapshot.Restore(constraints);
                    return new CandidateOutcome(false, "QUANTITY_SPLIT_FAILED:" + shrinkFailure,
                        closure, new Dictionary<string, decimal>(), Array.Empty<ParentShareFact>(), false);
                }

                shrinkApplied = true;
                taskMoves = CollectTaskMoves(taskBaseline, tasks);
            }

            // ── 0号位 v1.47 `:3191`「重新排两父及真实祖先/共享占用」——**下游份额守恒** ──
            //   被释放父件缩量后，它作为**供给方**能交出的量不得少于已承诺给下游的量。
            //   本原型不替下游重新排程；一旦「承诺 > 产出」，必须整次拒绝，
            //   否则下游拿着账上的量却拿不到货（账实不符，且是静默的）。
            if (shrinkApplied)
            {
                var produced = tasks
                    .Where(t => t is not null
                                && string.Equals(t.SourceDraftId, releasedParentKey, StringComparison.Ordinal))
                    .Sum(t => t.Quantity);
                var committedOut = constraints.SharedSupplyConsumedQty.GetValueOrDefault(releasedParentKey);

                if (committedOut > produced + 0.0001m)
                {
                    RestoreTasks(tasks, taskBaseline);
                    snapshot.Restore(constraints);
                    return new CandidateOutcome(
                        false,
                        $"DOWNSTREAM_QUANTITY_BREACH:{releasedParentKey}"
                        + $"(committed={committedOut:G29}/produced={produced:G29})",
                        closure, new Dictionary<string, decimal>(), Array.Empty<ParentShareFact>(), false);
                }
            }

            // 0号位 v1.47 §3 第四项：**A/B 与 ATS/身份**是事务必须维护的内容。
            //   批键、Stage 批键、连续身份、MES 发布、执行锁、物料/Stage/工序一律不许变；
            //   数量只在「本候选显式声明保留量、走了真实数量拆分」时允许变（`shrinkApplied`）。
            if (!ValidateIdentityPreserved(
                    taskBaseline, tasks, out var identityFailure,
                    allowQuantityChange: shrinkApplied))
            {
                RestoreTasks(tasks, taskBaseline);
                snapshot.Restore(constraints);
                return new CandidateOutcome(false, "IDENTITY_LOST:" + identityFailure,
                    closure, new Dictionary<string, decimal>(), Array.Empty<ParentShareFact>(), false,
                    IdentityPreserved: false);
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

            // ── 0号位 v1.47 §3 第四项：PI/Stage 自由量 ──
            //   裁决 F-02 红线：**不得以 PI Remaining 冒充 Stage 自由量**；上游没人给该 (PI × Stage) 行时
            //   **不得默认充足**（也不得默认 0），只如实标 `UNKNOWN`。
            //   本候选不改数量，此闸门只防「把超合法量的批搬进看起来合法的事务」。
            var piStageStatus = EvaluatePiStageFree(request, releasedParentKey, tasks, out var piStageDetail);
            if (piStageStatus == PiStageFreeExceeded)
            {
                RestoreTasks(tasks, taskBaseline);
                snapshot.Restore(constraints);
                return new CandidateOutcome(false, "PI_STAGE_FREE_EXCEEDED:" + piStageDetail,
                    closure, new Dictionary<string, decimal>(), Array.Empty<ParentShareFact>(), false,
                    PiStageFreeStatus: piStageStatus);
            }

            // ── 0号位 v1.47 §3 第五项：**U 及诊断** —— 本次候选凑不齐的父件（任一条必要边齐套时点为 null）。
            var unsatisfiedParents = facts
                .Where(f => f.EarliestReadyAt is null)
                .Select(f => f.ParentKey)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            // ── 0号位 v1.47 §3 第三项「拆合」：**部分释放只能评价、不能提交** ──
            //   账上撤了 20，物理上被释放父件仍产 40、仍吃 40 ⇒ 账实不符。
            //   真实拆分要连带重算工时、Stage 批量与下游份额（生产数量链），本原型拿不到 ⇒ 明确拒绝提交，
            //   对应 `:3191`「若 B 不可拆则按真实未排 40/剩余 20，**不强拆**」。
            if (isPartialRelease && !shrinkApplied && commit)
            {
                RestoreTasks(tasks, taskBaseline);
                snapshot.Restore(constraints);
                return new CandidateOutcome(
                    false,
                    "PARTIAL_RELEASE_REQUIRES_QUANTITY_SPLIT",
                    closure,
                    released,
                    facts,
                    Committed: false,
                    Evaluable: true,
                    Committable: false,
                    PiStageFreeStatus: piStageStatus,
                    UnsatisfiedParentKeys: unsatisfiedParents);
            }

            // 评价模式：账与任务都**逐值回到基线**，只把事实（含搬后的时点）带出去。
            if (!commit)
            {
                RestoreTasks(tasks, taskBaseline);
                snapshot.Restore(constraints);
                return new CandidateOutcome(true, string.Empty, closure, released, facts, false,
                    TaskMoves: taskMoves,
                    PiStageFreeStatus: piStageStatus,
                    UnsatisfiedParentKeys: unsatisfiedParents);
            }

            // 0号位 v2.23 §3.2：**没有 Task 落定配对就没有可提交事务**。
            //   不搬时间/不建任务就提交四账 ⇒ 「账上已承接、任务不存在」的幽灵承接。
            // 物理配对有两种：搬批（改时间）或真实数量拆分（改量，已在 `tasks` 上落地）。
            // 两样都没有 ⇒ 只有四账在动 ⇒ 幽灵承接，拒绝。
            if (movePlan is not { Count: > 0 } && !shrinkApplied)
            {
                RestoreTasks(tasks, taskBaseline);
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

            // 0号位 v1.47 §3 第三项：搬批 + 四账**同一事务**保留。
            //   走到这里说明：找槽合法（WORK 日历 + 资源占用 + 两侧 Setup）、
            //   整体校验通过（资源互斥 / 不可移动身份 / 跨物料 floor）、释放与接收都成功。
            return new CandidateOutcome(
                true,
                string.Empty,
                closure,
                released,
                facts,
                Committed: true,
                Evaluable: true,
                Committable: true,
                TaskMoves: taskMoves,
                PiStageFreeStatus: piStageStatus,
                UnsatisfiedParentKeys: unsatisfiedParents);
        }
        catch
        {
            // 异常也必须回到基线：不留半成品候选（账与任务一起回）。
            RestoreTasks(tasks, taskBaseline);
            snapshot.Restore(constraints);
            throw;
        }
    }

    /// <summary>PI/Stage 自由量判定结果（本原型是三态，**没有「默认充足」这一档**）。</summary>
    internal const string PiStageFreeExceeded = "EXCEEDED";

    /// <summary>
    /// **身份逐字段保持校验**（0号位 v1.47 §3 第四项「A/B 与 ATS/身份」）。
    ///
    /// <para>搬批只允许改时间与两侧 Setup。下面这些字段是**身份**，改一个就等于「把这批搬成另一批」：</para>
    /// <list type="bullet">
    ///   <item>`FinalDraftId`（任务主键）、`ExecutionBatchDraftKey`（真实物理批）、
    ///         `StageExecutionBatchDraftKey`（Stage 派生批）；</item>
    ///   <item>`ContinuationKey`（A/B 连续份额身份）、`ExistingMESPlanReleaseId`（既有 MES 发布身份）、
    ///         `ExecutionLockId`（执行锁）；</item>
    ///   <item>`MaterialId` / `StageCode` / `OperationCode` / `OperationSeq` / `Quantity`（工艺与数量身份）。</item>
    /// </list>
    /// </summary>
    private static bool ValidateIdentityPreserved(
        IReadOnlyList<FinalTaskDraft> before,
        List<FinalTaskDraft> after,
        out string failure,
        bool allowQuantityChange = false)
    {
        failure = string.Empty;
        var common = Math.Min(before.Count, after.Count);
        for (var i = 0; i < common; i++)
        {
            var a = before[i];
            var b = after[i];

            if (!string.Equals(a.FinalDraftId, b.FinalDraftId, StringComparison.Ordinal))
            {
                failure = $"Task 主键从 `{a.FinalDraftId}` 变成 `{b.FinalDraftId}`";
                return false;
            }

            if (!string.Equals(a.ExecutionBatchDraftKey, b.ExecutionBatchDraftKey, StringComparison.Ordinal)
                || !string.Equals(a.StageExecutionBatchDraftKey, b.StageExecutionBatchDraftKey, StringComparison.Ordinal)
                || !string.Equals(a.ContinuationKey, b.ContinuationKey, StringComparison.Ordinal))
            {
                failure = $"Task `{a.FinalDraftId}` 的批键/Stage 批键/连续身份被改动";
                return false;
            }

            if (!Equals(a.ExistingMESPlanReleaseId, b.ExistingMESPlanReleaseId)
                || !Equals(a.ExecutionLockId, b.ExecutionLockId))
            {
                failure = $"Task `{a.FinalDraftId}` 的 MES 发布/执行锁身份被改动";
                return false;
            }

            if (a.MaterialId != b.MaterialId
                || !string.Equals(a.StageCode, b.StageCode, StringComparison.Ordinal)
                || !string.Equals(a.OperationCode, b.OperationCode, StringComparison.Ordinal)
                || a.OperationSeq != b.OperationSeq
                // 数量只在「本候选显式声明了保留量、走真实数量拆分」时才允许变；
                //   其它任何路径（纯搬运）数量变一个数就是身份被破坏。
                || (!allowQuantityChange && a.Quantity != b.Quantity))
            {
                failure = $"Task `{a.FinalDraftId}` 的物料/Stage/工序/数量身份被改动";
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// **PI/Stage 自由量闸门**（0号位 v1.47 §3 第四项）。
    ///
    /// <para>裁决 F-02 红线：**不得以 PI Remaining 冒充 Stage 自由量**。三态：</para>
    /// <list type="bullet">
    ///   <item>`OK` —— 上游给了唯一一行，且本父自身批量未超「自由量 − 同 PI 同 Stage 已占」；</item>
    ///   <item>`UNKNOWN` —— 上游没给该 (PI × 物料 × Stage) 行，或撞键多行（**不静默取任一**）；
    ///         如实标注，**不当充足**，也**不默认 0**；</item>
    ///   <item>`EXCEEDED` —— 明确超量 ⇒ 拒绝整次候选。</item>
    /// </list>
    /// </summary>
    private static string EvaluatePiStageFree(
        DomainSolveRequest request,
        string parentKey,
        List<FinalTaskDraft> tasks,
        out string detail)
    {
        detail = string.Empty;

        var demand = request.LogicalProductionDemands?
            .FirstOrDefault(d => d is not null
                                 && string.Equals(d.LogicalDemandKey, parentKey, StringComparison.Ordinal));
        if (demand is null)
        {
            detail = $"需求 `{parentKey}` 不在本次请求的需求集内";
            return "UNKNOWN";
        }

        var piNo = demand.ProductionInstructionNo ?? string.Empty;
        var stage = demand.StartStageCode ?? string.Empty;
        if (piNo.Length == 0 || stage.Length == 0)
        {
            detail = $"需求 `{parentKey}` 缺 PI 号或 Stage（PI=`{piNo}`，Stage=`{stage}`）⇒ 无法键控";
            return "UNKNOWN";
        }

        var rows = (request.PiStageQuantityBaselines ?? new List<PiStageQuantityBaseline>())
            .Where(b => b is not null
                        && string.Equals(b.ProductionInstructionNo, piNo, StringComparison.Ordinal)
                        && b.MaterialId == demand.MaterialId
                        && string.Equals(b.StageCode, stage, StringComparison.Ordinal))
            .ToList();

        if (rows.Count == 0)
        {
            detail = $"上游未给 (PI `{piNo}` × 物料 {demand.MaterialId} × Stage `{stage}`) 的 Stage 自由量行";
            return "UNKNOWN";
        }

        if (rows.Count > 1)
        {
            detail = $"(PI `{piNo}` × 物料 {demand.MaterialId} × Stage `{stage}`) 有 {rows.Count} 行，撞键不可静默择一";
            return "UNKNOWN";
        }

        var free = rows[0].StageFreeEligibleQty - rows[0].AlreadyCommittedQty;
        var batchQty = tasks
            .Where(t => t is not null
                        && string.Equals(t.SourceDraftId, parentKey, StringComparison.Ordinal))
            .Sum(t => t.Quantity);

        if (batchQty > free)
        {
            detail = $"本父批量 {batchQty:G29} > Stage 自由量 {free:G29}"
                     + $"（自由 {rows[0].StageFreeEligibleQty:G29} − 同 PI 同 Stage 已占 {rows[0].AlreadyCommittedQty:G29}）";
            return PiStageFreeExceeded;
        }

        return "OK";
    }

    /// <summary>
    /// **真实数量拆分**：把 <paramref name="parentKey"/> 的 Task 数量缩到 <paramref name="keptQty"/>，
    /// 其余即让出量（对应 v1.47 `:3191`「B 合法拆 20 … 合法 U20」）。
    ///
    /// <para><b>工时口径（冻结，不另造）</b>：P0-02「5 拆 2 份 ⇒ 2+3，工时必须按各份自己的投入量算，
    /// **不得均分**」；实现式 `StandardDuration × 份量 ÷ CapacityFactor`
    /// （`PhaseFourLocalRepair.TrySplitOperation`）。同一工序同一资源下 `StandardDuration`/
    /// `CapacityFactor` 相同 ⇒ 等价于「原有效加工分钟 × 份量 ÷ 原量」。</para>
    ///
    /// <para><b>逐份分配</b>：沿用 P0-02 的「整除 + 余数」——各份按比例下取整，余数由**最后一份**吸收
    /// ⇒ 各份之和严格等于 <paramref name="keptQty"/>（不凭空增量、不留余差）。</para>
    /// </summary>
    private static bool TryShrinkToKeptQty(
        List<FinalTaskDraft> tasks,
        string parentKey,
        decimal keptQty,
        out string failure)
    {
        failure = string.Empty;

        var indices = new List<int>();
        for (var i = 0; i < tasks.Count; i++)
        {
            if (tasks[i] is not null
                && string.Equals(tasks[i].SourceDraftId, parentKey, StringComparison.Ordinal))
            {
                indices.Add(i);
            }
        }

        if (indices.Count == 0)
        {
            failure = "NO_TASKS:" + parentKey;
            return false;
        }

        var totalQty = indices.Sum(i => tasks[i].Quantity);
        if (totalQty <= 0m)
        {
            failure = "NON_POSITIVE_TOTAL:" + parentKey;
            return false;
        }

        if (keptQty <= 0m)
        {
            failure = $"KEPT_QTY_NOT_POSITIVE:{keptQty:G29}";
            return false;
        }

        if (keptQty >= totalQty - 0.0001m)
        {
            // 保留量不少于原量 ⇒ 本来就没让出量，不叫拆分。
            failure = $"KEPT_QTY_NOT_LESS_THAN_TOTAL({keptQty:G29}/{totalQty:G29})";
            return false;
        }

        var remaining = keptQty;
        for (var p = 0; p < indices.Count; p++)
        {
            var i = indices[p];
            var t = tasks[i];

            var isLast = p == indices.Count - 1;
            var pieceQty = isLast
                ? remaining
                : decimal.Floor(keptQty * t.Quantity / totalQty);

            if (pieceQty < 0m) pieceQty = 0m;
            if (pieceQty > remaining) pieceQty = remaining;
            remaining -= pieceQty;

            if (pieceQty <= 0m)
            {
                failure = $"PIECE_QTY_NOT_POSITIVE:{t.FinalDraftId}";
                return false;
            }

            var ratio = pieceQty / t.Quantity;
            var oldMinutes = t.EffectiveProcessMinutes
                             ?? (decimal)(t.PlannedEndTime - t.PlannedStartTime).TotalMinutes;
            var newEff = oldMinutes * ratio;
            var newProcQty = t.PlannedProcessQty * ratio;
            var newDuration = t.Duration.HasValue ? t.Duration.Value * ratio : (decimal?)null;
            var newStageBatchQty = t.StageExecutionBatchQty.HasValue
                ? t.StageExecutionBatchQty.Value * ratio
                : (decimal?)null;

            tasks[i] = CloneWithQuantity(t, pieceQty, newProcQty, newEff, newDuration, newStageBatchQty);
        }

        if (remaining > 0.0001m)
        {
            failure = $"KEPT_QTY_UNALLOCATED({remaining:G29})";
            return false;
        }

        return true;
    }

    /// <summary>
    /// 整只重建 Task，只换数量与由数量派生的量（其余字段逐字拷贝，26 个属性一个不漏）。
    /// ⚠ `FinalTaskDraft` 新增字段时必须同步本方法，否则该字段在拆分路径上被静默清零。
    /// </summary>
    private static FinalTaskDraft CloneWithQuantity(
        FinalTaskDraft t,
        decimal quantity,
        decimal plannedProcessQty,
        decimal effectiveProcessMinutes,
        decimal? duration,
        decimal? stageExecutionBatchQty)
        => new()
        {
            FinalDraftId = t.FinalDraftId,
            SourceDraftId = t.SourceDraftId,
            MaterialId = t.MaterialId,
            FactoryId = t.FactoryId,
            StageCode = t.StageCode,
            OperationCode = t.OperationCode,
            OperationSeq = t.OperationSeq,
            TaskType = t.TaskType,
            IsCriticalPath = t.IsCriticalPath,
            ResourceId = t.ResourceId,
            ResourceCode = t.ResourceCode,
            RouteCode = t.RouteCode,
            PathId = t.PathId,
            Quantity = quantity,
            PlannedProcessQty = plannedProcessQty,
            UOM = t.UOM,
            PlannedStartTime = t.PlannedStartTime,
            PlannedEndTime = t.PlannedEndTime,
            SetupTime = t.SetupTime,
            EffectiveProcessMinutes = effectiveProcessMinutes,
            Duration = duration,
            SetupSource = t.SetupSource,
            Priority = t.Priority,
            IsVirtual = t.IsVirtual,
            ExecutionBatchDraftKey = t.ExecutionBatchDraftKey,
            ContinuationKey = t.ContinuationKey,
            StageExecutionBatchDraftKey = t.StageExecutionBatchDraftKey,
            StageExecutionBatchQty = stageExecutionBatchQty,
            ExistingMESPlanReleaseId = t.ExistingMESPlanReleaseId,
            ExecutionLockId = t.ExecutionLockId
        };

    /// <summary>
    /// 按计划逐批调用既有事务原语 `BatchChangeTransaction.TryApply`（不另写找槽/校验）。
    /// 任一批失败 ⇒ 返回 false，由调用方**整体**还原（单批内部已自行回滚）。
    /// </summary>
    private static bool TryApplyMoves(
        DomainSolveRequest request,
        ConstraintContext constraints,
        List<FinalTaskDraft> tasks,
        IReadOnlyList<BatchMovePlan> plan,
        out string failure)
    {
        failure = string.Empty;
        foreach (var step in plan)
        {
            if (BatchChangeTransaction.TryApply(
                    tasks, request, constraints, step.SeedBatchKey, step.NewStart, out var refusal))
            {
                continue;
            }

            failure = refusal;
            return false;
        }

        return true;
    }

    /// <summary>对比基线与本轮结果，产出「实际移动了哪些 Task」的事实（未动的不列）。</summary>
    private static List<TaskMoveFact> CollectTaskMoves(
        IReadOnlyList<FinalTaskDraft> before,
        List<FinalTaskDraft> after)
    {
        var moves = new List<TaskMoveFact>();
        var common = Math.Min(before.Count, after.Count);
        for (var i = 0; i < common; i++)
        {
            var a = before[i];
            var b = after[i];
            if (a.PlannedStartTime == b.PlannedStartTime
                && a.PlannedEndTime == b.PlannedEndTime
                && a.SetupTime == b.SetupTime)
            {
                continue;
            }

            moves.Add(new TaskMoveFact(
                b.FinalDraftId,
                a.PlannedStartTime,
                a.PlannedEndTime,
                b.PlannedStartTime,
                b.PlannedEndTime,
                a.SetupTime,
                b.SetupTime));
        }

        return moves;
    }

    /// <summary>整体恢复为基线对象（含 Setup/身份/批键，逐字段等于进入事务前）。</summary>
    private static void RestoreTasks(List<FinalTaskDraft> tasks, IReadOnlyList<FinalTaskDraft> baseline)
    {
        var common = Math.Min(tasks.Count, baseline.Count);
        for (var i = 0; i < common; i++) tasks[i] = baseline[i];
        if (tasks.Count > common) tasks.RemoveRange(common, tasks.Count - common);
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
