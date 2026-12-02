using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;

namespace LPS.APS.Application.Services;

/// <summary>
/// **A/B 工艺异常估时的逐 OP 装配器**（0号位 2026-11-29 §2；2026-11-30 落）。
///
/// <para><b>为什么不是「Stage 剩余量 × 均值」</b>：0号位 明确否掉该算法——各未完成 OP 的剩余量不同、
/// 已完成 OP 不该计、同一 WO 多需求不能重复、候选路径的共同 OP 不能重复入均值。故载体改为逐 OP 事实。</para>
///
/// <para><b>本类只做装配与判定，不算分钟</b>（1号位 唯一秒→分钟入口）：
/// 输入是已经过「路径/去重/份额分摊」的 OP 事实，输出 `ProcessEstimateInput`；任何一条未完成 OP
/// 缺有效工时（≤0）或跨路径同 OP 冲突 ⇒ **返回 null**，让 1号位 走 Stage LT / 未闭合，
/// 不补数、不猜。</para>
/// </summary>
public static class ProcessEstimateBuilder
{
    /// <summary>
    /// 装配一条 (需求, Stage) 的逐 OP 估算输入；不可判定时返回 <c>null</c>。
    /// </summary>
    public static ProcessEstimateInput? Build(
        string logicalDemandKey,
        string stageCode,
        IReadOnlyList<ProcessEstimateOpInput>? ops,
        string? productionInstructionNo = null,
        string? mesWorkOrderNo = null,
        long allocationSequence = 0,
        int materialId = 0,
        string? demandKey = null,
        string? sliceKey = null)
    {
        if (string.IsNullOrWhiteSpace(logicalDemandKey) || string.IsNullOrWhiteSpace(stageCode))
            return null;
        if (ops is null || ops.Count == 0)
            return null;

        // 缺权威剩余量（null）⇒ 整条不可用；已完成（≤0）⇒ 不计
        if (ops.Any(o => o is null || o.RemainingQty is null))
            return null;
        var unfinished = ops.Where(o => o!.RemainingQty > 0m).ToList();
        if (unfinished.Count == 0)
            return null;

        var byKey = new Dictionary<string, ProcessEstimateOpInput>(StringComparer.OrdinalIgnoreCase);
        foreach (var op in unfinished)
        {
            // 有效工时缺失/非法 ⇒ 该 Stage 不可用（不补、不猜；由 1号位 走 Stage LT）
            if (op.DurationSeconds <= 0m) return null;
            if (string.IsNullOrWhiteSpace(op.OperationName) && string.IsNullOrWhiteSpace(op.OperationCode))
                return null;

            // 身份键用 MES 工序名（`OperationName`）：同一道 `MC` 在 Path1/Path2 的 OperationCode 不同
            // （J101/J201），按 code 去重会把「共同 OP」当成两道 ⇒ 必须按名去重、内容冲突即不可判。
            var key = string.IsNullOrWhiteSpace(op.OperationName) ? op.OperationCode! : op.OperationName;
            if (byKey.TryGetValue(key, out var existing))
            {
                // 共同 OP 在多条候选路径出现：完全一致 ⇒ 去重；不一致 ⇒ 身份不可判，整条不可用
                if (existing.RemainingQty != op.RemainingQty
                    || existing.DurationSeconds != op.DurationSeconds
                    || !string.Equals(existing.RouteCode ?? string.Empty, op.RouteCode ?? string.Empty, StringComparison.Ordinal)
                    || existing.PathId != op.PathId)
                    return null;
                continue;
            }
            byKey[key] = op;
        }

        var ordered = byKey.Values
            .OrderBy(o => o.OperationCode ?? o.OperationName, StringComparer.Ordinal)
            .ToList();

        return new ProcessEstimateInput
        {
            LogicalDemandKey = logicalDemandKey,
            StageCode = stageCode,
            ProductionInstructionNo = productionInstructionNo,
            MESWorkOrderNo = mesWorkOrderNo,
            AllocationSequence = allocationSequence,
            MaterialId = materialId,
            DemandKey = demandKey,
            SliceKey = sliceKey,
            // 旧字段保留兼容：均值仅作展示/回溯，**不再作为 1号位 计算依据**
            OpAverageSeconds = Math.Round(ordered.Average(o => o.DurationSeconds), 6),
            RemainingQty = ordered.Sum(o => o.RemainingQty ?? 0m),
            Ops = ordered
        };
    }
}
