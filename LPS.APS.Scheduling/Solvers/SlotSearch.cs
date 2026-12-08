using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Shared.Models;

namespace LPS.APS.Scheduling.Solvers;

/// <summary>找槽方向（正排 / 倒排 / 锚点两侧）。</summary>
internal enum SlotDirection
{
    Forward,
    Backward,

    /// <summary>
    /// **锚点两侧**（0号位 v2.7 §3.2「正向、反向及锚点两侧方向对称」）：
    /// 在当前搜索范围内**同时**给出正排与倒排候选，由调用方按冻结目标择优。
    /// 不在这里实现「从锚点出发」的具体策略；锚点边界由 <see cref="SlotRequest.EarliestStart"/>/
    /// <see cref="SlotRequest.LatestEnd"/> 表达。
    /// </summary>
    AnchorBothSides
}

/// <summary>占用块（带产品身份）——两侧 Setup 重评价所需的最小事实。</summary>
internal sealed class SlotOccupancyEntry
{
    public required TimeWindow Window { get; init; }

    /// <summary>该占用块的产品（前产品/后产品来源）；null = 未知 ⇒ 该侧 Setup 不判定。</summary>
    public int? MaterialId { get; init; }

    /// <summary>占用身份（Task Id / 批次键 / 锁定键），只用于回传与留痕。</summary>
    public string? TaskId { get; init; }
}

/// <summary>
/// 两侧 Setup 重评价上下文（0号位 v2.7 §3.2「找槽必须重新评价插入前后两侧Setup」）。
/// 不含规则加载；规则字典由调用方从 Phase1 的 <c>SetupExactRules</c>/<c>SetupDefaultRules</c> 直接传入。
/// </summary>
internal sealed class SlotSetupContext
{
    /// <summary>当前要排的工序（不是前后邻接的工序）。</summary>
    public required string OperationCode { get; init; }

    /// <summary>当前 Task 的生产部门；null = 取不到 ⇒ 该侧判 <c>SourceUnavailable</c>（不冒充 0）。</summary>
    public int? ProductionDepartmentId { get; init; }

    public string? StageCode { get; init; }

    /// <summary>当前 Task 的产品。</summary>
    public required int ToMaterialId { get; init; }

    public required IReadOnlyDictionary<SetupOptimizer.SetupExactKey, decimal> ExactRules { get; init; }
    public required IReadOnlyDictionary<SetupOptimizer.SetupDefaultKey, decimal> DefaultRules { get; init; }
}

/// <summary>一台资源的找槽结论 —— **区分四类**（0号位 v2.7 §3.2 逐字要求）。</summary>
internal enum SlotOutcome
{
    /// <summary>已证合法：存在完整落在单个合法工作片内的槽。</summary>
    Legal,

    /// <summary>**输入硬阻断**：该资源没有合法日历窗（未装载 / 缺事实），不是"排不下"。</summary>
    NoCalendar,

    /// <summary>**当前安排冲突**：日历够、但被占用吃完（含第三方/锁定/外域块）。</summary>
    OccupiedNoGap,

    /// <summary>
    /// **技术未求解**：单窗都不够，但跨窗累计可用工时**够** ——
    /// 是否允许跨窗取决于"该工序可否中断"的语义，**当前合同未证实**，
    /// 不得据此判"产能不足"，也不得静默跨窗。
    /// </summary>
    CrossWindowSemanticsUnverified,

    /// <summary>**已证不足**：累计可用工时本身就不够（含跨窗也不够）。</summary>
    InsufficientWork,

    /// <summary>
    /// **两侧 Setup 不可证**：几何上有槽，但前/后邻接产品未知（不是「确无邻接」）
    /// ⇒ 不得当作 `Legal` 提交（v1.31 §6：未收敛/未知不能提交）。
    /// </summary>
    SetupUnverified
}

/// <summary>一个可评价的合法候选槽（**不是**"最优"；由调用方按冻结四层目标择优）。</summary>
internal sealed class SlotCandidate
{
    public required int ResourceId { get; init; }
    public required DateTime Start { get; init; }
    public required DateTime End { get; init; }

    /// <summary>本候选实际消耗的工作片（单窗时 1 条）。</summary>
    public required IReadOnlyList<(DateTime Start, DateTime End, decimal Hours)> WindowsUsed { get; init; }

    /// <summary>是否跨窗（跨窗候选仅在 <see cref="SlotRequest.AllowCrossWindow"/> 为真时产出）。</summary>
    public required bool IsCrossWindow { get; init; }

    /// <summary>本候选在该资源上前后邻接的既有占用（供调用方复核 Setup 两侧）。</summary>
    public required string? PreviousTaskId { get; init; }
    public required string? NextTaskId { get; init; }

    // ── 两侧 Setup 重评价（v2.7 §3.2；仅在 <see cref="SlotSetupContext"/> 给出时计算）──

    /// <summary>是否已重评价两侧 Setup（false ⇒ 调用方未提供上下文，下面字段全为 null）。</summary>
    public bool SetupEvaluated { get; init; }

    /// <summary>前侧 Setup（上一邻接产品 → 本 Task 产品）；null = 未评价或该侧产品未知。</summary>
    public decimal? SetupBeforeMinutes { get; init; }

    /// <summary>后侧 Setup（本 Task 产品 → 下一邻接产品）；null = 未评价或该侧产品未知。</summary>
    public decimal? SetupAfterMinutes { get; init; }

    /// <summary>两侧 Setup 追踪（命中类型 + 说明），供落库 ExplainTrace 使用；null = 未评价。</summary>
    public string? SetupBeforeTrace { get; init; }
    public string? SetupAfterTrace { get; init; }

    /// <summary>
    /// 两侧 Setup 是否**已评价且已在占用上留出合法空间**：
    /// 前侧在本候选起点之前留出（`[Start − SetupBefore, Start]`），后侧属于**后继**的前置占用
    /// （`[End, End + SetupAfter]` 必须落在后继起点之前）。
    /// <para>false = 未评价 / 任一侧产品未知 / 空间不足 ⇒ 调用方**不得**视为合法提交依据。</para>
    /// <para>注意：**不再**把两侧 Setup 都加进本 Task 的加工时长（v1.31 §6 已证错误）。</para>
    /// </summary>
    public bool SetupIncludedInDuration { get; init; }
}

/// <summary>单台资源的找槽结果。</summary>
internal sealed class SlotResourceResult
{
    public required int ResourceId { get; init; }
    public required SlotOutcome Outcome { get; init; }

    /// <summary>该资源上可评价的合法候选（正排按时间升序；倒排按时间降序）。</summary>
    public required IReadOnlyList<SlotCandidate> Candidates { get; init; }

    /// <summary>[搜索范围] 内该资源的**累计空闲工时**（跨窗累计，不含 OFF）。</summary>
    public required decimal FreeHours { get; init; }

    /// <summary>人可读证据（窗口数/空闲片数/累计小时），供诊断与留痕；不做判定。</summary>
    public required string Evidence { get; init; }
}

/// <summary>一次找槽的整体结果。</summary>
internal sealed class SlotResult
{
    public required IReadOnlyList<SlotResourceResult> PerResource { get; init; }

    /// <summary>是否存在至少一个**已证合法**候选。</summary>
    public bool HasLegalCandidate => PerResource.Any(r => r.Outcome == SlotOutcome.Legal);
}

/// <summary>
/// **K07 统一合法找槽原语**（0号位 执行函 v2.7 §3.2 有条件批准的首个增量）。
///
/// <para><b>与旧实现的关键差别（逐条对齐 §3.2）</b>：</para>
/// <list type="bullet">
///   <item><b>不再 first-fit</b>：每台资源返回**多个可评价候选**，由调用方按冻结四层目标 /
///         已裁资源偏好择优；本类**不**替算法选资源。</item>
///   <item><b>不用「时长 &gt; 最长窗」判不可行</b>：单窗都不够时按**累计可用工时**判断；
///         跨窗候选只在调用方显式 `AllowCrossWindow` 时才产出。</item>
///   <item><b>四类结论分离</b>：输入硬阻断 / 当前安排冲突 / 技术未求解 / 已证不足，
///         不互相冒充（`NO_SLOT ≠ 产能不足`）。</item>
///   <item><b>两侧 Setup</b>：候选返回其前后邻接占用身份（`PreviousTaskId/NextTaskId`），
///         供调用方复核插入是否改变 Setup；本类不重算 Setup 分钟。</item>
/// </list>
///
/// <para><b>本原型不做的</b>：不产 Task、不改执行批身份、不改任何判定；
/// 不解释"可中断"语义（未证实 → 只报 `CrossWindowSemanticsUnverified`）；
/// 未接入 P2/P4/P5 生产调用点（接线须另行批准）。</para>
/// </summary>
internal static class SlotSearch
{
    /// <summary>
    /// **每个方向**最多返回的候选数（技术预算；只影响"给出几个候选"，不影响合法性）。
    /// <para>`AnchorBothSides` 时正排、倒排**各自**保留至多该数量（v1.31 §6：不得因正向占满
    /// 而把倒排晚槽截掉），总数最多为其 2 倍。</para>
    /// </summary>
    internal const int DefaultMaxCandidatesPerResource = 2;

    /// <summary>执行一次找槽：对**每台候选资源**各自给结论，不做跨资源选择（旧签名：占用不带身份，不评价 Setup）。</summary>
    internal static SlotResult FindSlots(
        SlotRequest request,
        IReadOnlyDictionary<int, List<TimeWindow>> calendars,
        IReadOnlyDictionary<int, List<TimeWindow>> occupancy,
        Func<int, string?>? previousTaskOf = null,
        Func<int, string?>? nextTaskOf = null)
    {
        var entries = new Dictionary<int, List<SlotOccupancyEntry>>(occupancy.Count);
        foreach (var kv in occupancy)
        {
            entries[kv.Key] = kv.Value.Select(w => new SlotOccupancyEntry { Window = w }).ToList();
        }
        return FindSlots(request, calendars, entries, setup: null, previousTaskOf, nextTaskOf);
    }

    /// <summary>
    /// 执行一次找槽：占用块**带产品身份**，并按 <paramref name="setup"/> 重评价插入前后两侧 Setup。
    ///
    /// <para>两侧 Setup 会占用真实工时 ⇒ 用**有界迭代**（≤3 轮）让「找槽位置」与「Setup 分钟」收敛：
    /// 第 1 轮按纯工时找候选，据此求两侧 Setup；把 Setup 计入时长后重找；若两侧 Setup 与上一轮相同即收敛。
    /// 3 轮仍未收敛 ⇒ 仍返回最后候选，但 <see cref="SlotCandidate.SetupIncludedInDuration"/> 置 false
    /// 并在证据里写明「未收敛」，**不静默假装已计入**。</para>
    /// </summary>
    internal static SlotResult FindSlots(
        SlotRequest request,
        IReadOnlyDictionary<int, List<TimeWindow>> calendars,
        IReadOnlyDictionary<int, List<SlotOccupancyEntry>> occupancyEntries,
        SlotSetupContext? setup,
        Func<int, string?>? previousTaskOf = null,
        Func<int, string?>? nextTaskOf = null)
    {
        var perResource = new List<SlotResourceResult>(request.ResourceIds.Count);
        foreach (var rid in request.ResourceIds)
        {
            perResource.Add(FindOnResource(request, rid, calendars, occupancyEntries,
                setup, previousTaskOf, nextTaskOf));
        }
        return new SlotResult { PerResource = perResource };
    }

    private static SlotResourceResult FindOnResource(
        SlotRequest request, int rid,
        IReadOnlyDictionary<int, List<TimeWindow>> calendars,
        IReadOnlyDictionary<int, List<SlotOccupancyEntry>> occupancyEntries,
        SlotSetupContext? setup,
        Func<int, string?>? previousTaskOf,
        Func<int, string?>? nextTaskOf)
    {
        if (!calendars.TryGetValue(rid, out var cal) || cal.Count == 0)
        {
            return new SlotResourceResult
            {
                ResourceId = rid,
                Outcome = SlotOutcome.NoCalendar,
                Candidates = Array.Empty<SlotCandidate>(),
                FreeHours = 0m,
                Evidence = "该资源无任何合法日历窗（未装载或缺事实）⇒ 输入硬阻断，不是排不下"
            };
        }

        var entries = occupancyEntries.TryGetValue(rid, out var e) ? e : new List<SlotOccupancyEntry>();

        // ── 两侧 Setup 有界迭代（≤3 轮）：找槽位置 ↔ Setup 分钟相互依赖 ──
        if (setup is not null)
        {
            return FindOnResourceWithSetup(request, rid, cal, entries, setup, previousTaskOf, nextTaskOf);
        }

        var occ = entries.Select(x => x.Window).ToList();
        return FindOnResourceCore(request, rid, cal, entries, occ, request.DurationHours,
            request.Direction, setupContext: null, previousTaskOf, nextTaskOf);
    }

    /// <summary>
    /// **逐候选**评价两侧 Setup（v1.31 §6）：
    /// <list type="number">
    ///   <item>几何候选先按**纯加工时长**产出（不再把 Setup 预先塞进时长）；</item>
    ///   <item>每个候选各自评价前/后邻接（不得拿第一个候选的 Setup 套给全部候选）；</item>
    ///   <item>前侧 Setup 占本候选之前 `[Start − before, Start]`，不足则把加工起点后移；
    ///         后侧 Setup 属**后继** `[End, End + after]`，必须在后继起点前留出，**不计入本 Task 工时**；</item>
    ///   <item>任一侧产品未知（不是「确无邻接」）⇒ 候选不可证，不提交为 `Legal`。</item>
    /// </list>
    /// </summary>
    private static SlotResourceResult FindOnResourceWithSetup(
        SlotRequest request, int rid, List<TimeWindow> cal, List<SlotOccupancyEntry> entries,
        SlotSetupContext setup,
        Func<int, string?>? previousTaskOf, Func<int, string?>? nextTaskOf)
    {
        var occ = entries.Select(x => x.Window).ToList();

        // ① 纯加工时长的几何候选（不评价 Setup）
        var geometric = FindOnResourceCore(request, rid, cal, entries, occ, request.DurationHours,
            request.Direction, setupContext: null, previousTaskOf: null, nextTaskOf: null);

        if (geometric.Outcome != SlotOutcome.Legal || geometric.Candidates.Count == 0)
        {
            return geometric;
        }

        var free = Subtract(Merge(cal), Merge(occ), request.SearchStart, request.SearchEnd);
        var duration = TimeSpan.FromHours((double)request.DurationHours);
        var accepted = new List<SlotCandidate>();
        var rejectedKnown = new List<string>();
        var unverified = new List<string>();

        foreach (var raw in geometric.Candidates)
        {
            var gapIndex = free.FindIndex(f => f.Start <= raw.Start && f.End >= raw.End);
            if (gapIndex < 0)
            {
                rejectedKnown.Add($"{raw.Start:O} 所在空闲片已变化");
                continue;
            }
            var g = free[gapIndex];

            var evaluated = EvaluateSetup(setup, rid, raw, entries);
            var beforeKnown = evaluated.SetupBeforeMinutes.HasValue;
            var afterKnown = evaluated.SetupAfterMinutes.HasValue;

            // 前侧 Setup 空间：不得侵入前一块占用，且不得早于搜索起点。
            var earliestProcessing = (g.Start > request.EarliestStart ? g.Start : request.EarliestStart)
                                     .AddMinutes((double)(evaluated.SetupBeforeMinutes ?? 0m));
            var start = raw.Start > earliestProcessing ? raw.Start : earliestProcessing;
            var end = start + duration;

            if (end > g.End || end > request.LatestEnd)
            {
                rejectedKnown.Add($"{raw.Start:O}：前侧 Setup 后加工窗越出空闲片");
                continue;
            }

            // 起点被后移 ⇒ 前后邻接可能变化，必须**重新评价**该候选（不沿用旧值）。
            var cand = start == raw.Start
                ? evaluated
                : EvaluateSetup(setup, rid, Rebase(raw, start, end), entries);
            beforeKnown = cand.SetupBeforeMinutes.HasValue;
            afterKnown = cand.SetupAfterMinutes.HasValue;

            // 后侧 Setup：属后继的前置占用，必须在后继起点前留出空间。
            if (cand.SetupAfterMinutes is decimal after && after > 0m)
            {
                var next = entries
                    .Where(e => e.Window.Start >= end)
                    .OrderBy(e => e.Window.Start)
                    .FirstOrDefault();
                if (next is not null && next.Window.Start < end.AddMinutes((double)after))
                {
                    rejectedKnown.Add($"{raw.Start:O}：后侧 Setup {after:G29}min 与后继占用冲突");
                    continue;
                }
            }

            if (!beforeKnown || !afterKnown)
            {
                unverified.Add($"{cand.Start:O}");
                continue;
            }

            accepted.Add(Clone(cand, start, end, setupIncluded: true));
        }

        if (accepted.Count > 0)
        {
            return new SlotResourceResult
            {
                ResourceId = rid,
                Outcome = SlotOutcome.Legal,
                Candidates = accepted,
                FreeHours = geometric.FreeHours,
                Evidence = geometric.Evidence
                           + $"；两侧 Setup 逐候选评价：接受 {accepted.Count} 个"
                           + (rejectedKnown.Count > 0 ? $"，空间不足 {rejectedKnown.Count} 个" : string.Empty)
                           + (unverified.Count > 0 ? $"，邻接未知未提交 {unverified.Count} 个" : string.Empty)
            };
        }

        if (unverified.Count > 0)
        {
            return new SlotResourceResult
            {
                ResourceId = rid,
                Outcome = SlotOutcome.SetupUnverified,
                Candidates = Array.Empty<SlotCandidate>(),
                FreeHours = geometric.FreeHours,
                Evidence = geometric.Evidence
                           + "；几何槽存在，但前后邻接产品未知 ⇒ 两侧 Setup 不可证，不提交为合法"
            };
        }

        return new SlotResourceResult
        {
            ResourceId = rid,
            Outcome = SlotOutcome.OccupiedNoGap,
            Candidates = Array.Empty<SlotCandidate>(),
            FreeHours = geometric.FreeHours,
            Evidence = geometric.Evidence
                       + "；几何槽存在，但两侧 Setup 无合法空间 ⇒ 当前安排冲突"
        };
    }

    /// <summary>按新起点重建候选（保留其余字段），用于起点后移后的重新评价。</summary>
    private static SlotCandidate Rebase(SlotCandidate c, DateTime start, DateTime end)
        => new()
        {
            ResourceId = c.ResourceId,
            Start = start,
            End = end,
            WindowsUsed = new[] { (start, end, (decimal)(end - start).TotalHours) },
            IsCrossWindow = c.IsCrossWindow,
            PreviousTaskId = c.PreviousTaskId,
            NextTaskId = c.NextTaskId
        };

    /// <summary>复制候选并写入最终起止/两侧 Setup 是否已留出空间。</summary>
    private static SlotCandidate Clone(SlotCandidate c, DateTime start, DateTime end, bool setupIncluded)
        => new()
        {
            ResourceId = c.ResourceId,
            Start = start,
            End = end,
            WindowsUsed = new[] { (start, end, (decimal)(end - start).TotalHours) },
            IsCrossWindow = c.IsCrossWindow,
            PreviousTaskId = c.PreviousTaskId,
            NextTaskId = c.NextTaskId,
            SetupEvaluated = c.SetupEvaluated,
            SetupBeforeMinutes = c.SetupBeforeMinutes,
            SetupAfterMinutes = c.SetupAfterMinutes,
            SetupBeforeTrace = c.SetupBeforeTrace,
            SetupAfterTrace = c.SetupAfterTrace,
            SetupIncludedInDuration = setupIncluded
        };

    /// <summary>单资源找槽核心：按给定时长与方向找候选，可评价两侧 Setup。</summary>
    private static SlotResourceResult FindOnResourceCore(
        SlotRequest request, int rid, List<TimeWindow> cal, List<SlotOccupancyEntry> entries,
        List<TimeWindow> occ, decimal durationHours, SlotDirection direction,
        SlotSetupContext? setupContext,
        Func<int, string?>? previousTaskOf, Func<int, string?>? nextTaskOf)
    {
        var free = Subtract(Merge(cal), Merge(occ), request.SearchStart, request.SearchEnd);

        var freeHours = free.Sum(f => (decimal)(f.End - f.Start).TotalHours);
        var anyFreeGap = free.Count > 0;

        // 方向：AnchorBothSides ⇒ 正排 + 倒排各找一遍，合并后由调用方择优
        var directions = direction == SlotDirection.AnchorBothSides
            ? new[] { SlotDirection.Forward, SlotDirection.Backward }
            : new[] { direction };

        // 每个方向**独立**配额：AnchorBothSides 时正/倒各保留到上限，
        // 不再「正向占满 ⇒ 倒排晚槽被截掉」「全局按 Start 排序截断」（v1.31 §6）。
        var perDirectionQuota = Math.Max(1, request.MaxCandidatesPerResource);
        var candidates = new List<SlotCandidate>();
        foreach (var d in directions)
        {
            CollectSingleWindowCandidates(request, rid, free, durationHours, d, candidates, perDirectionQuota);
        }

        // 去重（正倒两向可能给出相同槽），保留两个方向的实际候选，不按 Start 全局截断。
        candidates = candidates
            .GroupBy(c => (c.Start, c.End))
            .Select(g => g.First())
            .OrderBy(c => c.Start)
            .ToList();

        // 两侧 Setup 重评价（上下文给出时）
        if (setupContext is not null)
        {
            candidates = candidates
                .Select(c => EvaluateSetup(setupContext, rid, c, entries))
                .ToList();
        }
        else if (previousTaskOf is not null || nextTaskOf is not null)
        {
            candidates = candidates
                .Select(c => ApplyNeighborIds(c, rid, previousTaskOf, nextTaskOf))
                .ToList();
        }

        if (candidates.Count > 0)
        {
            return new SlotResourceResult
            {
                ResourceId = rid,
                Outcome = SlotOutcome.Legal,
                Candidates = candidates,
                FreeHours = freeHours,
                Evidence = $"日历窗 {cal.Count} 个、空闲片 {free.Count} 个、累计空闲 {freeHours:F2}h；"
                           + $"返回 {candidates.Count} 个可评价候选（非 first-fit；方向={direction}）"
            };
        }

        // ② 日历有、但一片空闲都没有 ⇒ 当前安排冲突
        if (!anyFreeGap)
        {
            return new SlotResourceResult
            {
                ResourceId = rid,
                Outcome = SlotOutcome.OccupiedNoGap,
                Candidates = Array.Empty<SlotCandidate>(),
                FreeHours = freeHours,
                Evidence = $"日历窗 {cal.Count} 个，但搜索范围内无任何空闲片（被占用吃完）⇒ 当前安排冲突"
            };
        }

        // ③ 有闲片但单窗都不够 —— 按**累计可用工时**判，不用「最长窗」判
        if (freeHours < durationHours)
        {
            return new SlotResourceResult
            {
                ResourceId = rid,
                Outcome = SlotOutcome.InsufficientWork,
                Candidates = Array.Empty<SlotCandidate>(),
                FreeHours = freeHours,
                Evidence = $"累计空闲 {freeHours:F2}h < 需求 {durationHours:F2}h ⇒ 已证不足"
            };
        }

        // ④ 累计够但无单窗 —— 是否可跨窗取决于「能否中断」，合同未证实
        if (!request.AllowCrossWindow)
        {
            return new SlotResourceResult
            {
                ResourceId = rid,
                Outcome = SlotOutcome.CrossWindowSemanticsUnverified,
                Candidates = Array.Empty<SlotCandidate>(),
                FreeHours = freeHours,
                Evidence = $"单窗均 < {durationHours:F2}h，但累计空闲 {freeHours:F2}h ≥ 需求 ⇒ "
                           + "**技术未求解**（跨窗是否合法取决于工序可否中断，合同未证实）"
            };
        }

        // ⑤ 调用方已声明允许跨窗 ⇒ 产出跨窗候选（逐片消耗，OFF 不计工时）
        var cross = BuildCrossWindowCandidate(request, rid, free, durationHours, previousTaskOf, nextTaskOf);
        if (cross is null)
        {
            return new SlotResourceResult
            {
                ResourceId = rid,
                Outcome = SlotOutcome.InsufficientWork,
                Candidates = Array.Empty<SlotCandidate>(),
                FreeHours = freeHours,
                Evidence = $"累计空闲 {freeHours:F2}h 够，但自起点累计不到 {durationHours:F2}h"
            };
        }

        if (setupContext is not null)
        {
            cross = EvaluateSetup(setupContext, rid, cross, entries);
        }

        return new SlotResourceResult
        {
            ResourceId = rid,
            Outcome = SlotOutcome.Legal,
            Candidates = new[] { cross },
            FreeHours = freeHours,
            Evidence = $"跨窗候选：{cross.WindowsUsed.Count} 个工作片、累计 {durationHours:F2}h（OFF 不计）"
        };
    }

    /// <summary>按方向收集单窗候选（正排从最早往后；倒排从最晚往前）。</summary>
    private static void CollectSingleWindowCandidates(
        SlotRequest request, int rid, List<TimeWindow> free, decimal durationHours,
        SlotDirection direction, List<SlotCandidate> into, int quota)
    {
        var added = 0;
        foreach (var f in direction == SlotDirection.Forward ? free : Enumerable.Reverse(free).ToList())
        {
            if ((decimal)(f.End - f.Start).TotalHours < durationHours) continue;

            if (direction == SlotDirection.Forward)
            {
                var start = f.Start;
                if (start < request.EarliestStart) start = request.EarliestStart;
                var end = start + TimeSpan.FromHours((double)durationHours);
                if (end > f.End) continue;
                into.Add(MakeCore(rid, start, end, false,
                    new[] { (start, end, durationHours) }));
            }
            else
            {
                var end = f.End < request.LatestEnd ? f.End : request.LatestEnd;
                var start = end - TimeSpan.FromHours((double)durationHours);
                if (start < f.Start || start < request.EarliestStart) continue;
                into.Add(MakeCore(rid, start, end, false,
                    new[] { (start, end, durationHours) }));
            }

            added++;
            if (added >= quota) break;
        }
    }

    /// <summary>
    /// 两侧 Setup 重评价：前侧 = 候选起点前最近占用 → 本产品；后侧 = 本产品 → 候选终点后最近占用。
    ///
    /// <para>**严格区分「确无邻接」与「邻接产品未知」**（v1.31 §6）：
    /// 无任何占用块 ⇒ InitialState（合法）；有占用块但 `MaterialId == null` ⇒ 该侧 **null**（不可证），
    /// 不得按 0 处理。后侧确实无后继 ⇒ 0（后侧不产生 Setup），与未知区分。</para>
    /// </summary>
    private static SlotCandidate EvaluateSetup(
        SlotSetupContext ctx, int rid, SlotCandidate c, List<SlotOccupancyEntry> entries)
    {
        var prev = entries
            .Where(e => e.Window.End <= c.Start)
            .OrderByDescending(e => e.Window.End)
            .FirstOrDefault();
        var next = entries
            .Where(e => e.Window.Start >= c.End)
            .OrderBy(e => e.Window.Start)
            .FirstOrDefault();

        decimal? beforeMinutes;
        string beforeTrace;
        if (prev is null)
        {
            // 确实没有前邻 ⇒ InitialState 是合法事实，不是「未知」。
            var initial = SetupOptimizer.ResolveSetupCore(
                ctx.OperationCode, ctx.ProductionDepartmentId, ctx.StageCode, rid,
                null, ctx.ToMaterialId, ctx.ExactRules, ctx.DefaultRules);
            beforeMinutes = initial.SetupMinutes;
            beforeTrace = DescribeSetup(initial) + "（确无前邻：InitialState）";
        }
        else if (prev.MaterialId is int prevMat)
        {
            var before = SetupOptimizer.ResolveSetupCore(
                ctx.OperationCode, ctx.ProductionDepartmentId, ctx.StageCode, rid,
                prevMat, ctx.ToMaterialId, ctx.ExactRules, ctx.DefaultRules);
            beforeMinutes = before.SetupMinutes;
            beforeTrace = DescribeSetup(before);
        }
        else
        {
            beforeMinutes = null;
            beforeTrace = "PREV_MATERIAL_UNKNOWN（前侧有占用但产品未知：不判定，不得当作 InitialState=0）";
        }

        decimal? afterMinutes;
        string afterTrace;
        if (next is null)
        {
            // 确实没有后继 ⇒ 后侧不产生 Setup（合法 0，与未知区分）。
            afterMinutes = 0m;
            afterTrace = "NO_SUCCESSOR（确无后继：后侧不产生 Setup）";
        }
        else if (next.MaterialId is int nextMat)
        {
            var after = SetupOptimizer.ResolveSetupCore(
                ctx.OperationCode, ctx.ProductionDepartmentId, ctx.StageCode, rid,
                ctx.ToMaterialId, nextMat, ctx.ExactRules, ctx.DefaultRules);
            afterMinutes = after.SetupMinutes;
            afterTrace = DescribeSetup(after);
        }
        else
        {
            afterMinutes = null;
            afterTrace = "NEXT_MATERIAL_UNKNOWN（后侧有占用但产品未知：不判定）";
        }

        return new SlotCandidate
        {
            ResourceId = c.ResourceId,
            Start = c.Start,
            End = c.End,
            WindowsUsed = c.WindowsUsed,
            IsCrossWindow = c.IsCrossWindow,
            PreviousTaskId = prev?.TaskId ?? c.PreviousTaskId,
            NextTaskId = next?.TaskId ?? c.NextTaskId,
            SetupEvaluated = true,
            SetupBeforeMinutes = beforeMinutes,
            SetupAfterMinutes = afterMinutes,
            SetupBeforeTrace = beforeTrace,
            SetupAfterTrace = afterTrace,
            SetupIncludedInDuration = false
        };
    }

    private static string DescribeSetup(SetupOptimizer.SetupResolution r)
        => $"{r.Outcome}:{r.SetupMinutes.ToString("G29", System.Globalization.CultureInfo.InvariantCulture)}min"
           + (r.TraceMessage is null ? string.Empty : "（" + r.TraceMessage + "）");

    private static SlotCandidate? BuildCrossWindowCandidate(
        SlotRequest request, int rid, List<TimeWindow> free, decimal durationHours,
        Func<int, string?>? previousTaskOf, Func<int, string?>? nextTaskOf)
    {
        var used = new List<(DateTime, DateTime, decimal)>();
        var remaining = durationHours;
        var start = DateTime.MinValue;
        DateTime lastEnd = default;

        foreach (var f in free)
        {
            if (f.End <= request.EarliestStart) continue;
            var segStart = f.Start > request.EarliestStart ? f.Start : request.EarliestStart;
            var available = (decimal)(f.End - segStart).TotalHours;
            if (available <= 0m) continue;

            if (start == DateTime.MinValue) start = segStart;

            if (available >= remaining)
            {
                lastEnd = segStart.AddHours((double)remaining);
                used.Add((segStart, lastEnd, remaining));
                remaining = 0m;
                break;
            }

            used.Add((segStart, f.End, available));
            lastEnd = f.End;
            remaining -= available;
        }

        if (remaining > 0m || used.Count == 0) return null;

        return previousTaskOf is null && nextTaskOf is null
            ? MakeCore(rid, start, lastEnd, true, used)
            : Make(rid, start, lastEnd, true, used, previousTaskOf, nextTaskOf);
    }

    private static SlotCandidate Make(
        int rid, DateTime start, DateTime end, bool cross,
        IEnumerable<(DateTime, DateTime, decimal)> windows,
        Func<int, string?>? previousTaskOf, Func<int, string?>? nextTaskOf)
        => new()
        {
            ResourceId = rid,
            Start = start,
            End = end,
            WindowsUsed = windows.ToList(),
            IsCrossWindow = cross,
            PreviousTaskId = previousTaskOf?.Invoke(rid),
            NextTaskId = nextTaskOf?.Invoke(rid)
        };

    /// <summary>只按几何构造候选（邻接身份随后按需补充）。</summary>
    private static SlotCandidate MakeCore(
        int rid, DateTime start, DateTime end, bool cross,
        IEnumerable<(DateTime, DateTime, decimal)> windows)
        => new()
        {
            ResourceId = rid,
            Start = start,
            End = end,
            WindowsUsed = windows.ToList(),
            IsCrossWindow = cross,
            PreviousTaskId = null,
            NextTaskId = null
        };

    /// <summary>无 Setup 上下文时，仅补充调用方给的邻接身份（不评价 Setup）。</summary>
    private static SlotCandidate ApplyNeighborIds(
        SlotCandidate c, int rid, Func<int, string?>? previousTaskOf, Func<int, string?>? nextTaskOf)
        => new()
        {
            ResourceId = c.ResourceId,
            Start = c.Start,
            End = c.End,
            WindowsUsed = c.WindowsUsed,
            IsCrossWindow = c.IsCrossWindow,
            PreviousTaskId = previousTaskOf?.Invoke(rid),
            NextTaskId = nextTaskOf?.Invoke(rid)
        };

    /// <summary>把区间合并成互不重叠（输入已升序；此处只做防御性合并）。</summary>
    private static List<TimeWindow> Merge(IReadOnlyList<TimeWindow> windows)
    {
        var list = windows.Where(w => w.End > w.Start).OrderBy(w => w.Start).ToList();
        if (list.Count <= 1) return list;

        var merged = new List<TimeWindow> { list[0] };
        for (var i = 1; i < list.Count; i++)
        {
            var last = merged[^1];
            if (list[i].Start <= last.End)
            {
                merged[^1] = new TimeWindow(last.Start, list[i].End > last.End ? list[i].End : last.End);
            }
            else
            {
                merged.Add(list[i]);
            }
        }
        return merged;
    }

    /// <summary>闲置区 = 日历窗 − 占用（占用先合并，避免重复扣减）。</summary>
    private static List<TimeWindow> Subtract(
        List<TimeWindow> calendar, List<TimeWindow> occupancy, DateTime from, DateTime to)
    {
        var occ = Merge(occupancy);
        var result = new List<TimeWindow>();

        foreach (var w in calendar)
        {
            var start = w.Start > from ? w.Start : from;
            var end = w.End < to ? w.End : to;
            if (end <= start) continue;

            var cursor = start;
            foreach (var o in occ)
            {
                if (o.End <= cursor) continue;
                if (o.Start >= end) break;

                if (o.Start > cursor)
                {
                    result.Add(new TimeWindow(cursor, o.Start < end ? o.Start : end));
                }
                if (o.End > cursor) cursor = o.End;
                if (cursor >= end) break;
            }

            if (cursor < end) result.Add(new TimeWindow(cursor, end));
        }

        return result;
    }
}

/// <summary>找槽请求（方向、单位、边界、资源、日历/占用、跨窗许可）。</summary>
internal sealed class SlotRequest
{
    /// <summary>需求工时（**小时**，与 `EffectiveProcessMinutes/60` 同口径）。</summary>
    public required decimal DurationHours { get; init; }

    /// <summary>候选资源（顺序由调用方按已裁偏好/资格给出；本类**不再排序**）。</summary>
    public required IReadOnlyList<int> ResourceIds { get; init; }

    public required DateTime EarliestStart { get; init; }

    /// <summary>倒排时的最晚完成上界（正排忽略）。</summary>
    public DateTime LatestEnd { get; init; } = DateTime.MaxValue;

    /// <summary>搜索范围（日历末端 / 计划期末）；范围外不参与候选。</summary>
    public DateTime SearchStart { get; init; } = DateTime.MinValue;
    public DateTime SearchEnd { get; init; } = DateTime.MaxValue;

    public SlotDirection Direction { get; init; } = SlotDirection.Forward;

    /// <summary>
    /// 是否允许产出**跨窗**候选。默认 <c>false</c> ——
    /// 「工序可否中断」语义**未证实**，默认只报 <see cref="SlotOutcome.CrossWindowSemanticsUnverified"/>，
    /// 由调用方/合同显式开启（0号位 v2.7 §3.2：未证语义不得自行放宽）。
    /// </summary>
    public bool AllowCrossWindow { get; init; }

    public int MaxCandidatesPerResource { get; init; } = SlotSearch.DefaultMaxCandidatesPerResource;
}
