using LPS.APS.Core.Dto;

namespace LPS.APS.Application.Services;

/// <summary>
/// 「生产需求净量 = 已排净量 + 未排净量」这条**恒等式**的纯内存计算核。
///
/// 【为什么要独立成一个类】
///   该恒等式的原始实现**内联**在 `PeggingOrchestrator.PersistDomainAndPeggingInTransactionAsync`
///   的事务体里（B8 未排净量 ＋ B10 Run 级三量对账）。内联 ⇒ **无法被测试** ⇒ 键域取错也没人发现。
///   2026-10-13 P3「未排净量闭合验证」正是为此：把计算搬成纯函数，恒等式与它的**四种失效模式**
///   由单测逐条钉住（`QuantityReconciliationTests`）。纯函数不做 IO、不依赖库、不调求解器。
///
/// 【键域（本类存在的全部理由）—— 三个 key 只有两个是同一命名空间】
///   · `LogicalProductionDemand.LogicalDemandKey` = `{PlanVersionId}_{AllocationSequence}`
///     （见 `BuildLogicalProductionDemand`；分片再带 `/WO:{MESWorkOrderNo}`、`/FREE` 后缀）。
///   · `UnscheduledTaskResult.DraftId` = **同一个** `LogicalDemandKey`（1号位 原样回传）。
///   · `SupplyAllocation.DemandKey` = `ORDER_{OrderId}_{MaterialCode}_{Seq}` —— **业务需求键，
///     与上者不同名空间**（`ExtractOrderIdFromDemandKey` 能从它解出订单号，LogicalDemandKey 不能）。
///   ⇒ 任何「按 DemandKey 建索引、按 LogicalDemandKey 查表」的写法都**恒不命中**。
///   ⇒ 份额归集键 = **`AllocationTaskShare.AllocationSequence` → `LogicalProductionDemand.LogicalDemandKey`**。
///     ⚠ **不能用 `FinalTaskDraft.SourceDraftId` 当归属键**：合批/共享批时它只是**锚点/代表需求**，
///       一个 Task 可承载多个（不同 seq 的）需求份额；按锚点归集会把非锚点需求的 `S` 记成 0。
///       2026-12-03 实测：PV999692 的 **1,171 条** `RECONCILIATION_REMAINDER` 全部由此产生
///       （1,171/1,171 的 ATS 同 seq 均有份额，ΣU 47,318 = Σ份额 47,318）。
///       仅当**同一 seq 对应多条 LPD**（`/FREE`、`/WO:` 分片）时，才把 `SourceDraftId` 当作
///       "该 Task 所属分片"的候选之一参与消歧，且仍须唯一命中。
///
/// 【恒等式成立的两个前提，以及各自失守时的可观测信号】
///   ①并集完整（不丢需求）→ `MissingDemandKeys`（既无份额、又未报未排程）
///   ②交集为空（不重复）→ `OverlapDetected`（既排了又报未排程）
///   另有两条**原设计覆盖不到**的失效模式，本类补上：
///   ③**部分已排却未报未排程** → `UnderScheduledDemandKeys`。它会让 Δ≠0，但**不在** ①的名单里
///     （它确实产生了份额）⇒ 旧口径会出现「Δ 报警但清单为空」的哑火。
///   ④份额归到不在需求集内的键 → `UnmatchedScheduledKeys`（1号位 回传了 voucher 里没有的需求键）。
/// </summary>
public static class QuantityReconciliation
{
    /// <summary>
    /// 份额归集的产物。各计数 &gt; 0 均须显性告警，不得静默：
    /// `UnmappedShareCount`＝seq 与旧路径都归不到任何需求；`IsolatedShareCount`＝任务未落库/被隔离；
    /// `SeqNotFoundShareCount`＝seq 不在 LPD 集、退回旧路径命中；`AmbiguousShareCount`＝同 seq 多 LPD 消歧失败。
    /// </summary>
    public sealed record ScheduledAggregation(
        IReadOnlyDictionary<string, decimal> ScheduledQtyByDemandKey,
        int UnmappedShareCount,
        int IsolatedShareCount = 0,
        int SeqNotFoundShareCount = 0,
        int AmbiguousShareCount = 0,
        IReadOnlyList<string>? AmbiguousShareSamples = null);

    /// <summary>
    /// Run 级三量对账结果（对应 B10 写入 `ObjectType='DOMAIN'` 的那一行）。
    ///
    /// 【`UnscheduledQtyTotal` 与 `UnreportedRemainderQty` 必须分开看】
    ///   · `UnscheduledQtyTotal` = **1号位 报上来的** `UnscheduledTasks` 逐条的 `max(Q−S,0)` 之和。
    ///     它只覆盖「1号位 主动报未排程」的集合，**不等于本 Run 的全部未排净量**。
    ///   · `UnreportedRemainderQty` = **未报未排程**的需求的 `max(Q−S,0)` 之和
    ///     （即 `MissingDemandKeys` ＋ `UnderScheduledDemandKeys` 两族对应的量）。
    ///   · 两者相加才是「全部未排净量」：`UnscheduledQtyTotal + UnreportedRemainderQty`
    ///     ＝ `DemandNetQtyTotal − ScheduledQtyTotal`（在无越域份额时严格成立）。
    ///   ⇒ 只拿 `UnscheduledQtyTotal` 当「未排量」会把 ③ 两族（凭空蒸发／部分已排未报）**漏记**，
    ///     这正是 2026-10-19 复核发现的 DOMAIN 行口径问题。
    /// </summary>
    public sealed record RunLevelReconciliation(
        decimal DemandNetQtyTotal,
        decimal ScheduledQtyTotal,
        decimal UnscheduledQtyTotal,
        decimal UnreportedRemainderQty,
        decimal DeltaQty,
        int DemandCount,
        int ScheduledDemandCount,
        int UnscheduledDemandCount,
        IReadOnlyList<string> MissingDemandKeys,
        IReadOnlyList<string> UnderScheduledDemandKeys,
        IReadOnlyList<string> UnmatchedScheduledKeys);

    /// <summary>
    /// 单个需求的未排净量：`max(需求净量 − 已排份额, 0)`，并给出重叠标记。
    /// `OverlapDetected=true` ⇒ 该需求**部分已排**却仍被 1号位 列为未排程，「整单记账」假定被打破。
    ///
    /// 【判据为何是 `已排 &gt; 0 且 剩余 &gt; 0` 而不是只看「已排 &gt; 0」】
    ///   重叠的语义前提是「**还欠量**却同时出现在两侧」。若 `已排 ≥ 需求净量`，该需求**已排满**
    ///   （剩余被截为 0），此时它出现在 `UnscheduledTasks` 里属「1号位 报了一条 U=0 的未排程」，
    ///   是上游回执口径问题，**不是重叠**。旧判据 `scheduled &gt; 0` 会把这类 U=0 行打成重叠，
    ///   再叠加落库侧 `Severity='ERROR'` ⇒ 「已排满」被读成「异常」。
    /// </summary>
    public static (decimal UnscheduledQty, bool OverlapDetected) PerDemandRemaining(
        decimal netOutputQty, decimal scheduledShareQty)
    {
        var remaining = netOutputQty - scheduledShareQty;
        if (remaining < 0m) remaining = 0m;
        return (remaining, scheduledShareQty > 0m && remaining > 0m);
    }

    /// <summary>
    /// 把求解器回传的份额按 **LogicalDemandKey** 聚合。
    ///
    /// <para><b>归集键 = `AllocationTaskShare.AllocationSequence` → `LogicalProductionDemand.LogicalDemandKey`。</b>
    /// **不用** `FinalTaskDraft.SourceDraftId`：合批/共享批时它只是**锚点**，一个 Task 可承载多个
    /// （不同 seq 的）需求份额；按锚点归集会让非锚点需求 `S=0`（2026-12-03 实测 1,171 条由此产生）。</para>
    ///
    /// <para><b>消歧顺序（同 seq 多 LPD 时）</b>：①`SourceDraftId` 命中候选（该 Task 所属分片）
    /// → ②物料唯一 → ③`ComponentQty == NetOutputQty` 唯一 → 否则计 `AmbiguousShareCount` 并留痕，
    /// **不取首条、不猜**（1号位 2026-12-03 回执 §2.3）。</para>
    ///
    /// <para><b>其它边界</b>：任务不在 `finalTasks`（被隔离/未落库）⇒ 计 `IsolatedShareCount`，不计份额；
    /// seq 不在 LPD 集 ⇒ 退回旧路径且仅在键属本 PV 需求集时计入，并计 `SeqNotFoundShareCount`；
    /// 组件量为 0 ⇒ 直接跳过。</para>
    /// </summary>
    public static ScheduledAggregation AggregateScheduledByDemandKey(
        IReadOnlyList<LogicalProductionDemand> demands,
        IReadOnlyList<FinalTaskDraft> finalTasks,
        IReadOnlyList<AllocationTaskShare> shares)
    {
        var taskByDraftId = new Dictionary<string, FinalTaskDraft>(StringComparer.Ordinal);
        var draftIdToDemandKey = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in finalTasks)
        {
            if (string.IsNullOrEmpty(f.FinalDraftId)) continue;
            taskByDraftId[f.FinalDraftId] = f;
            if (!string.IsNullOrEmpty(f.SourceDraftId))
                draftIdToDemandKey[f.FinalDraftId] = f.SourceDraftId;
        }

        var demandKeys = new HashSet<string>(
            demands.Where(d => !string.IsNullOrEmpty(d.LogicalDemandKey))
                   .Select(d => d.LogicalDemandKey),
            StringComparer.Ordinal);

        // seq → 该 seq 下的 LPD 候选（同键去重，保留首条的物料/净量）
        var seqToDemands = demands
            .Where(d => !string.IsNullOrEmpty(d.LogicalDemandKey))
            .GroupBy(d => d.AllocationSequence)
            .ToDictionary(
                g => g.Key,
                g => g.GroupBy(d => d.LogicalDemandKey, StringComparer.Ordinal)
                      .Select(x =>
                      {
                          var d = x.First();
                          return (Key: x.Key, d.MaterialId, d.NetOutputQty);
                      })
                      .ToList());

        var byDemandKey = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var unmapped = 0;
        var isolated = 0;
        var seqNotFound = 0;
        var ambiguous = 0;
        var samples = new List<string>(4);

        void Add(string key, decimal qty)
        {
            byDemandKey.TryGetValue(key, out var acc);
            byDemandKey[key] = acc + qty;
        }

        foreach (var share in shares)
        {
            if (share.ComponentQty == 0m) continue;

            if (!taskByDraftId.TryGetValue(share.FinalDraftId, out var task))
            {
                isolated++;   // 任务未落库/被隔离：份额不构成已排
                continue;
            }

            if (seqToDemands.TryGetValue(share.AllocationSequence, out var candidates) && candidates.Count > 0)
            {
                if (candidates.Count == 1)
                {
                    Add(candidates[0].Key, share.ComponentQty);
                    continue;
                }

                // 同 seq 多 LPD（分片）：先看该 Task 的 SourceDraftId 是否就是其中一片
                if (!string.IsNullOrEmpty(task.SourceDraftId)
                    && candidates.Any(c => string.Equals(c.Key, task.SourceDraftId, StringComparison.Ordinal)))
                {
                    Add(task.SourceDraftId, share.ComponentQty);
                    continue;
                }

                var sameMaterial = candidates.Where(c => c.MaterialId == task.MaterialId).ToList();
                if (sameMaterial.Count == 1)
                {
                    Add(sameMaterial[0].Key, share.ComponentQty);
                    continue;
                }

                var pool = sameMaterial.Count > 1 ? sameMaterial : candidates;
                var exactQty = pool.Where(c => c.NetOutputQty == share.ComponentQty).ToList();
                if (exactQty.Count == 1)
                {
                    Add(exactQty[0].Key, share.ComponentQty);
                    continue;
                }

                ambiguous++;
                if (samples.Count < 4)
                    samples.Add($"seq={share.AllocationSequence} qty={share.ComponentQty} 候选=" +
                                string.Join("/", candidates.Select(c => c.Key)));
                continue;
            }

            // seq 不在 LPD 集：退回旧路径，但只认本 PV 需求集内的键
            if (draftIdToDemandKey.TryGetValue(share.FinalDraftId, out var fallbackKey)
                && demandKeys.Contains(fallbackKey))
            {
                seqNotFound++;
                Add(fallbackKey, share.ComponentQty);
                continue;
            }

            unmapped++;
        }

        return new ScheduledAggregation(byDemandKey, unmapped, isolated, seqNotFound, ambiguous, samples);
    }

    /// <summary>
    /// Run 级三量对账：`Δ = 需求净量Σ − (已排净量Σ + 未排净量Σ)`。
    /// **Δ 的作用是「报警」不是「未排量」**：它按 1号位 报上来的未排程集合算 U，故 Δ≠0 恰说明
    /// 有需求没被报到；其中「未报未排程」的那部分量由 `UnreportedRemainderQty` 显性给出。
    /// 读「本 Run 到底还有多少没排」必须用 `UnscheduledQtyTotal + UnreportedRemainderQty`。
    /// Δ≠0 或任一清单非空 ⇒ 恒等式未闭合（调用方据此置 `Severity='ERROR'`）。**本函数不抛、不阻断**
    /// （PM 2026-09-11 硬口径：记账差异不得反过来阻断落库）。
    /// </summary>
    public static RunLevelReconciliation Reconcile(
        IReadOnlyList<LogicalProductionDemand> demands,
        IReadOnlyDictionary<string, decimal> scheduledQtyByDemandKey,
        IReadOnlyList<UnscheduledTaskResult> unscheduledTasks)
    {
        var demandNetQtyTotal = 0m;
        var netByDemandKey = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var d in demands)
        {
            if (string.IsNullOrEmpty(d.LogicalDemandKey)) continue;
            // 同键重复出现不得重复计入总量 ⇒ 只记首条。**总量必须与去重后的字典同源**，
            // 否则 Δ 会因重复键凭空多出来（本实现的第一版即栽在这：总量循环里累加、字典里去重）。
            if (netByDemandKey.ContainsKey(d.LogicalDemandKey)) continue;
            netByDemandKey[d.LogicalDemandKey] = d.NetOutputQty;
            demandNetQtyTotal += d.NetOutputQty;
        }

        var unscheduledKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var u in unscheduledTasks) unscheduledKeys.Add(u.DraftId);

        var missing = new List<string>();
        var underScheduled = new List<string>();
        var unreportedRemainderQty = 0m;

        foreach (var kv in netByDemandKey)
        {
            var key = kv.Key;
            scheduledQtyByDemandKey.TryGetValue(key, out var scheduled);
            if (unscheduledKeys.Contains(key)) continue;   // 已报未排程 ⇒ 由 ②/未排净量 管辖

            // 未报未排程的需求：其剩余量**不进** `UnscheduledQtyTotal`（那只统计 1号位 报上来的集合），
            // 但必须单独计量 —— 否则 Run 级「未排量」会整族漏掉 Missing/UnderScheduled 两类需求。
            unreportedRemainderQty += PerDemandRemaining(kv.Value, scheduled).UnscheduledQty;

            if (scheduled <= 0m)
            {
                missing.Add(key);              // ③之一：既无份额、又未报未排程
            }
            else if (scheduled < kv.Value)
            {
                underScheduled.Add(key);       // ③之二：有份额但不足，且未报未排程（旧口径的哑火点）
            }
        }

        var scheduledQtyTotal = 0m;
        foreach (var v in scheduledQtyByDemandKey.Values) scheduledQtyTotal += v;

        var unscheduledQtyTotal = 0m;
        foreach (var u in unscheduledTasks)
        {
            netByDemandKey.TryGetValue(u.DraftId, out var net);
            scheduledQtyByDemandKey.TryGetValue(u.DraftId, out var scheduled);
            var (rest, _) = PerDemandRemaining(net, scheduled);
            unscheduledQtyTotal += rest;
        }

        var unmatched = new List<string>();
        foreach (var key in scheduledQtyByDemandKey.Keys)
        {
            if (!netByDemandKey.ContainsKey(key)) unmatched.Add(key);
        }

        return new RunLevelReconciliation(
            DemandNetQtyTotal: demandNetQtyTotal,
            ScheduledQtyTotal: scheduledQtyTotal,
            UnscheduledQtyTotal: unscheduledQtyTotal,
            UnreportedRemainderQty: unreportedRemainderQty,
            DeltaQty: demandNetQtyTotal - (scheduledQtyTotal + unscheduledQtyTotal),
            DemandCount: netByDemandKey.Count,
            ScheduledDemandCount: scheduledQtyByDemandKey.Count,
            UnscheduledDemandCount: unscheduledKeys.Count,
            MissingDemandKeys: missing,
            UnderScheduledDemandKeys: underScheduled,
            UnmatchedScheduledKeys: unmatched);
    }
}
