using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Shared.Models;

namespace LPS.APS.Scheduling.Solvers;

/// <summary>
/// **K07 生产候选适配器开关**（0号位 执行函 v2.8 §2.2「新路径接入隔离生产入口：先 P2 正排与倒排」）。
///
/// <para><b>默认 <see cref="Off"/></b>：P2 走既有 <c>CalendarSlotLocator</c> / <c>IsWithinCalendar</c>+
/// <c>HasConflict</c>，程序集行为逐字不变。</para>
/// <para><b><see cref="Forward"/></b>：正排入口改走统一原语 <see cref="SlotSearch"/> 产出候选，
/// 倒排保持旧判据。</para>
/// <para><b><see cref="Both"/></b>：正排 + 倒排都走统一原语（倒排只做「给定窗口是否合法」的原语复核）。</para>
///
/// <para><b>只由内部注入启用</b>：无环境变量开关、无生产参数、不落库。v2.8 明确「仍不授权正式启用」，
/// 这里只提供可切换路径供合成夹具实际执行 <c>SolveAsync</c> 验证，默认关闭。</para>
internal enum K07AdapterMode
{
    Off,
    Forward,
    Both
}

/// <summary>一次适配器结论：<see cref="Slot"/> 为已证合法槽（非法时 null）；<see cref="Outcome"/> 为统一原语四类。</summary>
internal sealed class K07AdapterOutcome
{
    internal required SlotOutcome Outcome { get; init; }

    internal TimeWindow? Slot { get; init; }

    internal required string Evidence { get; init; }

    internal bool Legal => Outcome == SlotOutcome.Legal && Slot.HasValue;

    /// <summary>
    /// 带 `SlotSetupContext` 时该候选的**前侧/后侧 Setup 分钟数**（0号位 v2.16 §K07）。
    /// <para>⚠ 语义：此时 <see cref="Slot"/>.Start **已含前侧 Setup**（加工开始时刻）；
    /// 生产调用方若按「Slot.Start 不含 Setup」的旧约定消费，必须换算 `freeStart = Start − SetupBefore`，
    /// 否则任务会整体后移一个 Setup 时长。</para>
    /// </summary>
    internal decimal? SetupBeforeMinutes { get; init; }

    internal decimal? SetupAfterMinutes { get; init; }
}

/// <summary>
/// **K07 统一原语在生产入口的消费适配层**（v2.8 §2.2 / §3 Q07）。
///
/// <para><b>Q07 边界</b>：「K07 负责合法候选生成 AND 正确消费/适配既有选择逻辑」——
/// 本类只回答「这台资源在 [起点, 时长] 下最早合法槽在哪」与「给定窗口是否合法」，
/// **不做**跨资源择优、不产 Task、不改占用、不写批身份；择优仍由
/// <c>PhaseTwoInitialScheduler</c> 既有评分次序（按期 → 偏好 → 完成更早）执行。</para>
///
/// <para><b>不用「时长 &gt; 最长窗」判不可行</b>：单窗不足但累计够时返回
/// <see cref="SlotOutcome.CrossWindowSemanticsUnverified"/>，**不静默跨窗**——
/// P2 正排/倒排的 <c>AllowCrossWindow</c> 恒为 false（跨窗只在 Phase4 一次性重试里开）。</para>
///
/// <para><b>已知技术边界（如实写明，不隐藏）</b>：<see cref="SlotRequest.DurationHours"/> 是 decimal 小时，
/// 由 <see cref="TimeSpan.Ticks"/> 精确换算；而原语内部再用 <c>TimeSpan.FromHours(double)</c> 落回时间轴，
/// 亚 tick 量级可能有 1 tick 以内偏差。因此本类**返回的槽终点一律按调用方原始 <see cref="TimeSpan"/> 重算**，
/// 并以精确 ticks 复核日历/占用边界（见 <see cref="LocateForward"/>）。</para>
/// </summary>
internal static class K07SlotAdapter
{
    /// <summary>
    /// 正排：返回「最早一个能完整落在单个合法工作片内」的候选（P2 口径，不跨窗）。
    ///
    /// <para>与 <c>CalendarSlotLocator.Locate</c> 同一语义：从 <paramref name="earliestStart"/> 起，
    /// 找占用表里最早可行起点，且该段必须整体落在某个日历窗内。</para>
    /// </summary>
    internal static K07AdapterOutcome LocateForward(
        DateTime earliestStart,
        TimeSpan duration,
        int resourceId,
        List<TimeWindow> calendar,
        List<TimeWindow>? occupancy,
        bool allowCrossWindow = false,
        IReadOnlyList<SlotOccupancyEntry>? occupancyEntries = null,
        SlotSetupContext? setup = null,
        int maxCandidatesPerResource = 1)
    {
        if (duration < TimeSpan.Zero)
        {
            return new K07AdapterOutcome
            {
                Outcome = SlotOutcome.InsufficientWork,
                Slot = null,
                Evidence = "时长为负 ⇒ 输入非法（不是排不下）"
            };
        }

        if (duration == TimeSpan.Zero)
        {
            // 零时长：旧实现返回 [earliestStart, earliestStart] 且只要落在日历内即放行。
            var zeroLegal = calendar.Any(c => c.Start <= earliestStart && c.End >= earliestStart);
            return new K07AdapterOutcome
            {
                Outcome = zeroLegal ? SlotOutcome.Legal : SlotOutcome.NoCalendar,
                Slot = zeroLegal ? new TimeWindow(earliestStart, earliestStart) : null,
                Evidence = zeroLegal ? "零时长 ⇒ 零长槽（落在日历内）" : "零时长但起点不在任何日历窗内"
            };
        }

        var request = new SlotRequest
        {
            DurationHours = ToExactHours(duration),
            ResourceIds = new[] { resourceId },
            EarliestStart = earliestStart,
            Direction = SlotDirection.Forward,
            AllowCrossWindow = allowCrossWindow,
            // v1.31 §6：不再固定 1；默认仍 1（旧调用行为不变），受控入口可要多候选。
            MaxCandidatesPerResource = Math.Max(1, maxCandidatesPerResource)
        };

        var calendars = new Dictionary<int, List<TimeWindow>> { [resourceId] = calendar };
        var entries = occupancyEntries
                      ?? (occupancy ?? new List<TimeWindow>())
                          .Select(w => new SlotOccupancyEntry { Window = w })
                          .ToList();
        var occupancies = new Dictionary<int, List<SlotOccupancyEntry>> { [resourceId] = entries.ToList() };

        var result = SlotSearch.FindSlots(request, calendars, occupancies, setup);
        var rr = result.PerResource.FirstOrDefault();
        if (rr is null)
        {
            return new K07AdapterOutcome
            {
                Outcome = SlotOutcome.NoCalendar,
                Slot = null,
                Evidence = "原语未返回该资源结论（防御性：按输入硬阻断处理）"
            };
        }

        if (rr.Outcome != SlotOutcome.Legal || rr.Candidates.Count == 0)
        {
            return new K07AdapterOutcome
            {
                Outcome = rr.Outcome,
                Slot = null,
                Evidence = rr.Evidence
            };
        }

        var occ = occupancy ?? new List<TimeWindow>();
        foreach (var c in rr.Candidates)
        {
            // 单窗：终点按原始 TimeSpan 重算（见类注释「已知技术边界」）；
            // 跨窗：实际跨越的空闲片终点可能晚于 Start+duration（OFF 不计工时）⇒ 用 c.End。
            var slot = new TimeWindow(c.Start, c.IsCrossWindow ? c.End : c.Start + duration);

            // 原语判定用的是 decimal 小时；逐候选做**精确 ticks** 复核：
            //   单窗候选核整段；跨窗候选核**每个实际使用的窗口片**（v1.31 §6：不再只核单窗）。
            if (!FitsExactly(slot, c.WindowsUsed, calendar, occ))
            {
                continue;
            }

            return new K07AdapterOutcome
            {
                Outcome = SlotOutcome.Legal,
                Slot = slot,
                SetupBeforeMinutes = c.SetupBeforeMinutes,
                SetupAfterMinutes = c.SetupAfterMinutes,
                Evidence = rr.Evidence
                           + (setup is not null
                               ? $"；两侧 Setup 前 {(c.SetupBeforeMinutes?.ToString("G29", System.Globalization.CultureInfo.InvariantCulture) ?? "未知")}min"
                                 + $" / 后 {(c.SetupAfterMinutes?.ToString("G29", System.Globalization.CultureInfo.InvariantCulture) ?? "未知")}min"
                               : string.Empty)
            };
        }

        return new K07AdapterOutcome
        {
            Outcome = SlotOutcome.CrossWindowSemanticsUnverified,
            Slot = null,
            Evidence = "原语给出候选，但精确 ticks 逐片复核全部未通过（亚 tick 边界）⇒ 技术未求解，不采用"
        };
    }

    /// <summary>
    /// **倒排：在 [earliestAllowed, latestEnd] 内找最晚的合法单窗槽**（v2.16 §K07「正倒多候选」）。
    ///
    /// <para>与 <see cref="VerifyWindow"/>（只复核调用方给定窗）的区别：给定窗被占时，
    /// 本方法会**继续往前找**合法槽，而不是直接判不可行。</para>
    ///
    /// <para>语义边界：</para>
    /// <list type="bullet">
    ///   <item>不跨窗（与 P2/P4 同口径）；</item>
    ///   <item>返回**最晚**一个合法候选（倒排锚在 `latestEnd` 侧，越晚越接近交期）；</item>
    ///   <item>**不带 Setup 上下文**：倒排的 Setup 由调用方既有收敛迭代处理（与正排 Off 路径同源），
    ///         本方法只负责几何候选；调用方传入的 `duration` 需已含其当前 Setup 值。</item>
    /// </list>
    /// </summary>
    internal static K07AdapterOutcome LocateBackward(
        DateTime latestEnd,
        TimeSpan duration,
        DateTime earliestAllowed,
        int resourceId,
        List<TimeWindow> calendar,
        List<TimeWindow>? occupancy,
        int maxCandidatesPerResource = 4)
    {
        if (duration <= TimeSpan.Zero || latestEnd <= earliestAllowed)
        {
            return new K07AdapterOutcome
            {
                Outcome = SlotOutcome.InsufficientWork,
                Slot = null,
                Evidence = "倒排输入非法：时长 ≤ 0 或窗口上下界倒置（不是排不下）"
            };
        }

        var request = new SlotRequest
        {
            DurationHours = ToExactHours(duration),
            ResourceIds = new[] { resourceId },
            EarliestStart = earliestAllowed,
            LatestEnd = latestEnd,
            Direction = SlotDirection.Backward,
            AllowCrossWindow = false,
            MaxCandidatesPerResource = Math.Max(1, maxCandidatesPerResource)
        };

        var calendars = new Dictionary<int, List<TimeWindow>> { [resourceId] = calendar };
        var occ = occupancy ?? new List<TimeWindow>();
        var occupancies = new Dictionary<int, List<TimeWindow>> { [resourceId] = occ };

        var result = SlotSearch.FindSlots(request, calendars, occupancies);
        var rr = result.PerResource.FirstOrDefault();
        if (rr is null)
        {
            return new K07AdapterOutcome
            {
                Outcome = SlotOutcome.NoCalendar,
                Slot = null,
                Evidence = "原语未返回该资源结论（防御性：按输入硬阻断处理）"
            };
        }

        if (rr.Outcome != SlotOutcome.Legal || rr.Candidates.Count == 0)
        {
            return new K07AdapterOutcome
            {
                Outcome = rr.Outcome,
                Slot = null,
                Evidence = rr.Evidence
            };
        }

        // 候选已按 Start 升序；倒排取**最晚**一个通过精确复核者。
        for (var i = rr.Candidates.Count - 1; i >= 0; i--)
        {
            var c = rr.Candidates[i];
            var slot = new TimeWindow(c.Start, c.End);
            if (!FitsExactly(slot, c.WindowsUsed, calendar, occ)) continue;

            return new K07AdapterOutcome
            {
                Outcome = SlotOutcome.Legal,
                Slot = slot,
                Evidence = rr.Evidence
            };
        }

        return new K07AdapterOutcome
        {
            Outcome = SlotOutcome.CrossWindowSemanticsUnverified,
            Slot = null,
            Evidence = "原语给出倒排候选，但精确 ticks 逐片复核全部未通过 ⇒ 技术未求解，不采用"
        };
    }

    /// <summary>
    /// 精确 ticks 复核：单窗候选核整段；跨窗候选核每个 `WindowsUsed` 片段
    /// （每片必须在某个日历窗内且不与占用重叠）。
    /// </summary>
    private static bool FitsExactly(
        TimeWindow slot,
        IReadOnlyList<(DateTime Start, DateTime End, decimal Hours)>? windowsUsed,
        List<TimeWindow> calendar,
        List<TimeWindow> occupancy)
    {
        if (windowsUsed is { Count: > 0 })
        {
            foreach (var (start, end, _) in windowsUsed)
            {
                var seg = new TimeWindow(start, end);
                if (!calendar.Any(w => w.Start <= seg.Start && w.End >= seg.End)) return false;
                if (occupancy.Any(o => Overlaps(o, seg))) return false;
            }
            return true;
        }

        return calendar.Any(w => w.Start <= slot.Start && w.End >= slot.End)
               && !occupancy.Any(o => Overlaps(o, slot));
    }

    /// <summary>
    /// 倒排：**给定候选窗口**的合法性复核（不重新搜索）。与旧
    /// <c>IsWithinCalendar &amp;&amp; !HasConflict</c> 同一语义，只是判据统一到原语。
    /// </summary>
    internal static K07AdapterOutcome VerifyWindow(
        TimeWindow candidate,
        int resourceId,
        List<TimeWindow>? calendar,
        List<TimeWindow>? occupancy)
    {
        if (calendar is null || calendar.Count == 0)
        {
            return new K07AdapterOutcome
            {
                Outcome = SlotOutcome.NoCalendar,
                Slot = null,
                Evidence = "该资源无任何合法日历窗 ⇒ 输入硬阻断"
            };
        }

        var duration = candidate.End - candidate.Start;
        if (duration <= TimeSpan.Zero)
        {
            var legal = calendar.Any(c => c.Start <= candidate.Start && c.End >= candidate.End)
                        && !(occupancy ?? new List<TimeWindow>()).Any(o => Overlaps(o, candidate));
            return new K07AdapterOutcome
            {
                Outcome = legal ? SlotOutcome.Legal : SlotOutcome.InsufficientWork,
                Slot = legal ? candidate : null,
                Evidence = legal ? "零/负时长窗口落在日历内且无冲突" : "零/负时长窗口不合法"
            };
        }

        var request = new SlotRequest
        {
            DurationHours = ToExactHours(duration),
            ResourceIds = new[] { resourceId },
            EarliestStart = candidate.Start,
            LatestEnd = candidate.End,
            Direction = SlotDirection.Forward,
            AllowCrossWindow = false,
            MaxCandidatesPerResource = 1
        };

        var calendars = new Dictionary<int, List<TimeWindow>> { [resourceId] = calendar };
        var occupancies = new Dictionary<int, List<TimeWindow>>
        {
            [resourceId] = occupancy ?? new List<TimeWindow>()
        };

        var result = SlotSearch.FindSlots(request, calendars, occupancies);
        var rr = result.PerResource.FirstOrDefault();
        if (rr is null || rr.Outcome != SlotOutcome.Legal || rr.Candidates.Count == 0)
        {
            return new K07AdapterOutcome
            {
                Outcome = rr?.Outcome ?? SlotOutcome.NoCalendar,
                Slot = null,
                Evidence = rr?.Evidence ?? "原语未返回该资源结论"
            };
        }

        var c = rr.Candidates[0];
        if (c.Start != candidate.Start)
        {
            // 给定窗口本身不合法：原语只能给出更晚的起点 ⇒ 该窗口不可用。
            return new K07AdapterOutcome
            {
                Outcome = SlotOutcome.OccupiedNoGap,
                Slot = null,
                Evidence = $"给定窗口不可用；原语最早合法起点为 {c.Start:O}（晚于候选 {candidate.Start:O}）"
            };
        }

        // 精确 ticks 复核（同正排）。
        var exact = calendar.Any(w => w.Start <= candidate.Start && w.End >= candidate.End)
                    && !(occupancy ?? new List<TimeWindow>()).Any(o => Overlaps(o, candidate));
        if (!exact)
        {
            return new K07AdapterOutcome
            {
                Outcome = SlotOutcome.CrossWindowSemanticsUnverified,
                Slot = null,
                Evidence = "原语判合法但精确 ticks 复核未通过（亚 tick 边界）⇒ 不采用"
            };
        }

        return new K07AdapterOutcome
        {
            Outcome = SlotOutcome.Legal,
            Slot = candidate,
            Evidence = rr.Evidence
        };
    }

    /// <summary>
    /// **受控入口：多资源 × 多候选**统一找槽，并逐候选做精确 ticks 复核（跨窗逐片）。
    ///
    /// <para>不做跨资源择优（仍由调用方按冻结目标选）；返回每个资源自己的候选集合。
    /// 精确复核不通过的候选被剔除，不冒充 `Legal`。</para>
    /// </summary>
    internal static SlotResult LocateVerified(
        SlotRequest request,
        IReadOnlyDictionary<int, List<TimeWindow>> calendars,
        IReadOnlyDictionary<int, List<SlotOccupancyEntry>> occupancy,
        SlotSetupContext? setup = null)
    {
        var raw = SlotSearch.FindSlots(request, calendars, occupancy, setup);
        var perResource = new List<SlotResourceResult>(raw.PerResource.Count);

        foreach (var rr in raw.PerResource)
        {
            var cal = calendars.TryGetValue(rr.ResourceId, out var c) ? c : new List<TimeWindow>();
            var occ = (occupancy.TryGetValue(rr.ResourceId, out var e)
                    ? e
                    : new List<SlotOccupancyEntry>())
                .Select(x => x.Window)
                .ToList();

            var verified = rr.Candidates
                .Where(cand => FitsExactly(
                    new TimeWindow(cand.Start, cand.End), cand.WindowsUsed, cal, occ))
                .ToList();

            perResource.Add(new SlotResourceResult
            {
                ResourceId = rr.ResourceId,
                Outcome = verified.Count > 0
                    ? SlotOutcome.Legal
                    : rr.Outcome == SlotOutcome.Legal
                        ? SlotOutcome.CrossWindowSemanticsUnverified
                        : rr.Outcome,
                Candidates = verified,
                FreeHours = rr.FreeHours,
                Evidence = rr.Evidence
                           + (verified.Count != rr.Candidates.Count
                               ? $"；精确复核剔除 {rr.Candidates.Count - verified.Count} 个"
                               : string.Empty)
            });
        }

        return new SlotResult { PerResource = perResource };
    }

    /// <summary>把 TimeSpan 的 ticks **精确**换算成 decimal 小时（不经 double，避免亚 tick 抖动）。</summary>
    private static decimal ToExactHours(TimeSpan span)
        => new decimal(span.Ticks) / TimeSpan.TicksPerHour;

    private static bool Overlaps(TimeWindow a, TimeWindow b)
        => a.Start < b.End && b.Start < a.End;
}

/// <summary>
/// 适配器会话：记录「旧路径 vs 统一原语」的逐次结论（只作诊断正文；参与判定的只有被采用那一侧）。
/// </summary>
internal sealed class K07AdapterSession
{
    internal int ForwardCalls;
    internal int ForwardAgree;
    internal int ForwardEarlier;
    internal int ForwardLater;
    internal int ForwardAdapterOnlyLegal;
    internal int ForwardIllegalOutcome;      // 旧路径有槽但原语判非法（潜在退化，需独立复核）
    internal int ForwardBothNone;

    internal int BackwardCalls;
    internal int BackwardAgree;
    internal int BackwardAdapterOnlyLegal;
    internal int BackwardLegacyOnlyLegal;
    internal int BackwardBothIllegal;

    // ── P2 生产调用点（带产品身份 / 两侧 Setup，经 `FindSlotWithAdapter`）：只计「有没有找到」──
    //   本口径下旧路径**不并行计算**（Off 才走旧路径），故无可比对的第二个结论 ——
    //   记录它只是为了让受控启用时有自报，不冒充一致性统计。
    internal int ForwardSetupContextCalls;
    internal int ForwardSetupContextMiss;

    internal int Records => ForwardCalls + BackwardCalls + ForwardSetupContextCalls;

    /// <summary>P2 生产调用点（`FindSlotWithAdapter`）的每次结论。<paramref name="adapterLegal"/> = 是否给出合法槽。</summary>
    internal void RecordForwardSetupContext(bool adapterLegal)
    {
        ForwardSetupContextCalls++;
        if (!adapterLegal) ForwardSetupContextMiss++;
    }

    /// <summary>正排：<paramref name="legacy"/> 为旧路径结果（只读比对），<paramref name="adapter"/> 为统一原语结论（实际采用）。</summary>
    internal void RecordForward(TimeWindow? legacy, K07AdapterOutcome adapter)
    {
        ForwardCalls++;
        if (legacy.HasValue && adapter.Legal)
        {
            if (legacy.Value.Start == adapter.Slot!.Value.Start && legacy.Value.End == adapter.Slot.Value.End)
                ForwardAgree++;
            else if (adapter.Slot.Value.Start < legacy.Value.Start)
                ForwardEarlier++;
            else
                ForwardLater++;
        }
        else if (legacy.HasValue)
        {
            // 旧路径有槽、原语没槽：Legal 不可能（上面已覆盖）⇒ 必是四类非法之一。
            ForwardIllegalOutcome++;
        }
        else if (adapter.Legal)
        {
            ForwardAdapterOnlyLegal++;
        }
        else
        {
            ForwardBothNone++;
        }
    }

    /// <summary>倒排：<paramref name="legacyLegal"/> 为旧判据结论（只读比对），<paramref name="adapter"/> 为统一原语复核（实际采用）。</summary>
    internal void RecordBackward(bool legacyLegal, K07AdapterOutcome adapter)
    {
        BackwardCalls++;
        if (legacyLegal && adapter.Legal) BackwardAgree++;
        else if (!legacyLegal && adapter.Legal) BackwardAdapterOnlyLegal++;
        else if (legacyLegal) BackwardLegacyOnlyLegal++;
        else BackwardBothIllegal++;
    }

    internal string Summary()
        => $"正排 {ForwardCalls} 次：同槽 {ForwardAgree} / 更早 {ForwardEarlier} / 更晚 {ForwardLater} / "
           + $"仅原语有槽 {ForwardAdapterOnlyLegal} / 旧有槽但原语判非法 {ForwardIllegalOutcome} / "
           + $"两侧无槽 {ForwardBothNone}；"
           + $"倒排 {BackwardCalls} 次：一致 {BackwardAgree} / 仅原语合法 {BackwardAdapterOnlyLegal} / "
           + $"仅旧判据合法 {BackwardLegacyOnlyLegal} / 两侧非法 {BackwardBothIllegal}；"
           + $"P2 产品身份找槽 {ForwardSetupContextCalls} 次：给槽 {ForwardSetupContextCalls - ForwardSetupContextMiss} / "
           + $"无槽(含两侧Setup不可证/未找到) {ForwardSetupContextMiss}";
}
