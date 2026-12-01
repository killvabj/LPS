using System;
using LPS.APS.Core.Dto;

namespace LPS.APS.Scheduling.Solvers;

/// <summary>
/// A/B 估时（`DomainSolveRequest.ProcessEstimates`）的**计算层**消费器（2026-11-30）。
///
/// <para><b>口径来源</b>：0号位 2026-11-29 §2／2号位 2026-11-30《AB估时载体更正》：
/// 逐 OP 求和 <c>Σ(Ops[i].RemainingQty × Ops[i].DurationSeconds)</c>，**先求和、最后只除一次 60**。
/// 旧式 <c>OpAverageSeconds × RemainingQty</c> 已被 0号位 否掉，本类**不读**那两个字段。</para>
///
/// <para><b>不可判定即不产估算</b>：任一行 <c>RemainingQty</c> 为 null（无权威事实）或
/// <c>DurationSeconds</c> 非正 ⇒ 整条不可用，调用方走既有 Stage LT（不出半截估算）。</para>
///
/// <para><b>边界</b>：本类只**算分钟**，不产 Task、不占资源、不改任何判定；
/// 也不构造 <c>StageTimingSegmentFact</c> —— 其 <c>MatchLevel</c> 合法值域当前只有 4 个
/// （<c>DEPT_EXACT</c> / <c>FACTORY_STAGE_DEFAULT</c> / <c>GLOBAL_STAGE_DEFAULT</c> /
/// <c>STAGE_LEADTIME_MISSING</c>），**尚无「OP 估算」对应值**，接线待 0号位／2号位 定值。</para>
/// </summary>
internal static class ProcessEstimateResolver
{
    /// <summary>一条可用的估时结果（分钟）。</summary>
    internal readonly struct Estimate
    {
        public required string StageCode { get; init; }
        public required decimal Minutes { get; init; }
        public required int OpCount { get; init; }
        public required bool HasAverageSource { get; init; }
    }

    /// <summary>
    /// 尝试为该需求解析出**唯一**可用的估时。
    /// 同一需求若多行（多 Stage）⇒ 只取 <see cref="Estimate.StageCode"/> 最小的一行，保证确定性；
    /// 其余行是否也要消费（多 Stage 串联累加）属未定口径，不在本版自行决定。
    /// </summary>
    internal static bool TryResolve(
        DomainSolveRequest? request,
        string? logicalDemandKey,
        out Estimate estimate)
    {
        estimate = default;
        if (request is null || string.IsNullOrEmpty(logicalDemandKey))
        {
            return false;
        }

        var rows = request.ProcessEstimates;
        if (rows is null || rows.Count == 0)
        {
            return false;
        }

        ProcessEstimateInput? hit = null;
        foreach (var row in rows)
        {
            if (row is null || !string.Equals(row.LogicalDemandKey, logicalDemandKey, StringComparison.Ordinal))
            {
                continue;
            }
            if (hit is null || string.CompareOrdinal(row.StageCode, hit.StageCode) < 0)
            {
                hit = row;
            }
        }

        if (hit is null)
        {
            return false;
        }

        // 契约：无权威量的 (需求, Stage) 2号位**不出行**；这里对「出行但 Ops 空」再兜一层。
        var ops = hit.Ops;
        if (ops is null || ops.Count == 0)
        {
            return false;
        }

        decimal seconds = 0m;
        var counted = 0;
        var hasAverage = false;
        foreach (var op in ops)
        {
            if (op is null)
            {
                continue;
            }

            // null ⇒ 该 OP 无权威剩余量 ⇒ 整条不可判定（不得假定为 0）。
            if (op.RemainingQty is not decimal remaining)
            {
                return false;
            }

            if (remaining <= 0m)
            {
                continue;   // 已完成，不计
            }

            if (op.DurationSeconds <= 0m)
            {
                return false;   // 工时无效 ⇒ 不可判定
            }

            seconds += remaining * op.DurationSeconds;
            counted++;
            if (string.Equals(op.Source, ProcessEstimateOpSource.OpAverage, StringComparison.Ordinal))
            {
                hasAverage = true;
            }
        }

        if (counted == 0 || seconds <= 0m)
        {
            return false;
        }

        estimate = new Estimate
        {
            StageCode = hit.StageCode ?? string.Empty,
            Minutes = seconds / 60m,   // ★ 只在这里除一次
            OpCount = counted,
            HasAverageSource = hasAverage
        };
        return true;
    }
}
