using System;
using System.Collections.Generic;
using LPS.APS.Core.Dto;

namespace LPS.APS.Scheduling.Solvers;

/// <summary>
/// A/B 估时（`DomainSolveRequest.ProcessEstimates`）的**计算层**消费器。
///
/// <para><b>口径来源</b>：0号位 2026-11-29 §2；2号位 2026-11-30《AB估时载体更正》：
/// 逐 OP 求和 <c>Σ(Ops[i].RemainingQty × Ops[i].DurationSeconds)</c>，**先求和、最后只除一次 60**。
/// 旧式 <c>OpAverageSeconds × RemainingQty</c> 已被 0号位 否掉，本类**不读**那两个字段。</para>
///
/// <para><b>2026-12-01 修正（0号位 v2.4 §3 A-4 指出的实际缺陷）</b>：
/// 原实现按 `LogicalDemandKey` 扫全部行、**取字典序最小 StageCode**，违反「(Demand, Stage) 粒度」；
/// 且 `null` OP 直接 continue、负量当完成。本版改为：
/// ① **逐 (Demand, Stage) 行独立**产出，不按字符串序挑一行、也不忽略后续 Stage；
/// ② 任一 OP 的 `RemainingQty` 为 null ⇒ **该行整条不可用**（走 Stage LT），不得当 0；
/// ③ `RemainingQty &lt; 0` ⇒ **不可判定**（既非完成也非有效剩余），不得当完成；
/// ④ `DurationSeconds &lt;= 0` ⇒ 该行不可用；⑤ 重复 (Demand,Stage) 行、不同 Route/Path 分别产出并标注来源，
/// 由调用方按真实 Stage 序消费，不在本层合并或择一。</para>
///
/// <para><b>边界</b>：只**算分钟**，不产 Task、不占资源、不改任何判定；也不构造
/// <c>StageTimingSegmentFact</c> —— 其 `MatchLevel` 合法值域仅 4 个 Stage LT 值，
/// 按 0号位 A-4「不新增 OP_ESTIMATE、不硬填四值」，估时段级载体待最小联合提案获批后接线。</para>
/// </summary>
internal static class ProcessEstimateResolver
{
    /// <summary>一条可用的估时结果（分钟），粒度 = (Demand, Stage[, Route/Path])。</summary>
    internal readonly struct Estimate
    {
        public required string LogicalDemandKey { get; init; }
        public required string StageCode { get; init; }
        public required decimal Minutes { get; init; }
        public required int OpCount { get; init; }
        public required bool HasAverageSource { get; init; }
        public string? RouteCode { get; init; }
        public int? PathId { get; init; }

        // ── 2026-12-03（v1.31 I-08「多 Slice / 互斥 Path 不能任取或累加」）──
        //   保留行的真实身份，调用方按**同一身份**消费；不同 Slice/Path 是**并列候选**，
        //   不是可求和的分段。
        public long AllocationSequence { get; init; }
        public string? SliceKey { get; init; }
        public string? ProductionInstructionNo { get; init; }
        public string? MESWorkOrderNo { get; init; }
    }

    /// <summary>一条**不可用**行的原因（供诊断出口；调用方据此走 Stage LT）。</summary>
    internal readonly struct Rejection
    {
        public required string LogicalDemandKey { get; init; }
        public required string StageCode { get; init; }
        public required string Reason { get; init; }
    }

    /// <summary>
    /// **某需求的可追溯估时结果**（0号位 v2.23 §5：只给时长，不给日期）。
    ///
    /// <para>0号位 原文：「先在既有本方计算入口消费可信剩余 OP 数量×工时秒、按合法 Route/Path/Slice
    /// 选择、一次换算，输出计算时长、真实身份、缺参/冲突、估时性质的内部结果；起点未知则只有时长，
    /// 没有日期。」</para>
    ///
    /// <para><b>不产生任何时间点</b>：<see cref="Minutes"/> 是**剩余工时**，不得据此推
    /// `PlanningStart + 时长` 编造完工日期，也不得当作确定的下游硬供给。</para>
    ///
    /// <para><b>并列身份不求和</b>：不同 Slice/Path/AllocationSequence 是**并列候选**（v1.31 I-08），
    /// 此时 <see cref="HasAmbiguousIdentity"/> = true、<see cref="Minutes"/> = 0，
    /// 由调用方按真实身份各自消费，本层不择一也不累加。</para>
    /// </summary>
    internal readonly struct DemandEstimate
    {
        public required string LogicalDemandKey { get; init; }

        /// <summary>是否给出了可用的时长结论（唯一身份且无同 Stage 重复行）。</summary>
        public required bool HasDuration { get; init; }

        /// <summary>剩余工时（分钟）。仅当 <see cref="HasDuration"/> 时有意义。</summary>
        public required decimal Minutes { get; init; }

        /// <summary>覆盖的 Stage 行数（唯一身份下各 Stage 相加）。</summary>
        public required int StageCount { get; init; }

        /// <summary>存在多组并列身份（不同 Slice/Path/AllocationSequence 或同 Stage 多行）⇒ 不合计。</summary>
        public required bool HasAmbiguousIdentity { get; init; }

        /// <summary>
        /// **0号位 v2.24 §5（2026-12-08）**：本结果只是**部分证据** ——
        /// 有 Stage 行因缺参/冲突被拒（`Issues` 非空），剩余行合计**不能**代表整条需求时长。
        /// <para>此时 <see cref="HasDuration"/> 必须为 <c>false</c>（不得声称完整），
        /// 但 <see cref="Minutes"/> 仍保留已证实部分，供诊断与后续联签使用。</para>
        /// </summary>
        public bool IsPartial { get; init; }

        /// <summary>真实身份（唯一身份时有效；并列身份时为 null）。</summary>
        public string? RouteCode { get; init; }
        public int? PathId { get; init; }
        public long? AllocationSequence { get; init; }
        public string? SliceKey { get; init; }

        /// <summary>
        /// 估时性质：<c>FINITE_DURATION</c>（剩余量×工时秒算出的时长）、
        /// <c>AMBIGUOUS_IDENTITY</c>（并列身份，不合计）、<c>UNRESOLVED</c>（缺参/冲突/无正剩余）。
        /// 不新增持久枚举，只在内部结果与诊断里出现。
        /// </summary>
        public required string Nature { get; init; }

        /// <summary>缺参/冲突原因（逐 Stage，去重后转文本，供诊断出口）。</summary>
        public required IReadOnlyList<string> Issues { get; init; }
    }

    /// <summary>
    /// 0号位 v2.23 §5：把某需求的估时行收敛成**一份内部可追溯结果**。
    ///
    /// <para>规则：① 唯一身份（同一 Route/Path/Slice/AllocationSequence）⇒ 各 Stage 时长相加；
    /// ② 出现多组身份（含同 Stage 多行不同路径）⇒ 并列候选，**不求和、不择一**；
    /// ③ 任一行缺参/冲突 ⇒ 记入 <see cref="DemandEstimate.Issues"/>，不猜。</para>
    /// </summary>
    internal static DemandEstimate BuildForDemand(DomainSolveRequest? request, string? logicalDemandKey)
    {
        var rejections = new List<Rejection>();
        var rows = ResolveForDemand(request, logicalDemandKey, rejections);

        var issues = new List<string>();
        foreach (var r in rejections)
        {
            issues.Add(r.StageCode + ":" + r.Reason);
        }

        if (rows.Count == 0)
        {
            return new DemandEstimate
            {
                LogicalDemandKey = logicalDemandKey ?? string.Empty,
                HasDuration = false,
                Minutes = 0m,
                StageCount = 0,
                HasAmbiguousIdentity = false,
                Nature = "UNRESOLVED",
                Issues = issues
            };
        }

        var identities = new HashSet<(string Route, int Path, long Alloc, string Slice)>();
        var stageKeys = new HashSet<string>(StringComparer.Ordinal);
        decimal total = 0m;
        foreach (var e in rows)
        {
            identities.Add((
                e.RouteCode ?? string.Empty,
                e.PathId ?? 0,
                e.AllocationSequence,
                e.SliceKey ?? string.Empty));
            // 同 Stage 多行 = 并列候选（不同路径/Slice），不是可相加的分段。
            if (!stageKeys.Add(e.StageCode))
            {
                identities.Add(("|dup|" + e.StageCode, 0, 0L, string.Empty));
            }
            total += e.Minutes;
        }

        if (identities.Count > 1)
        {
            return new DemandEstimate
            {
                LogicalDemandKey = logicalDemandKey ?? string.Empty,
                HasDuration = false,
                Minutes = 0m,
                StageCount = rows.Count,
                HasAmbiguousIdentity = true,
                Nature = "AMBIGUOUS_IDENTITY",
                Issues = issues
            };
        }

        var first = rows[0];
        // ── 0号位 v2.24 §5（2026-12-08）：**有行被拒 ⇒ 只能算部分证据** ──
        //   旧行为：只要有合法行且 total>0 就 `HasDuration=true / FINITE_DURATION`，
        //   于是「同一身份两必要 Stage、一缺参」会把剩下的时长当成**整条需求**的时长。
        //   现行为：保留 Minutes（已证实部分），但 HasDuration=false、Nature=PARTIAL_EVIDENCE，
        //   任何消费者都不得据此声称完整时长/日期。
        var isPartial = rejections.Count > 0;
        return new DemandEstimate
        {
            LogicalDemandKey = logicalDemandKey ?? string.Empty,
            HasDuration = total > 0m && !isPartial,
            Minutes = total,
            StageCount = rows.Count,
            HasAmbiguousIdentity = false,
            IsPartial = isPartial,
            RouteCode = first.RouteCode,
            PathId = first.PathId,
            AllocationSequence = first.AllocationSequence,
            SliceKey = first.SliceKey,
            Nature = isPartial ? "PARTIAL_EVIDENCE" : (total > 0m ? "FINITE_DURATION" : "UNRESOLVED"),
            Issues = issues
        };
    }

    /// <summary>
    /// 解析某需求的**全部** (Demand, Stage) 可用估时行（不挑一行、不忽略后续 Stage）。
    /// 不可用行通过 <paramref name="rejections"/> 回传，供调用方登记「为何走 Stage LT」。
    /// </summary>
    internal static IReadOnlyList<Estimate> ResolveForDemand(
        DomainSolveRequest? request,
        string? logicalDemandKey,
        List<Rejection>? rejections = null)
    {
        var result = new List<Estimate>();
        if (request is null || string.IsNullOrEmpty(logicalDemandKey))
        {
            return result;
        }

        var rows = request.ProcessEstimates;
        if (rows is null || rows.Count == 0)
        {
            return result;
        }

        // 2026-12-03（v1.31 I-08）：**同一身份行**不得出现两次——
        //   去重键 = (Stage, AllocationSequence, SliceKey, RouteCode, PathId)。
        //   重复 ⇒ **不可判定**（既不能取首行、也不能把两行相加），登记原因后整行不用。
        var seenIdentity = new HashSet<(string Stage, long Alloc, string Slice, string Route, int Path)>();
        const string DuplicateRowReason = "DUPLICATE_ESTIMATE_ROW";

        foreach (var row in rows)
        {
            if (row is null || !string.Equals(row.LogicalDemandKey, logicalDemandKey, StringComparison.Ordinal))
            {
                continue;
            }

            var stage = row.StageCode ?? string.Empty;

            // 契约：无权威量的 (需求, Stage) 2号位**不出行**；这里对「出行但 Ops 空」再兜一层。
            var ops = row.Ops;
            if (ops is null || ops.Count == 0)
            {
                rejections?.Add(new Rejection
                {
                    LogicalDemandKey = logicalDemandKey,
                    StageCode = stage,
                    Reason = "OPS_EMPTY"
                });
                continue;
            }

            // 行的真实路径：同一行内应一致，取首个非空（跨行不合并）。
            string? route = null;
            int? path = null;
            foreach (var op in ops)
            {
                if (op is null) continue;
                route ??= op.RouteCode;
                path ??= op.PathId;
            }

            var identity = (
                Stage: stage,
                Alloc: row.AllocationSequence,
                Slice: row.SliceKey ?? string.Empty,
                Route: route ?? string.Empty,
                Path: path ?? 0);
            if (!seenIdentity.Add(identity))
            {
                rejections?.Add(new Rejection
                {
                    LogicalDemandKey = logicalDemandKey,
                    StageCode = stage,
                    Reason = DuplicateRowReason
                });
                continue;
            }

            decimal seconds = 0m;
            var counted = 0;
            var hasAverage = false;
            string? reject = null;

            foreach (var op in ops)
            {
                if (op is null)
                {
                    continue;
                }

                // ① null ⇒ 该 OP 无权威剩余量 ⇒ **整行不可用**（不得当 0）。
                if (op.RemainingQty is not decimal remaining)
                {
                    reject = "OP_REMAINING_NULL";
                    break;
                }

                // ③ 负量 ⇒ 不可判定（既非完成也非有效剩余），不得当完成。
                if (remaining < 0m)
                {
                    reject = "OP_REMAINING_NEGATIVE";
                    break;
                }

                if (remaining == 0m)
                {
                    continue;   // 已完成，不计
                }

                // ④ 工时非正 ⇒ 该行不可用（不得当 0）。
                if (op.DurationSeconds <= 0m)
                {
                    reject = "OP_DURATION_NON_POSITIVE";
                    break;
                }

                seconds += remaining * op.DurationSeconds;
                counted++;
                if (string.Equals(op.Source, ProcessEstimateOpSource.OpAverage, StringComparison.Ordinal))
                {
                    hasAverage = true;
                }
            }

            if (reject is not null)
            {
                rejections?.Add(new Rejection
                {
                    LogicalDemandKey = logicalDemandKey,
                    StageCode = stage,
                    Reason = reject
                });
                continue;
            }

            if (counted == 0 || seconds <= 0m)
            {
                rejections?.Add(new Rejection
                {
                    LogicalDemandKey = logicalDemandKey,
                    StageCode = stage,
                    Reason = "NO_POSITIVE_REMAINING"
                });
                continue;
            }

            result.Add(new Estimate
            {
                LogicalDemandKey = logicalDemandKey,
                StageCode = stage,
                Minutes = seconds / 60m,   // ★ 只在这里除一次
                OpCount = counted,
                HasAverageSource = hasAverage,
                RouteCode = route,
                PathId = path,
                AllocationSequence = row.AllocationSequence,
                SliceKey = row.SliceKey,
                ProductionInstructionNo = row.ProductionInstructionNo,
                MESWorkOrderNo = row.MESWorkOrderNo
            });
        }

        return result;
    }
}
