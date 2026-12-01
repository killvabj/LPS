using LPS.APS.BusinessRules.Repositories;
using LPS.APS.Core.Dto;

namespace LPS.APS.BusinessRules.Services;

/// <summary>
/// Pegging Trace查询业务服务
///
/// 5号位提供给4号位的供需分配追溯查询
/// 直接读取PeggingSupplyAllocation表，不重算Allocation
/// </summary>
public class PeggingTraceService
{
    private readonly IPeggingTraceRepository _repository;

    public PeggingTraceService(IPeggingTraceRepository repository)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    }

    /// <summary>
    /// 查询Pegging分配列表
    /// </summary>
        private static IReadOnlyList<string>? SplitCsv(string? csv) =>
        string.IsNullOrWhiteSpace(csv) ? null : csv.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();

public async Task<List<PeggingTraceDto>> QueryAsync(
        int planVersionId,
        string? materialCode = null,
        string? supplyType = null,
        string? commitmentStatus = null,
        string? orderNo = null,
        string? supplyDocumentNo = null,
        string? demandFactoryCode = null,
        string? supplyFactoryCode = null,
        string? supplyDocumentType = null,
        long? rootOrderId = null,
        int skip = 0,
        int take = 100,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null)
    {
        if (planVersionId <= 0) throw new ArgumentException("planVersionId is required");
        // 越界不静默回落（同 PI/订单页 R3 修法）：非正→默认 100；超上限→夹 500。
        if (take <= 0) take = 100;
        if (take > 500) take = 500;

        return await _repository.QueryAsync(
            planVersionId: planVersionId, materialCode: materialCode, supplyType: supplyType,
            commitmentStatus: commitmentStatus, orderNo: orderNo, supplyDocumentNo: supplyDocumentNo,
            rootOrderId: rootOrderId,
            demandFactoryCodes: SplitCsv(demandFactoryCode),
            supplyFactoryCodes: SplitCsv(supplyFactoryCode),
            supplyDocumentTypes: SplitCsv(supplyDocumentType),
            skip: skip, take: take, ct: ct, allowedFactories: allowedFactories);
    }

    /// <summary>筛选后总数（R2.1，11-14：与列表同参数集，含数据范围）。</summary>
    public async Task<int> CountAsync(
        int planVersionId,
        string? materialCode = null,
        string? supplyType = null,
        string? commitmentStatus = null,
        string? orderNo = null,
        string? supplyDocumentNo = null,
        string? demandFactoryCode = null,
        string? supplyFactoryCode = null,
        string? supplyDocumentType = null,
        long? rootOrderId = null,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null)
    {
        if (planVersionId <= 0) throw new ArgumentException("planVersionId is required");

        return await _repository.CountAsync(
            planVersionId: planVersionId, materialCode: materialCode, supplyType: supplyType,
            commitmentStatus: commitmentStatus, orderNo: orderNo, supplyDocumentNo: supplyDocumentNo,
            rootOrderId: rootOrderId,
            demandFactoryCodes: SplitCsv(demandFactoryCode),
            supplyFactoryCodes: SplitCsv(supplyFactoryCode),
            supplyDocumentTypes: SplitCsv(supplyDocumentType),
            ct: ct, allowedFactories: allowedFactories);
    }

    /// <summary>P07-R4（11-30）：未闭合结果列表（独立读面；take 上限 500 同主列表纪律）。</summary>
    public async Task<List<UnresolvedSupplyResultDto>> QueryUnresolvedAsync(
        int planVersionId,
        string? materialCode = null,
        string? category = null,
        int skip = 0,
        int take = 100,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null)
    {
        if (planVersionId <= 0) throw new ArgumentException("planVersionId is required");
        if (take <= 0) take = 100;
        if (take > 500) take = 500;
        return await _repository.QueryUnresolvedAsync(
            planVersionId, materialCode, category, skip, take, ct, allowedFactories);
    }

    /// <summary>P07-R4：未闭合结果总数（与列表同参数、同 WHERE）。</summary>
    public async Task<int> CountUnresolvedAsync(
        int planVersionId,
        string? materialCode = null,
        string? category = null,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null)
    {
        if (planVersionId <= 0) throw new ArgumentException("planVersionId is required");
        return await _repository.CountUnresolvedAsync(planVersionId, materialCode, category, ct, allowedFactories);
    }

    /// <summary>
    /// 按订单查询Pegging分配
    /// </summary>
    public async Task<List<PeggingTraceDto>> QueryByOrderAsync(
        int planVersionId,
        long orderId,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null)
    {
        if (planVersionId <= 0) throw new ArgumentException("planVersionId is required");
        if (orderId <= 0) throw new ArgumentException("orderId is required");

        return await _repository.QueryByOrderAsync(planVersionId, orderId, ct, allowedFactories);
    }

    /// <summary>
    /// 查询Pegging Trace汇总（R2.4，11-14：收进数据范围，与列表/计数同谓词）。
    /// </summary>
    public async Task<PeggingTraceSummaryDto> GetSummaryAsync(
        int planVersionId,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null)
    {
        if (planVersionId <= 0) throw new ArgumentException("planVersionId is required");

        return await _repository.GetSummaryAsync(planVersionId, ct, allowedFactories);
    }
}
