using LPS.APS.Engine.Data;
using System.Data;

namespace LPS.APS.BusinessRules.Services;

/// <summary>
/// 12-14 Owner 批准：**在制（WIP）供给的"最早可用时间"取 APS 排产计划完成时点**——
/// 经 P 头订单（`[Order].MTS_InstructionNo=PI 号`，同 PV）连 Task，取**全链 MAX(PlannedEndTime)**
/// （末序完成=链尾；不取首序、不按工序数猜）。
/// 语义=**计划值非 MES 承诺**——命中行出 `availableTimeSource='PLAN'` 源标，
/// 与在途 `ETA`（供应商承诺）、库存"在库即用"三语三源分立（12-11《定论件》经本批准修订：
/// MES 预计完工事实源仍不存在，未排产的 WIP≈半覆盖维持"未提供"）。
/// 覆盖（12-14 预跑 999725）：WIP 来源 18,377 个 PI 中 9,291（50.6%）可连；
/// 其余=APS 从未排产的纯 ERP 在制事实单（三样本跨全部版本 Task=0 实证）⇒ null=未提供，禁回退顶替。
/// </summary>
public static class WipPlanAvailabilityResolver
{
    /// <summary>源标值（供 DTO `availableTimeSource`）。</summary>
    public const string SourcePlan = "PLAN";

    private sealed class PiPlanEndRow
    {
        public string? PI { get; set; }
        public DateTime? PlanEnd { get; set; }
    }

    /// <summary>按 PI 号批取计划完成时点（≤500 键/次自动分批；无任务/未排产⇒该键缺席）。
    /// 失败静默返回已集部分（降级=未提供，不阻断列表）。</summary>
    public static async Task<Dictionary<string, DateTime>> ResolveAsync(
        DatabaseConnectionManager cm, int planVersionId, IReadOnlyCollection<string> piNos, CancellationToken ct = default)
    {
        var map = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        var distinct = piNos.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim())
                            .Distinct(StringComparer.Ordinal).ToList();
        if (distinct.Count == 0) return map;
        const string sql = @"
SELECT o.MTS_InstructionNo AS PI, MAX(t.PlannedEndTime) AS PlanEnd
FROM [Order] o
JOIN [Task] t ON t.OrderId = o.Id AND t.PlanVersionId = o.PlanVersionId
WHERE o.PlanVersionId = @Pv AND o.MTS_InstructionNo IN @Pis AND t.PlannedEndTime IS NOT NULL
GROUP BY o.MTS_InstructionNo";
        try
        {
            foreach (var chunk in Chunk(distinct, 500))
            {
                var rows = await cm.QueryPooledAsync<PiPlanEndRow>(
                    sql, new { Pv = planVersionId, Pis = chunk }, CommandType.Text, DatabaseId.APS,
                    commandTimeout: 15);
                foreach (var r in rows)
                    if (r.PI is not null && r.PlanEnd is not null)
                        map[r.PI] = r.PlanEnd.Value;
            }
        }
        catch (Exception)
        {
            // 降级=保持未提供——计划值缺失不得伪成 ETA/交期
        }
        return map;
    }

    private static IEnumerable<List<T>> Chunk<T>(List<T> list, int size)
    {
        for (var i = 0; i < list.Count; i += size)
            yield return list.GetRange(i, Math.Min(size, list.Count - i));
    }
}
