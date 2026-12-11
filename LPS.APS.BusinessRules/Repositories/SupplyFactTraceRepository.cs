using LPS.APS.Core.Dto;
using LPS.APS.Engine.Data;
using System.Data;

namespace LPS.APS.BusinessRules.Repositories;

/// <summary>
/// 供应事实原始追溯Repository实现
/// 从SupplyFact_Pipeline和ext_ERP_Received_ByDocument_View聚合查询
/// </summary>
public class SupplyFactTraceRepository : ISupplyFactTraceRepository
{
    private readonly DatabaseConnectionManager _connectionManager;

    public SupplyFactTraceRepository(DatabaseConnectionManager connectionManager)
    {
        _connectionManager = connectionManager ?? throw new ArgumentNullException(nameof(connectionManager));
    }

    // ── 12-10（4号位两件）：内层投影体单源——列表与 COUNT **共用同一文本**（分叉在源头堵死）。
    // 外层 documentType 谓词过滤在 CASE 计算列上（复用同一段映射，禁 WHERE 里另写第二份 CASE、
    // 禁反解成 SupplyType IN(...)——STOCK/PIPELINE 对 SupplyType 多对一，反解不唯一）。
    private const string PipelineProjection = @"
SELECT
    Id,
    'SUPPLY_PIPELINE' AS SourceType,
    SupplyType,
    MaterialCode,
    MaterialId,
    FactoryCode,
    StorageCode AS WarehouseCode,
    Quantity,
    ETA AS Eta,
    ReleaseDate,
    AvailableTime,
    CommitmentStatus,
    SourceDocumentNo,
    SourceDocumentLineNo,
    SourceSystem,
    SourceUpdatedAt,
    CAST(IsActive AS BIT) AS IsActive,
    SyncedAt,
    -- 12-10 Q4（4号位件）：单据类型=07 v5.1.17 冻结五值，映射与写侧 PeggingOrchestrator.MapPipelineDocumentType
    --   逐字同源（单源纪律）；未知细分=NULL（0≠未知）。禁由单号形态反推（CC/PO/TR/POT 混杂实测不可判）。
    CASE UPPER(LTRIM(RTRIM(ISNULL(SupplyType, ''))))
        WHEN 'OPEN_PO_REMAINING'   THEN 'PURCHASE_ORDER'
        WHEN 'VMI_ONSITE'          THEN 'STOCK'
        WHEN 'PURCHASE_IN_TRANSIT' THEN 'PIPELINE'
        WHEN 'ARRIVED_NOT_RECEIVED' THEN 'PIPELINE'
        ELSE NULL
    END AS DocumentType,
    NULL AS LastReceivedAt
FROM SupplyFact_Pipeline";

    /// <summary>过滤谓词（列表与 COUNT 单源；documentType 走外层计算列，与内层 CASE 同一份映射）。</summary>
    private const string PipelineWhere = @"
WHERE 1=1
    AND (@ActiveOnly = 0 OR IsActive = 1)
    AND (@MaterialCode IS NULL OR MaterialCode = @MaterialCode)
    AND (@MaterialId IS NULL OR MaterialId = @MaterialId)
    AND (@FactoryCode IS NULL OR FactoryCode = @FactoryCode)
    AND (@SupplyType IS NULL OR SupplyType = @SupplyType)
    AND (@SourceDocumentNo IS NULL OR SourceDocumentNo = @SourceDocumentNo)
    AND (@HasFactories = 0 OR FactoryCode IN @AllowedFactories)";

    /// <summary>12-10 R2（4号位件）：分页语义修**甲案且比甲更严**——排序/分页整体下推 SQL
    /// （单腿在跑=合并层恒等；"每腿各截 take 行再合并跳页"的旧形废止）。
    /// ⚠ RECEIVED 腿将来经 0 裁恢复时，须改为跨腿统一分页（UNION ALL 外层或全量归并），本注释即提示位。</summary>
    public async Task<(List<SupplyFactTraceDto> Items, int Total)> QueryPipelinePageAsync(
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
        // Dapper 列表参数只能出现在 IN 内；标量判空随列表扩参会触发 SQL 4145——用 Has 标志；
        // 空集 fail-closed 返空行＋total=0（0 为真值，键不省——4号位 R1 口径表逐行照办）。
        if (allowedFactories is { Count: 0 })
            return (new List<SupplyFactTraceDto>(), 0);
        var hasFactories = allowedFactories is { Count: > 0 };

        var parameters = new
        {
            ActiveOnly = activeOnly ? 1 : 0,
            MaterialCode = materialCode,
            MaterialId = materialId,
            FactoryCode = factoryCode,
            SupplyType = supplyType,
            SourceDocumentNo = sourceDocumentNo,
            HasFactories = hasFactories,
            AllowedFactories = allowedFactories,
            DocumentType = documentType,   // 上层已归一大写；null=不限
            Skip = Math.Max(0, skip),
            Take = take
        };

        var inner = PipelineProjection + PipelineWhere;
        // R1：documentType 过滤作用在**计算列**上（派生表外层，同一份 CASE——4号位 单源要点照办；
        //     不在 WHERE 另写 CASE、不反解 SupplyType IN）。
        var docFilter = documentType is null ? string.Empty
            : " AND x.DocumentType = @DocumentType";

        var total = await _connectionManager.QueryFirstOrDefaultAsync<int>(
            "SELECT COUNT(*) FROM (" + inner + ") x WHERE 1=1" + docFilter,
            parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 30);

        var results = (await _connectionManager.QueryAsync<SupplyFactTraceDto>(
            "SELECT x.* FROM (" + inner + ") x WHERE 1=1" + docFilter + @"
ORDER BY x.SyncedAt DESC, x.Id   -- tiebreaker：分页确定性（沿用旧主键全序）
OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY",
            parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 30)).ToList();

        await FillWarehouseNamesAsync(results, ct);   // 12-10 Q3-①：页内 ≤500 仓码批量解析（同 P07-R22 字典件）
        return (results, total);
    }

    public async Task<List<SupplyFactTraceDto>> QueryPipelineAsync(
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
        var (items, _) = await QueryPipelinePageAsync(
            materialCode, materialId, factoryCode, supplyType, sourceDocumentNo,
            activeOnly, skip, take, ct, allowedFactories);
        return items;
    }

    /// <summary>12-10 Q3-①：仓名解析（`ext_MES_ProcessCode_View.processname`，与 P07-R22 同一字典单源）；
    /// 字典未命中=保持 null（未提供），失败静默降级不阻断列表。</summary>
    private async Task FillWarehouseNamesAsync(List<SupplyFactTraceDto> rows, CancellationToken ct)
    {
        var codes = rows.Where(r => !string.IsNullOrWhiteSpace(r.WarehouseCode))
                        .Select(r => r.WarehouseCode!.Trim()).Distinct().ToList();
        if (codes.Count == 0) return;
        try
        {
            var pairs = (await _connectionManager.QueryAsync<WhCodeNameRow>(
                @"SELECT processcode AS Code, MIN(processname) AS Name
                  FROM ext_MES_ProcessCode_View
                  WHERE processcode IN @Codes
                  GROUP BY processcode",
                new { Codes = codes }, CommandType.Text, DatabaseId.APS, commandTimeout: 15)).ToList();
            var map = pairs.Where(p => !string.IsNullOrEmpty(p.Code))
                           .ToDictionary(p => p.Code!.Trim(), p => p.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase);
            foreach (var r in rows)
                if (!string.IsNullOrWhiteSpace(r.WarehouseCode)
                    && map.TryGetValue(r.WarehouseCode.Trim(), out var n) && !string.IsNullOrEmpty(n))
                    r.WarehouseName = n;
        }
        catch (Exception) { /* 降级=键省略，≠仓不存在 */ }
    }

    private sealed class WhCodeNameRow
    {
        public string? Code { get; set; }
        public string? Name { get; set; }
    }

    /// <summary>
    /// 【2026-11-24 起无调用方 · Owner 判定视图暂不使用】原读 ext_ERP_Received_ByDocument_View；
    /// 保留本方法仅作将来换源（直读 ERP_U13_Received 真表）的恢复骨架——恢复须经 0号位 裁决，
    /// 禁止在 QueryAllAsync 中直接改回读旧视图（其 DocumentType 为硬编码常量、底层为 U13 生产入库）。
    /// </summary>
    public async Task<List<SupplyFactTraceDto>> QueryReceivedAsync(
        string? materialCode = null,
        int? materialId = null,
        string? factoryCode = null,
        string? documentType = null,
        string? documentNo = null,
        bool activeOnly = true,
        int skip = 0,
        int take = 100,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null)
    {
        // Dapper 列表参数只进 IN；@AllowedFactories IS NULL 标量判空会随列表一起扩成 (…) 导致 4145，用 Has 标志替代；空集 fail-closed 返空。
        if (allowedFactories is { Count: 0 })
            return new List<SupplyFactTraceDto>();
        var hasFactories = allowedFactories is { Count: > 0 };

        // 从APS包装视图读取Received事实
        var sql = @"
SELECT
    'RECEIVED' AS SourceType,
    DocumentType AS SupplyType,
    MaterialCode,
    ISNULL(MasterID, 0) AS MaterialId,
    FactoryCode,
    WarehouseCode,
    ReceivedQty AS Quantity,
    NULL AS Eta,
    NULL AS ReleaseDate,
    NULL AS AvailableTime,
    NULL AS CommitmentStatus,
    DocumentNo AS SourceDocumentNo,
    NULL AS SourceDocumentLineNo,
    NULL AS SourceSystem,
    SourceUpdatedAt,
    CAST(IsActive AS BIT) AS IsActive,
    NULL AS SyncedAt,
    DocumentType,
    LastReceivedAt
FROM ext_ERP_Received_ByDocument_View
WHERE 1=1
    AND (@ActiveOnly = 0 OR IsActive = 1)
    AND (@MaterialCode IS NULL OR MaterialCode = @MaterialCode)
    AND (@MaterialId IS NULL OR MasterID = @MaterialId)
    AND (@FactoryCode IS NULL OR FactoryCode = @FactoryCode)
    AND (@DocumentType IS NULL OR DocumentType = @DocumentType)
    AND (@DocumentNo IS NULL OR DocumentNo = @DocumentNo)
    AND (@HasFactories = 0 OR FactoryCode IN @AllowedFactories)
ORDER BY LastReceivedAt DESC, DocumentType, DocumentNo, MaterialCode   -- tiebreaker：视图无 Id，文档三元组定序（全链清扫）
OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY";

        var parameters = new
        {
            ActiveOnly = activeOnly ? 1 : 0,
            MaterialCode = materialCode,
            MaterialId = materialId,
            FactoryCode = factoryCode,
            DocumentType = documentType,
            DocumentNo = documentNo,
            // P0 修复（4号位 10-19）：本段 SQL 有 @HasFactories 条件但参数对象漏传 → 端点必 500
            //（"必须声明标量变量 @HasFactories"）。第一段查询本就正确，本段照抄了 SQL 未照抄参数。
            HasFactories = hasFactories,
            AllowedFactories = allowedFactories,
            Skip = skip,
            Take = take
        };

        var results = await _connectionManager.QueryAsync<SupplyFactTraceDto>(
            sql, parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 30);

        return results.ToList();
    }

    /// <summary>12-10（4号位两件）：页形状读面——items（skip/take 作用在**合并后全量**的 SQL 上）
    /// ＋ total（**同筛选条件＋同授权范围**的 COUNT，与 items 同口径单源）。
    /// RECEIVED 腿仍整腿停用（2026-11-24 Owner 判定；恢复须经 0 裁决并改跨腿统一分页，见 QueryPipelinePageAsync 注释）。
    /// sourceType='RECEIVED' ⇒ 空 items＋total=0（如实空，不造行）。</summary>
    public async Task<(List<SupplyFactTraceDto> Items, int Total)> QueryPageAsync(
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
        if (!string.IsNullOrEmpty(sourceType) && sourceType != "SUPPLY_PIPELINE")
            return (new List<SupplyFactTraceDto>(), 0);   // 仅 RECEIVED 指定 ⇒ 停用腿如实空

        return await QueryPipelinePageAsync(
            materialCode, materialId, factoryCode, supplyType, sourceDocumentNo,
            activeOnly, skip, take, ct, allowedFactories, documentType);
    }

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
        var (items, _) = await QueryPageAsync(
            sourceType, materialCode, materialId, factoryCode, supplyType, sourceDocumentNo,
            activeOnly, skip, take, ct, allowedFactories);
        return items;
    }
}
