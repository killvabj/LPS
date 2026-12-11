using LPS.APS.Core.Dto;
using LPS.APS.Core.DTOs.Governance;
using LPS.APS.Engine.Data;
using Microsoft.Extensions.Logging;
using System.Data;
using System.Text.Json;

namespace LPS.APS.Application.Services.Query;

/// <summary>
/// Overview查询Repository实现
/// 直接读取APS_Production事实表
/// </summary>
public class OverviewQueryRepository : IOverviewQueryRepository
{
    private readonly DatabaseConnectionManager _connectionManager;
    private readonly ILogger<OverviewQueryRepository>? _logger;

    public OverviewQueryRepository(DatabaseConnectionManager connectionManager, ILogger<OverviewQueryRepository>? logger = null)
    {
        _connectionManager = connectionManager ?? throw new ArgumentNullException(nameof(connectionManager));
        _logger = logger;
    }

    // ───── candidate-summary 的 ScopeJson 投影（13 v1.8 §五；4号位 10-19 六字段请求）─────

    /// <summary>
    /// 读侧容忍属性名大小写。**不挂 JsonStringEnumConverter**（4号位 10-19 §3.3 更正）：
    /// BusinessTriggerType/PriorityMode 带类型级 EnumMemberJsonConverter（读契约字面量 SCREAMING_SNAKE），
    /// 类型属性优先于 options；此处再挂全局 converter 是误导性死配置。
    /// </summary>
    private static readonly JsonSerializerOptions ScopeReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>枚举 → 契约字面量（走类型级 EnumMember converter；ToString 会给 PascalCase 成员名，非契约值）。</summary>
    private static string? EnumLiteral(object? enumValue)
        => enumValue is null ? null : JsonSerializer.SerializeToElement(enumValue, ScopeReadOptions).GetString();

    /// <summary>行类型（DTO 为 sealed，不继承）：字段与 SELECT 列一一对应，ScopeJsonRaw 仅内部用、不出响应。</summary>
    private sealed class CandidateBriefRow
    {
        public int PlanVersionId { get; set; }
        public string VersionCode { get; set; } = string.Empty;
        public string? DomainKey { get; set; }
        public DateTime CreatedAt { get; set; }
        public string? CreatedByUserName { get; set; }
        public string? Status { get; set; }
        public int? SourceScheduleRunId { get; set; }
        public string? RunType { get; set; }
        public int? BasePlanVersionId { get; set; }
        public string? BaseVersionCode { get; set; }
        public bool CanActivate { get; set; }
        public string? ScopeJsonRaw { get; set; }
        public string? ErrorMessage { get; set; }
    }

    /// <summary>
    /// 单行映射。降级原则（列表接口，降级优于失败）：ScopeJson 缺失/坏 JSON → 仅该行五投影字段 null + Warning，
    /// 一条脏 Run 不打挂整页（同 10-19 全局收口对"一端点 500"的零容忍口径）。
    /// </summary>
    private CandidateBriefDto MapCandidateBrief(CandidateBriefRow r)
    {
        string? trigger = null, priorityMode = null;
        int? orderCount = null, taskCount = null, resourceCount = null;

        if (!string.IsNullOrWhiteSpace(r.ScopeJsonRaw))
        {
            try
            {
                var v2 = JsonSerializer.Deserialize<ScopeJsonV2>(r.ScopeJsonRaw, ScopeReadOptions);
                if (v2 is not null)
                {
                    // 显式 null 列表→0：STJ 遇 `"xxx": null` 会覆盖 [] 初始值；NRE 不是 JsonException、本闸接不住
                    //   （4号位 10-19 §二 漏口修复；此处 0 =「载荷存在但没有目标」，与外层「无载荷=null」不冲突）
                    orderCount = v2.OrderTargets?.Count ?? 0;
                    taskCount = v2.TaskTargets?.Count ?? 0;
                    resourceCount = v2.ChangedResourceIds?.Distinct().Count() ?? 0;   // 资源个数（去重），非任务数
                    trigger = System.Enum.IsDefined(v2.Trigger) ? EnumLiteral(v2.Trigger) : null;  // 缺/未定义值(如默认0)→null，不透出"0"（4号位 §三）
                    priorityMode = EnumLiteral(v2.PriorityMode);           // null 直传，禁兜底 NORMAL
                }
            }
            catch (JsonException ex)
            {
                _logger?.LogWarning(ex,
                    "candidate-summary: PlanVersion {PvId} 来源 Run {RunId} 的 ScopeJson 反序列化失败，五投影字段置 null",
                    r.PlanVersionId, r.SourceScheduleRunId);
            }
        }

        return new CandidateBriefDto
        {
            PlanVersionId = r.PlanVersionId,
            VersionCode = r.VersionCode,
            DomainKey = r.DomainKey,
            CreatedAt = r.CreatedAt,
            CreatedByUserName = r.CreatedByUserName,
            Status = r.Status,
            SourceScheduleRunId = r.SourceScheduleRunId,
            RunType = r.RunType,
            BasePlanVersionId = r.BasePlanVersionId,
            BaseVersionCode = r.BaseVersionCode,
            CanActivate = r.CanActivate,
            BusinessTriggerType = trigger,
            PriorityMode = priorityMode,
            OrderTargetCount = orderCount,
            TaskTargetCount = taskCount,
            ChangedResourceCount = resourceCount,
            ErrorMessage = r.ErrorMessage,
        };
    }

    public async Task<List<OverviewActivePlanDto>> GetActivePlanAsync(
        string? domainKey = null,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedDomains = null)
    {
        // Dapper 列表参数只能出现一次（IN 内），不得兼作标量 "@X IS NULL" 检查——
        // 否则 Dapper 会把所有 @AllowedDomains 扩成 (@p1,@p2)，产生非法 "@(@p1,@p2) IS NULL" → SqlException 4145（4号位 pmc 视角 active-plan 500 根因）。
        // 分治：null=global(无域过滤)；空集=有 scope 无 Domain 授权(fail-closed 返空)；非空=IN 过滤。
        if (allowedDomains is { Count: 0 })
            return new List<OverviewActivePlanDto>();

        // R1-a（2026-10-15）：由 TOP 1 单条 → 按 Domain 列表（冻结模型「每 Domain 至多一个生效版本」，
        // 由 PlanVersion 的 UQ 索引（谓词 Status='ACTIVE'）保证，故 ACTIVE 行数 = 生效 Domain 数，无需去重。
        // 供 4号位「各 Domain 生效版本一览」卡片使用；单条场景取 [0]。
        // 12-11 P10-R2：LEFT JOIN ScheduleRun 带出 r.DataCutoffTime（无来源 Run ⇒ null 缺键，B10 口径）。
        var baseSql = @"SELECT
    pv.Id AS PlanVersionId,
    pv.VersionCode,
    pv.DomainKey,
    pv.Status,
    pv.PlanHorizonStart,
    pv.PlanHorizonEnd,
    pv.ActivatedAt,
    pv.SourceScheduleRunId,
    ISNULL(pv.TotalTasks, 0) AS TotalTasks,
    ISNULL(pv.TotalOrders, 0) AS TotalOrders,
    pv.CreatedAt,
    r.DataCutoffTime
FROM PlanVersion pv
LEFT JOIN ScheduleRun r ON r.Id = pv.SourceScheduleRunId
WHERE pv.Status = 'ACTIVE'
    AND (@DomainKey IS NULL OR pv.DomainKey = @DomainKey)";

        string sql;
        object parameters;
        if (allowedDomains is null)
        {
            sql = baseSql + @"
ORDER BY pv.ActivatedAt DESC, pv.Id DESC";
            parameters = new { DomainKey = domainKey };
        }
        else
        {
            sql = baseSql + @"
    AND pv.DomainKey IN @AllowedDomains
ORDER BY pv.ActivatedAt DESC, pv.Id DESC";
            parameters = new { DomainKey = domainKey, AllowedDomains = allowedDomains };
        }

        var results = await _connectionManager.QueryAsync<OverviewActivePlanDto>(
            sql, parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 10);

        return results.ToList();
    }

    // 【2026-10-16 下线】GetTaskSummaryAsync 已移除（连同 OverviewTaskSummaryDto）。
    //   原因见 OverviewController 头注：6 字段中 4 个恒 0/不可判（Task.Status 字面量超冻结值域、
    //   Task 表无实际时间列），订单维度 KPI 已由 4号位 改走 order-query/summary。

    public async Task<List<OverviewResourceBottleneckDto>> GetResourceBottleneckAsync(
        int planVersionId,
        int topN = 10,
        CancellationToken ct = default)
    {
        // 注意：Bottleneck判定应由2号位正式Query提供，5号位不做二次计算
        // 此处仅返回资源任务数统计，不判定Bottleneck
        var sql = @"
SELECT TOP (@TopN)
    t.ResourceId,
    r.ResourceCode,
    r.ResourceName,
    r.ResourceType,
    COUNT(*) AS TaskCount,
    -- Duration 库值单位=小时（2号位 PeggingOrchestrator 落库口径 = 分钟数 /60，对齐冻结 07 `:3696`）。
    -- 读取侧不再 /60（0号位 2026-10-26 正式回复 §:60）。
    SUM(ISNULL(t.Duration, 0)) AS TotalPlannedHours,
    NULL AS UtilizationRate,
    -- C2-a（4号位 10-19）：原 0 AS IsBottleneck 把「未判定」谎报成「判定为非瓶颈」。
    -- 判定归 2号位 正式 Query（见上方注释），5号位无数据源 ⇒ 与 UtilizationRate 同型改 NULL（键省略=诚实未判定）。
    CAST(NULL AS BIT) AS IsBottleneck
FROM Task t
INNER JOIN Resource r ON r.Id = t.ResourceId
WHERE t.PlanVersionId = @PlanVersionId
    AND t.ResourceId IS NOT NULL
GROUP BY t.ResourceId, r.ResourceCode, r.ResourceName, r.ResourceType
ORDER BY TotalPlannedHours DESC";

        var parameters = new { PlanVersionId = planVersionId, TopN = topN };

        var results = (await _connectionManager.QueryAsync<OverviewResourceBottleneckDto>(
            sql, parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 30)).ToList();

        if (results.Count == 0)
            return results;

        // R6（2026-10-16，口径 = 本级 OFF）：
        //   资源级日历 ResourceCalendarSlot.AvailableFlag = 0 的窗口 = 该设备"明确停机"时段，
        //   限定在该 PlanVersion 的计划范围内（半开区间求交：Start < HorizonEnd AND End > HorizonStart）。
        //   一次 IN 取回后内存分组，避免 N+1。命中索引 IX_ResourceCalendarSlot_Resource_Time(ResourceId, StartTime, EndTime)。
        //   ⚠️ 不含部门/工厂级继承 OFF（口径 b"三级合并"未采用）。
        var resourceIds = results.Select(r => r.ResourceId).ToList();
        var offWindows = await _connectionManager.QueryAsync<ResourceOffWindowRow>(@"
SELECT
    rc.ResourceId,
    rc.StartTime AS [From],
    rc.EndTime   AS [To],
    rc.Remark    AS Reason
FROM ResourceCalendarSlot rc
INNER JOIN PlanVersion pv ON pv.Id = @PlanVersionId
WHERE rc.AvailableFlag = 0
    AND rc.ResourceId IN @ResourceIds
    AND rc.StartTime < pv.PlanHorizonEnd
    AND rc.EndTime   > pv.PlanHorizonStart
ORDER BY rc.ResourceId, rc.StartTime",
            new { PlanVersionId = planVersionId, ResourceIds = resourceIds },
            CommandType.Text, DatabaseId.APS, commandTimeout: 30);

        var byResource = offWindows
            .GroupBy(w => w.ResourceId)
            .ToDictionary(g => g.Key, g => g.ToList());

        foreach (var row in results)
        {
            if (!byResource.TryGetValue(row.ResourceId, out var list))
                continue;

            row.UnavailableWindows.AddRange(list.Select(w => new OverviewUnavailableWindowDto
            {
                From = w.From,
                To = w.To,
                Reason = w.Reason
            }));
        }

        return results;
    }

    public async Task<OverviewCandidateSummaryDto> GetCandidateSummaryAsync(
        CancellationToken ct = default)
    {
        // Candidate 列表 + 反查 ScheduleRun（Base 依 P0-04 权威落盘：SourceScheduleRunId → Run.BasePlanVersionId）
        // CanActivate = §12.3 前置：Candidate.BasePlanVersionId 仍为当前 Domain ACTIVE。
        // 边界：列表项仅承载候选元信息；Base vs Candidate 差集/Diff 由 3号位 ScheduleQueryService 提供，5号位不在此重复计算。
        var candidates = (await _connectionManager.QueryAsync<CandidateBriefRow>(@"
SELECT
    pv.Id                                      AS PlanVersionId,
    pv.VersionCode                             AS VersionCode,
    pv.DomainKey                               AS DomainKey,
    pv.Status                                  AS Status,
    pv.CreatedAt                               AS CreatedAt,
    pv.CreatedByUserName                       AS CreatedByUserName,
    pv.SourceScheduleRunId                     AS SourceScheduleRunId,
    sr.RunType                                 AS RunType,
    sr.BasePlanVersionId                       AS BasePlanVersionId,
    bpv.VersionCode                            AS BaseVersionCode,
    sr.ScopeJson                               AS ScopeJsonRaw,   -- 投影五字段在 C# 侧解析；列存在(08 DDL:8700 NVARCHAR(MAX))，夹具 Run 全 NULL 属预期
    sr.ErrorMessage                            AS ErrorMessage,   -- BL5：FAILED 候选可读原因（ScheduleRun.errorMessage 现成，零新源）
    CAST(CASE WHEN pv.Status = 'CANDIDATE'     -- BL5 语义防错：CanActivate 仅 CANDIDATE 可为真（FAILED 恒不可激活，杜绝「不可确认却可点确认」投影面）
               AND sr.BasePlanVersionId IS NOT NULL
               AND EXISTS (SELECT 1 FROM PlanVersion b
                            WHERE b.Id = sr.BasePlanVersionId
                              AND b.Status = 'ACTIVE'
                              AND b.DomainKey = pv.DomainKey)
         THEN 1 ELSE 0 END AS BIT)             AS CanActivate
FROM PlanVersion pv
LEFT JOIN ScheduleRun sr ON sr.Id = pv.SourceScheduleRunId
LEFT JOIN PlanVersion bpv ON bpv.Id = sr.BasePlanVersionId
WHERE pv.Status IN ('CANDIDATE', 'FAILED')   -- BL5 裁甲：列表列 CANDIDATE＋FAILED（FAILED 不可确认）；生命周期判定只看 Status（2号位 10-15 口径：VersionCategory 仅用于激活门禁身份，不参与状态判定）
ORDER BY pv.CreatedAt DESC, pv.Id", null, CommandType.Text, DatabaseId.APS, commandTimeout: 10))
            .Select(MapCandidateBrief).ToList();

        // BL5 语义防错：PendingCount 待处理数只计 CANDIDATE（FAILED 未生成候选、非待处理，不充数）
        var pendingCount = candidates.Count(c => string.Equals(c.Status, "CANDIDATE", StringComparison.Ordinal));
        return new OverviewCandidateSummaryDto
        {
            PendingCount = pendingCount,
            Candidates = candidates
        };
    }

    /// <summary>R6 内部行：资源级 OFF 窗口（Dapper 投影用，不对外）</summary>
    private sealed class ResourceOffWindowRow
    {
        public int ResourceId { get; init; }
        public DateTime From { get; init; }
        public DateTime To { get; init; }
        public string? Reason { get; init; }
    }

    /// <summary>对象级维度内部行：工厂主键（Order 表，DISTINCT 去重）</summary>
    private sealed class FactoryScopeDimensionRow
    {
        public int FactoryId { get; init; }
    }

    /// <summary>对象级维度内部行：产品族主键（Order 表，DISTINCT 去重）</summary>
    private sealed class ProductFamilyScopeDimensionRow
    {
        public int ProductFamilyId { get; init; }
    }

    /// <summary>对象级维度内部行：生产部门（Task 表，DISTINCT 去重）</summary>
    private sealed class TaskScopeDimensionRow
    {
        public int DepartmentId { get; init; }
    }

    /// <summary>对象级维度内部行：空部门 Task 计数（Task.ProductionDepartmentId IS NULL，历史兼容数据）</summary>
    private sealed class TaskNullDepartmentCountRow
    {
        public int NullCount { get; init; }
    }

    /// <inheritdoc />
    public async Task<PlanVersionObjectScopeDimensions> GetPlanVersionObjectScopeDimensionsAsync(
        int planVersionId,
        CancellationToken ct = default)
    {
        // R11-3b 对象级：直接读该版本已落 Order/Task 事实表取维度去重集，供激活/发布前按"真实变更范围"复核。
        // 只读、DISTINCT 去重、幂等；该版本无 Order/Task → 空集合（调用方按"无对象可越权"放行，不误拒）。
        // 工厂仅取 Order.FactoryId（主体计划厂），不含 Pegging 外厂只读 Supply（只读引用≠写权）。
        // M2：Factory 与 ProductFamily **各自独立查询**，其 NULL 过滤互不解耦（任一 Null 不影响另一维度入集）；
        //     避免「一行厂有值、族为空 → 整行丢弃 → 该厂逃脱 Factory 维度」的隐式 schema 不变量。
        var factorySql = @"
SELECT DISTINCT [FactoryId]
FROM [dbo].[Order]
WHERE [PlanVersionId] = @PlanVersionId
    AND [FactoryId] IS NOT NULL";

        var familySql = @"
SELECT DISTINCT [ProductFamilyId]
FROM [dbo].[Order]
WHERE [PlanVersionId] = @PlanVersionId
    AND [ProductFamilyId] IS NOT NULL";

        // M1：ProductionDepartmentId 在 DDL 可空（历史兼容，v5.1.8.3:4157）。非空 Task 取部门维度判定；
        //     空部门 Task（可能隐含越权）**单独计数**回传，由调用方决定记 Warning 或拒绝（本实现取 Warning，不静默）。
        var deptSql = @"
SELECT DISTINCT [ProductionDepartmentId] AS [DepartmentId]
FROM [dbo].[Task]
WHERE [PlanVersionId] = @PlanVersionId
    AND [ProductionDepartmentId] IS NOT NULL";

        var nullDeptSql = @"
SELECT COUNT(*) AS [NullCount]
FROM [dbo].[Task]
WHERE [PlanVersionId] = @PlanVersionId
    AND [ProductionDepartmentId] IS NULL";

        var factories = await _connectionManager.QueryAsync<FactoryScopeDimensionRow>(
            factorySql, new { PlanVersionId = planVersionId }, CommandType.Text, DatabaseId.APS, commandTimeout: 30);

        var families = await _connectionManager.QueryAsync<ProductFamilyScopeDimensionRow>(
            familySql, new { PlanVersionId = planVersionId }, CommandType.Text, DatabaseId.APS, commandTimeout: 30);

        var departments = await _connectionManager.QueryAsync<TaskScopeDimensionRow>(
            deptSql, new { PlanVersionId = planVersionId }, CommandType.Text, DatabaseId.APS, commandTimeout: 30);

        var nullDepartment = await _connectionManager.QueryFirstOrDefaultAsync<TaskNullDepartmentCountRow>(
            nullDeptSql, new { PlanVersionId = planVersionId }, CommandType.Text, DatabaseId.APS, commandTimeout: 30);

        return new PlanVersionObjectScopeDimensions
        {
            FactoryIds = factories.Select(o => o.FactoryId).Distinct().ToList(),
            ProductFamilyIds = families.Select(o => o.ProductFamilyId).Distinct().ToList(),
            DepartmentIds = departments.Select(d => d.DepartmentId).Distinct().ToList(),
            NullDepartmentTaskCount = nullDepartment?.NullCount ?? 0,
        };
    }
}
