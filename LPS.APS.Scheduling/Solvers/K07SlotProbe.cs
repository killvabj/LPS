using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using LPS.APS.Shared.Models;

namespace LPS.APS.Scheduling.Solvers;

/// <summary>探针工作模式。</summary>
internal enum K07ProbeMode
{
    /// <summary>关闭（默认）：零开销、零行为变化。</summary>
    Off,

    /// <summary>只在旧找槽**返回 null** 时复核，分类「为什么没排下」。</summary>
    FailuresOnly,

    /// <summary>旧找槽**成功**时也复核，按 v2.8 §2.1 的独立分类统计新旧差异。</summary>
    CompareAll
}

/// <summary>
/// **新旧比对的独立分类**（0号位 v2.8 §2.1）。
/// 时间不同不等于冲突，旧实现也不能充当正确性 oracle。
/// </summary>
internal enum K07CompareClass
{
    /// <summary>旧合法、新也合法且起点终点相同 ⇒ 同槽一致（仍须复核完整约束，不是全链验收）。</summary>
    SameSlotAgree,

    /// <summary>旧合法、新也合法但位置不同 ⇒ 合法差异，按冻结目标/上下文评价，**非自动冲突**。</summary>
    LegalDifference,

    /// <summary>旧合法、新无合法/未知/预算 ⇒ 潜在退化或未证，独立复核；**不丢掉已知合法见证**。</summary>
    PotentialRegression,

    /// <summary>旧无槽、新合法 ⇒ 新增可行见证候选；独立检查 Setup/WORK/固定块/资格/前置/份额。</summary>
    NewFeasibleCandidate,

    /// <summary>旧/新任一被独立判为非法 ⇒ 硬约束缺陷，立即阻止采用并纠偏（新旧相同也不豁免）。</summary>
    IllegalOutput,

    /// <summary>两侧无结果/未知/预算 ⇒ 保留分类，不能宣称全局不可行。</summary>
    NoConclusiveResult
}

internal static class K07SlotProbe
{
    /// <summary>环境开关：<c>APS_K07_PROBE=1</c> ⇒ FailuresOnly；<c>=all</c> ⇒ CompareAll。</summary>
    internal static K07ProbeMode ModeFromEnvironment { get; } =
        Environment.GetEnvironmentVariable("APS_K07_PROBE") switch
        {
            "1" => K07ProbeMode.FailuresOnly,
            "all" or "All" or "ALL" => K07ProbeMode.CompareAll,
            _ => K07ProbeMode.Off
        };

    /// <summary>注入值优先；<c>null</c> ⇒ 读环境变量。</summary>
    internal static K07ProbeMode ResolveMode(bool? injectedOverride)
        => injectedOverride is null
            ? ModeFromEnvironment
            : injectedOverride.Value ? K07ProbeMode.FailuresOnly : K07ProbeMode.Off;

    internal static K07ProbeMode ResolveMode(K07ProbeMode? injected) => injected ?? ModeFromEnvironment;
}

/// <summary>
/// 一次 <see cref="PhaseTwoInitialScheduler.Schedule"/> 调用的探针会话。
/// 计数器按实例持有，不跨 Run、不跨 Domain 共享。
///
/// <para><b>v2.8 §2.1 约束</b>：本探针**不更新**缓存/候选状态/预算计数/资源占用/共享批/份额/随机序列；
/// 只读副本进出、不产生持久化；分类计数与耗时以外的输出语义必须与关闭时一致。</para>
/// </summary>
internal sealed class K07ProbeSession
{
    private readonly Dictionary<SlotOutcome, int> _counts = new();
    private readonly Dictionary<K07CompareClass, int> _compare = new();
    private readonly List<string> _samples = new();

    // ── 维度分桶（v2.8 §2.1：正/倒、单/多资源、锚点、跨窗、固定/可移动、无日历/空窗/OFF/MISSING 分别统计）──
    private readonly Dictionary<string, Dictionary<K07CompareClass, int>> _byDimension = new(StringComparer.Ordinal);

    /// <summary>本次 Schedule 内被复核的总次数（含空与成功）。</summary>
    internal int Records { get; private set; }

    // ── 历史技术诊断计数（保留，不作为正确性门槛）──

    /// <summary>旧成功且新原语也给 Legal、且起点终点一致。</summary>
    internal int CompareAgree { get; private set; }

    /// <summary>旧返回 null，但新原语给出 Legal ⇒ 旧实现可能漏找。</summary>
    internal int NewLegalLegacyMissed { get; private set; }

    /// <summary>旧成功，但新原语非 Legal 或起点不一致（历史口径，**不是**错误判定）。</summary>
    internal int CompareConflict { get; private set; }

    internal int ClassCount(K07CompareClass cls) => _compare.TryGetValue(cls, out var n) ? n : 0;

    internal IReadOnlyDictionary<K07CompareClass, int> CompareCounts => _compare;
    internal IReadOnlyDictionary<string, Dictionary<K07CompareClass, int>> ByDimension => _byDimension;

    /// <summary>
    /// 复核一次：只读副本进出，**不修改**调用方传入的日历/占用列表。
    /// </summary>
    /// <param name="legacyResult">旧实现结果；null = 旧实现返回无槽。</param>
    /// <param name="legacySlotIndependentlyLegal">旧槽的**独立校验**结论；null = 未校验（不判非法）。</param>
    /// <param name="newSlotIndependentlyLegal">新槽的**独立校验**结论；null = 未校验（以原语自身 Legal 为准）。</param>
    /// <param name="direction">正排/倒排/锚点两侧（分维度统计）。</param>
    /// <param name="crossWindow">本次是否在允许跨窗的上下文（分维度统计）。</param>
    /// <param name="resourceCount">候选资源数（分维度统计）。</param>
    /// <param name="hasCalendar">该资源是否有合法日历（用于无日历维度）。</param>
    internal void Probe(
        int resourceId,
        DateTime earliestStart,
        TimeSpan duration,
        IReadOnlyList<TimeWindow>? calendar,
        IReadOnlyList<TimeWindow>? occupancy,
        TimeWindow? legacyResult = null,
        bool? legacySlotIndependentlyLegal = null,
        bool? newSlotIndependentlyLegal = null,
        SlotDirection direction = SlotDirection.Forward,
        bool crossWindow = false,
        int resourceCount = 1,
        bool hasCalendar = true)
    {
        var hours = (decimal)duration.Ticks / TimeSpan.TicksPerHour;
        if (hours <= 0m) return;   // 零时长不找槽（与生产同口径）

        var cal = new Dictionary<int, List<TimeWindow>>
        {
            [resourceId] = calendar is null ? new List<TimeWindow>() : new List<TimeWindow>(calendar)
        };
        var occ = new Dictionary<int, List<TimeWindow>>
        {
            [resourceId] = occupancy is null ? new List<TimeWindow>() : new List<TimeWindow>(occupancy)
        };

        var result = SlotSearch.FindSlots(
            new SlotRequest
            {
                DurationHours = hours,
                ResourceIds = new[] { resourceId },
                EarliestStart = earliestStart,
                SearchStart = earliestStart,
                Direction = direction
            },
            cal,
            occ);

        var rr = result.PerResource[0];
        Records++;
        _counts[rr.Outcome] = _counts.TryGetValue(rr.Outcome, out var n) ? n + 1 : 1;

        // ── 历史诊断计数（保留，不作为硬门槛）──
        if (legacyResult is { } legacy)
        {
            var c = rr.Candidates.Count > 0 ? rr.Candidates[0] : null;
            if (rr.Outcome == SlotOutcome.Legal && c is not null
                && c.Start == legacy.Start && c.End == legacy.End)
            {
                CompareAgree++;
            }
            else
            {
                CompareConflict++;
            }
        }
        else if (rr.Outcome == SlotOutcome.Legal)
        {
            NewLegalLegacyMissed++;
        }

        // ── v2.8 §2.1 独立分类 ──
        var cls = Classify(legacyResult, rr, legacySlotIndependentlyLegal, newSlotIndependentlyLegal);
        _compare[cls] = _compare.TryGetValue(cls, out var cn) ? cn + 1 : 1;

        var dim = BuildDimension(direction, crossWindow, resourceCount, hasCalendar, rr.Outcome);
        if (!_byDimension.TryGetValue(dim, out var bucket))
        {
            bucket = new Dictionary<K07CompareClass, int>();
            _byDimension[dim] = bucket;
        }
        bucket[cls] = bucket.TryGetValue(cls, out var dn) ? dn + 1 : 1;

        if (_samples.Count < 6)
        {
            var c = rr.Candidates.Count > 0 ? rr.Candidates[0] : null;
            _samples.Add($"{dim} r{resourceId}: {cls} legacy="
                         + (legacyResult is null ? "none" : $"{legacyResult.Value.Start:O}-{legacyResult.Value.End:O}")
                         + " new=" + rr.Outcome
                         + (c is null ? string.Empty : $" {c.Start:O}-{c.End:O}")
                         + " | " + rr.Evidence);
        }
    }

    private static K07CompareClass Classify(
        TimeWindow? legacy,
        SlotResourceResult rr,
        bool? legacyIndependentlyLegal,
        bool? newIndependentlyLegal)
    {
        var newLegal = rr.Outcome == SlotOutcome.Legal && rr.Candidates.Count > 0;
        var newIllegal = newIndependentlyLegal == false;
        var legacyIllegal = legacy is not null && legacyIndependentlyLegal == false;

        // 任一被独立判非法 ⇒ 硬约束缺陷
        if (newIllegal || legacyIllegal) return K07CompareClass.IllegalOutput;

        if (legacy is { } lg)
        {
            if (newLegal)
            {
                var c = rr.Candidates[0];
                return c.Start == lg.Start && c.End == lg.End
                    ? K07CompareClass.SameSlotAgree
                    : K07CompareClass.LegalDifference;
            }

            // 旧成功、新无合法：旧合法性未独立证实时不能直接断「退化」
            return legacyIndependentlyLegal == true
                ? K07CompareClass.PotentialRegression
                : K07CompareClass.NoConclusiveResult;
        }

        // 旧无槽
        return newLegal ? K07CompareClass.NewFeasibleCandidate : K07CompareClass.NoConclusiveResult;
    }

    private static string BuildDimension(
        SlotDirection direction, bool crossWindow, int resourceCount, bool hasCalendar, SlotOutcome outcome)
    {
        var dir = direction switch
        {
            SlotDirection.Forward => "FWD",
            SlotDirection.Backward => "BWD",
            SlotDirection.AnchorBothSides => "BOTH",
            _ => "?"
        };
        var res = resourceCount <= 1 ? "SINGLE" : "MULTI";
        var cal = hasCalendar ? "CAL" : "NOCAL";
        var xw = crossWindow ? "XWIN" : "NOWIN";
        // 无槽时再细分「当前安排冲突 / 技术未求解 / 已证不足」，便于按维度核对
        var outKind = outcome == SlotOutcome.Legal ? "LEGAL" : outcome.ToString();
        return $"{dir}/{res}/{cal}/{xw}/{outKind}";
    }

    /// <summary>人可读汇总（只用于 TraceNote 正文，不做判定）。</summary>
    internal string Summary()
    {
        if (Records == 0) return "0 次";
        var sb = new StringBuilder();
        sb.Append(Records).Append(" 次；");
        foreach (var kv in _counts.OrderBy(k => k.Key))
        {
            sb.Append(kv.Key).Append('=').Append(kv.Value).Append("，");
        }

        if (_compare.Count > 0)
        {
            sb.Append("新旧分类：");
            foreach (var kv in _compare.OrderBy(k => k.Key))
            {
                sb.Append(kv.Key).Append('=').Append(kv.Value).Append("，");
            }
        }

        if (CompareAgree + CompareConflict + NewLegalLegacyMissed > 0)
        {
            sb.Append("历史口径：一致=").Append(CompareAgree)
              .Append("，不一致=").Append(CompareConflict)
              .Append("，旧漏找(新Legal)=").Append(NewLegalLegacyMissed).Append("，");
        }

        return sb.ToString().TrimEnd('，');
    }

    internal IReadOnlyList<string> Samples => _samples;
}
