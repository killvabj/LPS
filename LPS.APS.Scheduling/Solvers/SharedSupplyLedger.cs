using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;

namespace LPS.APS.Scheduling.Solvers;

/// <summary>一条**共享供给事件**（库存/在途等非 Task 供给，或我方一个物理批的完工）。</summary>
internal readonly record struct SupplyEvent(DateTime At, decimal Qty, string SourceId);

/// <summary>一个父件的必要量需求（父边 `RequiredQty` + 适用 LT）。</summary>
internal readonly record struct ParentNeed(string ParentKey, decimal RequiredQty, decimal LagMinutes);

/// <summary>台账一行：某时点累计供给，以及该时点已齐套的父件。</summary>
internal readonly record struct SupplyLedgerRow(DateTime At, decimal CumulativeSupply, IReadOnlyList<string> ReadyParents);

/// <summary>
/// **一次检查真正选中的来源份额**（0号位 v2.23 §2.1）。
///
/// <para>旧实现只把「该子件共需多少」带出 <c>TryComputeEdgeFloors</c>，提交时再用
/// `AllocateRange(timeline, 已消费总量, take)` 按 FIFO **重新推**来源 ⇒ 检查说「A 占 S1 40」、
/// 提交却落成「A 占 S1 20 + S2 20」。本结构把检查选中的 `(子件, 来源, 量)` 原样带出，
/// 让提交点提交**同一份预留**，不得重算。</para>
///
/// <para>不新增公共 DTO：`internal` 结构，只在 Solver 内部流转。</para>
/// </summary>
internal readonly record struct SupplyReservation(string ChildKey, string SourceId, decimal Qty);

/// <summary>
/// **共享供给的逐父顺序消费台账**（0号位 v2.16 §3，对应两张验收图）。
///
/// <para><b>规则</b>：同一子需求的合法供给（库存 + 在途 + 我方物理批完工）按时间合并成一条时间表；
/// 父件按**既定顺序**依次消费：第 i 个父件的齐套时点 =
/// 累计供给首次 ≥ 「前 i 个父件必要量之和」的时点，再加该父件的适用 LT。</para>
///
/// <para><b>不算数的东西</b>：</para>
/// <list type="bullet">
///   <item>非 Task 供给若时间未知（`AvailableTime=null` 且不是库存）⇒ **不入账**，不当作即期可用；</item>
///   <item>同一物理批多道 OP 只算一次（批量取该批最大 `Quantity`，时点取最晚完工）；</item>
///   <item>多 Stage 时不重复发放：调用方传 <c>requiredStageCode</c> 只取该 Stage 的批。</item>
/// </list>
///
/// <para>计划消费 ≠ 实际领用；结果只作计划下界，必须标明计算依据。</para>
/// </summary>
internal static class SharedSupplyLedger
{
    /// <summary>
    /// 供给事实的**已知程度**（0号位 v2.22 §2.2）：
    /// 用来区分「明确合法可用量 0」与「没有任何供给事实 / 时间未知」——
    /// 前者必须 <c>UNREACHED</c>（不得当作可执行供给），后者只能 <c>UNKNOWN</c>（不可判）。
    /// </summary>
    internal enum SupplyFactKind
    {
        /// <summary>台账里没有任何该子件的供给事实（合法 LT-only / 未装载）。</summary>
        None = 0,

        /// <summary>有供给行，但合法可用量为 0（显式 0 行、已耗尽等）。</summary>
        KnownZero = 1,

        /// <summary>有正量供给行，但可用时间未知且不是库存 ⇒ 不可当作即期可用。</summary>
        UnknownTime = 2,

        /// <summary>至少有一笔可入账的正量供给。</summary>
        Usable = 3,

        /// <summary>
        /// **非法输入**：出现负数量行（0号位 v2.23 §2.4：负数不是合法零）。
        /// 既不能当「已完成」，也不能当「确定不足」——按不可判处理，并如实留痕。
        /// </summary>
        InvalidNegative = 4
    }

    /// <summary>
    /// 按**同一份输入**判定某子件的供给事实类别（不读库、不猜）。
    /// 与 <see cref="BuildTimelineForDemand"/> 使用同一匹配口径（原始 `DemandKey`）。
    /// </summary>
    internal static SupplyFactKind ClassifySupplyFacts(
        DomainSolveRequest request,
        IEnumerable<FinalTaskDraft>? scheduledTasks,
        string childDemandKey)
    {
        var lpd = request.LogicalProductionDemands
            .FirstOrDefault(d => string.Equals(d.LogicalDemandKey, childDemandKey, StringComparison.Ordinal));

        var hasZero = false;
        var hasUnknownTime = false;
        var hasNegative = false;

        if (lpd is not null && !string.IsNullOrEmpty(lpd.DemandKey))
        {
            foreach (var row in request.AllocationLineage ?? Array.Empty<AllocationLineage>())
            {
                if (row is null) continue;
                if (!string.Equals(row.DemandKey, lpd.DemandKey, StringComparison.Ordinal)) continue;

                // 0号位 v2.23 §2.4：**负数属非法输入**，不是合法零；按不可判处理并让调用方留痕。
                if (row.Quantity < 0m)
                {
                    hasNegative = true;
                    continue;
                }

                if (row.Quantity == 0m)
                {
                    hasZero = true;
                    continue;
                }

                // 与 `BuildTimeline` 同一判据：**有时间，或库存**，才真正入账；
                //   正量但时间未知的非库存 ⇒ 不入账 ⇒ 只能算「不可判」，不能冒充确定可用。
                if (row.AvailableTime is null
                    && !string.Equals(row.SupplyType, "INVENTORY", StringComparison.OrdinalIgnoreCase))
                {
                    hasUnknownTime = true;
                }
            }
        }

        // 0号位 v2.23 §2.4：分类必须与 `BuildTimeline` 使用**同一份已校验事件集合** ——
        //   所以直接看真实 timeline（含 Stage 作用域、批内取最大、时间未知不入账等全部规则），
        //   不再用「任意 SourceDraftId 相同的 Task 即 Usable」这种粗判。
        if (hasNegative) return SupplyFactKind.InvalidNegative;

        var timeline = BuildTimelineForDemand(request, scheduledTasks, childDemandKey);
        if (timeline.Any(e => e.Qty > 0m)) return SupplyFactKind.Usable;

        if (hasUnknownTime) return SupplyFactKind.UnknownTime;
        return hasZero ? SupplyFactKind.KnownZero : SupplyFactKind.None;
    }

    /// <summary>
    /// 合并供给时间表：非 Task 供给（库存等）＋ 我方物理批完工。
    /// </summary>
    /// <param name="nonTaskSupplies">(数量, 可用时间, 供给类型, 来源标识)；`INVENTORY` 且时间为空 ⇒ 计划起点可用。</param>
    /// <param name="childTasks">该子需求已落 Task。</param>
    /// <param name="planningStart">计划起点（库存的默认可用时点）。</param>
    /// <param name="requiredStageCode">必要的 Stage；提供时只取该 Stage 的 Task，避免跨 Stage 重复发放。</param>
    internal static List<SupplyEvent> BuildTimeline(
        IEnumerable<(decimal Quantity, DateTime? AvailableAt, string? SupplyType, string SourceId)>? nonTaskSupplies,
        IEnumerable<FinalTaskDraft>? childTasks,
        DateTime planningStart,
        string? requiredStageCode = null)
    {
        var events = new List<SupplyEvent>();

        foreach (var s in nonTaskSupplies ?? Enumerable.Empty<(decimal, DateTime?, string?, string)>())
        {
            if (s.Quantity <= 0m) continue;

            DateTime at;
            if (s.AvailableAt is { } known)
            {
                at = known;
            }
            else if (string.Equals(s.SupplyType, "INVENTORY", StringComparison.OrdinalIgnoreCase))
            {
                // 库存：已在库 ⇒ 计划起点可用（图上「当前 30」）。
                at = planningStart;
            }
            else
            {
                // 时间未知的非库存供给：不当作即期可用（0号位：「未知不作即期」）。
                continue;
            }

            events.Add(new SupplyEvent(at, s.Quantity, s.SourceId));
        }

        if (childTasks is not null)
        {
            var scoped = string.IsNullOrEmpty(requiredStageCode)
                ? childTasks
                : childTasks.Where(t => t is not null
                                        && string.Equals(t.StageCode, requiredStageCode, StringComparison.Ordinal));

            foreach (var batch in scoped
                         .Where(t => t is not null)
                         .GroupBy(t => K06BatchLedger.StageBatchKeyOf(t) ?? ("#" + t.FinalDraftId), StringComparer.Ordinal))
            {
                // 同一物理批多道 OP 只算一次。
                events.Add(new SupplyEvent(
                    batch.Max(t => t.PlannedEndTime),
                    batch.Max(t => t.Quantity),
                    "TASK:" + batch.Key));
            }
        }

        // 0号位 v2.19 §5（RulePriority/P-003 核证）：来源顺序必须按**合法序号数值**，
        //   不能按字符串——`LINEAGE:10` 字典序在 `LINEAGE:2` 之前，会把第 10 笔提前扣掉。
        return events
            .OrderBy(e => e.At)
            .ThenBy(e => SourceOrderKind(e.SourceId))
            .ThenBy(e => SourceOrderNumber(e.SourceId))
            .ThenBy(e => e.SourceId, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>来源标识序号部分：`LINEAGE:{seq}` 取数值；其它来源按字典序排在后面。</summary>
    private static long SourceOrderNumber(string sourceId)
    {
        var colon = sourceId.IndexOf(':');
        return colon > 0 && long.TryParse(sourceId.AsSpan(colon + 1), out var number)
            ? number
            : long.MaxValue;
    }

    private static int SourceOrderKind(string sourceId)
        => SourceOrderNumber(sourceId) == long.MaxValue ? 1 : 0;

    /// <summary>
    /// 按**子需求键**建其共享供给时间表：`AllocationLineage` 中同一原始 `DemandKey` 的非 Task 供给
    /// （库存按计划起点；其它未知时间不入账）＋ 我方物理批（同批多 OP 一次、按必要 Stage 过滤）。
    /// </summary>
    internal static List<SupplyEvent> BuildTimelineForDemand(
        DomainSolveRequest request,
        IEnumerable<FinalTaskDraft>? scheduledTasks,
        string childDemandKey)
    {
        var lpd = request.LogicalProductionDemands
            .FirstOrDefault(d => string.Equals(d.LogicalDemandKey, childDemandKey, StringComparison.Ordinal));

        var nonTask = new List<(decimal Quantity, DateTime? AvailableAt, string? SupplyType, string SourceId)>();
        if (lpd is not null && !string.IsNullOrEmpty(lpd.DemandKey))
        {
            foreach (var row in request.AllocationLineage ?? Array.Empty<AllocationLineage>())
            {
                if (row is null) continue;
                if (!string.Equals(row.DemandKey, lpd.DemandKey, StringComparison.Ordinal)) continue;
                nonTask.Add((row.Quantity, row.AvailableTime, row.SupplyType, "LINEAGE:" + row.AllocationSequence));
            }
        }

        var tasks = (scheduledTasks ?? Enumerable.Empty<FinalTaskDraft>())
            .Where(t => t is not null && string.Equals(t.SourceDraftId, childDemandKey, StringComparison.Ordinal))
            .ToList();

        return BuildTimeline(nonTask, tasks, request.PlanningStart, lpd?.RequiredStageCode);
    }

    /// <summary>
    /// 从供给时间表中按 FIFO 取出 <c>[skipQty, skipQty+takeQty)</c> 这一段，返回**逐来源**的数量。
    /// <para>用于把父件的预留归属到具体供给来源（库存/某批），而不是只记一个总量。</para>
    /// </summary>
    internal static List<(string SourceId, decimal Qty)> AllocateRange(
        IReadOnlyList<SupplyEvent> timeline, decimal skipQty, decimal takeQty)
    {
        var rows = new List<(string SourceId, decimal Qty)>();
        if (takeQty <= 0m) return rows;

        var skip = skipQty > 0m ? skipQty : 0m;
        var remaining = takeQty;

        foreach (var supply in timeline)
        {
            if (supply.Qty <= 0m) continue;

            if (skip >= supply.Qty)
            {
                skip -= supply.Qty;
                continue;
            }

            var available = supply.Qty - skip;
            skip = 0m;

            var take = available < remaining ? available : remaining;
            if (take > 0m)
            {
                rows.Add((supply.SourceId, take));
                remaining -= take;
            }

            if (remaining <= 0m) break;
        }

        return rows;
    }

    /// <summary>
    /// 逐边计算下界：<c>max_e( τ_e + lag_e )</c>，其中 τ_e = 累计供给首次 ≥
    /// (该子件已消费量 + 本边必要量) 的时点。成功时输出本次应登记的预留（尚未生效）。
    ///
    /// <para><b>前缀口径（2026-12-04 修）</b>：优先用 <paramref name="businessPrefixByChild"/>
    /// （= 按**父件业务顺序**累计到本父件为止的必要量），**不再**用「已落定量 + 自己」——
    /// 后者会让「后序父件先落定」变成事实上的业务优先级（0号位 v2.16/v2.17「逐父顺序不得新造业务优先级」）。
    /// 未提供（父件顺序不可知 / 存在多义边）⇒ 显式失败 <c>K06_ORDER_UNRESOLVED</c>，不再回落技术顺序。</para>
    ///
    /// <para><b>总量守恒闸（0号位 v2.20 §3.1）</b>：时间前缀按业务顺序算，但**任何父件**
    /// （含后序已先提交者）的已提交量 + 本边剩余量不得超过可证明供给总量；否则先提交的
    /// 父件会把后修复的父件挤成超额（B 先交 40、A 再要 40、供给 60 ⇒ 总提交 80）。
    /// 命中即 <c>K06_SHARED_SUPPLY_UNREACHED</c>，由调用方局部未闭合。</para>
    /// </summary>
    internal static bool TryComputeEdgeFloors(
        IReadOnlyList<(string ChildKey, decimal RequiredQty, decimal LagMinutes)> edges,
        Func<string, List<SupplyEvent>> timelineForChild,
        IReadOnlyDictionary<string, decimal> consumedByChild,
        out DateTime floor,
        out Dictionary<string, decimal> reservations,
        out IReadOnlyList<string> failures,
        IReadOnlyDictionary<string, decimal>? businessPrefixByChild = null,
        IReadOnlyDictionary<string, decimal>? ownCommittedByChild = null,
        IReadOnlyDictionary<string, decimal>? requestedQtyByChild = null,
        Func<string, SupplyFactKind>? supplyFactKindForChild = null,
        IReadOnlyDictionary<(string ChildKey, string SourceId), decimal>? committedBySource = null)
        => TryComputeEdgeFloorsCore(
            edges, timelineForChild, consumedByChild,
            out floor, out reservations, out failures, out _,
            businessPrefixByChild, ownCommittedByChild, requestedQtyByChild,
            supplyFactKindForChild, committedBySource);

    /// <summary>
    /// 同上，但**同时带出检查时选中的逐来源份额**（0号位 v2.23 §2.1）。
    /// 提交点必须提交这份预留本身，禁止再用 `AllocateRange(timeline, 已消费总量, take)` 重推来源。
    /// </summary>
    internal static bool TryComputeEdgeFloors(
        IReadOnlyList<(string ChildKey, decimal RequiredQty, decimal LagMinutes)> edges,
        Func<string, List<SupplyEvent>> timelineForChild,
        IReadOnlyDictionary<string, decimal> consumedByChild,
        out DateTime floor,
        out Dictionary<string, decimal> reservations,
        out IReadOnlyList<string> failures,
        out List<SupplyReservation> reservationDetails,
        IReadOnlyDictionary<string, decimal>? businessPrefixByChild = null,
        IReadOnlyDictionary<string, decimal>? ownCommittedByChild = null,
        IReadOnlyDictionary<string, decimal>? requestedQtyByChild = null,
        Func<string, SupplyFactKind>? supplyFactKindForChild = null,
        IReadOnlyDictionary<(string ChildKey, string SourceId), decimal>? committedBySource = null)
        => TryComputeEdgeFloorsCore(
            edges, timelineForChild, consumedByChild,
            out floor, out reservations, out failures, out reservationDetails,
            businessPrefixByChild, ownCommittedByChild, requestedQtyByChild,
            supplyFactKindForChild, committedBySource);

    private static bool TryComputeEdgeFloorsCore(
        IReadOnlyList<(string ChildKey, decimal RequiredQty, decimal LagMinutes)> edges,
        Func<string, List<SupplyEvent>> timelineForChild,
        IReadOnlyDictionary<string, decimal> consumedByChild,
        out DateTime floor,
        out Dictionary<string, decimal> reservations,
        out IReadOnlyList<string> failures,
        out List<SupplyReservation> reservationDetails,
        IReadOnlyDictionary<string, decimal>? businessPrefixByChild,
        IReadOnlyDictionary<string, decimal>? ownCommittedByChild,
        IReadOnlyDictionary<string, decimal>? requestedQtyByChild,
        Func<string, SupplyFactKind>? supplyFactKindForChild,
        IReadOnlyDictionary<(string ChildKey, string SourceId), decimal>? committedBySource)
    {
        floor = DateTime.MinValue;
        reservations = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var details = new List<SupplyReservation>();
        reservationDetails = details;
        var failing = new List<string>();
        // 同一次调用内、同一子件多条边的候选预留（按来源 FIFO 占用），避免后一条边重复吃同一来源。
        var pendingBySource = new Dictionary<(string ChildKey, string SourceId), decimal>();

        foreach (var edge in edges)
        {
            if (edge.RequiredQty <= 0m) continue;   // 阈值为 0/负 ⇒ 对数量无约束，交由既有时间口径
            var timeline = timelineForChild(edge.ChildKey);

            // 0号位 v2.20 §3.1：总量守恒闸（见方法注释）。先提交的父件（含后序）不得被本父件挤成超额。
            var totalSupply = 0m;
            foreach (var supply in timeline) totalSupply += supply.Qty;
            var totalCommitted = consumedByChild.TryGetValue(edge.ChildKey, out var already) ? already : 0m;
            var ownCommitted = ownCommittedByChild is not null
                               && ownCommittedByChild.TryGetValue(edge.ChildKey, out var own) ? own : 0m;
            var ownRemaining = Math.Max(0m, edge.RequiredQty - ownCommitted);
            // 0号位 v2.21 §3.1-3：本次实际候选批的必要量（按合法父批折算），
            //   不能把全边剩余量一概当作本次批的需求（否则父剩 40、可用 20、合法 20 批会被误阻断）。
            var requested = requestedQtyByChild is not null
                ? Math.Max(0m, requestedQtyByChild.TryGetValue(edge.ChildKey, out var req) ? req : 0m)
                : ownRemaining;
            // 0号位 v2.22 §2.2：**明确合法可用量 0**（显式 0 行/已全部耗尽）必须判 UNREACHED，
            //   不得与「没有任何供给事实 / 时间未知」统一成 UNKNOWN；后者才允许保守下界。
            var factKind = supplyFactKindForChild?.Invoke(edge.ChildKey) ?? SupplyFactKind.None;
            if (totalSupply <= 0m && factKind == SupplyFactKind.KnownZero)
            {
                failing.Add($"{edge.ChildKey}:K06_SHARED_SUPPLY_UNREACHED(0/{totalCommitted + requested})");
                continue;
            }

            // 台账没有任何供给事件（LT-only / 纯计时）⇒ 不能判「数量不足」，交给下方 UNKNOWN 走保守下界。
            if (totalSupply > 0m && totalCommitted + requested > totalSupply)
            {
                failing.Add($"{edge.ChildKey}:K06_SHARED_SUPPLY_UNREACHED({totalSupply}/{totalCommitted + requested})");
                continue;
            }

            // 0号位 v2.19 §2.2 / §2.3：**没有可证明的业务顺序前缀 ⇒ 不得回落「已落定量 + 本边」**。
            //   旧口径的「已落定量」来自 Solver 技术落定先后，会把技术顺序冒充业务优先级；
            //   这里改为显式失败（K06_ORDER_UNRESOLVED），由调用方走「保守下界 + 留痕 / 局部未闭合」，
            //   绝不静默用技术顺序算供给前缀。
            var pending = reservations.TryGetValue(edge.ChildKey, out var pend) ? pend : 0m;
            if (businessPrefixByChild is null)
            {
                failing.Add($"{edge.ChildKey}:K06_ORDER_UNRESOLVED");
                continue;
            }
            if (!businessPrefixByChild.TryGetValue(edge.ChildKey, out var businessPrefix))
            {
                failing.Add($"{edge.ChildKey}:K06_ORDER_UNRESOLVED(no-prefix)");
                continue;
            }
            // 时点位置 = max(业务前缀, **已提交总量 + 本次请求**)，再叠加同调用多边 pending。
            //   v2.21 §3.1-1：后序父件已先实际承接时，本次消费必须排在其已提交量之后
            //   （业务前缀只解决「谁优先」，不能把已被占用的份额当作仍可用）。
            //   v2.21 §3.1-3：业务前缀里「本边全量需求」要换成**本次批的实际必要量**，
            //     否则父剩 40、可用 20、合法 20 批会被全边剩余量误阻断。
            var selfNeeded = requestedQtyByChild is not null ? requested : edge.RequiredQty;
            var effectiveBusinessPrefix = Math.Max(0m, businessPrefix - edge.RequiredQty + selfNeeded);
            var allocationPrefix = totalCommitted + requested;
            var prefix = (effectiveBusinessPrefix > allocationPrefix ? effectiveBusinessPrefix : allocationPrefix) + pending;

            DateTime? readyAt = null;
            decimal cumulative = 0m;
            // 逐来源账必须与「已提交总量」对得上；测试/旧调用只填总量时退回总量前缀口径，
            // 避免把已消费的份额误当可用（0号位 v2.22 §2.1：不证明时不得虚假提前）。
            var sourceCommittedTotal = committedBySource is null
                ? 0m
                : committedBySource
                    .Where(kv => string.Equals(kv.Key.ChildKey, edge.ChildKey, StringComparison.Ordinal))
                    .Sum(kv => kv.Value);
            // 0号位 v2.23 §2.2：**必须是相等**，不是 `>=`。
            //   过量/负数/孤立来源同样说明账本错位；只要对不上就退回前缀口径，绝不用错位的账算早。
            var usePerSource = committedBySource is not null
                               && (totalCommitted <= 0m
                                   || Math.Abs(sourceCommittedTotal - totalCommitted) <= 0.0001m);
            if (usePerSource)
            {
                // 0号位 v2.22 §2.1：已提交量不一定是**连续前缀**（释放会形成来源空洞）。
                //   逐来源扣掉真实已提交 + 本调用候选预留后，再求最早累计足量；
                //   `prefix`（总量 skip）只用于守恒闸与诊断，不再作为可用量位置。
                var available = new List<SupplyEvent>(timeline.Count);
                foreach (var supply in timeline)
                {
                    var committed = committedBySource.TryGetValue((edge.ChildKey, supply.SourceId), out var c) ? c : 0m;
                    var reserved = pendingBySource.TryGetValue((edge.ChildKey, supply.SourceId), out var r) ? r : 0m;
                    var left = supply.Qty - committed - reserved;
                    if (left > 0m) available.Add(new SupplyEvent(supply.At, left, supply.SourceId));
                }

                foreach (var supply in available)
                {
                    cumulative += supply.Qty;
                    if (cumulative >= requested)
                    {
                        readyAt = supply.At;
                        break;
                    }
                }

                if (readyAt is not null)
                {
                    var take = requested;
                    foreach (var supply in available)
                    {
                        if (take <= 0m) break;
                        var used = supply.Qty < take ? supply.Qty : take;
                        var key = (edge.ChildKey, supply.SourceId);
                        pendingBySource[key] = pendingBySource.GetValueOrDefault(key) + used;
                        // 0号位 v2.23 §2.1：把**本边真正选中的来源**带出去，提交点照此提交，不重推。
                        details.Add(new SupplyReservation(edge.ChildKey, supply.SourceId, used));
                        take -= used;
                    }
                }
                else
                {
                    var code = cumulative <= 0m
                        ? (totalSupply > 0m || factKind == SupplyFactKind.KnownZero
                            ? "K06_SHARED_SUPPLY_UNREACHED"
                            : "K06_SHARED_SUPPLY_UNKNOWN")
                        : "K06_SHARED_SUPPLY_UNREACHED";
                    failing.Add($"{edge.ChildKey}:{code}({cumulative}/{requested})"
                                + (factKind == SupplyFactKind.InvalidNegative ? "｜非法负数量行" : string.Empty));
                    continue;
                }
            }
            else
            {
                foreach (var supply in timeline)
                {
                    cumulative += supply.Qty;
                    if (cumulative >= prefix)
                    {
                        readyAt = supply.At;
                        break;
                    }
                }

                // 0号位 v2.23 §2.1：退回前缀口径时同样要**带出本次选中的来源**——
                //   时点按「累计首次 ≥ prefix」算，本边就占 [prefix-requested, prefix) 这一段。
                //   若这里不给明细，提交点又会在别的位置重推，两账必然分叉。
                if (readyAt is not null && requested > 0m)
                {
                    foreach (var allocated in AllocateRange(timeline, prefix - requested, requested))
                    {
                        details.Add(new SupplyReservation(edge.ChildKey, allocated.SourceId, allocated.Qty));
                    }
                }
            }

            if (readyAt is null)
            {
                // 台账里没有任何可用供给（LT-only / 纯计时 / 未装载）⇒ 不能断言「数量不足」，
                // 只能判「台账不可判」，由调用方走保守下界（max 子件完工）；
                // 有供给但累计仍不足 ⇒ 才是真正的数量不足（局部未闭合）。
                var code = cumulative <= 0m
                    ? (factKind == SupplyFactKind.KnownZero
                        ? "K06_SHARED_SUPPLY_UNREACHED"
                        : "K06_SHARED_SUPPLY_UNKNOWN")
                    : "K06_SHARED_SUPPLY_UNREACHED";
                failing.Add($"{edge.ChildKey}:{code}({cumulative}/{prefix})"
                            + (factKind == SupplyFactKind.InvalidNegative ? "｜非法负数量行" : string.Empty));
                continue;
            }

            var candidate = readyAt.Value.AddMinutes((double)edge.LagMinutes);
            if (candidate > floor) floor = candidate;
            reservations[edge.ChildKey] =
                (reservations.TryGetValue(edge.ChildKey, out var sum) ? sum : 0m) + requested;
        }

        failures = failing;
        return failing.Count == 0;
    }

    /// <summary>
    /// **按父件业务顺序算出「累计到本父件为止」的必要量前缀**（0号位 v2.16 §3 / v2.17 §2）。
    ///
    /// <para>顺序依据 = `LogicalProductionDemands.DemandSequence`（2号位 给定的业务顺序），
    /// **不是**「谁先落定」——后者会让技术执行顺序变成业务优先级。</para>
    ///
    /// <para><b>不猜</b>：本父件顺序未知、或该子件存在多义边、或有父件顺序未知 ⇒ 返回 <c>null</c>。
    /// 调用方**不得**再回落「已消费量 + 本边」（那是 Solver 技术落定顺序冒充业务优先级），
    /// 只能走「保守下界 + 留痕」；若数量不足或身份不能证明，则局部未闭合。</para>
    ///
    /// <para>前缀口径（0号位 v2.19 §2.2）：本父件自己的必要量按边需求计入；**前序父件只计
    /// <see cref="ConstraintContext.SharedSupplyCommittedByEdge"/> 中真实已提交的量**——
    /// 前序父件失败/零落定/撤销后，其计划需求不得继续占住共享份额。</para>
    /// </summary>
    internal static Dictionary<string, decimal>? TryComputeBusinessPrefixes(
        DomainSolveRequest request,
        ConstraintContext constraints,
        string parentKey,
        IReadOnlyCollection<string> childKeys)
    {
        var orderByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var demand in request.LogicalProductionDemands ?? new List<LogicalProductionDemand>())
        {
            if (demand?.LogicalDemandKey is { Length: > 0 } key)
            {
                orderByKey.TryAdd(key, demand.DemandSequence);
            }
        }

        var hasMyOrder = orderByKey.TryGetValue(parentKey, out var myOrder);

        var result = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var child in childKeys)
        {
            decimal sum = 0m;
            foreach (var kv in constraints.CrossMaterialEdges)
            {
                if (!string.Equals(kv.Key.Child, child, StringComparison.Ordinal)) continue;
                if (constraints.CrossMaterialEdgeAmbiguous.Contains(kv.Key) || kv.Value.Count != 1) return null;

                var edge = kv.Value[0];
                if (edge.RequiredQty <= 0m) continue;

                var isSelf = string.Equals(kv.Key.Parent, parentKey, StringComparison.Ordinal);
                if (isSelf)
                {
                    // 本父件自己的必要量：按边需求计入（尚未提交，属当前候选的计划预留）。
                    // 只有本父件消费该子件 ⇒ 不需要业务顺序，直接可算。
                    sum += edge.RequiredQty;
                    continue;
                }

                // 有其它父件参与同一子件 ⇒ 必须有可证明的业务顺序及前序已提交量。
                if (!hasMyOrder) return null;
                if (!orderByKey.TryGetValue(kv.Key.Parent, out var parentOrder)) return null;

                // 同序并列 ⇒ 无法判定谁先 ⇒ 不猜，整体回落保守口径。
                if (parentOrder == myOrder) return null;

                if (parentOrder < myOrder)
                {
                    // 0号位 v2.19 §2.2：前序父件只累计**真实已提交**量；
                    // 失败/零落定/撤销的计划需求不得继续占位（否则 B 会为已释放的 A 份额让路）。
                    if (constraints.SharedSupplyCommittedByEdge.TryGetValue((kv.Key.Parent, child), out var committed))
                    {
                        sum += committed;
                    }
                }
            }
            result[child] = sum;
        }

        return result;
    }

    /// <summary>
    /// **扣掉「其它父件」之后的可用供给**（0号位 v2.22 §2.1）：
    /// 按来源逐笔减去**除 <paramref name="parentKey"/> 以外**各父件在该子件上的已提交量，
    /// 返回剩余为正的供给事件（保持时间序）。自己的承接**不扣**，否则会把自己的份额当成被别人吃掉。
    ///
    /// <para>P5 的「逐父来源余额」与 §3.1 跨父释放候选共用本方法 —— 只有一份实现，
    /// 不允许各写一遍公式（两份实现必然漂移）。</para>
    /// </summary>
    internal static List<SupplyEvent> AvailableAfterOthers(
        ConstraintContext constraints,
        string childKey,
        string parentKey,
        IReadOnlyList<SupplyEvent> timeline,
        IReadOnlyCollection<string> allParents)
    {
        var available = new List<SupplyEvent>(timeline.Count);
        foreach (var supply in timeline)
        {
            var occupiedByOthers = 0m;
            foreach (var other in allParents)
            {
                if (string.Equals(other, parentKey, StringComparison.Ordinal)) continue;
                if (constraints.SharedSupplyCommittedByParentSource.TryGetValue(
                        (other, childKey, supply.SourceId), out var q) && q > 0m)
                {
                    occupiedByOthers += q;
                }
            }

            var left = supply.Qty - occupiedByOthers;
            if (left > 0m) available.Add(new SupplyEvent(supply.At, left, supply.SourceId));
        }

        return available;
    }

    /// <summary>
    /// **Run 内共享供给索引**（0号位 v2.23 §2.3）。
    ///
    /// <para>问题：P5 每个 child 都要扫一遍 `SharedSupplyConsumedBySource` /
    /// `SharedSupplyCommittedByParentSource` 全字典，`AvailableAfterOthers` 还要「每事件 × 每父件」内循环 ⇒
    /// 十万级需求下是二次复杂度。</para>
    ///
    /// <para>本索引**一次建、多处用**：按 child 预聚合「逐父逐来源」与「逐来源合计」，
    /// 之后每次查询都是 O(该 child 的来源数)，与全表规模无关。</para>
    ///
    /// <para><b>生命周期</b>：只读快照。台账写入后必须重建 —— 调用方在每次
    /// `ComputeLedgerReadyTimes` / 候选评价开始时建一次，不跨提交点复用。</para>
    /// </summary>
    internal sealed class SupplyLedgerIndex
    {
        private static readonly IReadOnlyDictionary<(string Parent, string Source), decimal> Empty
            = new Dictionary<(string, string), decimal>();

        private readonly Dictionary<string, Dictionary<(string Parent, string Source), decimal>> _byChildParentSource;
        private readonly Dictionary<string, Dictionary<string, decimal>> _sourceTotalByChild;

        private SupplyLedgerIndex(
            Dictionary<string, Dictionary<(string Parent, string Source), decimal>> byChildParentSource,
            Dictionary<string, Dictionary<string, decimal>> sourceTotalByChild)
        {
            _byChildParentSource = byChildParentSource;
            _sourceTotalByChild = sourceTotalByChild;
        }

        public static SupplyLedgerIndex Build(ConstraintContext constraints)
        {
            var byChildParentSource =
                new Dictionary<string, Dictionary<(string, string), decimal>>(StringComparer.Ordinal);
            var sourceTotalByChild =
                new Dictionary<string, Dictionary<string, decimal>>(StringComparer.Ordinal);

            foreach (var kv in constraints.SharedSupplyCommittedByParentSource)
            {
                if (kv.Value == 0m) continue;
                var child = kv.Key.Child;

                if (!byChildParentSource.TryGetValue(child, out var byPs))
                {
                    byChildParentSource[child] = byPs = new Dictionary<(string, string), decimal>();
                }
                var psKey = (kv.Key.Parent, kv.Key.SourceId);
                byPs[psKey] = byPs.GetValueOrDefault(psKey) + kv.Value;

                if (!sourceTotalByChild.TryGetValue(child, out var bySrc))
                {
                    sourceTotalByChild[child] = bySrc = new Dictionary<string, decimal>(StringComparer.Ordinal);
                }
                bySrc[kv.Key.SourceId] = bySrc.GetValueOrDefault(kv.Key.SourceId) + kv.Value;
            }

            return new SupplyLedgerIndex(byChildParentSource, sourceTotalByChild);
        }

        /// <summary>该 child 的逐父逐来源明细（无记录时返回空表，不做空判断）。</summary>
        public IReadOnlyDictionary<(string Parent, string Source), decimal> ForChild(string childKey)
            => _byChildParentSource.TryGetValue(childKey, out var d) ? d : Empty;

        /// <summary>该 child 在某来源上的**全部父件**已提交合计。</summary>
        public decimal SourceTotal(string childKey, string sourceId)
            => _sourceTotalByChild.TryGetValue(childKey, out var d)
               && d.TryGetValue(sourceId, out var q) ? q : 0m;
    }

    /// <summary>
    /// 索引版 `AvailableAfterOthers`：占用方 = 「该来源全部父件合计 − 本父自己的份额」，
    /// 单次 O(事件数)，不再有「事件 × 父件」内循环。
    /// </summary>
    internal static List<SupplyEvent> AvailableAfterOthers(
        SupplyLedgerIndex index,
        string childKey,
        string parentKey,
        IReadOnlyList<SupplyEvent> timeline)
    {
        var available = new List<SupplyEvent>(timeline.Count);
        var mine = index.ForChild(childKey);

        foreach (var supply in timeline)
        {
            var total = index.SourceTotal(childKey, supply.SourceId);
            var own = mine.TryGetValue((parentKey, supply.SourceId), out var q) ? q : 0m;
            var left = supply.Qty - (total - own);
            if (left > 0m) available.Add(new SupplyEvent(supply.At, left, supply.SourceId));
        }

        return available;
    }

    /// <summary>在可用供给序列上求「累计首次 ≥ <paramref name="required"/>」的时点；凑不够返回 <c>null</c>。</summary>
    internal static DateTime? EarliestReach(IReadOnlyList<SupplyEvent> available, decimal required)
    {
        if (required <= 0m) return available.Count > 0 ? available[0].At : (DateTime?)null;

        decimal cumulative = 0m;
        foreach (var supply in available)
        {
            cumulative += supply.Qty;
            if (cumulative >= required) return supply.At;
        }
        return null;
    }

    /// <summary>
    /// **候选覆盖层原型（v2.21 §3.2）**：在**同一本账**内撤销某个后序父件已提交的共享份额，
    /// 并按业务顺序重放其余已提交父件的逐来源扣量。仅供隔离原型/反例使用，**不接生产 P4**；
    /// 调用方必须在候选失败时自行恢复调用前的三本账（`SharedSupplyCommittedByEdge` /
    /// `SharedSupplyConsumedQty` / `SharedSupplyConsumedBySource`）。
    ///
    /// <para>本方法**不**改 Task、占用、时间线、PI/Stage 量或任何其它状态；只回答
    /// 「若释放 B，账面上 A/B 能各自提交多少」。是否合法释放由上层业务规则裁决。</para>
    /// </summary>
    internal static bool TryReleaseCommittedParent(
        DomainSolveRequest request,
        ConstraintContext constraints,
        string parentKey,
        IReadOnlyList<FinalTaskDraft> currentTasks,
        out Dictionary<string, decimal> releasedByChild,
        out string failure)
    {
        releasedByChild = new Dictionary<string, decimal>(StringComparer.Ordinal);
        failure = string.Empty;

        var children = constraints.CrossMaterialEdges
            .Where(kv => string.Equals(kv.Key.Parent, parentKey, StringComparison.Ordinal))
            .Select(kv => kv.Key.Child)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (children.Count == 0)
        {
            failure = "NO_EDGES";
            return false;
        }

        var release = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var child in children)
        {
            if (constraints.SharedSupplyCommittedByEdge.TryGetValue((parentKey, child), out var qty) && qty > 0m)
            {
                release[child] = qty;
            }
        }
        if (release.Count == 0)
        {
            failure = "NO_COMMITTED";
            return false;
        }

        // ── 0号位 v2.23 §3.1：**只按被释放父件的真实逐来源足迹撤销** ──
        //   旧实现按 DemandSequence 重放全部父件、再用 `AllocateRange(timeline, skip, qty)` 反推
        //   被释放父件「应该」占哪些来源，最后又从总来源账减去这个**推导量**，而逐父明细却按真实足迹整片删
        //   ⇒ 两本账当场分叉（撤 B 扣了 S1 40，A 的明细仍记 S1 40，三本合计还都是 40，校验抓不住）。
        //   现在：只认 `SharedSupplyCommittedByParentSource` 里的真实足迹，逐键校验
        //   「完整 / 非负 / 等于逐父边提交量 / 不超总账记录 / 来源仍在当前 timeline」，
        //   任何一条不满足 ⇒ 整体拒绝并保持基线不变（不按历史重算，不用 `max(0)` 吞差）。
        var releaseFootprint = new Dictionary<(string ChildKey, string SourceId), decimal>();
        foreach (var kv in release)
        {
            var child = kv.Key;
            var releasedQty = kv.Value;

            var footprint = constraints.SharedSupplyCommittedByParentSource
                .Where(x => string.Equals(x.Key.Parent, parentKey, StringComparison.Ordinal)
                            && string.Equals(x.Key.Child, child, StringComparison.Ordinal)
                            && x.Value != 0m)
                .ToList();

            if (footprint.Count == 0)
            {
                failure = "SOURCE_FOOTPRINT_MISSING:" + child;
                return false;
            }

            if (footprint.Any(x => x.Value < 0m))
            {
                failure = "SOURCE_FOOTPRINT_NEGATIVE:" + child;
                return false;
            }

            var footprintSum = footprint.Sum(x => x.Value);
            if (Math.Abs(footprintSum - releasedQty) > 0.0001m)
            {
                failure = $"SOURCE_FOOTPRINT_MISMATCH:{child}({footprintSum}/{releasedQty})";
                return false;
            }

            var liveSources = new HashSet<string>(
                BuildTimelineForDemand(request, currentTasks, child).Select(e => e.SourceId),
                StringComparer.Ordinal);

            foreach (var row in footprint)
            {
                var recorded = constraints.SharedSupplyConsumedBySource
                    .GetValueOrDefault((child, row.Key.SourceId));
                if (recorded + 0.0001m < row.Value)
                {
                    failure = $"SOURCE_LEDGER_UNDERFLOW:{child}/{row.Key.SourceId}({recorded}/{row.Value})";
                    return false;
                }
                if (!liveSources.Contains(row.Key.SourceId))
                {
                    failure = $"SOURCE_NOT_LIVE:{child}/{row.Key.SourceId}";
                    return false;
                }

                var key = (child, row.Key.SourceId);
                releaseFootprint[key] = releaseFootprint.GetValueOrDefault(key) + row.Value;
            }
        }

        // 全部校验通过后才动账（失败时上面已 return，任何一本账都没被改过）。
        foreach (var kv in releaseFootprint)
        {
            var current = constraints.SharedSupplyConsumedBySource.GetValueOrDefault(kv.Key);
            var left = current - kv.Value;
            if (left > 0m) constraints.SharedSupplyConsumedBySource[kv.Key] = left;
            else constraints.SharedSupplyConsumedBySource.Remove(kv.Key);
        }

        // v2.22 §2.1：逐父 + 逐来源账同点撤销 —— 被释放父件在该子件上的全部来源足迹清空。
        foreach (var child in release.Keys)
        {
            var stale = constraints.SharedSupplyCommittedByParentSource
                .Where(kv => string.Equals(kv.Key.Parent, parentKey, StringComparison.Ordinal)
                             && string.Equals(kv.Key.Child, child, StringComparison.Ordinal))
                .Select(kv => kv.Key)
                .ToList();
            foreach (var key in stale) constraints.SharedSupplyCommittedByParentSource.Remove(key);
        }

        foreach (var kv in release)
        {
            constraints.SharedSupplyCommittedByEdge.Remove((parentKey, kv.Key));
            var current = constraints.SharedSupplyConsumedQty.GetValueOrDefault(kv.Key);
            var left = current - kv.Value;
            if (left > 0m) constraints.SharedSupplyConsumedQty[kv.Key] = left;
            else constraints.SharedSupplyConsumedQty.Remove(kv.Key);
            releasedByChild[kv.Key] = kv.Value;
        }

        return true;
    }

    /// <summary>
    /// 按父件顺序计算齐套时点。
    /// </summary>
    /// <param name="parentsInOrder">父件必要量（**顺序即消费顺序**；合成夹具可明确 A 优先）。</param>
    /// <param name="timeline"><see cref="BuildTimeline"/> 的结果。</param>
    internal static bool TryComputeReadyTimes(
        IReadOnlyList<ParentNeed> parentsInOrder,
        IReadOnlyList<SupplyEvent> timeline,
        out Dictionary<string, DateTime> readyAt,
        out IReadOnlyList<SupplyLedgerRow> ledger,
        out IReadOnlyList<string> failures)
    {
        readyAt = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        var failing = new List<string>();

        decimal cumulative = 0m;
        var eventIndex = 0;

        decimal prefixRequired = 0m;
        foreach (var parent in parentsInOrder)
        {
            prefixRequired += parent.RequiredQty;

            while (eventIndex < timeline.Count && cumulative < prefixRequired)
            {
                cumulative += timeline[eventIndex].Qty;
                eventIndex++;
            }

            if (cumulative < prefixRequired)
            {
                failing.Add($"{parent.ParentKey}:K06_SHARED_SUPPLY_UNREACHED({cumulative}/{prefixRequired})");
                continue;
            }

            // 齐套时点 = 达到该父件前缀必要量的那个供给事件时点 + 该父件适用 LT。
            var reachedAt = timeline[eventIndex - 1].At;
            readyAt[parent.ParentKey] = reachedAt.AddMinutes((double)parent.LagMinutes);
        }

        // 台账：每个供给事件时点的累计量 + 该时点已齐套的父件（按时间聚合）。
        var rows = new List<SupplyLedgerRow>();
        var readyByTime = readyAt
            .Select(kv => (At: kv.Value, Parent: kv.Key))
            .OrderBy(x => x.At)
            .ThenBy(x => x.Parent, StringComparer.Ordinal)
            .ToList();

        decimal running = 0m;
        var readyCursor = 0;
        foreach (var e in timeline)
        {
            running += e.Qty;
            var readyHere = new List<string>();
            while (readyCursor < readyByTime.Count && readyByTime[readyCursor].At <= e.At)
            {
                readyHere.Add(readyByTime[readyCursor].Parent);
                readyCursor++;
            }
            rows.Add(new SupplyLedgerRow(e.At, running, readyHere));
        }

        ledger = rows;
        failures = failing;
        return failing.Count == 0;
    }
}
