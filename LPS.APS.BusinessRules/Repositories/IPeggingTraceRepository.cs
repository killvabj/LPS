using LPS.APS.Core.Dto;

namespace LPS.APS.BusinessRules.Repositories;

/// <summary>
/// Pegging Trace查询Repository接口
/// </summary>
public interface IPeggingTraceRepository
{
    /// <summary>
    /// 查询Pegging分配列表
    /// </summary>
    Task<List<PeggingTraceDto>> QueryAsync(
        int planVersionId,
        string? materialCode = null,
        string? supplyType = null,
        string? commitmentStatus = null,
        string? orderNo = null,
        string? supplyDocumentNo = null,
        long? rootOrderId = null,
        IReadOnlyList<string>? demandFactoryCodes = null,
        IReadOnlyList<string>? supplyFactoryCodes = null,
        IReadOnlyList<string>? supplyDocumentTypes = null,
        int skip = 0,
        int take = 100,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null,
        IReadOnlyList<string>? supplyWarehouseCodes = null,   // P07-R9（12-01）：仓库码（多值；列现值全空，谓词先备）
        string? supplySourceKey = null,
        IReadOnlyList<long>? rootOrderIds = null,
        IReadOnlyList<string>? lateStates = null);                     // P07-R13：来源级下钻（与归组同一身份表达式）；P08-Q1：晚到三态过滤（列表仅 LATE/ON_TIME）

    /// <summary>
    /// 筛选后总数（R2.1，11-14：与 <see cref="QueryAsync"/> 同一 WHERE 文本/同一参数对象；空范围集 fail-closed=0）。
    /// </summary>
    Task<int> CountAsync(
        int planVersionId,
        string? materialCode = null,
        string? supplyType = null,
        string? commitmentStatus = null,
        string? orderNo = null,
        string? supplyDocumentNo = null,
        long? rootOrderId = null,
        IReadOnlyList<string>? demandFactoryCodes = null,
        IReadOnlyList<string>? supplyFactoryCodes = null,
        IReadOnlyList<string>? supplyDocumentTypes = null,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null,
        IReadOnlyList<string>? supplyWarehouseCodes = null,
        string? supplySourceKey = null,
        IReadOnlyList<long>? rootOrderIds = null,
        IReadOnlyList<string>? lateStates = null);   // P08-Q1：晚到三态计数（**三态全支持**，含 UNDETERMINED）

    /// <summary>
    /// P07-R4（11-30）：**未闭合结果**独立读面（`APS_UnresolvedCrossFactorySupplyResult` 只读；
    /// 不并入 PSA 主列表——稿第 235 行「不伪装成正式 Supply」）。与 <see cref="CountUnresolvedAsync"/> 同一 WHERE 单源。
    /// </summary>
    Task<List<UnresolvedSupplyResultDto>> QueryUnresolvedAsync(
        int planVersionId,
        string? materialCode = null,
        string? category = null,
        int skip = 0,
        int take = 100,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null);

    /// <summary>P07-R4：未闭合结果总数（与列表同一 WHERE；空范围集 fail-closed=0）。</summary>
    Task<int> CountUnresolvedAsync(
        int planVersionId,
        string? materialCode = null,
        string? category = null,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null);

    /// <summary>
    /// 按订单查询Pegging分配（11-14：补数据范围谓词，同列表单源）。
    /// </summary>
    Task<List<PeggingTraceDto>> QueryByOrderAsync(
        int planVersionId,
        long orderId,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null);

    /// <summary>
    /// 查询Pegging Trace汇总（11-14：三查全部收进数据范围，与列表/计数同谓词单源）。
    /// </summary>
    Task<PeggingTraceSummaryDto> GetSummaryAsync(
        int planVersionId,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null);

    /// <summary>
    /// P07-R13（11-30/12-01）：**供给清单服务端归组**——一行一个供给来源（身份表达式与列表行同一单源）。
    /// 与列表同一 WHERE（筛选参数全同源）⇒ 覆盖筛选后的**全部**来源，不再依赖前端窗口。空范围集 fail-closed=空。
    /// </summary>
    Task<PeggingSupplyGroupResultDto> QuerySuppliesAsync(
        int planVersionId,
        string? materialCode = null,
        string? supplyType = null,
        string? commitmentStatus = null,
        string? orderNo = null,
        string? supplyDocumentNo = null,
        long? rootOrderId = null,
        IReadOnlyList<string>? demandFactoryCodes = null,
        IReadOnlyList<string>? supplyFactoryCodes = null,
        IReadOnlyList<string>? supplyDocumentTypes = null,
        IReadOnlyList<string>? supplyWarehouseCodes = null,
        string? supplySourceKey = null,
        IReadOnlyList<long>? rootOrderIds = null,
        int skip = 0,
        int take = 200,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null);

    /// <summary>P07-R21-③（12-01 v1.4）：**需求级读面**（一行＝一个「根订单 × 物料」需求；零承接需求不在此面）。</summary>
    Task<PeggingDemandLedgerResultDto> QueryDemandsAsync(
        int planVersionId,
        string? materialCode = null,
        string? supplyType = null,
        string? commitmentStatus = null,
        string? orderNo = null,
        string? supplyDocumentNo = null,
        long? rootOrderId = null,
        IReadOnlyList<string>? demandFactoryCodes = null,
        IReadOnlyList<string>? supplyFactoryCodes = null,
        IReadOnlyList<string>? supplyDocumentTypes = null,
        IReadOnlyList<string>? supplyWarehouseCodes = null,
        string? supplySourceKey = null,
        IReadOnlyList<long>? rootOrderIds = null,
        int skip = 0,
        int take = 200,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null);

    /// <summary>P07-R18（12-01 v1.3）：物料候选（编码＋品名＋单位；模糊、limit≤200）。</summary>
    Task<List<MaterialLookupItemDto>> QueryMaterialsAsync(
        string? search = null, int limit = 50, CancellationToken ct = default);

    /// <summary>P07-R13：来源总数（与 <see cref="QuerySuppliesAsync"/> 同一 WHERE 与同一来源身份表达式）。</summary>
    Task<int> CountSuppliesAsync(
        int planVersionId,
        string? materialCode = null,
        string? supplyType = null,
        string? commitmentStatus = null,
        string? orderNo = null,
        string? supplyDocumentNo = null,
        long? rootOrderId = null,
        IReadOnlyList<string>? demandFactoryCodes = null,
        IReadOnlyList<string>? supplyFactoryCodes = null,
        IReadOnlyList<string>? supplyDocumentTypes = null,
        IReadOnlyList<string>? supplyWarehouseCodes = null,
        string? supplySourceKey = null,
        IReadOnlyList<long>? rootOrderIds = null,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null);
}
