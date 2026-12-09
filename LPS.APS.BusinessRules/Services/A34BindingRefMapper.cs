using System.Text.Json;

namespace LPS.APS.BusinessRules.Services;

/// <summary>
/// P02/P03 联合裁决（0号位 12-04 v1.0）§七职责②（2026-12-05）：读侧消费 A34 `EvidenceJson.BindingRefs`，
/// 给 `/bom-structure` 每条父→子结构边回填**真实父边必要需求量**与**真实消费需求实例键**。
///
/// <para><b>数据出处</b>（2号位 投影已入库 r14755，盘上核实）：`DemandStageTimingProjector.BuildEvidence` 逐边写
/// <c>BindingKey/ParentDemandKey/ParentMaterialCode/ConsumerLogicalDemandKey/Scope/BOMNO/WorksetId/NeedBy/Qty/QtySource/ChainRefId/Status</c>；
/// 其中 <c>Qty</c> 取自 <c>SnapshotEdgeRequirements</c>（**LinkSharedPiProductionSource 重写前**的原始值），
/// <c>QtyScope/QtyRef</c> 在行级标出处——与裁决 §五「禁未经核证直拷 RequiredQty 承接份额」同旨，
/// 本读侧**只消费投影已写的 Qty**，不自行由需求净量/结构倍率推演、不按边分摊。</para>
///
/// <para><b>匹配规则</b>：A34 行按 <c>DemandKey</c>＝节点 <c>mergedDemandKey</c> 归组；组内取
/// <c>ParentMaterialCode</c> 匹配且 <c>BOMNO</c> 一致（ref 侧为空视作未限定）的元素。
/// 数量唯一才给；多值冲突 / 全部缺 / 多合法消费实例 / 行缺 分类如实落 basis，**不取首条、不猜**。</para>
/// </summary>
public static class A34BindingRefMapper
{
    // parentEdgeBasis 字面量（护栏钉名，防漂移）
    public const string BasisEdgeRequired = "EDGE_REQUIRED";          // 真实父边必要量已得
    public const string BasisEdgeNotProvided = "EDGE_NOT_PROVIDED";  // A34 有行、该父边元素存在但 Qty 缺
    public const string BasisEdgeMultiQty = "EDGE_MULTI_QTY";        // 同边多元素数量冲突（不取首条）
    public const string BasisNoMatch = "NO_MATCH";                   // A34 有行，但无该父边元素
    public const string BasisA34NoRow = "A34_NO_ROW";                // 该 DemandKey 无 A34 行（纯供给/无计时）
    public const string BasisInvalidJson = "INVALID_JSON";           // EvidenceJson 非法 JSON

    /// <summary>BindingRefs 元素（只取读侧需要的列；字段名与 2号位 r14755 投影逐字对齐；
    /// <c>NeedBy</c> 为 12-09 P08-Q1 追加——逐笔晚到三态的需用日来源）。</summary>
    public sealed record BindingRef(
        string? BindingKey,
        string? ParentMaterialCode,
        string? BomNo,
        string? ConsumerLpd,
        decimal? Qty,
        string? QtySource,
        string? Status,
        string? NeedBy = null);   // 12-09 P08-Q1 追加（带默认值——既有 7 参构造点不受影响）

    /// <summary>父边回填结果：数量、消费实例键、取数状态。<c>Basis≠EDGE_REQUIRED</c> ⇒ 页面按"未提供"。</summary>
    public sealed record ParentEdge(decimal? Qty, string? ConsumerLpd, string Basis);

    /// <summary>
    /// 解析 EvidenceJson 的 `BindingRefs` 数组。返回（元素列表, 是否非法 JSON）。
    /// null/空文本或缺少 `BindingRefs` ⇒ 空列表且不判非法；解析异常 ⇒ 空列表＋非法=true（调用方落 INVALID_JSON）。
    /// </summary>
    public static (IReadOnlyList<BindingRef> Refs, bool InvalidJson) ParseEvidence(string? evidenceJson)
    {
        if (string.IsNullOrWhiteSpace(evidenceJson))
            return (Array.Empty<BindingRef>(), false);
        try
        {
            using var doc = JsonDocument.Parse(evidenceJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("BindingRefs", out var arr)
                || arr.ValueKind != JsonValueKind.Array)
                return (Array.Empty<BindingRef>(), false);

            var list = new List<BindingRef>();
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                list.Add(new BindingRef(
                    GetString(el, "BindingKey"),
                    GetString(el, "ParentMaterialCode"),
                    GetString(el, "BOMNO"),
                    GetString(el, "ConsumerLogicalDemandKey"),
                    GetDecimal(el, "Qty"),
                    GetString(el, "QtySource"),
                    GetString(el, "Status"),
                    GetString(el, "NeedBy")));
            }
            return (list, false);
        }
        catch (JsonException)
        {
            return (Array.Empty<BindingRef>(), true);
        }
    }

    /// <summary>
    /// 在**同一 DemandKey 组**的合并元素中解析某条父边的必要量与消费实例键。
    /// 数量/实例键均"唯一才给"；多值冲突、全部缺值分类落 basis——禁 First、禁按份额分摊。
    /// </summary>
    public static ParentEdge Resolve(IReadOnlyList<BindingRef>? refs, string? parentMaterialCode, string? bomNo)
    {
        if (refs is null || refs.Count == 0) return new ParentEdge(null, null, BasisNoMatch);
        if (string.IsNullOrWhiteSpace(parentMaterialCode)) return new ParentEdge(null, null, BasisNoMatch);

        var candidates = refs
            .Where(r => r.ParentMaterialCode is not null
                        && string.Equals(r.ParentMaterialCode.Trim(), parentMaterialCode.Trim(), StringComparison.OrdinalIgnoreCase))
            .Where(r => string.IsNullOrWhiteSpace(bomNo) || string.IsNullOrWhiteSpace(r.BomNo)
                        || string.Equals(r.BomNo.Trim(), bomNo.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (candidates.Count == 0) return new ParentEdge(null, null, BasisNoMatch);

        var lpdValues = candidates
            .Select(c => c.ConsumerLpd)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        string? consumerLpd = lpdValues.Count == 1 ? lpdValues[0] : null; // 多合法消费 ⇒ null，不取首条

        var qtyValues = candidates
            .Where(c => c.Qty.HasValue)
            .Select(c => c.Qty!.Value)
            .Distinct()
            .ToList();

        if (qtyValues.Count > 1) return new ParentEdge(null, consumerLpd, BasisEdgeMultiQty);
        if (qtyValues.Count == 1) return new ParentEdge(qtyValues[0], consumerLpd, BasisEdgeRequired);
        return new ParentEdge(null, consumerLpd, BasisEdgeNotProvided);
    }

    private static string? GetString(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static decimal? GetDecimal(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d)
            ? d : null;
}
