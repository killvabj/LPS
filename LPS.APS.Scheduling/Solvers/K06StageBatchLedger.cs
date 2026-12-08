using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using LPS.APS.Core.Dto;
using LPS.APS.Shared.Models;

namespace LPS.APS.Scheduling.Solvers;

/// <summary>
/// 数量-时间事件的供给类型（0号位 v2.9 §3「TimeBasis 不是 SupplyType」）。
/// <para><b>判定来源</b>：`AllocationLineage.SupplyType`（真实供给身份）。</para>
/// <para>`TimeBasis`（WORK/ELAPSED、SH_LINKED 等）**只表计时单位/基准，不得用于识别 SH**——
/// 这是 r14632 的错误实现，已按本版纠正。</para>
/// </summary>
internal enum K06QuantityEventKind
{
    /// <summary>供给身份不可判（有分配行但 `SupplyType` 为空）⇒ 不猜，事件不进入确定可用。</summary>
    Unknown,

    /// <summary>普通 PI 产出：供给身份非 `INTER_FACTORY_ORDER`，或合法独立需求（无分配行）。</summary>
    NormalPi,

    /// <summary>SH 供给：`AllocationLineage.SupplyType == INTER_FACTORY_ORDER`（真实 SH 身份）。</summary>
    Sh
}

/// <summary>
/// 一条**无法生成数量-时间事件**的拒绝记录（0号位 v2.9 §3.2「无 ATS 不等于整 Task 量可供给」）。
/// <para>缺 ATS 且有分配行 ⇒ **不得**按 Task 整量发放，也不得静默丢弃：登记原因供上位核对。</para>
/// </summary>
internal sealed class K06QuantityEventRejection
{
    internal required string FinalDraftId { get; init; }
    internal required string DemandKey { get; init; }
    internal required string StageCode { get; init; }
    internal required string Reason { get; init; }
}

/// <summary>
/// **K06 P4 受控入口模式**（0号位 v2.9 §3「已授权接 P4 隔离主循环」）。
/// <para>`Off`＝默认，生产行为逐字不变；`Validate`＝只记诊断（不阻塞）；`Enforce`＝缺 ATS 的修复任务
/// **不进入最终结果**（其需求回落到未排，由 Phase5 按既有口径出原因）。</para>
/// </summary>
internal enum K06P4Mode
{
    Off,
    Validate,
    Enforce
}

/// <summary>P4 闸的结论：事件、拒绝、被拦下的需求键。</summary>
internal sealed class K06P4GateResult
{
    internal required IReadOnlyList<K06QuantityTimeEvent> Events { get; init; }
    internal required IReadOnlyList<K06QuantityEventRejection> Rejections { get; init; }
    internal required IReadOnlySet<string> BlockedDemandKeys { get; init; }
}

/// <summary>拒绝原因取值。</summary>
internal static class K06QuantityEventRejectReasons
{
    /// <summary>该需求有 AllocationLineage（应由 ATS 给份额），但该 Task 没有任何 AllocationTaskShare。</summary>
    internal const string AtsMissing = "K06_ATS_MISSING";

    /// <summary>分配行的 SupplyType 为空 ⇒ 供给身份未知，不按普通 PI 发放。</summary>
    internal const string SupplyIdentityUnknown = "K06_SUPPLY_IDENTITY_UNKNOWN";

    /// <summary>
    /// 份额自身的 `AllocationSequence` 反查不到唯一真实分配行（为 0、缺行或同序号多义）
    /// ⇒ **不得**回落到 Task 锚点需求/DemandKey 顶替，也不得填 0（v1.31 K06-4）。
    /// </summary>
    internal const string ShareIdentityUnknown = "K06_SHARE_IDENTITY_UNKNOWN";

    /// <summary>SH 供给身份已确认但缺真实 `SupplyKey` ⇒ 无法证明整单，fail-closed。</summary>
    internal const string ShKeyMissing = "K06_SH_KEY_MISSING";

    /// <summary>
    /// 事件归属的需求键**不是本 Run 的真实 LPD 键**（无 `LogicalDemandKey` 证据）
    /// ⇒ 不得按 Task 整量/份额静默发放（v2.13 §5.2：没有 `AllocationLineage` 不等于合法独立 Demand）。
    /// </summary>
    internal const string DemandIdentityUnknown = "K06_DEMAND_IDENTITY_UNKNOWN";
}

/// <summary>
/// 一条**数量-时间事件**：某需求在某 Stage、某时点有 <see cref="Qty"/> 可用。
///
/// <para>与时间事件分开：时间只是「何时」，数量才是「多少」。K06 的传播必须以两者同时成立为依据。</para>
/// </summary>
internal sealed class K06QuantityTimeEvent
{
    internal required string DemandKey { get; init; }
    internal required string StageCode { get; init; }
    internal required DateTime At { get; init; }
    internal required decimal Qty { get; init; }
    internal required K06QuantityEventKind Kind { get; init; }
    internal required string FinalDraftId { get; init; }

    /// <summary>份额所属 AllocationSequence；无份额（按 Task 整量）时为 null。</summary>
    internal long? AllocationSequence { get; init; }

    /// <summary>
    /// 真实供给身份键（`AllocationLineage.SupplyKey`）。SH 整单合并按它归组；
    /// 无分配行/空键时为 null（不参与 SH 合并）。
    /// </summary>
    internal string? SupplyKey { get; init; }
}

/// <summary>
/// **版本化写集**：一次提交实际改了哪些下标、改前/改后各是什么。
/// <para>版本号由 <see cref="K06BatchLedger"/> 单调递增；调用方必须带「读到的版本」提交，
/// 不匹配即拒绝（乐观并发，不覆盖他人改动）。</para>
/// </summary>
internal sealed class K06WriteSet
{
    internal required int Version { get; init; }
    internal required IReadOnlyDictionary<int, (DateTime Start, DateTime End)> Before { get; init; }
    internal required IReadOnlyDictionary<int, (DateTime Start, DateTime End)> After { get; init; }

    internal IEnumerable<int> ChangedIndices
        => Before.Keys.Where(i => After.TryGetValue(i, out var a) && a != Before[i]);

    // ── 2026-12-02（v2.9 §3.4 全状态写集）──
    /// <summary>改前全状态摘要（任务 + 数量时间事件 + 占用）。</summary>
    internal string BeforeDigest { get; init; } = string.Empty;

    /// <summary>改后全状态摘要。</summary>
    internal string AfterDigest { get; init; } = string.Empty;

    /// <summary>本次真正变动的任务身份（不是下标）。</summary>
    internal IReadOnlyList<string> ChangedTaskIds { get; init; } = Array.Empty<string>();

    /// <summary>新增的数量时间事件键。</summary>
    internal IReadOnlyList<string> AddedEventKeys { get; init; } = Array.Empty<string>();

    /// <summary>消失的数量时间事件键。</summary>
    internal IReadOnlyList<string> RemovedEventKeys { get; init; } = Array.Empty<string>();
}

/// <summary>
/// **K06 全状态快照**（0号位 v2.9 §3.4）：任务、数量时间事件、按资源占用（含 Setup 前置）。
/// <para>`Digest` 对三者做规范化排序后哈希，用于「提交前/后」与「增量 vs 重建」比对。</para>
/// </summary>
internal sealed class K06StateSnapshot
{
    internal required IReadOnlyDictionary<string, (DateTime Start, DateTime End, int? ResourceId, decimal Qty, decimal SetupMinutes)>
        Tasks { get; init; }

    internal required IReadOnlyList<K06QuantityTimeEvent> Events { get; init; }

    /// <summary>资源 → 占用窗（含 Setup 前置），按开始升序。</summary>
    internal required IReadOnlyDictionary<int, IReadOnlyList<(DateTime Start, DateTime End)>> Occupancy { get; init; }

    internal required string Digest { get; init; }
}

/// <summary>
/// **K06 Stage 物理批账本（隔离原型，v2.8 §4）**。
///
/// <para>本类只做四件事，均**不接入生产主循环**：</para>
/// <list type="number">
///   <item><see cref="BuildStageBatchMembers"/>：以 **Stage 物理批键**（`StageExecutionBatchDraftKey`，
///         缺失时回落 `ExecutionBatchDraftKey`）建批成员索引 —— 不按 `SourceDraftId`/物料折叠；</item>
///   <item><see cref="BuildQuantityTimeEvents"/>：把 Task + 份额展开成**数量-时间事件**，
///         并按供给片时间语义区分普通 PI / SH；</item>
///   <item><see cref="TryApply"/>：带**版本号**的乐观提交，版本不符即拒绝（不改一处）；</item>
///   <item>提交成功后记录 <see cref="K06WriteSet"/>（改前/改后/版本），失败或异常 ⇒ **整体回滚**。</item>
/// </list>
///
/// <para><b>本原型仍不做</b>：不做 Stage 可用事件的跨批合并、不做份额账的重分配、
/// 不修改未排判定与数量；`8` 轮传播上限只作**技术停止**（不是业务不可行证明）。</para>
/// </summary>
internal sealed class K06BatchLedger
{
    /// <summary>乐观并发版本号（每次成功提交 +1）。</summary>
    internal int Version { get; private set; }

    /// <summary>最近一次成功提交的写集；未提交过为 null。</summary>
    internal K06WriteSet? LastWriteSet { get; private set; }

    /// <summary>最近一次失败原因（成功时为 null），供诊断。</summary>
    internal string? LastRefusal { get; private set; }

    /// <summary>
    /// 建 **Stage 物理批成员索引**：`StageExecutionBatchDraftKey`（缺失时回落 `ExecutionBatchDraftKey`）
    /// → 该批全部 Task 下标。
    /// </summary>
    internal static Dictionary<string, List<int>> BuildStageBatchMembers(IReadOnlyList<FinalTaskDraft> tasks)
    {
        var map = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < tasks.Count; i++)
        {
            var key = StageBatchKeyOf(tasks[i]);
            if (string.IsNullOrEmpty(key)) continue;
            if (!map.TryGetValue(key, out var list)) map[key] = list = new List<int>();
            list.Add(i);
        }
        return map;
    }

    /// <summary>Stage 物理批键：优先 `StageExecutionBatchDraftKey`，缺失才回落 `ExecutionBatchDraftKey`。</summary>
    internal static string? StageBatchKeyOf(FinalTaskDraft task)
    {
        if (!string.IsNullOrEmpty(task.StageExecutionBatchDraftKey)) return task.StageExecutionBatchDraftKey;
        return string.IsNullOrEmpty(task.ExecutionBatchDraftKey) ? null : task.ExecutionBatchDraftKey;
    }

    /// <summary>
    /// **LPD 索引：`LogicalDemandKey` → 需求对象**（v2.15 §3「两种键必须区别核对」）。
    ///
    /// <para><b>键域事实</b>（现行 SVN）：`PeggingOrchestrator.cs:20375` 构造
    /// `LPD.LogicalDemandKey = "{PlanVersionId}_{AllocationSequence}"`；
    /// `:21417` 构造 `AllocationLineage.DemandKey = 原始需求键`（如 `999633_2324`）。
    /// **两者不同域**，直接等值比较恒不命中 ⇒ 必须以 LPD 为桥
    /// （`DemandKey` + `AllocationSequence` ↔ `LogicalDemandKey`）。</para>
    /// </summary>
    internal static Dictionary<string, LogicalProductionDemand> BuildLpdByLogicalKey(DomainSolveRequest? request)
    {
        var map = new Dictionary<string, LogicalProductionDemand>(StringComparer.Ordinal);
        foreach (var demand in request?.LogicalProductionDemands ?? Array.Empty<LogicalProductionDemand>())
        {
            if (demand is null || string.IsNullOrEmpty(demand.LogicalDemandKey)) continue;
            map.TryAdd(demand.LogicalDemandKey, demand);   // 重复键不覆盖：首条为准，歧义另判
        }
        return map;
    }

    /// <summary>**LPD 索引：`AllocationSequence` → 该序号的 LPD 列表**（多个 = 歧义，调用方 fail-closed）。</summary>
    internal static Dictionary<long, List<LogicalProductionDemand>> BuildLpdByAllocationSequence(DomainSolveRequest? request)
    {
        var map = new Dictionary<long, List<LogicalProductionDemand>>();
        foreach (var demand in request?.LogicalProductionDemands ?? Array.Empty<LogicalProductionDemand>())
        {
            if (demand is null || demand.AllocationSequence <= 0) continue;
            if (!map.TryGetValue(demand.AllocationSequence, out var list))
            {
                map[demand.AllocationSequence] = list = new List<LogicalProductionDemand>();
            }
            list.Add(demand);
        }
        return map;
    }

    /// <summary>
    /// 把一条**分配行**解析成其唯一归属 LPD。解析不到 / 多义 ⇒ <c>null</c>（调用方 fail-closed）。
    ///
    /// <para><b>只用身份，不用数量</b>：优先「序号 → LPD 且原始 `DemandKey` 一致」；
    /// 兼容「上游把 `lineage.DemandKey` 直接填成 LPD 键」的旧装配，
    /// 但要求该 LPD 的序号与分配行一致。**不按 Quantity 相等反推**（v1.31 K06-4 已禁止）。</para>
    /// </summary>
    internal static LogicalProductionDemand? ResolveLineageOwner(
        AllocationLineage? row,
        IReadOnlyDictionary<long, List<LogicalProductionDemand>> lpdBySeq,
        IReadOnlyDictionary<string, LogicalProductionDemand> lpdByLdk)
    {
        if (row is null) return null;

        // ① 序号 → LPD（最强身份）：只接受原始 DemandKey 一致的候选；多个即歧义，不猜。
        if (row.AllocationSequence > 0 && lpdBySeq.TryGetValue(row.AllocationSequence, out var candidates))
        {
            var matched = candidates
                .Where(d => string.IsNullOrEmpty(d.DemandKey)
                            || string.Equals(d.DemandKey, row.DemandKey, StringComparison.Ordinal))
                .ToList();
            if (matched.Count == 1) return matched[0];
            if (matched.Count > 1) return null;
        }

        // ② 兼容：`lineage.DemandKey` 本身就是 LPD 键（旧装配/旧夹具）。
        //    LPD 自带序号时必须一致；LPD 序号未知（0）才允许仅按键相等（否则生产上永不成立）。
        if (!string.IsNullOrEmpty(row.DemandKey)
            && lpdByLdk.TryGetValue(row.DemandKey, out var byLdk)
            && (byLdk.AllocationSequence <= 0 || byLdk.AllocationSequence == row.AllocationSequence))
        {
            return byLdk;
        }

        return null;
    }

    /// <summary>
    /// 展开**数量-时间事件**（0号位 v2.9 §3 纠正版）。
    ///
    /// <para><b>供给身份</b>：只认 `AllocationLineage.SupplyType`——
    /// `INTER_FACTORY_ORDER` ⇒ `Sh`；其它非空 ⇒ `NormalPi`；为空 ⇒ `Unknown`（不猜）。
    /// **不再用 `TimeBasis`**（WORK/ELAPSED 只表计时基准，不是供给类型）。</para>
    ///
    /// <para><b>无 ATS 的处理</b>：需求**有分配行**却没拿到 `AllocationTaskShare` ⇒ 登记
    /// `K06_ATS_MISSING` 且**不产事件**（不得按 Task 整量顶替）；需求**无分配行**（合法独立需求）
    /// ⇒ 按 Task 整量一条，这是其自身份额证据。</para>
    ///
    /// <para><b>同一批多道 OP 不重复发放</b>：按 `(批键, 需求, Stage, 分配序号)` 归并，
    /// 取**最晚完成时点**与**该组最大份额量**（不是求和）。示例：共享批 100、A60/B40、三道 OP
    /// ⇒ 每个 (批,需求,Stage) 一条，得 60 与 40，而不是 300。</para>
    /// </summary>
    internal static (List<K06QuantityTimeEvent> Events, List<K06QuantityEventRejection> Rejections)
        BuildQuantityTimeEvents(
            IReadOnlyList<FinalTaskDraft> tasks,
            IReadOnlyList<AllocationTaskShare>? shares,
            DomainSolveRequest request)
    {
        // ── 真实份额身份索引：只按 ATS `AllocationSequence` 反查（v1.31 K06-4）──
        //   同一序号出现互相矛盾的多行 ⇒ 记为**多义**，消费时 fail-closed，不挑 First。
        // ── 2026-12-04（v2.15 §3 键域纠正）：LPD 键 ≠ AllocationLineage.DemandKey ──
        //   旧实现把 `lineage.DemandKey`（原始需求键）直接当 LPD 键用，两处恒不命中：
        //     ① `demandHasLineage` 用它比对 `task.SourceDraftId`（= `LogicalDemandKey`）⇒ 永不命中
        //        ⇒ 合批需求被误判「无分配行」⇒ **整 Task 量当作合法独立需求发放**（fail-OPEN）；
        //     ② 份额事件把 `lineage.DemandKey` 与 LDK 集合比 ⇒ 恒拒。
        //   现统一以 LPD 为桥解析归属需求，事件/拒绝一律输出 **LPD 键**。
        var lpdByLdk = BuildLpdByLogicalKey(request);
        var lpdBySeq = BuildLpdByAllocationSequence(request);

        var lineageBySeq = new Dictionary<long, AllocationLineage>();
        var ambiguousSeq = new HashSet<long>();
        var demandHasLineage = new HashSet<string>(StringComparer.Ordinal);

        foreach (var lineageRow in request?.AllocationLineage ?? Array.Empty<AllocationLineage>())
        {
            if (lineageRow is null) continue;
            var lineageOwner = ResolveLineageOwner(lineageRow, lpdBySeq, lpdByLdk);
            if (lineageOwner is not null && !string.IsNullOrEmpty(lineageOwner.LogicalDemandKey))
            {
                demandHasLineage.Add(lineageOwner.LogicalDemandKey);
            }
            else if (!string.IsNullOrEmpty(lineageRow.DemandKey))
            {
                // 解析不到归属 LPD 时保留原始键：宁可多判「有分配行」走 ATS_MISSING，也不误判独立需求。
                demandHasLineage.Add(lineageRow.DemandKey);
            }
            if (lineageRow.AllocationSequence <= 0) continue;

            if (lineageBySeq.TryGetValue(lineageRow.AllocationSequence, out var existing))
            {
                if (!string.Equals(existing.DemandKey, lineageRow.DemandKey, StringComparison.Ordinal)
                    || !string.Equals(existing.SupplyType ?? string.Empty, lineageRow.SupplyType ?? string.Empty, StringComparison.Ordinal)
                    || !string.Equals(existing.SupplyKey ?? string.Empty, lineageRow.SupplyKey ?? string.Empty, StringComparison.Ordinal))
                {
                    ambiguousSeq.Add(lineageRow.AllocationSequence);
                }
                continue;
            }

            lineageBySeq[lineageRow.AllocationSequence] = lineageRow;
        }

        var sharesByTask = (shares ?? Array.Empty<AllocationTaskShare>())
            .Where(s => !string.IsNullOrEmpty(s.FinalDraftId))
            .GroupBy(s => s.FinalDraftId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        // ── 2026-12-04（v2.13 §5.2）：**真实需求身份索引** ──
        //   「没有 AllocationLineage」本身**不证明**是合法独立 Demand；事件归属的需求键
        //   必须在本 Run 的 `LogicalProductionDemands` 里存在（真实 LPD 键）。
        //   不存在 ⇒ `K06_DEMAND_IDENTITY_UNKNOWN`，不按 Task 整量/份额静默发放。
        var knownDemandKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var demand in request?.LogicalProductionDemands ?? Array.Empty<LogicalProductionDemand>())
        {
            if (demand is not null && !string.IsNullOrEmpty(demand.LogicalDemandKey))
            {
                knownDemandKeys.Add(demand.LogicalDemandKey);
            }
        }

        // 批键索引**一次建好**（v1.31 K06-4：禁止事件×Task 的线性扫描 O(N²)）。
        var batchKeyByTask = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var t in tasks)
        {
            if (t is null || string.IsNullOrEmpty(t.FinalDraftId)) continue;
            batchKeyByTask[t.FinalDraftId] = StageBatchKeyOf(t) ?? ("#" + t.FinalDraftId);
        }

        var raw = new List<K06QuantityTimeEvent>(tasks.Count);
        var rejections = new List<K06QuantityEventRejection>();

        foreach (var task in tasks)
        {
            if (task is null || string.IsNullOrEmpty(task.SourceDraftId)) continue;

            if (sharesByTask.TryGetValue(task.FinalDraftId, out var taskShares) && taskShares.Count > 0)
            {
                foreach (var share in taskShares)
                {
                    // ── 份额身份：必须由**该份额自己的** AllocationSequence 反查 ──
                    //   查不到/为 0/多义 ⇒ 拒绝；**不得**用 Task.SourceDraftId 顶替，也不得填 0。
                    if (share.AllocationSequence <= 0
                        || ambiguousSeq.Contains(share.AllocationSequence)
                        || !lineageBySeq.TryGetValue(share.AllocationSequence, out var shareLineage)
                        || string.IsNullOrEmpty(shareLineage.DemandKey))
                    {
                        rejections.Add(new K06QuantityEventRejection
                        {
                            FinalDraftId = task.FinalDraftId,
                            DemandKey = task.SourceDraftId,
                            StageCode = task.StageCode,
                            Reason = K06QuantityEventRejectReasons.ShareIdentityUnknown
                        });
                        continue;
                    }

                    // ── 份额归属需求：以 **LPD 为桥**解析（v2.15 §3：两种键必须区别核对）──
                    //   不得再拿 `lineage.DemandKey`（原始键）与 LPD 键直接比较；事件一律输出 LPD 键。
                    var shareOwner = ResolveLineageOwner(shareLineage, lpdBySeq, lpdByLdk);
                    if (shareOwner is null || string.IsNullOrEmpty(shareOwner.LogicalDemandKey))
                    {
                        rejections.Add(new K06QuantityEventRejection
                        {
                            FinalDraftId = task.FinalDraftId,
                            DemandKey = shareLineage.DemandKey,
                            StageCode = task.StageCode,
                            Reason = K06QuantityEventRejectReasons.DemandIdentityUnknown
                        });
                        continue;
                    }

                    var shareDemandIdentity = shareOwner.LogicalDemandKey;

                    var kind = ResolveKindOf(shareLineage);
                    if (kind == K06QuantityEventKind.Unknown)
                    {
                        rejections.Add(new K06QuantityEventRejection
                        {
                            FinalDraftId = task.FinalDraftId,
                            DemandKey = shareDemandIdentity,
                            StageCode = task.StageCode,
                            Reason = K06QuantityEventRejectReasons.SupplyIdentityUnknown
                        });
                        continue;
                    }

                    // SH 身份已确认但无真实 SupplyKey ⇒ 无法证明整单，fail-closed（不原样留存）。
                    if (kind == K06QuantityEventKind.Sh && string.IsNullOrEmpty(shareLineage.SupplyKey))
                    {
                        rejections.Add(new K06QuantityEventRejection
                        {
                            FinalDraftId = task.FinalDraftId,
                            DemandKey = shareDemandIdentity,
                            StageCode = task.StageCode,
                            Reason = K06QuantityEventRejectReasons.ShKeyMissing
                        });
                        continue;
                    }

                    raw.Add(new K06QuantityTimeEvent
                    {
                        DemandKey = shareDemandIdentity,
                        StageCode = task.StageCode,
                        At = task.PlannedEndTime,
                        Qty = share.ComponentQty,
                        Kind = kind,
                        FinalDraftId = task.FinalDraftId,
                        AllocationSequence = share.AllocationSequence,
                        SupplyKey = string.IsNullOrEmpty(shareLineage.SupplyKey) ? null : shareLineage.SupplyKey
                    });
                }
                continue;
            }

            // ── 无 ATS：**不得**默认整 Task 量可供给 ──
            if (demandHasLineage.Contains(task.SourceDraftId))
            {
                rejections.Add(new K06QuantityEventRejection
                {
                    FinalDraftId = task.FinalDraftId,
                    DemandKey = task.SourceDraftId,
                    StageCode = task.StageCode,
                    Reason = K06QuantityEventRejectReasons.AtsMissing
                });
                continue;
            }

            // ── 2026-12-04（v2.13 §5.2）：无分配行**不等于**合法独立 Demand ──
            //   需求键必须在本 Run 的真实 LPD 里存在；否则是身份未知，整量不发放（不猜）。
            if (!knownDemandKeys.Contains(task.SourceDraftId))
            {
                rejections.Add(new K06QuantityEventRejection
                {
                    FinalDraftId = task.FinalDraftId,
                    DemandKey = task.SourceDraftId,
                    StageCode = task.StageCode,
                    Reason = K06QuantityEventRejectReasons.DemandIdentityUnknown
                });
                continue;
            }

            // 合法独立需求（无分配行）：Task 整量即其自身份额
            raw.Add(new K06QuantityTimeEvent
            {
                DemandKey = task.SourceDraftId,
                StageCode = task.StageCode,
                At = task.PlannedEndTime,
                Qty = task.Quantity,
                Kind = K06QuantityEventKind.NormalPi,
                FinalDraftId = task.FinalDraftId,
                AllocationSequence = null
            });
        }

        // ── 同一批多 OP 去重：取最晚时点 + 该组最大量（不求和）──
        var deduped = raw
            .GroupBy(e => (
                BatchKey: batchKeyByTask.TryGetValue(e.FinalDraftId, out var bk) ? bk : ("#" + e.FinalDraftId),
                e.DemandKey,
                e.StageCode,
                e.AllocationSequence), new EventGroupKeyComparer())
            .Select(g => new K06QuantityTimeEvent
            {
                DemandKey = g.First().DemandKey,
                StageCode = g.First().StageCode,
                At = g.Max(x => x.At),
                Qty = g.Max(x => x.Qty),
                Kind = g.First().Kind,
                FinalDraftId = g.OrderBy(x => x.FinalDraftId, StringComparer.Ordinal).First().FinalDraftId,
                AllocationSequence = g.Key.AllocationSequence,
                SupplyKey = g.Select(x => x.SupplyKey).FirstOrDefault(k => !string.IsNullOrEmpty(k))
            })
            .ToList();

        // ── 真实 SH 整单（v2.9 §3.3 / v1.31 K06-4）──
        //   同一 (需求, **Stage**, SH 键) 的量**不能被分段提前消费**，合并为一条：
        //   Qty = 该 Stage 各必要份额之和，At = 该 Stage **最后必要完成时点**。
        //   ⚠ 必须带 StageCode：两个必要 Stage 各 100 件同 SH 键是 **两条 100**，不是一条 200。
        var shMerged = deduped
            .Where(e => e.Kind == K06QuantityEventKind.Sh && !string.IsNullOrEmpty(e.SupplyKey))
            .GroupBy(e => (e.DemandKey, e.StageCode, SupplyKey: e.SupplyKey!), ShStageKeyComparer.Instance)
            .Select(g => new K06QuantityTimeEvent
            {
                DemandKey = g.Key.DemandKey,
                StageCode = g.Key.StageCode,
                At = g.Max(x => x.At),
                Qty = g.Sum(x => x.Qty),
                Kind = K06QuantityEventKind.Sh,
                FinalDraftId = g.OrderBy(x => x.FinalDraftId, StringComparer.Ordinal).First().FinalDraftId,
                AllocationSequence = null,
                SupplyKey = g.Key.SupplyKey
            })
            .ToList();

        var rest = deduped
            .Where(e => !(e.Kind == K06QuantityEventKind.Sh && !string.IsNullOrEmpty(e.SupplyKey)))
            .ToList();

        var events = shMerged
            .Concat(rest)
            .OrderBy(e => e.DemandKey, StringComparer.Ordinal)
            .ThenBy(e => e.StageCode, StringComparer.Ordinal)
            .ThenBy(e => e.AllocationSequence ?? -1)
            .ToList();

        return (events, rejections);
    }

    /// <summary>
    /// **P4 受控入口闸**（v2.9 §3）：对修复结果生成数量-时间事件并收集拒绝。
    /// <para>`mode == Off` ⇒ 不调用（调用方保证）；本方法本身不改变任何任务，只返回结论，
    /// 由调用方按 `Enforce` 决定是否剔除。</para>
    /// </summary>
    internal static K06P4GateResult EvaluateP4Gate(
        DomainSolveRequest request,
        IReadOnlyList<FinalTaskDraft> allTasks,
        IReadOnlyList<AllocationTaskShare> shares)
    {
        var (events, rejections) = BuildQuantityTimeEvents(allTasks, shares, request);
        var blocked = rejections
            .Select(r => r.DemandKey)
            .Where(k => !string.IsNullOrEmpty(k))
            .ToHashSet(StringComparer.Ordinal);

        return new K06P4GateResult
        {
            Events = events,
            Rejections = rejections,
            BlockedDemandKeys = blocked
        };
    }

    /// <summary>单条真实分配行的供给身份 → 事件类型。`SupplyType` 空 ⇒ `Unknown`（不猜）。</summary>
    private static K06QuantityEventKind ResolveKindOf(AllocationLineage lineage)
    {
        if (string.IsNullOrWhiteSpace(lineage.SupplyType)) return K06QuantityEventKind.Unknown;
        return string.Equals(lineage.SupplyType, "INTER_FACTORY_ORDER", StringComparison.OrdinalIgnoreCase)
            ? K06QuantityEventKind.Sh
            : K06QuantityEventKind.NormalPi;
    }

    /// <summary>SH 整单归组键：需求 + **必要 Stage** + 真实 SH 键（缺 Stage 会把两个必要 Stage 错合成一条）。</summary>
    private sealed class ShStageKeyComparer : IEqualityComparer<(string DemandKey, string StageCode, string SupplyKey)>
    {
        internal static readonly ShStageKeyComparer Instance = new();

        public bool Equals(
            (string DemandKey, string StageCode, string SupplyKey) x,
            (string DemandKey, string StageCode, string SupplyKey) y)
            => string.Equals(x.DemandKey, y.DemandKey, StringComparison.Ordinal)
               && string.Equals(x.StageCode, y.StageCode, StringComparison.Ordinal)
               && string.Equals(x.SupplyKey, y.SupplyKey, StringComparison.Ordinal);

        public int GetHashCode((string DemandKey, string StageCode, string SupplyKey) obj)
            => HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(obj.DemandKey ?? string.Empty),
                StringComparer.Ordinal.GetHashCode(obj.StageCode ?? string.Empty),
                StringComparer.Ordinal.GetHashCode(obj.SupplyKey ?? string.Empty));
    }

    /// <summary>分组键比较器（含可空 AllocationSequence）。</summary>
    private sealed class EventGroupKeyComparer
        : IEqualityComparer<(string BatchKey, string DemandKey, string StageCode, long? AllocationSequence)>
    {
        public bool Equals(
            (string BatchKey, string DemandKey, string StageCode, long? AllocationSequence) x,
            (string BatchKey, string DemandKey, string StageCode, long? AllocationSequence) y)
            => string.Equals(x.BatchKey, y.BatchKey, StringComparison.Ordinal)
               && string.Equals(x.DemandKey, y.DemandKey, StringComparison.Ordinal)
               && string.Equals(x.StageCode, y.StageCode, StringComparison.Ordinal)
               && x.AllocationSequence == y.AllocationSequence;

        public int GetHashCode(
            (string BatchKey, string DemandKey, string StageCode, long? AllocationSequence) obj)
            => HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(obj.BatchKey ?? string.Empty),
                StringComparer.Ordinal.GetHashCode(obj.DemandKey ?? string.Empty),
                StringComparer.Ordinal.GetHashCode(obj.StageCode ?? string.Empty),
                obj.AllocationSequence);
    }

    /// <summary>
    /// 带版本号的提交：<paramref name="expectedVersion"/> 必须等于 <see cref="Version"/>，
    /// 否则拒绝（`K06_VERSION_CONFLICT`，一处不改）。成功后版本 +1 并记录写集。
    /// </summary>
    internal bool TryApply(
        List<FinalTaskDraft> tasks,
        DomainSolveRequest request,
        ConstraintContext constraints,
        string seedBatchKey,
        DateTime seedBatchNewStart,
        int expectedVersion,
        out string refusal)
    {
        if (expectedVersion != Version)
        {
            refusal = $"K06_VERSION_CONFLICT：期望版本 {expectedVersion}，当前 {Version} ⇒ 拒绝提交（不覆盖他人改动）";
            LastRefusal = refusal;
            return false;
        }

        // **完整不可变快照**：`FinalTaskDraft` 全属性 init-only ⇒ 保存对象引用即全字段快照
        //   （v1.31 K06-2：不再只存 Start/End，回滚不得丢 Priority/IsVirtual/StageExecutionBatchQty/
        //    ExistingMESPlanReleaseId/Setup 等任何字段）。
        var baseline = SnapshotTasks(tasks);
        var before = TimeSnapshot(baseline);

        try
        {
            if (!BatchChangeTransaction.TryApply(
                    tasks, request, constraints, seedBatchKey, seedBatchNewStart, out refusal))
            {
                RestoreTasks(tasks, baseline);
                LastRefusal = refusal;
                return false;
            }
        }
        catch (Exception ex)
        {
            // 异常也必须回到基线：不把半改的任务表交出去
            RestoreTasks(tasks, baseline);
            refusal = $"K06_EXCEPTION：{ex.GetType().Name}: {ex.Message} ⇒ 已整体回滚";
            LastRefusal = refusal;
            return false;
        }

        Version++;
        LastWriteSet = new K06WriteSet
        {
            Version = Version,
            Before = before,
            After = TimeSnapshot(tasks)
        };
        LastRefusal = null;
        return true;
    }

    /// <summary>
    /// **带全状态对账的提交**（v2.9 §3.4）：在 <see cref="TryApply"/> 之上
    /// ① 提交前/后各拍一次全状态快照；② 用「增量增删占用」与「全量重建」互校；
    /// ③ 不一致 ⇒ 整体回滚并撤销版本号；④ 写集记录改前/后摘要、变动任务身份、事件增删。
    /// </summary>
    internal bool TryApplyWithState(
        List<FinalTaskDraft> tasks,
        DomainSolveRequest request,
        ConstraintContext constraints,
        string seedBatchKey,
        DateTime seedBatchNewStart,
        int expectedVersion,
        IReadOnlyList<AllocationTaskShare>? shares,
        out string refusal,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            refusal = "K06_CANCELLED：事务未开始即已取消";
            LastRefusal = refusal;
            return false;
        }

        // 版本检查必须在**任何改动之前**（v1.31 K06-2：不得先提交再校验）。
        if (expectedVersion != Version)
        {
            refusal = $"K06_VERSION_CONFLICT：期望版本 {expectedVersion}，当前 {Version} ⇒ 拒绝提交（不覆盖他人改动）";
            LastRefusal = refusal;
            return false;
        }

        var baseline = SnapshotTasks(tasks);
        var indexBefore = TimeSnapshot(baseline);
        var before = CaptureState(tasks, shares, request, constraints);

        try
        {
            if (!BatchChangeTransaction.TryApply(
                    tasks, request, constraints, seedBatchKey, seedBatchNewStart, out refusal))
            {
                RestoreTasks(tasks, baseline);
                LastRefusal = refusal;
                return false;
            }

            // ① 按真实邻接重算 Setup（v2.9 §3.4）；违例即整体回滚
            if (!RecomputeSetupAdjacency(tasks, constraints, out var setupViolation))
            {
                RestoreTasks(tasks, baseline);
                refusal = setupViolation;
                LastRefusal = refusal;
                return false;
            }

            // 提交前取消检查：已取消 ⇒ 撤销本次试排，不提交未收敛状态
            if (cancellationToken.IsCancellationRequested)
            {
                RestoreTasks(tasks, baseline);
                refusal = "K06_CANCELLED：提交前检测到取消 ⇒ 整体回滚";
                LastRefusal = refusal;
                return false;
            }

            var after = CaptureState(tasks, shares, request, constraints);

            if (!OccupancyMatchesRebuild(before, after, constraints))
            {
                RestoreTasks(tasks, baseline);
                refusal = "K06_REBUILD_MISMATCH：增量占用与全量重建不一致 ⇒ 整体回滚（不提交未收敛状态）";
                LastRefusal = refusal;
                return false;
            }

            var changedIds = before.Tasks.Keys
                .Union(after.Tasks.Keys, StringComparer.Ordinal)
                .Where(k => !before.Tasks.TryGetValue(k, out var b)
                            || !after.Tasks.TryGetValue(k, out var a)
                            || a != b)
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToList();

            var beforeKeys = before.Events.Select(EventKey).ToHashSet(StringComparer.Ordinal);
            var afterKeys = after.Events.Select(EventKey).ToHashSet(StringComparer.Ordinal);

            // **全部校验通过后才递增版本**；失败路径不改 Version、不清上一份合法写集
            //   （v1.31 K06-2：失败时 LastWriteSet=null 不能证明恢复上次合法写集）。
            Version++;
            LastWriteSet = new K06WriteSet
            {
                Version = Version,
                Before = indexBefore,
                After = TimeSnapshot(tasks),
                BeforeDigest = before.Digest,
                AfterDigest = after.Digest,
                ChangedTaskIds = changedIds,
                AddedEventKeys = afterKeys.Except(beforeKeys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToList(),
                RemovedEventKeys = beforeKeys.Except(afterKeys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToList()
            };

            LastRefusal = null;
            return true;
        }
        catch (Exception ex)
        {
            RestoreTasks(tasks, baseline);
            refusal = $"K06_EXCEPTION：{ex.GetType().Name}: {ex.Message} ⇒ 已整体回滚（版本与上一份合法写集不变）";
            LastRefusal = refusal;
            return false;
        }
    }

    /// <summary>
    /// **按真实邻接重算两侧 Setup**（0号位 v2.9 §3.4「合法占用及 Setup 前后邻接」）。
    ///
    /// <para>对每台资源按开始时间排序，逐条用「上一产品 → 本产品」的真实规则重解析 Setup；
    /// 解析值变化则回写该任务（时间不变，只改 Setup）。随后校验
    /// `上一任务.End ≤ 本任务.Start − 本任务.Setup`，越界即判邻接违例。</para>
    ///
    /// <para>不改变任何业务排序/优先；只让「占用账」与真实资源时间轴一致。</para>
    /// </summary>
    internal static bool RecomputeSetupAdjacency(
        List<FinalTaskDraft> tasks,
        ConstraintContext constraints,
        out string violation)
    {
        violation = string.Empty;

        // 每任务只取一次下标（v1.31 K06-2/K06-3：禁 `tasks.IndexOf` 的 O(N²) 全域扫描）。
        var groups = new List<(int ResourceId, List<(int Index, FinalTaskDraft Task)> Items)>();
        var byResource = new Dictionary<int, List<(int Index, FinalTaskDraft Task)>>();
        for (var i = 0; i < tasks.Count; i++)
        {
            if (tasks[i] is not { ResourceId: int rid }) continue;
            if (!byResource.TryGetValue(rid, out var list))
            {
                byResource[rid] = list = new List<(int, FinalTaskDraft)>();
                groups.Add((rid, list));
            }
            list.Add((i, tasks[i]));
        }

        foreach (var (_, items) in groups)
        {
            var ordered = items
                .OrderBy(x => x.Task.PlannedStartTime)
                .ThenBy(x => x.Task.PlannedEndTime)
                .ToList();
            int? previousMaterial = null;

            foreach (var item in ordered)
            {
                var task = item.Task;
                var department = SetupOptimizer.LookupDepartment(
                    constraints.DepartmentByMaterialStage, task.MaterialId, task.StageCode);

                var resolved = SetupOptimizer.ResolveSetupCore(
                    task.OperationCode, department, task.StageCode, task.ResourceId!.Value,
                    previousMaterial, task.MaterialId,
                    constraints.SetupExactRules, constraints.SetupDefaultRules);

                if (resolved.SetupMinutes != task.SetupTime)
                {
                    tasks[item.Index] = CloneWithTimes(
                        task, task.PlannedStartTime, task.PlannedEndTime,
                        resolved.SetupMinutes,
                        SetupOptimizer.SetupOutcomeToSource(resolved.Outcome));
                }

                previousMaterial = task.MaterialId;
            }
        }

        // 邻接 + WORK 窗 + 外域/固定块联合校验（用重算后的当前表）
        foreach (var (resourceId, items) in groups)
        {
            var ordered = items
                .OrderBy(x => tasks[x.Index].PlannedStartTime)
                .ThenBy(x => tasks[x.Index].PlannedEndTime)
                .ToList();

            for (var i = 1; i < ordered.Count; i++)
            {
                var previous = tasks[ordered[i - 1].Index];
                var current = tasks[ordered[i].Index];
                var currentStartWithSetup = current.PlannedStartTime.AddMinutes(-(double)current.SetupTime);
                if (previous.PlannedEndTime > currentStartWithSetup)
                {
                    violation = $"K06_SETUP_ADJACENCY_VIOLATION：资源 {resourceId} 上 "
                                + $"`{previous.FinalDraftId}`(End={previous.PlannedEndTime:O}) 与 "
                                + $"`{current.FinalDraftId}`(SetupStart={currentStartWithSetup:O}) 重叠";
                    return false;
                }
            }

            var hasWindow = constraints.ResourceCalendars.TryGetValue(resourceId, out var windows)
                            && windows is { Count: > 0 };
            var hasBlocks = constraints.ResourceBlocks.TryGetValue(resourceId, out var blocks)
                            && blocks is { Count: > 0 };

            foreach (var item in ordered)
            {
                var current = tasks[item.Index];
                var setupStart = current.PlannedStartTime.AddMinutes(-(double)current.SetupTime);

                if (hasWindow && !windows!.Any(w =>
                        w.Start <= current.PlannedStartTime && w.End >= current.PlannedEndTime))
                {
                    violation = $"K06_WORK_WINDOW_VIOLATION：资源 {resourceId} 上 `{current.FinalDraftId}` "
                                + $"[{current.PlannedStartTime:O}, {current.PlannedEndTime:O}] 不在任何 WORK 窗内";
                    return false;
                }

                if (hasBlocks)
                {
                    foreach (var block in blocks!)
                    {
                        if (block.EndTime <= block.StartTime) continue;
                        if (block.StartTime < current.PlannedEndTime && block.EndTime > setupStart)
                        {
                            violation = $"K06_FIXED_BLOCK_OVERLAP：资源 {resourceId} 上 `{current.FinalDraftId}` "
                                        + $"[{setupStart:O}, {current.PlannedEndTime:O}] 与外域固定块 "
                                        + $"[{block.StartTime:O}, {block.EndTime:O}] 重叠";
                            return false;
                        }
                    }
                }
            }
        }

        return true;
    }

    /// <summary>
    /// **把被拦下的需求恢复成 P4 前基线**（v2.9 §3.4「合法基础解保持」）。
    ///
    /// <para>只处理被拦需求：删掉 P4 新修出来的任务；`scheduleResult` 里被 P4 移动/替换的任务
    /// 用 <paramref name="preP4Tasks"/> 中的原对象恢复。其它需求一个不动。</para>
    /// </summary>
    internal static void RestoreDemandBaseline(
        List<FinalTaskDraft> scheduledTasks,
        IReadOnlyList<FinalTaskDraft> preP4Tasks,
        List<FinalTaskDraft> repairedTasks,
        IEnumerable<string> blockedDemandKeys)
    {
        foreach (var key in blockedDemandKeys)
        {
            if (string.IsNullOrEmpty(key)) continue;

            repairedTasks.RemoveAll(t => string.Equals(t.SourceDraftId, key, StringComparison.Ordinal));

            var baseline = preP4Tasks
                .Where(t => string.Equals(t.SourceDraftId, key, StringComparison.Ordinal))
                .ToList();

            scheduledTasks.RemoveAll(t => string.Equals(t.SourceDraftId, key, StringComparison.Ordinal));
            if (baseline.Count > 0)
            {
                scheduledTasks.AddRange(baseline);
            }
        }
    }

    private static string EventKey(K06QuantityTimeEvent e)
        => $"{e.DemandKey}|{e.StageCode}|{e.AllocationSequence?.ToString() ?? "-"}|{e.At:O}|{e.Qty:0.####}";

    /// <summary>
    /// **全状态快照**：任务（身份→时间/资源/量）、数量时间事件、按资源占用（含 Setup 前置）。
    /// </summary>
    internal static K06StateSnapshot CaptureState(
        IReadOnlyList<FinalTaskDraft> tasks,
        IReadOnlyList<AllocationTaskShare>? shares,
        DomainSolveRequest request,
        ConstraintContext? constraints = null)
    {
        var taskMap = new Dictionary<string, (DateTime, DateTime, int?, decimal, decimal)>(StringComparer.Ordinal);
        foreach (var t in tasks)
        {
            if (t is null || string.IsNullOrEmpty(t.FinalDraftId)) continue;
            taskMap[t.FinalDraftId] = (t.PlannedStartTime, t.PlannedEndTime, t.ResourceId, t.Quantity, t.SetupTime);
        }

        var (events, _) = BuildQuantityTimeEvents(tasks, shares, request);
        var occupancy = BuildOccupancy(tasks, constraints);
        var digest = ComputeDigest(taskMap, events, occupancy);

        return new K06StateSnapshot
        {
            Tasks = taskMap,
            Events = events,
            Occupancy = occupancy,
            Digest = digest
        };
    }

    /// <summary>
    /// 按资源建占用窗：任务窗（`Start = PlannedStartTime − SetupTime`，`End = PlannedEndTime`）
    /// **+ 外域/其它 Domain 固定块**（v2.9 §3.4「锁/外域」）。升序。
    /// </summary>
    internal static Dictionary<int, IReadOnlyList<(DateTime Start, DateTime End)>> BuildOccupancy(
        IReadOnlyList<FinalTaskDraft> tasks,
        ConstraintContext? constraints = null)
    {
        var map = new Dictionary<int, List<(DateTime, DateTime)>>();
        foreach (var t in tasks)
        {
            if (t?.ResourceId is not int rid) continue;
            var start = t.PlannedStartTime.AddMinutes(-(double)t.SetupTime);
            var end = t.PlannedEndTime;
            if (end <= start) continue;
            if (!map.TryGetValue(rid, out var list)) map[rid] = list = new List<(DateTime, DateTime)>();
            list.Add((start, end));
        }

        // 外域/固定块：只加窗口，不改任务
        if (constraints?.ResourceBlocks is { Count: > 0 } blocks)
        {
            foreach (var perResource in blocks)
            {
                foreach (var block in perResource.Value)
                {
                    if (block.EndTime <= block.StartTime) continue;
                    if (!map.TryGetValue(block.ResourceId, out var list))
                    {
                        map[block.ResourceId] = list = new List<(DateTime, DateTime)>();
                    }
                    list.Add((block.StartTime, block.EndTime));
                }
            }
        }

        return map.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<(DateTime, DateTime)>)kv.Value.OrderBy(w => w.Item1).ThenBy(w => w.Item2).ToList());
    }

    /// <summary>
    /// **增量 vs 重建比对**（0号位 v2.9 §3.4）：
    /// 以 `before` 的占用为起点，按任务差异**逐个增删窗口**得到增量视图；
    /// 再与 `after` 的**全量重建**（直接按 after 的任务集合建）逐资源逐窗比较。
    /// </summary>
    internal static bool OccupancyMatchesRebuild(
        K06StateSnapshot before, K06StateSnapshot after, ConstraintContext? constraints = null)
    {
        // ① 增量视图：复制 before，然后按差异增删
        var incremental = new Dictionary<int, List<(DateTime Start, DateTime End)>>();
        foreach (var kv in before.Occupancy)
        {
            incremental[kv.Key] = kv.Value.ToList();
        }

        foreach (var kv in before.Tasks)
        {
            var changed = !after.Tasks.TryGetValue(kv.Key, out var afterTask) || afterTask != kv.Value;
            if (!changed) continue;

            if (kv.Value.ResourceId is int ridOld && incremental.TryGetValue(ridOld, out var oldList))
            {
                var window = (Start: kv.Value.Start.AddMinutes(-(double)kv.Value.SetupMinutes), End: kv.Value.End);
                oldList.Remove(window);
                if (oldList.Count == 0) incremental.Remove(ridOld);
            }
        }

        foreach (var kv in after.Tasks)
        {
            var changed = !before.Tasks.TryGetValue(kv.Key, out var beforeTask) || beforeTask != kv.Value;
            if (!changed) continue;

            if (kv.Value.ResourceId is int ridNew)
            {
                if (!incremental.TryGetValue(ridNew, out var newList))
                {
                    incremental[ridNew] = newList = new List<(DateTime, DateTime)>();
                }
                newList.Add((kv.Value.Start.AddMinutes(-(double)kv.Value.SetupMinutes), kv.Value.End));
            }
        }

        // ② 全量重建：直接按 after 的任务集合建（含外域固定块，与 Capture 同口径）
        var rebuilt = BuildOccupancyFromSnapshot(after.Tasks, constraints);

        // ③ 三重校验：
        //    (a) 记录下来的 after 占用 == 重建（防止状态载体自身与实际任务脱节）
        //    (b) 增量视图 == 重建（增量为多步事务时，漏删/漏加会在这里暴露）
        if (!OccupancyEquals(after.Occupancy, rebuilt)) return false;

        var incrementalView = incremental.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<(DateTime Start, DateTime End)>)kv.Value);
        if (!OccupancyEquals(incrementalView, rebuilt)) return false;

        return true;
    }

    private static bool OccupancyEquals(
        IReadOnlyDictionary<int, IReadOnlyList<(DateTime Start, DateTime End)>> left,
        IReadOnlyDictionary<int, IReadOnlyList<(DateTime Start, DateTime End)>> right)
    {
        if (left.Count != right.Count) return false;
        foreach (var kv in right)
        {
            if (!left.TryGetValue(kv.Key, out var actual)) return false;
            var sortedActual = actual.OrderBy(w => w.Item1).ThenBy(w => w.Item2).ToList();
            if (sortedActual.Count != kv.Value.Count) return false;
            for (var i = 0; i < sortedActual.Count; i++)
            {
                if (sortedActual[i] != kv.Value[i]) return false;
            }
        }
        return true;
    }

    private static Dictionary<int, IReadOnlyList<(DateTime Start, DateTime End)>> BuildOccupancyFromSnapshot(
        IReadOnlyDictionary<string, (DateTime Start, DateTime End, int? ResourceId, decimal Qty, decimal SetupMinutes)> tasks,
        ConstraintContext? constraints = null)
    {
        var map = new Dictionary<int, List<(DateTime, DateTime)>>();
        foreach (var kv in tasks)
        {
            if (kv.Value.ResourceId is not int rid) continue;
            var start = kv.Value.Start.AddMinutes(-(double)kv.Value.SetupMinutes);
            var end = kv.Value.End;
            if (end <= start) continue;
            if (!map.TryGetValue(rid, out var list)) map[rid] = list = new List<(DateTime, DateTime)>();
            list.Add((start, end));
        }

        if (constraints?.ResourceBlocks is { Count: > 0 } blocks)
        {
            foreach (var perResource in blocks)
            {
                foreach (var block in perResource.Value)
                {
                    if (block.EndTime <= block.StartTime) continue;
                    if (!map.TryGetValue(block.ResourceId, out var list))
                    {
                        map[block.ResourceId] = list = new List<(DateTime, DateTime)>();
                    }
                    list.Add((block.StartTime, block.EndTime));
                }
            }
        }

        return map.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<(DateTime, DateTime)>)kv.Value.OrderBy(w => w.Item1).ThenBy(w => w.Item2).ToList());
    }

    private static string ComputeDigest(
        IReadOnlyDictionary<string, (DateTime Start, DateTime End, int? ResourceId, decimal Qty, decimal SetupMinutes)> tasks,
        IReadOnlyList<K06QuantityTimeEvent> events,
        IReadOnlyDictionary<int, IReadOnlyList<(DateTime Start, DateTime End)>> occupancy)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var kv in tasks.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            sb.Append(kv.Key).Append('|')
              .Append(kv.Value.Start.ToString("O")).Append('|')
              .Append(kv.Value.End.ToString("O")).Append('|')
              .Append(kv.Value.ResourceId?.ToString() ?? "-").Append('|')
              .Append(kv.Value.Qty.ToString("G29", CultureInfo.InvariantCulture)).Append('|')
              .Append(kv.Value.SetupMinutes.ToString("G29", CultureInfo.InvariantCulture)).Append('\n');
        }
        sb.Append("--events--\n");
        foreach (var e in events
                     .OrderBy(e => e.DemandKey, StringComparer.Ordinal)
                     .ThenBy(e => e.StageCode, StringComparer.Ordinal)
                     .ThenBy(e => e.AllocationSequence ?? -1))
        {
            // v1.31 K06-2：摘要不得漏身份字段（份额序号 / SH 键）；数量按原精度 round-trip，不做 4 位截断。
            sb.Append(e.DemandKey).Append('|').Append(e.StageCode).Append('|')
              .Append(e.AllocationSequence?.ToString(CultureInfo.InvariantCulture) ?? "-").Append('|')
              .Append(e.SupplyKey ?? "-").Append('|')
              .Append(e.At.ToString("O")).Append('|')
              .Append(e.Qty.ToString("G29", CultureInfo.InvariantCulture)).Append('|')
              .Append(e.Kind).Append('\n');
        }
        sb.Append("--occupancy--\n");
        foreach (var kv in occupancy.OrderBy(k => k.Key))
        {
            foreach (var w in kv.Value)
            {
                sb.Append(kv.Key).Append('|').Append(w.Start.ToString("O")).Append('|')
                  .Append(w.End.ToString("O")).Append('\n');
            }
        }

        using var sha = System.Security.Cryptography.SHA256.Create();
        var bytes = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(bytes);
    }

    /// <summary>
    /// **完整不可变快照**：`FinalTaskDraft` 所有属性均为 init-only，保存对象引用即全字段快照。
    /// <para>回滚时直接换回原对象，**不做**「克隆当前对象再改时间」——后者会把新 Setup/新身份留在原地
    /// （v1.31 K06-2 反例：锁定任务 Setup 5→20、时间不变，旧 Restore 直接跳过）。</para>
    /// </summary>
    private static List<FinalTaskDraft> SnapshotTasks(IReadOnlyList<FinalTaskDraft> tasks)
        => tasks.ToList();

    /// <summary>把任务表整体恢复为快照对象（含长度对齐），与当前值是否相同无关。</summary>
    private static void RestoreTasks(List<FinalTaskDraft> tasks, IReadOnlyList<FinalTaskDraft> baseline)
    {
        var common = Math.Min(tasks.Count, baseline.Count);
        for (var i = 0; i < common; i++) tasks[i] = baseline[i];
        if (tasks.Count > common) tasks.RemoveRange(common, tasks.Count - common);
    }

    /// <summary>仅时间视图（写集对外形状）；**不是**回滚依据。</summary>
    private static Dictionary<int, (DateTime Start, DateTime End)> TimeSnapshot(IReadOnlyList<FinalTaskDraft> tasks)
    {
        var map = new Dictionary<int, (DateTime, DateTime)>(tasks.Count);
        for (var i = 0; i < tasks.Count; i++)
        {
            map[i] = (tasks[i].PlannedStartTime, tasks[i].PlannedEndTime);
        }
        return map;
    }

    private static FinalTaskDraft CloneWithTimes(FinalTaskDraft t, DateTime start, DateTime end)
        => CloneWithTimes(t, start, end, t.SetupTime, t.SetupSource);

    private static FinalTaskDraft CloneWithTimes(
        FinalTaskDraft t, DateTime start, DateTime end, decimal setupMinutes, string? setupSource)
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
            Quantity = t.Quantity,
            PlannedProcessQty = t.PlannedProcessQty,
            UOM = t.UOM,
            PlannedStartTime = start,
            PlannedEndTime = end,
            SetupTime = setupMinutes,
            SetupSource = setupSource,
            EffectiveProcessMinutes = t.EffectiveProcessMinutes,
            ExecutionBatchDraftKey = t.ExecutionBatchDraftKey,
            StageExecutionBatchDraftKey = t.StageExecutionBatchDraftKey,
            StageExecutionBatchQty = t.StageExecutionBatchQty,
            ExecutionLockId = t.ExecutionLockId,
            Duration = t.Duration,
            ContinuationKey = t.ContinuationKey,
            // v1.31 K06-2：以下字段旧克隆漏抄 ⇒ 回滚/重算时静默丢身份与状态。
            Priority = t.Priority,
            IsVirtual = t.IsVirtual,
            ExistingMESPlanReleaseId = t.ExistingMESPlanReleaseId
        };
}
