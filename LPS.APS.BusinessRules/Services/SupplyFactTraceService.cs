using LPS.APS.BusinessRules.Repositories;
using LPS.APS.Core.Dto;

namespace LPS.APS.BusinessRules.Services;

/// <summary>
/// 供应事实原始追溯业务服务（5号位提供给4号位）
///
/// 用于页面查看Procurement/VMI/Received/Transit原始供应事实
/// 来源：SupplyFact_Pipeline（2026-11-24 起 RECEIVED 腿停用：Owner 判定 ext_ERP_Received_ByDocument_View 暂不使用）
/// </summary>
public class SupplyFactTraceService
{
    private readonly ISupplyFactTraceRepository _repository;

    public SupplyFactTraceService(ISupplyFactTraceRepository repository)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    }

    /// <summary>
    /// 聚合查询所有供应事实（旧裸列表形状，保留兼容；新调用请走 <see cref="QueryPageAsync"/>）。
    /// </summary>
    public async Task<List<SupplyFactTraceDto>> QueryAllAsync(
        string? sourceType = null,
        string? materialCode = null,
        int? materialId = null,
        string? factoryCode = null,
        string? supplyType = null,
        string? sourceDocumentNo = null,
        bool activeOnly = true,
        int skip = 0,
        int take = 100,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null)
    {
        // 越界夹上限不静默回落（4号位 10-19 R2：我 §六 说"第三处已修"，实际修的是 PeggingTraceService，
        // 本处属同型未扫到副本——教训第三次应用，已按建议 grep `take <= 0 || take >` 全库一次收净）。
        if (take <= 0) take = 100;
        if (take > 500) take = 500;

        return await _repository.QueryAllAsync(
            sourceType, materialCode, materialId, factoryCode,
            supplyType, sourceDocumentNo, activeOnly, skip, take, ct, allowedFactories);
    }

    /// <summary>
    /// 页形状读面（12-10 4号位两件）：`items`＝skip/take 作用在**合并后全量**（分页语义甲案·SQL 下推）；
    /// `total`＝**当前筛选＋授权范围内**总行数（与 items 同一 WHERE 单源；0=真值不省略；
    /// take 被夹不影响 total——R3 两确认照办）。
    /// </summary>
    public async Task<SupplyFactTracePageDto> QueryPageAsync(
        string? sourceType = null,
        string? materialCode = null,
        int? materialId = null,
        string? factoryCode = null,
        string? supplyType = null,
        string? sourceDocumentNo = null,
        bool activeOnly = true,
        int skip = 0,
        int take = 100,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null,
        string? documentType = null)
    {
        if (take <= 0) take = 100;
        if (take > 500) take = 500;
        var effSkip = Math.Max(0, skip);

        var (items, total) = await _repository.QueryPageAsync(
            sourceType, materialCode, materialId, factoryCode,
            supplyType, sourceDocumentNo, activeOnly, effSkip, take, ct, allowedFactories,
            documentType);

        return new SupplyFactTracePageDto { Items = items, Total = total, Skip = effSkip, Take = take };
    }
}
