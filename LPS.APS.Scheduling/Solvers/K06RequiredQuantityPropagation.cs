using System;
using System.Collections.Generic;
using System.Linq;
using LPS.APS.Core.Dto;

namespace LPS.APS.Scheduling.Solvers;

/// <summary>
/// **K06-3 必要数量阈值传播**（0号位 v2.14 §3「必要数量传播伪算法」的隔离实现）。
///
/// <para><b>算法</b>：对真实边 <c>e = (父, 子, RequiredQty, Lag)</c>，
/// 在**子件的真实物理批**上按完工时点累计**该边自己的合法份额**，找到
/// **最早累计 ≥ RequiredQty 的时点 τ_e**，再加一次适用 Lag；
/// 父件下界 = 全部必要边的 <c>max(τ_e + lag_e)</c>。</para>
///
/// <para><b>多 OP / 多 Stage 不加倍</b>：同一物理批（`StageExecutionBatchDraftKey`，缺失回落
/// `ExecutionBatchDraftKey`）的多个 Task 只算**一次**；批内份额取该批该序号的最大份额量，时点取该批最晚完工。</para>
///
/// <para><b>不可重复消费（关键）</b>：份额按边的 `ProducerAllocationSequence` 归属。
/// 该序号查不到份额时，只有在「子件全部产出都不足以满足本边」时才允许用整批量（此时归属不影响结果）；
/// 否则一律 <c>K06_SHARE_ATTRIBUTION_UNKNOWN</c> **不消费** —— 绝不拿别的父件的份额顶账。</para>
///
/// <para><b>本件尚未接线</b>：生产时间下界目前仍是「max(子件完工)+lag」。接线须另行确认落点与降级路径，
/// 并补 SolveAsync 级正反例。</para>
/// </summary>
internal static class K06RequiredQuantityPropagation
{
    /// <summary>一条边的数量阈值需求（从 <see cref="ConstraintContext.CrossMaterialEdge"/> 投影）。</summary>
    internal readonly record struct EdgeRequirement(
        string ChildKey,
        long ProducerAllocationSequence,
        decimal RequiredQty,
        decimal LagMinutes);

    /// <summary>
    /// 计算某父需求在**必要数量阈值**下的时间下界。
    /// </summary>
    /// <param name="edgesOfParent">该父需求的全部真实边（可跨多个子需求）。</param>
    /// <param name="childTasksByDemand">子需求键 → 该子件的已落 Task。</param>
    /// <param name="sharesByTask">TaskId → 该 Task 的份额（ATS）。缺省/null 表示无份额证据。</param>
    /// <param name="ambiguousPairs">已知「同父同子多边」的边对；命中即不消费。</param>
    /// <param name="parentKey">父需求键。</param>
    /// <param name="floor">成功时为下界；失败时为已能确定的部分下界（调用方不得据此放行）。</param>
    /// <param name="failures">失败原因。</param>
    internal static bool TryComputeParentFloor(
        IReadOnlyList<EdgeRequirement> edgesOfParent,
        IReadOnlyDictionary<string, List<FinalTaskDraft>> childTasksByDemand,
        IReadOnlyDictionary<string, List<AllocationTaskShare>>? sharesByTask,
        IReadOnlySet<(string Parent, string Child)> ambiguousPairs,
        string parentKey,
        out DateTime floor,
        out IReadOnlyList<string> failures,
        IReadOnlySet<string>? singleConsumerChildren = null)
    {
        floor = DateTime.MinValue;
        var failing = new List<string>();

        foreach (var group in edgesOfParent.GroupBy(e => e.ChildKey, StringComparer.Ordinal))
        {
            var childKey = group.Key;

            if (ambiguousPairs.Contains((parentKey, childKey)))
            {
                failing.Add($"{childKey}:K06_EDGE_AMBIGUOUS");
                continue;
            }

            var edges = group.ToList();
            if (edges.Count > 1)
            {
                // 同一子件多条边但未登记为歧义 —— 不允许自行求和或任取，一律不消费。
                failing.Add($"{childKey}:K06_EDGE_MULTI_UNRESOLVED");
                continue;
            }

            var edge = edges[0];

            if (!childTasksByDemand.TryGetValue(childKey, out var tasks) || tasks.Count == 0)
            {
                failing.Add($"{childKey}:K06_CHILD_NOT_SCHEDULED");
                continue;
            }

            if (edge.RequiredQty <= 0m)
            {
                // 阈值为 0/负 ⇒ 该边对数量无约束，但仍需等该子件**全部完工**（与既有时间下界同口径，
                // 只是不走数量累计；否则「替换下界」会把这条子件的时间约束丢掉）。
                var childEnd = tasks.Max(t => t.PlannedEndTime).AddMinutes((double)edge.LagMinutes);
                if (childEnd > floor) floor = childEnd;
                continue;
            }

            // 物理批聚合：同一批的多道 OP 只算一次。
            var batches = tasks
                .Where(t => t is not null)
                .GroupBy(t => K06BatchLedger.StageBatchKeyOf(t) ?? ("#" + t.FinalDraftId), StringComparer.Ordinal)
                .Select(g => (
                    Qty: BatchQtyForEdge(
                        g.ToList(), edge.ProducerAllocationSequence, sharesByTask,
                        allowWholeBatch: singleConsumerChildren is not null
                                         && singleConsumerChildren.Contains(childKey)),
                    End: g.Max(t => t.PlannedEndTime)))
                .OrderBy(b => b.End)
                .ToList();

            if (batches.Any(b => b.Qty is null))
            {
                failing.Add($"{childKey}:K06_SHARE_ATTRIBUTION_UNKNOWN(seq={edge.ProducerAllocationSequence})");
                continue;
            }

            var accumulated = 0m;
            DateTime? reachedAt = null;
            foreach (var batch in batches)
            {
                accumulated += batch.Qty!.Value;
                if (accumulated >= edge.RequiredQty)
                {
                    reachedAt = batch.End;
                    break;
                }
            }

            if (reachedAt is null)
            {
                failing.Add($"{childKey}:K06_REQUIRED_QTY_UNREACHED({accumulated}/{edge.RequiredQty})");
                continue;
            }

            var candidate = reachedAt.Value.AddMinutes((double)edge.LagMinutes);
            if (candidate > floor) floor = candidate;
        }

        failures = failing;
        return failing.Count == 0;
    }

    /// <summary>
    /// 某物理批中**属于该边序号**的份额量。
    /// <para>有份额：取该批内该序号的最大份额量（多 OP 重复携带同一份额，不求和）。</para>
    /// <para>无份额证据：仅当「整批量也不足本边需求」时用整批量（归属不影响结果）；
    /// 否则返回 null ⇒ 调用方 fail-closed（不拿别人的份额顶账）。</para>
    /// </summary>
    private static decimal? BatchQtyForEdge(
        List<FinalTaskDraft> batchTasks,
        long producerAllocationSequence,
        IReadOnlyDictionary<string, List<AllocationTaskShare>>? sharesByTask,
        bool allowWholeBatch)
    {
        // 该子件**只有本父件一个消费者**时，整批产出归属无歧义 ⇒ 允许用整批量。
        var wholeBatch = allowWholeBatch ? batchTasks.Max(t => t.Quantity) : (decimal?)null;

        if (sharesByTask is not null && sharesByTask.Count > 0)
        {
            decimal? attributed = null;
            var sawAnyShare = false;
            foreach (var task in batchTasks)
            {
                if (!sharesByTask.TryGetValue(task.FinalDraftId, out var shares) || shares is null) continue;
                foreach (var share in shares)
                {
                    sawAnyShare = true;
                    if (share.AllocationSequence != producerAllocationSequence) continue;
                    if (attributed is null || share.ComponentQty > attributed.Value)
                    {
                        attributed = share.ComponentQty;
                    }
                }
            }

            // 本批有份额、但没有一条属于本边序号 ⇒ 本批**不属于**该边，贡献 0（不是 unknown）。
            // 本批**完全没有**份额证据 ⇒ 单消费者时用整批量，否则 null（无法归属，调用方 fail-closed）。
            return sawAnyShare ? attributed ?? 0m : wholeBatch;
        }

        // 无份额证据：多消费者时**不冒充归属**（整批可能属于别的父件 ⇒ 会重复消费）；
        // 单消费者时才允许整批量。
        return wholeBatch;
    }
}
