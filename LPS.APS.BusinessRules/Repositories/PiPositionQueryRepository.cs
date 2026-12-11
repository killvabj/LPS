using LPS.APS.Core.Dto;
using LPS.APS.Engine.Data;
using System.Data;

namespace LPS.APS.BusinessRules.Repositories;

/// <summary>
/// PI Position查询Repository实现
/// 直接读取ProductionInstructionPositionSnapshot表
/// </summary>
public class PiPositionQueryRepository : IPiPositionQueryRepository
{
    private readonly DatabaseConnectionManager _connectionManager;

    public PiPositionQueryRepository(DatabaseConnectionManager connectionManager)
    {
        _connectionManager = connectionManager ?? throw new ArgumentNullException(nameof(connectionManager));
    }

    public async Task<List<PiPositionDto>> QueryAsync(
        int planVersionId,
        string? productionInstructionNo = null,
        string? materialCode = null,
        string? positionType = null,
        string? stageCode = null,
        int skip = 0,
        int take = 100,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null)
    {
        // Dapper 列表参数只进 IN；@AllowedFactories IS NULL 标量判空会随列表一起扩成 (…) 导致 4145，用 Has 标志替代；空集 fail-closed 返空。
        if (allowedFactories is { Count: 0 })
            return new List<PiPositionDto>();
        var hasFactories = allowedFactories is { Count: > 0 };

        var sql = @"
SELECT
    p.Id,
    p.ScheduleRunId,
    p.PlanVersionId,
    p.ProductionInstructionNo,
    p.MaterialId,
    p.MaterialCode,
    p.PositionType,
    p.Quantity,
    p.CurrentStageCode,
    p.NextStageCode,
    p.AvailableTime,
    p.SourceType,
    p.SourceKey,
    p.IssueCode,
    p.Confidence,
    p.CreatedAt
FROM ProductionInstructionPositionSnapshot p
LEFT JOIN [Order] o
    ON o.PlanVersionId = p.PlanVersionId
   AND o.MTS_InstructionNo = p.ProductionInstructionNo
WHERE p.PlanVersionId = @PlanVersionId
    AND (@PINO IS NULL OR p.ProductionInstructionNo LIKE '%' + @PINO + '%')
    AND (@MaterialCode IS NULL OR p.MaterialCode LIKE '%' + @MaterialCode + '%')
    AND (@PositionType IS NULL OR p.PositionType = @PositionType)
    AND (@StageCode IS NULL OR p.CurrentStageCode = @StageCode OR p.NextStageCode = @StageCode)
    AND (@HasFactories = 0 OR o.SourceFactoryId IN @AllowedFactories)
ORDER BY p.ProductionInstructionNo, p.PositionType, p.Id   -- tiebreaker：同 PI 同类型可多行，分页需唯一尾键（全链清扫）
OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY";

        var parameters = new
        {
            PlanVersionId = planVersionId,
            PINO = productionInstructionNo,
            MaterialCode = materialCode,
            PositionType = positionType,
            StageCode = stageCode,
            HasFactories = hasFactories,
            AllowedFactories = allowedFactories,
            Skip = skip,
            Take = take
        };

        var results = await _connectionManager.QueryPooledHeavyAsync<PiPositionDto>(
            sql, parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 30);

        return results.ToList();
    }

    public async Task<PiPositionSummaryDto> GetSummaryAsync(
        int planVersionId,
        CancellationToken ct = default)
    {
        var summaryParams = new { PlanVersionId = planVersionId };

        // 汇总统计
        var summarySql = @"
SELECT
    @PlanVersionId AS PlanVersionId,
    COUNT(DISTINCT ProductionInstructionNo) AS PiCount,
    COUNT(*) AS TotalPositions
FROM ProductionInstructionPositionSnapshot
WHERE PlanVersionId = @PlanVersionId";

        var summary = (await _connectionManager.QueryPooledHeavyAsync<PiPositionSummaryDto>(
            summarySql, summaryParams, CommandType.Text, DatabaseId.APS, commandTimeout: 10))
            .FirstOrDefault() ?? new PiPositionSummaryDto { PlanVersionId = planVersionId };

        // PositionType统计
        var typeSql = @"
SELECT
    PositionType,
    COUNT(*) AS Count,
    SUM(Quantity) AS TotalQuantity
FROM ProductionInstructionPositionSnapshot
WHERE PlanVersionId = @PlanVersionId
GROUP BY PositionType
ORDER BY COUNT(*) DESC";

        var typeCounts = (await _connectionManager.QueryPooledHeavyAsync<PositionTypeCountDto>(
            typeSql, summaryParams, CommandType.Text, DatabaseId.APS, commandTimeout: 10))
            .ToList();

        return new PiPositionSummaryDto
        {
            PlanVersionId = summary.PlanVersionId,
            PiCount = summary.PiCount,
            TotalPositions = summary.TotalPositions,
            PositionTypeCounts = typeCounts
        };
    }

    /// <summary>
    /// 单 PI 的全部 Position 行。
    /// ⚠12-01 顺修同族 Scope 洞：旧版**完全不过 Data Scope**（受限账号凭一个 PI 号即可拿到他厂位置行，
    /// 与 11-14 供需追溯 `order/{id}` 同型）——现补 `[Order]` LEFT JOIN + `SourceFactoryId` IN 授权集（空集 fail-closed）。
    /// </summary>
    public async Task<List<PiPositionDto>> GetByProductionInstructionAsync(
        int planVersionId,
        string productionInstructionNo,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null)
    {
        if (allowedFactories is { Count: 0 })
            return new List<PiPositionDto>();
        var hasFactories = allowedFactories is { Count: > 0 };

        var sql = @"
SELECT
    p.Id,
    p.ScheduleRunId,
    p.PlanVersionId,
    p.ProductionInstructionNo,
    p.MaterialId,
    p.MaterialCode,
    p.PositionType,
    p.Quantity,
    p.CurrentStageCode,
    p.NextStageCode,
    p.AvailableTime,
    p.SourceType,
    p.SourceKey,
    p.IssueCode,
    p.Confidence,
    p.CreatedAt
FROM ProductionInstructionPositionSnapshot p
LEFT JOIN [Order] o
    ON o.PlanVersionId = p.PlanVersionId
   AND o.MTS_InstructionNo = p.ProductionInstructionNo
WHERE p.PlanVersionId = @PlanVersionId
    AND p.ProductionInstructionNo = @ProductionInstructionNo
    AND (@HasFactories = 0 OR o.SourceFactoryId IN @AllowedFactories)
ORDER BY p.PositionType, p.Id";

        var parameters = new
        {
            PlanVersionId = planVersionId,
            ProductionInstructionNo = productionInstructionNo,
            HasFactories = hasFactories,
            AllowedFactories = allowedFactories
        };

        var results = await _connectionManager.QueryPooledHeavyAsync<PiPositionDto>(
            sql, parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 10);

        return results.ToList();
    }

    /// <summary>P07（12-01）：**单 PI 位置总量**——同一 Scope 谓词；一行总量 + 按 PositionType 分组。</summary>
    public async Task<PiPositionTotalDto> GetTotalAsync(
        int planVersionId,
        string productionInstructionNo,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null)
    {
        if (allowedFactories is { Count: 0 })
            return new PiPositionTotalDto { PlanVersionId = planVersionId, ProductionInstructionNo = productionInstructionNo };
        var hasFactories = allowedFactories is { Count: > 0 };
        var parameters = new
        {
            PlanVersionId = planVersionId,
            ProductionInstructionNo = productionInstructionNo,
            HasFactories = hasFactories,
            AllowedFactories = allowedFactories
        };

        // 12-11 函四 Q1（4号位件·1.5s/并发串行定因两条，本件修其一、索引归 2号位）：
        // ①并发串行=本方法两查询原走**旧单连接通道**（QueryAsync 进程内每库一条连接 take/release），
        //   20 并发排队⇒30s 超时——改 `QueryPooledHeavyAsync`（r14665 池化入口族，同甘特迁移批口径）；
        // ②单发慢=`[Order]` 关联无 `MTS_InstructionNo` 前导索引（每 PV ~12 万行 join 扫）。
        //   本件修：**厂范围授权存在才挂 join**（Global 视角直接单表 IX_PIPosition_Plan_PI seek，毫秒级）；
        //   带厂过滤的 join 保留正确性优先，索引 `IX_Order_Pv_MTS(PlanVersionId, MTS_InstructionNo) INCLUDE(SourceFactoryId)`
        //   属 2号位 库对象——回执已列请求。
        var joinClause = hasFactories ? @"
LEFT JOIN [Order] o
    ON o.PlanVersionId = p.PlanVersionId
   AND o.MTS_InstructionNo = p.ProductionInstructionNo" : string.Empty;
        var facClause = hasFactories ? @"
    AND o.SourceFactoryId IN @AllowedFactories" : string.Empty;

        var totalSql = @"
SELECT COUNT(*) AS PositionCount, ISNULL(SUM(p.Quantity), 0) AS TotalQuantity
FROM ProductionInstructionPositionSnapshot p" + joinClause + @"
WHERE p.PlanVersionId = @PlanVersionId
    AND p.ProductionInstructionNo = @ProductionInstructionNo" + facClause;

        var typeSql = @"
SELECT p.PositionType, COUNT(*) AS Count, ISNULL(SUM(p.Quantity), 0) AS TotalQuantity
FROM ProductionInstructionPositionSnapshot p" + joinClause + @"
WHERE p.PlanVersionId = @PlanVersionId
    AND p.ProductionInstructionNo = @ProductionInstructionNo" + facClause + @"
GROUP BY p.PositionType
ORDER BY COUNT(*) DESC";

        var head = (await _connectionManager.QueryPooledHeavyAsync<PiPositionTotalHeadRow>(
            totalSql, parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 10)).FirstOrDefault();
        var types = (await _connectionManager.QueryPooledHeavyAsync<PositionTypeCountDto>(
            typeSql, parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 10)).ToList();

        return new PiPositionTotalDto
        {
            PlanVersionId = planVersionId,
            ProductionInstructionNo = productionInstructionNo,
            TotalQuantity = head?.TotalQuantity ?? 0m,
            PositionCount = head?.PositionCount ?? 0,
            PositionTypes = types
        };
    }

    private sealed class PiPositionTotalHeadRow
    {
        public int PositionCount { get; set; }
        public decimal TotalQuantity { get; set; }
    }
}
