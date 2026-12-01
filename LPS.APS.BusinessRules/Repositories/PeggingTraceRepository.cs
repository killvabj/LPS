using LPS.APS.Core.Dto;
using LPS.APS.Engine.Data;
using System.Data;

namespace LPS.APS.BusinessRules.Repositories;

/// <summary>
/// Pegging Trace查询Repository实现
/// 直接读取PeggingSupplyAllocation表
/// </summary>
public class PeggingTraceRepository : IPeggingTraceRepository
{
    private readonly DatabaseConnectionManager _connectionManager;

    public PeggingTraceRepository(DatabaseConnectionManager connectionManager)
    {
        _connectionManager = connectionManager ?? throw new ArgumentNullException(nameof(connectionManager));
    }

    // ── 11-14（4号位《供需追溯列表端点需返筛选后total…》件 R2.2）：**列表 / count / summary 同一 WHERE 文本单源** ──
    // 核心筛选与数据范围谓词分两段常量，三处拼接；「total 与列表两个口径」结构性消除
    // （同订单页 KPI 三桶单源、人工ETA 桶常量的同型纪律）。
    // 核心筛选沿用 10-19 既定语义：commitmentStatus=UNKNOWN 特判 IS NULL（与汇总 ISNULL 同口径）、
    // orderNo 依赖 RootOrderNo/CurrentOrderNo（dev 全 NULL，写入侧归 2号位，筛选用 rootOrderId）。
    // 11-30 P07 件后：列一律 **p. 限定**（列表/按单两路新增 [Order]、CrossFactoryEdge 两个 LEFT JOIN，
    // 不限定会与 [Order].Id/MaterialCode/OrderType 撞名）。
    private const string TraceWhereCore = @"
WHERE p.PlanVersionId = @PlanVersionId
    AND (@MaterialCode IS NULL OR p.MaterialCode LIKE '%' + @MaterialCode + '%')
    AND (@SupplyType IS NULL OR p.SupplyType = @SupplyType)
    AND (@CommitmentStatus IS NULL
         OR (@CommitmentStatus = 'UNKNOWN' AND p.CommitmentStatus IS NULL)
         OR p.CommitmentStatus = @CommitmentStatus)
    AND (@OrderNo IS NULL OR p.RootOrderNo LIKE '%' + @OrderNo + '%' OR p.CurrentOrderNo LIKE '%' + @OrderNo + '%')
    AND (@RootOrderId IS NULL OR p.RootOrderId = @RootOrderId)
    AND (@SupplyDocumentNo IS NULL OR p.SupplyDocumentNo LIKE '%' + @SupplyDocumentNo + '%')
    -- P07 H1/H3（11-23 4号位件）：工厂双侧独立参数（语义不同不合并；合并判据待 0 裁）＋来源单据类型。
    -- ⚠supplyDocumentType 列实库全 NULL（**3,290,383/3,290,383**，11-30 复测）⇒ 谓词合法、现值域任何取值实测空；数据缺口归 0 分派 2号位。
    -- Dapper 列表纪律：Has 标志＋IN，禁 `@X IS NULL OR IN @X`（SQL 4145 教训）。
    AND (@HasDemandFactories = 0 OR p.DemandFactoryCode IN @DemandFactoryCodes)
    AND (@HasSupplyFactories = 0 OR p.SupplyFactoryCode IN @SupplyFactoryCodes)
    AND (@HasDocTypes = 0 OR p.SupplyDocumentType IN @SupplyDocumentTypes)";

    /// <summary>数据范围谓词（DemandFactoryCode，31-0 Q2 裁决；空集 fail-closed 由调用方前置处理）。</summary>
    private const string TraceScopePredicate = @"
    AND (@HasFactories = 0 OR p.DemandFactoryCode IN @AllowedFactories)";

    // 11-30（P07 件）：两个**只读富化** LEFT JOIN（都不是新事实，只是把已有键翻成可读身份）：
    //  ① [Order] 按 RootOrderId=Id ⇒ `RootInstructionNo`＝MTS_InstructionNo（PI Position 两侧互认的**数值**键，
    //    实测 PV 999679 覆盖 540/540 行、其中 PI 类 524/524 行在 Position 快照内）；
    //  ② APS_BOM_CROSS_FACTORY_EDGE_RAW 按 CrossFactoryEdgeId=Id ⇒ SH 的**源/目标厂**（实测 join 100%：999634 84,877/84,877）。
    private const string TraceFromJoins = @"
FROM PeggingSupplyAllocation p
LEFT JOIN [Order] o ON o.Id = p.RootOrderId AND o.PlanVersionId = p.PlanVersionId
LEFT JOIN APS_BOM_CROSS_FACTORY_EDGE_RAW r ON r.Id = p.CrossFactoryEdgeId";

    private const string TraceSelectCols = @"
SELECT
    p.Id,
    p.PlanVersionId,
    p.ScheduleRunId,
    p.AllocationSequence,
    p.RootOrderId,
    p.RootOrderNo,
    o.MTS_InstructionNo AS RootInstructionNo,
    p.CurrentOrderId,
    p.CurrentOrderNo,
    p.OrderType,
    p.MaterialCode,
    p.MaterialId,
    p.DemandFactoryCode,
    p.DemandStageCode,
    p.DemandQty,
    p.AllocatedQty,
    p.SupplyType,
    p.SupplyFactoryCode,
    p.SupplyWarehouseCode,
    p.ERPProperty,
    p.SupplyDocumentType,
    p.SupplyDocumentNo,
    p.SupplyMode,
    p.CrossFactoryEdgeId,
    r.FromFactoryCode AS CrossFactorySourceFactoryCode,
    r.ToFactoryCode AS CrossFactoryTargetFactoryCode,
    p.TransportLeadTimeHours,
    p.ETA,
    p.KnownAvailableTime,
    p.CommitmentStatus,
    p.AttachStageCode,
    p.CompletedStageCode,
    p.NextRequiredStageCode,
    p.CreatedAt";

    public async Task<List<PeggingTraceDto>> QueryAsync(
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
        IReadOnlySet<string>? allowedFactories = null)
    {
        // Dapper 列表参数只进 IN；@AllowedFactories IS NULL 标量判空会随列表一起扩成 (…) 导致 4145，用 Has 标志替代；空集 fail-closed 返空。
        if (allowedFactories is { Count: 0 })
            return new List<PeggingTraceDto>();
        var hasFactories = allowedFactories is { Count: > 0 };
        var hasDemandFactories = demandFactoryCodes is { Count: > 0 };
        var hasSupplyFactories = supplyFactoryCodes is { Count: > 0 };
        var hasDocTypes = supplyDocumentTypes is { Count: > 0 };

        var sql = TraceSelectCols + TraceFromJoins + TraceWhereCore + TraceScopePredicate + @"
ORDER BY p.AllocationSequence
OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY";

        var parameters = new
        {
            PlanVersionId = planVersionId,
            MaterialCode = materialCode,
            SupplyType = supplyType,
            CommitmentStatus = commitmentStatus,
            OrderNo = orderNo,
            SupplyDocumentNo = supplyDocumentNo,
            RootOrderId = rootOrderId,
            HasDemandFactories = hasDemandFactories,
            DemandFactoryCodes = demandFactoryCodes,
            HasSupplyFactories = hasSupplyFactories,
            SupplyFactoryCodes = supplyFactoryCodes,
            HasDocTypes = hasDocTypes,
            SupplyDocumentTypes = supplyDocumentTypes,
            HasFactories = hasFactories,
            AllowedFactories = allowedFactories,
            Skip = skip,
            Take = take
        };

        var results = await _connectionManager.QueryAsync<PeggingTraceDto>(
            sql, parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 30);

        return results.ToList();
    }

    /// <summary>
    /// R2.1（11-14 4号位件，形状 B）：与 <see cref="QueryAsync"/> **同一 WHERE 文本**的筛选后总数。
    /// 空范围集 fail-closed=0；返回 0 与"查无数据"在**范围集为空**时不可区分——调用方（端点）只对真实空集返回 0，
    /// 范围拒绝应另走权限语义（本端点权限在控制器层，越权账号在 Scope 解析处即被收窄/拒绝）。
    /// </summary>
    public async Task<int> CountAsync(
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
        IReadOnlySet<string>? allowedFactories = null)
    {
        if (allowedFactories is { Count: 0 })
            return 0;
        var hasFactories = allowedFactories is { Count: > 0 };
        var hasDemandFactories = demandFactoryCodes is { Count: > 0 };
        var hasSupplyFactories = supplyFactoryCodes is { Count: > 0 };
        var hasDocTypes = supplyDocumentTypes is { Count: > 0 };

        // count 无 JOIN（列已 p. 限定 ⇒ 只需给基表加别名即可，与列表同一 WHERE 文本）
        var sql = "SELECT COUNT(*) FROM PeggingSupplyAllocation p" + TraceWhereCore + TraceScopePredicate;

        var parameters = new
        {
            PlanVersionId = planVersionId,
            MaterialCode = materialCode,
            SupplyType = supplyType,
            CommitmentStatus = commitmentStatus,
            OrderNo = orderNo,
            SupplyDocumentNo = supplyDocumentNo,
            RootOrderId = rootOrderId,
            HasDemandFactories = hasDemandFactories,
            DemandFactoryCodes = demandFactoryCodes,
            HasSupplyFactories = hasSupplyFactories,
            SupplyFactoryCodes = supplyFactoryCodes,
            HasDocTypes = hasDocTypes,
            SupplyDocumentTypes = supplyDocumentTypes,
            HasFactories = hasFactories,
            AllowedFactories = allowedFactories
        };

        return await _connectionManager.QueryFirstOrDefaultAsync<int>(
            sql, parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 30);
    }

    // ── P07-R4（11-30 4号位件）：**未闭合结果读面**（`APS_UnresolvedCrossFactorySupplyResult`，只读） ──
    // 稿第 235 行要求「非正式、非承诺结果…作为辅助说明/未闭合结果**显示**，不伪装成正式 Supply/Allocation/PI/SH 单据」；
    // 该表 22 列（含 UnresolvedCategory/RequiredQty/LegallyAllocatedQty/UnresolvedQty/EvidenceBasisCode/
    // ActualSHOrderNo/ActualProductionInstructionNo/CommitmentStatus/NeedByTime），实测 7 PV 共 2,165 行、
    // 分类唯一值 SH_MISSING、承诺性 NOT_COMMITTED；本节按**独立读面**投影，绝不并入 PSA 主列表。
    private const string UnresolvedWhere = @"
WHERE u.PlanVersionId = @PlanVersionId
    AND (@MaterialCode IS NULL OR u.MaterialCode LIKE '%' + @MaterialCode + '%')
    AND (@Category IS NULL OR u.UnresolvedCategory = @Category)
    AND (@HasFactories = 0 OR tf.Code IN @AllowedFactories)";

    private const string UnresolvedSelectCols = @"
SELECT
    u.Id, u.PlanVersionId, u.ScheduleRunId, u.RootOrderId,
    o.OrderNo                AS RootOrderNo,
    u.RootDemandKey, u.MaterialId, u.MaterialCode, u.DomainKey,
    sf.Code                  AS SourceFactoryCode,
    tf.Code                  AS TargetFactoryCode,
    u.NeedByTime, u.RequiredQty, u.LegallyAllocatedQty, u.UnresolvedQty,
    u.UnresolvedCategory, u.ActualSHOrderNo, u.ActualProductionInstructionNo,
    u.EvidenceBasisCode, u.IssueRemark, u.CommitmentStatus, u.CreatedAt
FROM APS_UnresolvedCrossFactorySupplyResult u
LEFT JOIN Factory sf ON sf.Id = u.SourceFactoryId
LEFT JOIN Factory tf ON tf.Id = u.TargetFactoryId
LEFT JOIN [Order] o ON o.Id = u.RootOrderId AND o.PlanVersionId = u.PlanVersionId";

    /// <summary>未闭合结果列表（与 <see cref="CountUnresolvedAsync"/> 同一 UnresolvedWhere 单源）。</summary>
    public async Task<List<UnresolvedSupplyResultDto>> QueryUnresolvedAsync(
        int planVersionId,
        string? materialCode = null,
        string? category = null,
        int skip = 0,
        int take = 100,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null)
    {
        if (allowedFactories is { Count: 0 })
            return new List<UnresolvedSupplyResultDto>();
        var hasFactories = allowedFactories is { Count: > 0 };

        var sql = UnresolvedSelectCols + UnresolvedWhere + @"
ORDER BY u.Id
OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY";

        var results = await _connectionManager.QueryAsync<UnresolvedSupplyResultDto>(
            sql,
            new
            {
                PlanVersionId = planVersionId,
                MaterialCode = materialCode,
                Category = category,
                HasFactories = hasFactories,
                AllowedFactories = allowedFactories,
                Skip = skip,
                Take = take
            },
            CommandType.Text, DatabaseId.APS, commandTimeout: 30);

        return results.ToList();
    }

    /// <summary>未闭合结果计数（与列表同一 UnresolvedWhere；空范围集 fail-closed=0）。</summary>
    public async Task<int> CountUnresolvedAsync(
        int planVersionId,
        string? materialCode = null,
        string? category = null,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null)
    {
        if (allowedFactories is { Count: 0 })
            return 0;
        var hasFactories = allowedFactories is { Count: > 0 };

        var sql = @"SELECT COUNT(*)
FROM APS_UnresolvedCrossFactorySupplyResult u
LEFT JOIN Factory tf ON tf.Id = u.TargetFactoryId" + UnresolvedWhere;

        return await _connectionManager.QueryFirstOrDefaultAsync<int>(
            sql,
            new
            {
                PlanVersionId = planVersionId,
                MaterialCode = materialCode,
                Category = category,
                HasFactories = hasFactories,
                AllowedFactories = allowedFactories
            },
            CommandType.Text, DatabaseId.APS, commandTimeout: 30);
    }

    /// <summary>
    /// 按订单查询Pegging分配。
    /// 11-14：补数据范围谓词（同列表同一 TraceScopePredicate）——此前本查询**完全不过 Scope**，
    /// 属同族越权面（受限账号可凭一个 orderId 拿到他厂分配行）；空范围集 fail-closed 返空。
    /// </summary>
    public async Task<List<PeggingTraceDto>> QueryByOrderAsync(
        int planVersionId,
        long orderId,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null)
    {
        if (allowedFactories is { Count: 0 })
            return new List<PeggingTraceDto>();
        var hasFactories = allowedFactories is { Count: > 0 };

        var sql = TraceSelectCols + TraceFromJoins + @"
WHERE p.PlanVersionId = @PlanVersionId
    AND (p.RootOrderId = @OrderId OR p.CurrentOrderId = @OrderId)" + TraceScopePredicate + @"
ORDER BY p.AllocationSequence";

        var parameters = new
        {
            PlanVersionId = planVersionId,
            OrderId = orderId,
            HasFactories = hasFactories,
            AllowedFactories = allowedFactories
        };

        var results = await _connectionManager.QueryAsync<PeggingTraceDto>(
            sql, parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 30);

        return results.ToList();
    }

    /// <summary>
    /// Pegging Trace汇总。
    /// 11-14（R2.4 裁定**收进数据范围**）：三查全部追加同一 <see cref="TraceScopePredicate"/>——
    /// 旧版不带范围，受限账号看到全厂总数（dev 999512：pmc 列表 17,181 而 summary 报 73,375，虚高 4.27 倍），
    /// 既是口径分叉也是元数据泄漏；空范围集 fail-closed 返空汇总。
    /// ⚠ 前端「当前计划版本的全部笔数」文案需改为「当前账号可见笔数」（复函已告知）。
    /// </summary>
    public async Task<PeggingTraceSummaryDto> GetSummaryAsync(
        int planVersionId,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null)
    {
        if (allowedFactories is { Count: 0 })
            return new PeggingTraceSummaryDto { PlanVersionId = planVersionId };
        var hasFactories = allowedFactories is { Count: > 0 };
        var summaryParams = new { PlanVersionId = planVersionId, HasFactories = hasFactories, AllowedFactories = allowedFactories };

        // 总数统计
        var totalSql = @"
SELECT COUNT(*) AS TotalAllocations
FROM PeggingSupplyAllocation p
WHERE p.PlanVersionId = @PlanVersionId" + TraceScopePredicate;

        var total = (await _connectionManager.QueryAsync<int>(
            totalSql, summaryParams, CommandType.Text, DatabaseId.APS, commandTimeout: 10))
            .FirstOrDefault();

        // SupplyType统计
        var supplyTypeSql = @"
SELECT
    p.SupplyType,
    COUNT(*) AS Count,
    SUM(p.AllocatedQty) AS TotalAllocatedQty
FROM PeggingSupplyAllocation p
WHERE p.PlanVersionId = @PlanVersionId" + TraceScopePredicate + @"
GROUP BY p.SupplyType
ORDER BY COUNT(*) DESC";

        var supplyTypeCounts = (await _connectionManager.QueryAsync<SupplyTypeCountDto>(
            supplyTypeSql, summaryParams, CommandType.Text, DatabaseId.APS, commandTimeout: 10))
            .ToList();

        // CommitmentStatus统计
        var commitmentSql = @"
SELECT
    ISNULL(p.CommitmentStatus, 'UNKNOWN') AS CommitmentStatus,
    COUNT(*) AS Count,
    SUM(p.AllocatedQty) AS TotalAllocatedQty
FROM PeggingSupplyAllocation p
WHERE p.PlanVersionId = @PlanVersionId" + TraceScopePredicate + @"
GROUP BY p.CommitmentStatus
ORDER BY COUNT(*) DESC";

        var commitmentCounts = (await _connectionManager.QueryAsync<CommitmentStatusCountDto>(
            commitmentSql, summaryParams, CommandType.Text, DatabaseId.APS, commandTimeout: 10))
            .ToList();

        // Q3（11-16 4号位矩阵回执 §四.Q3）：「源批缺」**追溯侧显式位**——判据=供给事实现批在否
        // （D05 定稿：IsActive=现批代理）。姿势注记：现批恒为最新插入段（实库 MIN(active Id)=5.35M、
        // 全表 85 万），**倒序 TOP 1=0ms**；正向 EXISTS 全扫 ≈217ms 禁用。探测失败= null（未判定），
        // 不把故障说成"没批次"（三态纪律，同 isMatched 口径）。
        bool? batchPresent = null;
        string? batchNo = null;
        try
        {
            batchNo = await _connectionManager.QueryFirstOrDefaultAsync<string>(
                @"SELECT TOP 1 BatchNo FROM SupplyFact_Pipeline WHERE IsActive = 1 ORDER BY Id DESC",
                null, CommandType.Text, DatabaseId.APS, commandTimeout: 5);
            batchPresent = batchNo is not null;
        }
        catch
        {
            // 保持 null：前端此态显示"未判定"，不落"源批缺"文案。
        }

        return new PeggingTraceSummaryDto
        {
            PlanVersionId = planVersionId,
            TotalAllocations = total,
            SupplyTypeCounts = supplyTypeCounts,
            CommitmentStatusCounts = commitmentCounts,
            SupplyBatchPresent = batchPresent,
            SupplyBatchNo = batchNo
        };
    }
}
