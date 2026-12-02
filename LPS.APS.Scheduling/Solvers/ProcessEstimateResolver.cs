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
    }

    /// <summary>一条**不可用**行的原因（供诊断出口；调用方据此走 Stage LT）。</summary>
    internal readonly struct Rejection
    {
        public required string LogicalDemandKey { get; init; }
        public required string StageCode { get; init; }
        public required string Reason { get; init; }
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

            // ⑤ Route/Path 取本行首个非空（同一行内应一致；跨行不合并，由调用方按 Stage 序消费）。
            string? route = null;
            int? path = null;
            foreach (var op in ops)
            {
                if (op is null) continue;
                route ??= op.RouteCode;
                path ??= op.PathId;
            }

            result.Add(new Estimate
            {
                LogicalDemandKey = logicalDemandKey,
                StageCode = stage,
                Minutes = seconds / 60m,   // ★ 只在这里除一次
                OpCount = counted,
                HasAverageSource = hasAverage,
                RouteCode = route,
                PathId = path
            });
        }

        return result;
    }
}
