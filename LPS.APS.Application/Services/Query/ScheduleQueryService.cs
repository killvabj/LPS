using Dapper;
using System.Data;
using LPS.APS.Application.Services.Query.Dto;
using LPS.APS.Core.Authorization;
using LPS.APS.Core.Interfaces;
using LPS.APS.Engine.Data;
using Microsoft.Extensions.Logging;

namespace LPS.APS.Application.Services.Query;

/// <summary>
/// 排程结果查询服务实现（**5号位**——头注原标「3号位」系历史署名，Owner 2026-10-19 裁定归属 5号位；
/// 消费方 CandidateController/Governance 等仍属 3号位，其页面数据语义变化照常知会）
///
/// 架构红线：
///   - 只读 APS_Production 库（已落盘数据），不触碰推演期内存沙盘
///   - 不包含任何排程/重排逻辑，纯查询投影
///   - Dapper 直连，避免 EF 跟踪开销（大结果集场景）
/// </summary>
public class ScheduleQueryService : IScheduleQueryService
{
    private readonly DatabaseConnectionManager _connectionManager;
    private readonly IDataScopeService _dataScopeService;
    private readonly ILogger<ScheduleQueryService> _logger;

    public ScheduleQueryService(
        DatabaseConnectionManager connectionManager,
        IDataScopeService dataScopeService,
        ILogger<ScheduleQueryService> logger,
        Services.IResourceCalendarService resourceCalendarService,
        LPS.APS.BusinessRules.Repositories.IMesStatusRepository mesStatusRepository)
    {
        _connectionManager = connectionManager ?? throw new ArgumentNullException(nameof(connectionManager));
        _dataScopeService = dataScopeService ?? throw new ArgumentNullException(nameof(dataScopeService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        // P12① 分母专用：三级继承解析**唯一件**（A6 禁抄第二份解析——同甘特窗口件纪律）。
        _resourceCalendarService = resourceCalendarService ?? throw new ArgumentNullException(nameof(resourceCalendarService));
        // P06 H3（11-21/23）：执行事实单源=P11 仓储（禁在详情另起一套快照谓词——E2 挂载点也在这件）。
        _mesStatusRepository = mesStatusRepository ?? throw new ArgumentNullException(nameof(mesStatusRepository));
    }

    private readonly Services.IResourceCalendarService _resourceCalendarService;
    private readonly LPS.APS.BusinessRules.Repositories.IMesStatusRepository _mesStatusRepository;

    /// <inheritdoc />
    // 12-11 P10-R1（4号位件）：过滤谓词单源——列表与 COUNT **共用本文本**（旧两处各写一份、参数被忽略的形态废止）。
    // 空串=不限；domainKey/status 等值；sourceScheduleRunId 精确。
    private const string VersionFilters = @"
    AND (@FDomainKey IS NULL OR pv.DomainKey = @FDomainKey)
    AND (@FStatus IS NULL OR pv.Status = @FStatus)
    AND (@FRunId IS NULL OR pv.SourceScheduleRunId = @FRunId)";

    public async Task<IReadOnlyList<PlanVersionSummaryDto>> GetVersionsAsync(
        int userId,
        int take = 30,
        CancellationToken cancellationToken = default,
        string? domainKey = null,
        string? status = null,
        int? sourceScheduleRunId = null,
        int page = 0,
        int pageSize = 0)
    {
        // 分页语义（R1 附带必改）：**take 超限夹 200 不回落默认**（旧 take>200→30＝"要得多反而拿得少"）；
        // page/pageSize 同传时生效（1 起），OFFSET 走参数；两口径齐传以 pageSize 为准。
        var effSize = pageSize > 0 ? Math.Min(pageSize, 200) : (take <= 0 ? 30 : Math.Min(take, 200));
        var effPage = Math.Max(1, page);
        var offset = pageSize > 0 ? (effPage - 1) * effSize : 0;

        var allowed = await ResolveAllowedDomainKeysAsync(userId, cancellationToken);
        if (allowed is { Count: 0 })
            return Array.Empty<PlanVersionSummaryDto>();

        var sql = @"SELECT
                pv.Id, pv.VersionCode, pv.VersionCategory,
                pv.DomainKey,
                pv.PlanHorizonStart, pv.PlanHorizonEnd,
                pv.Status,
                CASE WHEN pv.Status = 'ACTIVE' THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END AS IsDefault,   -- R5(11-12)：域内当前生效位（UQ_OneActivePerDomain 保证每域≤1）
                pv.ComputedAt,
                pv.TotalTasks, pv.CreatedAt,
                pv.SourceScheduleRunId, pv.ActivatedAt,
                r.DataCutoffTime, r.RunType, r.TriggeredBy,
                CASE WHEN pv.VersionCategory = 'CANDIDATE' OR pv.Status = 'ARCHIVED'
                     THEN (
                         SELECT TOP 1 b.Id
                         FROM PlanVersion b
                         WHERE b.DomainKey = pv.DomainKey
                           AND b.Status = 'ARCHIVED'
                           AND b.ActivatedAt <= pv.CreatedAt
                         ORDER BY b.ActivatedAt DESC, b.Id DESC
                     )
                     ELSE NULL
                END AS BasePlanVersionId
              FROM PlanVersion pv
              LEFT JOIN ScheduleRun r ON r.Id = pv.SourceScheduleRunId   -- B10(11-05)：§77A第6项 DataCutoffTime/触发方式
              WHERE pv.ArchivedAt IS NULL";

        string fd = string.IsNullOrWhiteSpace(domainKey) ? null! : domainKey.Trim();
        string fs = string.IsNullOrWhiteSpace(status) ? null! : status.Trim().ToUpperInvariant();
        int? fr = sourceScheduleRunId is > 0 ? sourceScheduleRunId : null;

        var filterTail = VersionFilters;
        if (allowed is not null)
            filterTail += " AND pv.DomainKey IN @ScopeDomainKeys";

        sql += filterTail;
        // 全序键=CreatedAt DESC + Id tiebreaker（分页确定性，同全链清扫纪律）。
        sql += @"
                ORDER BY pv.CreatedAt DESC, pv.Id DESC
                OFFSET @Offset ROWS FETCH NEXT @Size ROWS ONLY";

        object parameters = allowed is null
            ? new { FDomainKey = fd, FStatus = fs, FRunId = fr, Offset = offset, Size = effSize }
            : new { FDomainKey = fd, FStatus = fs, FRunId = fr, Offset = offset, Size = effSize, ScopeDomainKeys = allowed.ToList() };

        var rows = await _connectionManager.QueryPooledHeavyAsync<PlanVersionSummaryDto>(
            sql, parameters, db: DatabaseId.APS);

        return rows.ToList();
    }

    /// <summary>
    /// R5（11-12 4号位件）＋12-11 R1：版本条数——WHERE 与 <see cref="GetVersionsAsync"/> **同式单源**
    /// （ArchivedAt IS NULL + VersionFilters + 同域范围），供 X-Total-Count（**随筛选口径**，非恒全库）；
    /// 空域授权 fail-closed=0。
    /// </summary>
    public async Task<int> CountVersionsAsync(
        int userId,
        CancellationToken cancellationToken = default,
        string? domainKey = null,
        string? status = null,
        int? sourceScheduleRunId = null)
    {
        var allowed = await ResolveAllowedDomainKeysAsync(userId, cancellationToken);
        if (allowed is { Count: 0 })
            return 0;

        var fd = string.IsNullOrWhiteSpace(domainKey) ? null : domainKey.Trim();
        var fs = string.IsNullOrWhiteSpace(status) ? null : status.Trim().ToUpperInvariant();
        var fr = sourceScheduleRunId is > 0 ? sourceScheduleRunId : null;

        var sql = "SELECT COUNT(*) FROM PlanVersion pv WHERE pv.ArchivedAt IS NULL" + VersionFilters;
        object parameters;
        if (allowed is null)
        {
            parameters = new { FDomainKey = fd, FStatus = fs, FRunId = fr };
        }
        else
        {
            sql += " AND pv.DomainKey IN @ScopeDomainKeys";
            parameters = new { FDomainKey = fd, FStatus = fs, FRunId = fr, ScopeDomainKeys = allowed.ToList() };
        }
        return await _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<int>(
            sql, parameters, db: DatabaseId.APS);
    }

    /// <summary>
    /// 12-11 P10-R1 方案 B：按 Run 取该批产生的版本（P10「产生的计划版本」列官方载体）——
    /// 与 <see cref="GetVersionsAsync"/> 同一投影/同一 join（含 dataCutoffTime），WHERE 恒 `SourceScheduleRunId=@RunId`
    /// ＋域范围 fail-closed；**不受 take 上限影响**（按批天然小集，内部硬闸 200 仅防异常巨批，触闸如实给 X-Has-More 由头省略——超 200 即数据异常请回函）。
    /// </summary>
    public async Task<IReadOnlyList<PlanVersionSummaryDto>> GetVersionsByRunAsync(
        int userId, int runId, CancellationToken cancellationToken = default)
    {
        var allowed = await ResolveAllowedDomainKeysAsync(userId, cancellationToken);
        if (allowed is { Count: 0 } || runId <= 0)
            return Array.Empty<PlanVersionSummaryDto>();

        // 投影体单源复用：与 GetVersionsAsync 同一段 SELECT（此处按 Id 反查，小集全给）。
        var sql = VersionByRunSelect;
        if (allowed is not null)
            sql += " AND pv.DomainKey IN @ScopeDomainKeys";
        sql += " ORDER BY pv.DomainKey, pv.Id DESC";

        object parameters = allowed is null
            ? new { RunId = runId, Size = 200 }
            : new { RunId = runId, Size = 200, ScopeDomainKeys = allowed.ToList() };

        var rows = await _connectionManager.QueryPooledHeavyAsync<PlanVersionSummaryDto>(
            sql, parameters, db: DatabaseId.APS);
        return rows.ToList();
    }

    /// <summary>by-run 专用投影（与列表同列同 join；WHERE 键不同，故文本单列但列面逐字同构——改动须两处同步，护栏锁列面）。</summary>
    private const string VersionByRunSelect = @"SELECT TOP (@Size)
                pv.Id, pv.VersionCode, pv.VersionCategory,
                pv.DomainKey,
                pv.PlanHorizonStart, pv.PlanHorizonEnd,
                pv.Status,
                CASE WHEN pv.Status = 'ACTIVE' THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END AS IsDefault,
                pv.ComputedAt,
                pv.TotalTasks, pv.CreatedAt,
                pv.SourceScheduleRunId, pv.ActivatedAt,
                r.DataCutoffTime, r.RunType, r.TriggeredBy,
                CASE WHEN pv.VersionCategory = 'CANDIDATE' OR pv.Status = 'ARCHIVED'
                     THEN (
                         SELECT TOP 1 b.Id
                         FROM PlanVersion b
                         WHERE b.DomainKey = pv.DomainKey
                           AND b.Status = 'ARCHIVED'
                           AND b.ActivatedAt <= pv.CreatedAt
                         ORDER BY b.ActivatedAt DESC, b.Id DESC
                     )
                     ELSE NULL
                END AS BasePlanVersionId
              FROM PlanVersion pv
              LEFT JOIN ScheduleRun r ON r.Id = pv.SourceScheduleRunId
              WHERE pv.ArchivedAt IS NULL
                AND pv.SourceScheduleRunId = @RunId";

    /// <inheritdoc />
    /// <summary>
    /// 窗口/资源过滤谓词——**明细计数、明细体、buckets 三处共用的单源**（Q1 收敛教训：口径修复必须单源，不抄第三份副本）。
    /// NULL 计划时间恒保留；`from/to` 为 naive 比较（列无时区，Z 在绑参时已抹平——桶条同源定稿 2026-10-30）。
    /// </summary>
    /// <summary>P04 H2（11-23 4号位件）：甘特用户侧筛选尾（部门多选＋订单号模糊）。
    /// 三消费点（资源行/COUNT/任务体）同一文本——"totalTasks 随过滤变化"即由此结构保证。</summary>
    private const string GanttUserFilterTail = @"
                AND (@HasUserDepts = 0 OR t.ProductionDepartmentId IN @UserDeptIds)
                AND (@HasGanttOrderNo = 0 OR EXISTS (SELECT 1 FROM [Order] og
                     WHERE og.PlanVersionId = @Id AND og.Id = t.OrderId
                       AND og.OrderNo LIKE '%' + @GanttOrderNo + '%'))";
    // P04 H2 修（11-29 4号位件）：①原 '% ' 含前导空格＝笔误（恒空实证：真单号与不存在串同为 0、'%' 亦 0）；改 '%'。
    // ②OR @X IS NULL 包裹→Has 标志（消除常量折叠盲区）；③补 og.PlanVersionId=@Id —— 模糊匹配限定本 PV 订单集（万行级扫描），
    // 免全 [Order] 表扫描（45~60s/请求实证；四消费点同文本各自一次）。

    private const string GanttWindowPredicate = @"
                AND (@From IS NULL OR t.PlannedEndTime IS NULL OR t.PlannedEndTime >= @From)
                AND (@To IS NULL OR t.PlannedStartTime IS NULL OR t.PlannedStartTime <= @To)
                AND (@HasResources = 0 OR t.ResourceId IN @ResourceIds)";

    // ───────────────────────── 11-16 矩阵 A4/A5：P05 任务清单 + P06 详情 ─────────────────────────
    // 窗口/部门/域范围**复用甘特同一套单源件**（GanttWindowPredicate、DepartmentPredicate、
    // WithDepartmentScope、ResolveAllowedDomainKeysAsync/ResolveAllowedDepartmentCodesAsync、IsDomainAllowed）：
    // P05 列表与 P04 甘特是同一事实的两种表达（v0.2 §5），筛选口径物理上不允许分叉。
    // COUNT 与列表体同一段 WHERE 文本（订单页/manual-eta/追溯页同族纪律）。

    /// <summary>P05 列表 JOIN 骨架（全为 PK 1:1 左联，COUNT 不带扇出）。</summary>
    // N2（11-17 4号位 v1.1 §四）补两列的联接：TaskDispatch 按 UX_TaskDispatch_SourceTask 唯一键 1:1
    // （实库核），COUNT 无扇出风险；该 Task 不在下发队列 ⇒ null=未提供（**非"未下发"**——
    // 队列资格权威未建 Q-a、消费环留痕缺口 Q-d，禁反推）。
    private const string TaskListFrom = @"
                FROM [Task] t
                LEFT JOIN Material m ON m.Id = t.MaterialId
                LEFT JOIN Resource r ON r.Id = t.ResourceId
                LEFT JOIN ManualCapacitySlot ms ON ms.ManualSlotId = t.ManualSlotId
                LEFT JOIN ProductionDepartment pd ON pd.Id = t.ProductionDepartmentId
                LEFT JOIN TaskDispatch dpx ON dpx.SourceTaskId = t.Id
                LEFT JOIN ext_MES_StageDict sd ON sd.StageCode = t.StageCode";

    /// <summary>P05 追加筛选片段（窗口/部门在 <see cref="GanttWindowPredicate"/>+DepartmentPredicate 里，不重复定义）。</summary>
    private const string TaskListFilterTail = @"
                AND (@HasStages = 0 OR t.StageCode IN @StageCodes)
                AND (@HasOperations = 0 OR t.OperationCode IN @OperationCodes)
                AND (@HasDepts = 0 OR t.ProductionDepartmentId IN @DepartmentIds)
                AND (@Status IS NULL OR t.Status = @Status)
                -- P05 R1（12-02 4号位件）：keyword 补**订单号**第四路——与 P04 甘特 `GanttUserFilterTail`
                -- 逐字同式（EXISTS + og.PlanVersionId=@Id 收窄本 PV 订单集），保证「同一事实两种表达、筛选口径不分叉」。
                -- 口径=**所属订单**（t.OrderId→[Order].OrderNo）；**不是**顶层/根订单（根订单是多对一扇出，见 R2 回执）。
                -- 写法选 EXISTS 而非 LEFT JOIN：真库实测（PV999692、476,287 行）LEFT JOIN+LIKE 计数 5.3s vs
                -- EXISTS 4.0s；且 EXISTS 与甘特同一段文本形状，COUNT 无新增 JOIN 扇出风险。
                AND (@Kw IS NULL OR m.MaterialCode LIKE @Kw OR m.MaterialName LIKE @Kw OR t.TaskNo LIKE @Kw
                     OR EXISTS (SELECT 1 FROM [Order] og
                                WHERE og.PlanVersionId = @Id AND og.Id = t.OrderId
                                  AND og.OrderNo LIKE @Kw))
                AND (@MesMode = 0
                     OR (@MesMode = 1 AND t.MESWorkOrderNo IS NOT NULL AND t.MESWorkOrderNo <> '')
                     OR (@MesMode = 2 AND (t.MESWorkOrderNo IS NULL OR t.MESWorkOrderNo = '')))";

    private const string TaskListSelect = @"
                SELECT
                    t.Id AS TaskId, t.TaskNo, t.PlanVersionId,
                    t.MaterialId, m.MaterialCode, m.MaterialName,
                    t.OrderId,                                              -- R3：任务所属订单（A5 订单侧字段的键）
                    t.StageCode, sd.StageName, sd.CategoryName AS StageCategoryName,
                    t.OperationCode, t.OperationName,
                    t.StageExecutionBatchDraftKey AS StageExecutionBatchKey,   -- R2：执行批身份（与甘特同名）
                    t.StageExecutionBatchQty,                                 -- R2：执行批量
                    t.ResourceId, r.ResourceName, r.ResourceCode,
                    t.ManualSlotId, ms.SlotCode AS ManualSlotCode,
                    t.ProductionDepartmentId, pd.DeptName AS ProductionDepartmentName,
                    t.Quantity, t.PlannedProcessQty, t.Uom AS Uom,
                    t.PlannedStartTime, t.PlannedEndTime, t.Duration,
                    t.Status, t.IsLocked, t.IsCriticalPath, t.TaskType,
                    t.MTS_InstructionNo AS MtsInstructionNo, t.MESWorkOrderNo AS MesWorkOrderNo,
                    dpx.DispatchStatus AS MesDispatchStatus, t.SetupSource,
                    " + MesCategoryCaseExpr + " AS MesRequirementCategory";

    /// <summary>
    /// 12-11 P05-R1（4号位件）：MES 衔接分类位——**Q-a 未裁前的最短落键**（11-23 §五自持承诺的 INELIGIBLE 一腿）。
    /// 谓词=「无正式 PI 执行身份且无 MES 工单」⇒ INELIGIBLE（UNLOCATED 订单行天然被本谓词涵盖，无需 Order join）；
    /// 其余一律 **UNKNOWN**——REQUIRED/NOT_REQUIRED 两腿**等 Q-a 权威**，禁提前给半权威值。
    /// SELECT 与筛选谓词**共用本表达式**（单源，防第二份映射漂移）。四枚举命名沿用 11-23 认领。
    /// </summary>
    private const string MesCategoryCaseExpr = @"CASE WHEN (t.MTS_InstructionNo IS NULL OR t.MTS_InstructionNo = N'')
                          AND (t.MESWorkOrderNo IS NULL OR t.MESWorkOrderNo = N'')
                     THEN 'INELIGIBLE' ELSE 'UNKNOWN' END";

    /// <summary>12-11 R1 筛选：值域四枚举（大写），非法值由控制器拒绝；未传=不限。</summary>
    private const string MesCategoryFilter = @"
                AND (@HasMesCat = 0 OR " + MesCategoryCaseExpr + @" IN @MesCats)";

    /// <summary>12-11 P05-R3.1（4号位件）：可选"按计划开始落窗"口径——默认关=沿用全链重叠谓词（GanttWindowPredicate
    /// **不动**，甘特/桶/清单默认口径同尺不破）；开=行须 PlannedStartTime 非空且落于 [from,to]（NULL 时刻行出局=如实）。
    /// 只影响任务清单的 count+体两处（同一 where 单源）。</summary>
    private const string StartWindowFilter = @"
                AND (@StartWinOnly = 0 OR (t.PlannedStartTime IS NOT NULL
                     AND (@From IS NULL OR t.PlannedStartTime >= @From)
                     AND (@To IS NULL OR t.PlannedStartTime <= @To)))";

    /// <summary>P05 排序白名单（缺省=计划开始升序；全序 tiebreaker=ISNULL(ResourceId,-1), Id——同甘特游标那把尺；
    /// **唯一例外 id**：主键本身全序，重复挂 tiebreaker 触发 SQL 169（N1 修复注）。</summary>
    private static readonly Dictionary<string, string> TaskSortMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["plannedstart"] = "t.PlannedStartTime",
        ["quantity"]     = "t.Quantity",
        ["materialcode"] = "m.MaterialCode",
        ["taskno"]       = "t.TaskNo",
        ["id"]           = "t.Id",
    };

    public async Task<LPS.APS.Core.Dto.TaskListResultDto> QueryTasksAsync(
        int userId,
        int planVersionId,
        DateTime? from = null,
        DateTime? to = null,
        IReadOnlyList<int>? resourceIds = null,
        IReadOnlyList<string>? stageCodes = null,
        IReadOnlyList<string>? operationCodes = null,
        IReadOnlyList<int>? departmentIds = null,
        string? keyword = null,
        string? status = null,
        bool? hasWorkOrder = null,
        string? sortBy = null,
        string? sortDir = null,
        int pageIndex = 1,
        int pageSize = 50,
        bool withTotal = true,
        // 12-11 R3.1：true⇒只取"计划开始落窗"行（默认 false=重叠口径不变）。
        bool startWindowOnly = false,
        // 12-11 R1：MES 衔接分类位筛选（四枚举大写，Has 标志纪律）。
        IReadOnlyList<string>? mesRequirementCategories = null,
        CancellationToken cancellationToken = default)
    {
        // 参数即纪律（sortBy 家族同 manual-eta/order：非法⇒ArgumentException⇒GlobalExceptionFilter 真400，
        // 绝不静默回落缺省序——"看着像排过"的返回比报错更坏）。
        var sortKey = string.IsNullOrWhiteSpace(sortBy) ? "plannedstart" : sortBy.Trim();
        if (!TaskSortMap.TryGetValue(sortKey, out var sortExpr))
            throw new ArgumentException($"非法 sortBy：{sortBy}（允许：plannedStart/quantity/materialCode/taskNo/id 或不传=计划开始升序）");
        var dir = string.IsNullOrWhiteSpace(sortDir) ? "ASC"
            : sortDir.Trim().Equals("desc", StringComparison.OrdinalIgnoreCase) ? "DESC"
            : sortDir.Trim().Equals("asc", StringComparison.OrdinalIgnoreCase) ? "ASC"
            : throw new ArgumentException($"非法 sortDir：{sortDir}（允许：asc/desc 或不传）");
        // 空集筛选=fail-closed（IN () 非法且空清单当"全放行"必错口径；同 manual-eta）
        if (resourceIds is { Count: 0 } || stageCodes is { Count: 0 } || operationCodes is { Count: 0 } || departmentIds is { Count: 0 })
            return new LPS.APS.Core.Dto.TaskListResultDto
            { Items = new(), Total = 0, Page = Math.Max(1, pageIndex), PageSize = Math.Clamp(pageSize, 1, 200) };

        var allowed = await ResolveAllowedDomainKeysAsync(userId, cancellationToken);
        var departmentCodes = await ResolveAllowedDepartmentCodesAsync(userId, cancellationToken);

        var header = await _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<PlanVersionHeaderRow>(
            "SELECT TOP 1 Id, DomainKey, Status FROM PlanVersion WHERE Id = @Id",
            new { Id = planVersionId }, db: DatabaseId.APS);
        if (header is null || header.Id == 0)
            return new LPS.APS.Core.Dto.TaskListResultDto { VersionExists = false, Items = new(), Total = 0 };
        if (!IsDomainAllowed(allowed, header.DomainKey))
            return new LPS.APS.Core.Dto.TaskListResultDto { ScopeDenied = true, Items = new(), Total = 0 };

        var effectivePage = Math.Max(1, pageIndex);
        var effectiveSize = Math.Clamp(pageSize <= 0 ? 50 : pageSize, 1, 200);
        var parameters = WithDepartmentScope(new
        {
            Id = planVersionId,
            From = from,
            To = to,
            HasResources = resourceIds is { Count: > 0 },
            ResourceIds = resourceIds,
            HasStages = stageCodes is { Count: > 0 },
            StageCodes = stageCodes,
            HasOperations = operationCodes is { Count: > 0 },
            OperationCodes = operationCodes,
            HasDepts = departmentIds is { Count: > 0 },
            DepartmentIds = departmentIds,
            Status = string.IsNullOrWhiteSpace(status) ? null : status.Trim(),
            Kw = string.IsNullOrWhiteSpace(keyword) ? null : "%" + keyword.Trim() + "%",
            MesMode = hasWorkOrder is null ? 0 : hasWorkOrder.Value ? 1 : 2,
            StartWinOnly = startWindowOnly ? 1 : 0,
            HasMesCat = mesRequirementCategories is { Count: > 0 },
            MesCats = mesRequirementCategories,
            Skip = (effectivePage - 1) * effectiveSize,
            Take = effectiveSize
        }, departmentCodes);

        var where = $@"
                WHERE t.PlanVersionId = @Id{GanttWindowPredicate}{StartWindowFilter}{DepartmentPredicate("t")}{TaskListFilterTail}{MesCategoryFilter}";

        // N1（11-17 4号位 v1.1 件·我方 bug，认账）：sortBy=id 时 tiebreaker 再挂 t.Id
        // ⇒ SQL Server 错误 169「在排序依据列表中多次指定了某一列」⇒ 500。四键正常恰因它们≠tiebreaker。
        // t.Id 本身即全序主键，重复追加无意义 ⇒ 该键单列收尾；其余键维持 tiebreaker 全序。
        var tiebreak = string.Equals(sortExpr, "t.Id", StringComparison.OrdinalIgnoreCase)
            ? "" : ", ISNULL(t.ResourceId, -1), t.Id";

        // 12-03：COUNT 与本页查询互不依赖 ⇒ 并发发起（串行和约 1.0s → 墙钟≈最慢一条）。
        // R3（12-03 4号位）：`withTotal=false` ⇒ **不发 COUNT**，响应 total=null（参数口子先留着，前端暂不开）。
        var totalTask = withTotal
            ? _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<int>(
                "SELECT COUNT(*)" + TaskListFrom + where, parameters, db: DatabaseId.APS)
            : null;
        var itemsTask = _connectionManager.QueryPooledHeavyAsync<LPS.APS.Core.Dto.TaskListItemDto>(
            TaskListSelect + TaskListFrom + where
            + $"\n                ORDER BY {sortExpr} {dir}{tiebreak}"
            + "\n                OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY",
            parameters, db: DatabaseId.APS);
        if (totalTask is not null)
            await Task.WhenAll(totalTask, itemsTask);
        else
            await itemsTask;
        int? total = totalTask is null ? null : await totalTask;
        var items = (await itemsTask).ToList();

        // R3（12-02 4号位件）：**根订单号**页内富化（同甘特口径：唯一根给值，多根/无份额=null+count）。
        // 单页 ≤200 行 ⇒ STRING_SPLIT + HASH JOIN（沿用甘特 A2/N2 同一姿势，避免逐行 seek）。
        if (items.Count > 0)
        {
            // R1（12-03 4号位）：**所属订单号**页内富化（按行 orderId 批量反查 `[Order].OrderNo`）。
            // ⚠ 与根订单号（`AllocationTaskShare.RootOrderId → [Order].OrderNo`）是**两个不同的数**：
            //   本处只补「任务所属订单」；`rootOrderNo` 仍由下面那段按份额行给唯一根/多根 null。
            var rootIds = string.Join(",", items.Select(x => x.TaskId));
            var orderIds = string.Join(",", items.Where(x => x.OrderId is > 0)
                .Select(x => x.OrderId!.Value).Distinct());

            var rootTask = _connectionManager.QueryPooledHeavyAsync<TaskRootOrderRow>(
                @"SELECT s.TaskId, o.OrderNo
                    FROM (SELECT CAST(value AS bigint) AS TaskId FROM STRING_SPLIT(@Ids, ',')) v
                    JOIN AllocationTaskShare s ON s.TaskId = v.TaskId
                    LEFT JOIN [Order] o ON o.Id = s.RootOrderId AND o.PlanVersionId = s.PlanVersionId
                    OPTION (HASH JOIN)",
                new { Ids = rootIds }, CommandType.Text, DatabaseId.APS, commandTimeout: 30);
            var orderNoTask = orderIds.Length == 0
                ? null
                : _connectionManager.QueryPooledHeavyAsync<TaskOrderNoRow>(
                    @"SELECT o.Id AS OrderId, o.OrderNo
                        FROM (SELECT CAST(value AS bigint) AS OrderId FROM STRING_SPLIT(@Ids, ',')) v
                        JOIN [Order] o ON o.Id = v.OrderId AND o.PlanVersionId = @Pv
                        OPTION (HASH JOIN)",
                    new { Ids = orderIds, Pv = planVersionId },
                    CommandType.Text, DatabaseId.APS, commandTimeout: 30);

            if (orderNoTask is null) await rootTask;
            else await Task.WhenAll(rootTask, orderNoTask);

            var rootRows = await rootTask;
            var rootByTask = rootRows.GroupBy(r => r.TaskId).ToDictionary(g => g.Key, g => g.ToList());
            foreach (var item in items)
            {
                if (!rootByTask.TryGetValue(item.TaskId, out var rows)) continue;
                item.RootOrderCount = rows.Count;
                var nos = rows.Select(x => x.OrderNo).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
                item.RootOrderNo = nos.Count == 1 ? nos[0] : null;
            }

            if (orderNoTask is not null)
            {
                var orderNoById = (await orderNoTask)
                    .GroupBy(r => r.OrderId).ToDictionary(g => g.Key, g => g.First().OrderNo);
                foreach (var item in items)
                {
                    if (item.OrderId is > 0
                        && orderNoById.TryGetValue(item.OrderId!.Value, out var no)
                        && !string.IsNullOrWhiteSpace(no))
                    {
                        item.OrderNo = no;
                    }
                }
            }
        }
        return new LPS.APS.Core.Dto.TaskListResultDto
        {
            Items = items,
            Total = total,
            Page = effectivePage,
            PageSize = effectiveSize
        };
    }

    public async Task<LPS.APS.Core.Dto.TaskDetailResultDto> GetTaskDetailAsync(
        int userId, long taskId, CancellationToken cancellationToken = default)
    {
        var allowed = await ResolveAllowedDomainKeysAsync(userId, cancellationToken);
        var departmentCodes = await ResolveAllowedDepartmentCodesAsync(userId, cancellationToken);

        // ① 身份头（不带部门谓词的单 PK 查）——先分"不存在"与"越权"两态，不得混报。
        var ident = await _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<TaskIdentRow>(
            @"SELECT TOP 1 t.Id, pv.DomainKey, pv.Id AS PlanVersionId
              FROM [Task] t
              INNER JOIN PlanVersion pv ON pv.Id = t.PlanVersionId
              WHERE t.Id = @TaskId",
            new { TaskId = taskId }, db: DatabaseId.APS);
        if (ident is null || ident.Id == 0)
            return new LPS.APS.Core.Dto.TaskDetailResultDto { Found = false };
        if (!IsDomainAllowed(allowed, ident.DomainKey))
            return new LPS.APS.Core.Dto.TaskDetailResultDto { Found = true, ScopeDenied = true };

        // ② 全行（带部门谓词——本部门外的 Task 不可经详情旁路读到）。
        var parameters = WithDepartmentScope(new { TaskId = taskId }, departmentCodes);
        var row = await _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<TaskDetailRow>(
            TaskListSelect + @",
                    pv.VersionCode, pv.Status AS PlanVersionStatus, sr.DataCutoffTime,
                    sr.Id AS SourceRunId, sr.RunType AS SourceRunType, sr.TriggeredBy AS RunTriggeredBy
                FROM [Task] t
                LEFT JOIN Material m ON m.Id = t.MaterialId
                LEFT JOIN Resource r ON r.Id = t.ResourceId
                LEFT JOIN ManualCapacitySlot ms ON ms.ManualSlotId = t.ManualSlotId
                LEFT JOIN ProductionDepartment pd ON pd.Id = t.ProductionDepartmentId
                LEFT JOIN TaskDispatch dpx ON dpx.SourceTaskId = t.Id
                LEFT JOIN ext_MES_StageDict sd ON sd.StageCode = t.StageCode
                INNER JOIN PlanVersion pv ON pv.Id = t.PlanVersionId
                LEFT JOIN ScheduleRun sr ON sr.Id = pv.SourceScheduleRunId
                WHERE t.Id = @TaskId" + DepartmentPredicate("t"),
            parameters, db: DatabaseId.APS);
        if (row is null || row.TaskId == 0)
            return new LPS.APS.Core.Dto.TaskDetailResultDto { Found = true, ScopeDenied = true };

        // ③ 份额：同 PV 全量给（共享 Task 多根订单逐行——v0.2 §P06"不得贴单一订单为唯一来源"）；
        //    根订单号=同 PV [Order] 反查（D05-12：RootOrderNo 列空，此路径实测 100% 命中）。
        var shares = (await _connectionManager.QueryPooledHeavyAsync<LPS.APS.Core.Dto.TaskShareDto>(
            @"SELECT s.AllocationSequence, s.DemandType, s.DemandKey, s.RootOrderId,
                     o.OrderNo AS RootOrderNo, s.ShareQty
              FROM AllocationTaskShare s
              LEFT JOIN [Order] o ON o.Id = s.RootOrderId AND o.PlanVersionId = s.PlanVersionId
              WHERE s.TaskId = @TaskId AND s.PlanVersionId = @PvId
              ORDER BY s.AllocationSequence",
            new { TaskId = taskId, PvId = ident.PlanVersionId }, db: DatabaseId.APS)).ToList();

        // 执行事实：需 源Run＋PI＋Stage 三者齐（缺一=未提供 null；不猜别的 Run——快照装载纪律同 P11）。
        var execFacts = (row.SourceRunId is > 0 && !string.IsNullOrWhiteSpace(row.MtsInstructionNo)
                         && !string.IsNullOrWhiteSpace(row.StageCode))
            ? await _mesStatusRepository.GetTaskExecFactsAsync(
                row.SourceRunId, row.MtsInstructionNo, row.StageCode, row.MesWorkOrderNo, cancellationToken)
            : null;

        // R3（12-02 4号位件）：**订单侧身份**（任务所属订单的数量/型号/单号——与任务侧物料分别给，不互相顶替）
        // ⚠12-02 P0 修：[Order] **无 MaterialName 列**（冻结 08:4227 只冗余了 MaterialCode，品名在 Material）——
        //   原查询 SELECT MaterialName FROM [Order] 直接列名无效 ⇒ A5 详情全量 500（我方落码未预跑该 SQL，纪律违反已记档）。
        //   改法＝4号位 §2.3 建议：LEFT JOIN Material 取品名，零 DDL。
        var orderSide = row.OrderId is > 0
            ? await _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<OrderSideRow>(
                @"SELECT TOP 1 o.OrderNo, o.Quantity, o.MaterialCode, m.MaterialName
                  FROM [Order] o
                  LEFT JOIN Material m ON m.Id = o.MaterialId
                  WHERE o.PlanVersionId = @Pv AND o.Id = @OrderId",
                new { Pv = ident.PlanVersionId, OrderId = row.OrderId }, db: DatabaseId.APS)
            : null;

        return new LPS.APS.Core.Dto.TaskDetailResultDto
        {
            Found = true,
            Task = row,
            OrderNo = orderSide?.OrderNo,
            OrderQuantity = orderSide?.Quantity,
            OrderMaterialCode = orderSide?.MaterialCode,
            OrderMaterialName = orderSide?.MaterialName,
            VersionCode = row.VersionCode,
            DomainKey = ident.DomainKey,
            PlanVersionStatus = row.PlanVersionStatus,
            DataCutoffTime = row.DataCutoffTime,
            Shares = shares,
            SharesProvided = true,
            // P06 H4：源 Run 身份（无源 Run=键省略 null）。
            SourceRunId = row.SourceRunId,
            SourceRunType = row.SourceRunType,
            RunTriggeredBy = row.RunTriggeredBy,
            // P06 H3：MES 执行事实（P11 同键单源）。
            MesWorkOrderStatus = execFacts?.WorkOrderStatus,
            MesReported = execFacts is null ? null : execFacts.Reported,
            MesPlannedQtyReported = execFacts?.PlannedQtyReported,
            MesGoodQty = execFacts?.GoodQty, MesScrapQty = execFacts?.ScrapQty,
            MesReworkQty = execFacts?.ReworkQty, MesRemainingQty = execFacts?.RemainingQty,
            MesLastReportTime = execFacts?.LastReportTime
        };
    }

    /// <summary>详情行投影=列表行 + 版本身份三列（内部件；DomainKey 走身份头查询，不在本投影重复）。</summary>
    private sealed class TaskDetailRow : LPS.APS.Core.Dto.TaskListItemDto
    {
        public string? VersionCode { get; set; }
        public string? PlanVersionStatus { get; set; }
        public DateTime? DataCutoffTime { get; set; }
        public long? SourceRunId { get; set; }
        public string? SourceRunType { get; set; }
        public string? RunTriggeredBy { get; set; }
    }

    /// <summary>A5 订单侧投影（R3，12-02）：任务所属订单的单号/数量/型号。</summary>
    private sealed class OrderSideRow
    {
        public string? OrderNo { get; set; }
        public decimal? Quantity { get; set; }
        public string? MaterialCode { get; set; }
        public string? MaterialName { get; set; }
    }

    /// <summary>P05 根订单页内富化行（R3，12-02）。</summary>
    private sealed class TaskRootOrderRow
    {
        public long TaskId { get; set; }
        public string? OrderNo { get; set; }
    }

    /// <summary>所属订单号投影（内部件）：`Task.OrderId → [Order].OrderNo`。</summary>
    private sealed class TaskOrderNoRow
    {
        public long OrderId { get; set; }
        public string? OrderNo { get; set; }
    }

    /// <summary>详情身份头投影（内部件）。</summary>
    private sealed class TaskIdentRow
    {
        public long Id { get; init; }
        public string DomainKey { get; init; } = string.Empty;
        public int PlanVersionId { get; init; }
    }

    /// <summary>版本头投影（内部件；P05 列表入口用）。</summary>
    private sealed class PlanVersionHeaderRow
    {
        public int Id { get; init; }
        public string DomainKey { get; init; } = string.Empty;
        public string? Status { get; init; }
    }
    // ─────────────────────────────── A4/A5 段结束 ───────────────────────────────

    // ───────────── 11-17 矩阵 A6/A7：P12 资源负荷三率（0号位 Q-b 裁后首件） ─────────────
    // 三件单源纪律：①分子=Task 切片（域/部门 Scope 与甘特同件、窗口同语义）；②①分母=
    // IResourceCalendarService.ResolvePreviewAsync（三级继承**唯一解析件**，其内部自带 S5-01 fail-closed）；
    // ③Setup 权威=1号位 Solver 落库产物——**当前无持久列（Task 只有 SetupSource 标签列，实库已核）**，
    // 故 SetupHoursAvailable 恒 false、③一律"未具备数据条件"，**禁读时重匹配 SetupRule、禁拿 Duration 代**（Q-b 原文）。
    // 零合法可用小时=不适用（v0.2：严禁把无 Calendar 假设为 8h 或全天开放，禁 0 冒充）。

    public async Task<LPS.APS.Core.Dto.ResourceLoadResultDto> GetResourceLoadAsync(
        int userId,
        int planVersionId,
        DateTime? from,
        DateTime? to,
        IReadOnlyList<int>? resourceIds = null,
        CancellationToken cancellationToken = default,
        int resourceOffset = 0,
        int resourceLimit = 0)
    {
        if (from is null || to is null)
            throw new ArgumentException("from/to 必填（P12 按 设备×业务日 出数，无窗不出数——同 buckets 纪律）");
        var fromDay = from.Value.Date;
        var toDay = to.Value.Date;
        var spanDays = (toDay - fromDay).Days;
        if (spanDays < 0)
            throw new ArgumentException($"窗口非法：to({toDay:yyyy-MM-dd}) 早于 from({fromDay:yyyy-MM-dd})");
        if (spanDays > 30)
            throw new ArgumentException($"窗口超限：{(spanDays + 1)} 天 > 31 天（P12=单日默认/短窗视图，长窗请逐日查——限行数防页面无意义膨胀）");

        // 12-09 方案甲（4号位件）：设备维度分页——发现路径 offset/limit（ResourceId 升序，同甘特资源行那把尺），
        // 响应补 resourceTotal；显式清单超 200 **fail-soft 截断**（原 400 撤销——用户限窄反而弄挂页面）。
        var effOffset = Math.Max(0, resourceOffset);
        var effLimit = resourceLimit <= 0 ? 200 : Math.Min(resourceLimit, 200);
        if (resourceIds is { Count: 0 })
            return new LPS.APS.Core.Dto.ResourceLoadResultDto { From = fromDay, To = toDay, ResourceLimit = effLimit };
        bool explicitTrimmed = resourceIds is { Count: > 200 };
        if (explicitTrimmed)
            resourceIds = resourceIds.Take(200).ToList();

        var allowed = await ResolveAllowedDomainKeysAsync(userId, cancellationToken);
        var departmentCodes = await ResolveAllowedDepartmentCodesAsync(userId, cancellationToken);

        var header = await _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<ResourceLoadPvHeader>(
            @"SELECT TOP 1 pv.Id, pv.DomainKey, pv.Status AS PlanVersionStatus, sr.DataCutoffTime
              FROM PlanVersion pv
              LEFT JOIN ScheduleRun sr ON sr.Id = pv.SourceScheduleRunId
              WHERE pv.Id = @Id",
            new { Id = planVersionId }, db: DatabaseId.APS);
        if (header is null || header.Id == 0)
            return new LPS.APS.Core.Dto.ResourceLoadResultDto { VersionExists = false, From = fromDay, To = toDay };
        if (!IsDomainAllowed(allowed, header.DomainKey))
            return new LPS.APS.Core.Dto.ResourceLoadResultDto { ScopeDenied = true, From = fromDay, To = toDay };

        // ── 分子：Task 切片（先定设备宇宙：显式清单 > 窗内有 Task 的设备 TOP 200） ──
        var baseParams = WithDepartmentScope(new { Id = planVersionId, From = from, To = to }, departmentCodes);
        var universe = resourceIds?.ToList();
        var truncated = false;
        int? resourceTotal = null;
        if (universe is not null)
        {
            // PL4（11-24 4号位件）：显式清单**同样过授权**——只保留"窗内存在本部门授权 Task"的设备。
            // 语义与发现路径同一谓词（DepartmentPredicate(t) 按任务执行部门）；非授权设备整行不出
            // （此前直调可拿设备编码/名称＝存在性小泄漏，UI 不可达但端点应收口；Global 不收窄）。
            if (departmentCodes is { Count: > 0 })
            {
                var authorized = (await _connectionManager.QueryPooledHeavyAsync<int>(
                    @"SELECT DISTINCT t.ResourceId
                      FROM [Task] t
                      WHERE t.PlanVersionId = @Id
                        AND t.ResourceId IN @Requested
                        AND t.PlannedStartTime IS NOT NULL AND t.PlannedEndTime IS NOT NULL
                        AND t.PlannedEndTime >= @From AND t.PlannedStartTime <= @To"
                    + DepartmentPredicate("t"),
                    WithDepartmentScope(new { Id = planVersionId, From = from, To = to, Requested = universe }, departmentCodes),
                    db: DatabaseId.APS)).ToHashSet();
                universe = universe.Where(authorized.Contains).ToList();
            }
            // 12-09 方案甲：显式清单模式 total=授权匹配数；truncated=**清单超 200 被 fail-soft 截断**（不再 400）。
            resourceTotal = universe.Count;
            truncated = explicitTrimmed;
        }
        else
        {
            // 12-09 方案甲：发现路径=先 COUNT 窗内排产设备总数（resourceTotal），再按 ResourceId 升序取一页
            //（排序键=甘特资源行/任务游标同一把尺，10-31 定稿；分页在窗内设备列表上推进，PV 单域 ⇒ 天然域内）。
            resourceTotal = await _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<int>(
                @"SELECT COUNT(DISTINCT t.ResourceId)
                  FROM [Task] t
                  WHERE t.PlanVersionId = @Id
                    AND t.ResourceId IS NOT NULL
                    AND t.PlannedStartTime IS NOT NULL AND t.PlannedEndTime IS NOT NULL
                    AND t.PlannedEndTime >= @From AND t.PlannedStartTime <= @To"
                + DepartmentPredicate("t"), baseParams, db: DatabaseId.APS);
            universe = (await _connectionManager.QueryPooledHeavyAsync<int>(
                @"SELECT DISTINCT t.ResourceId
                  FROM [Task] t
                  WHERE t.PlanVersionId = @Id
                    AND t.ResourceId IS NOT NULL
                    AND t.PlannedStartTime IS NOT NULL AND t.PlannedEndTime IS NOT NULL
                    AND t.PlannedEndTime >= @From AND t.PlannedStartTime <= @To"
                + DepartmentPredicate("t") + @"
                  ORDER BY t.ResourceId
                  OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY",
                WithDepartmentScope(new { Id = planVersionId, From = from, To = to, Offset = effOffset, Limit = effLimit }, departmentCodes),
                db: DatabaseId.APS)).ToList();
            truncated = (long)effOffset + universe.Count < resourceTotal;
        }
        if (universe.Count == 0)
            return new LPS.APS.Core.Dto.ResourceLoadResultDto
            {
                PlanVersionId = planVersionId, DomainKey = header.DomainKey,
                PlanVersionStatus = header.PlanVersionStatus, DataCutoffTime = header.DataCutoffTime,
                From = fromDay, To = toDay, ResourcesTruncated = truncated,
                ResourceTotal = resourceTotal, ResourceOffset = resourceIds is not null ? 0 : effOffset,
                ResourceLimit = effLimit
            };

        var sliceSql = @"
;WITH days AS (
    SELECT CAST(@FromDay AS date) AS d
    UNION ALL
    SELECT DATEADD(day, 1, d) FROM days WHERE d < @ToDay
),
tk AS (
    SELECT t.Id, t.ResourceId, t.PlannedStartTime, t.PlannedEndTime, t.ProductionDepartmentId
    FROM [Task] t
    WHERE t.PlanVersionId = @Id
      AND t.ResourceId IN @Universe
      AND t.PlannedStartTime IS NOT NULL AND t.PlannedEndTime IS NOT NULL
      AND t.PlannedEndTime > t.PlannedStartTime
      AND t.PlannedEndTime >= @From AND t.PlannedStartTime <= @To" + DepartmentPredicate("t") + @"
)
-- PL2 甲（11-24 3号位 裁）：切片按 资源×日×执行部门 拆（行装配侧合并工时/任务数并出执行部门数组；
-- 一任务恰属一部门 ⇒ COUNT(DISTINCT) 跨部门相加不重不漏）。
SELECT tk.ResourceId,
       CAST(days.d AS datetime2) AS BusinessDate,
       tk.ProductionDepartmentId AS ExecDeptId,
       pd2.DeptCode AS ExecDeptCode, pd2.DeptName AS ExecDeptName,
       CAST(SUM(CAST(DATEDIFF(second,
             CASE WHEN tk.PlannedStartTime > CAST(days.d AS datetime2) THEN tk.PlannedStartTime ELSE CAST(days.d AS datetime2) END,
             CASE WHEN tk.PlannedEndTime < DATEADD(day, 1, CAST(days.d AS datetime2)) THEN tk.PlannedEndTime
                  ELSE DATEADD(day, 1, CAST(days.d AS datetime2)) END) AS decimal(18,4)) / 3600.0) AS decimal(18,4)) AS ScheduledHours,
       COUNT(DISTINCT tk.Id) AS TaskCount
FROM tk
JOIN days
  ON tk.PlannedStartTime < DATEADD(day, 1, CAST(days.d AS datetime2))
 AND tk.PlannedEndTime >= CAST(days.d AS datetime2)
LEFT JOIN ProductionDepartment pd2 ON pd2.Id = tk.ProductionDepartmentId
GROUP BY tk.ResourceId, days.d, tk.ProductionDepartmentId, pd2.DeptCode, pd2.DeptName
ORDER BY tk.ResourceId, days.d, tk.ProductionDepartmentId
OPTION (MAXRECURSION 40)";

        var slices = (await _connectionManager.QueryPooledHeavyAsync<ResourceLoadSliceRow>(
            sliceSql,
            new
            {
                Id = planVersionId, From = from, To = to,
                FromDay = fromDay, ToDay = toDay, Universe = universe,
                ScopeHasDepartments = departmentCodes is { Count: > 0 },
                ScopeDepartmentCodes = departmentCodes
            }, db: DatabaseId.APS)).ToList();

        // ── ①分母：三级继承解析件（唯一件，含 S5-01 fail-closed；越界设备被其剔除） ──
        List<LPS.APS.Application.Services.Dto.ResourceCalendarResolvePreviewDto> resolved;
        try
        {
            resolved = await _resourceCalendarService.ResolvePreviewAsync(
                universe, fromDay, toDay, userId,
                additionalAllowedResourceIds: universe.ToHashSet(),   // PL3 甲：本部门任务设备→日历分母放行（工厂维仍过）
                cancellationToken);
        }
        catch (Exception ex)
        {
            // 日历解析失败 ≠ 可用小时 0：整窗 Calendar 留 null（未判定），①不适用；②仍可给。
            _logger.LogWarning(ex, "P12 日历解析失败 pv={Pv}", planVersionId);
            resolved = new();
        }
        var calByResourceDay = new Dictionary<(int, DateOnly), (decimal Hours, string Source)>();
        foreach (var r in resolved)
        {
            foreach (var w in r.Windows)
            {
                var d = w.Start.Date;
                var wEnd = w.End;
                while (d < wEnd.Date || (d == wEnd.Date && wEnd > wEnd.Date)) // 覆盖含尾日的部分片
                {
                    var dayStart = d;
                    var dayEnd = d.AddDays(1);
                    var lo = w.Start > dayStart ? w.Start : dayStart;
                    var hi = wEnd < dayEnd ? wEnd : dayEnd;
                    if (hi > lo)
                    {
                        var key = (r.ResourceId, DateOnly.FromDateTime(d));
                        var add = (decimal)(hi - lo).TotalHours;
                        calByResourceDay.TryGetValue(key, out var cur);
                        // 同日多层片：来源取"最具体"（Resource>Department>Factory），小时累加。
                        var src = Rank(w.Source) >= Rank(cur.Source) ? w.Source : cur.Source;
                        calByResourceDay[key] = (cur.Hours + add, string.IsNullOrEmpty(src) ? w.Source : src);
                    }
                    d = d.AddDays(1);
                }
            }
        }
        static int Rank(string? s) => s switch { "Resource" => 3, "Department" => 2, "Factory" => 1, _ => 0 };

        // ── 组装：设备×日全矩阵（无排产无日历的日子=Calendar 未解析⇒①不适用；②恒 0） ──
        // PL2 甲：同键多部门切片先分组（逐行合并工时/任务数＋执行部门数组）
        var sliceMap = slices.GroupBy(s => (s.ResourceId, DateOnly.FromDateTime(s.BusinessDate)))
            .ToDictionary(g => g.Key, g => g.ToList());
        var resMeta = (await _connectionManager.QueryPooledHeavyAsync<ResourceLoadResMeta>(
            @"SELECT r.Id AS ResourceId, r.ResourceCode, r.ResourceName,
                     r.ProductionDepartmentId, pd.DeptCode AS DepartmentCode, pd.DeptName AS DepartmentName
              FROM Resource r
              LEFT JOIN ProductionDepartment pd ON pd.Id = r.ProductionDepartmentId
              WHERE r.Id IN @Ids",
            new { Ids = universe }, db: DatabaseId.APS)).ToDictionary(x => x.ResourceId);
        var resolvedIds = resolved.Select(x => x.ResourceId).ToHashSet();

        var rows = new List<LPS.APS.Core.Dto.ResourceLoadRowDto>();
        for (var off = 0; off <= spanDays; off++)
        {
            var day = fromDay.AddDays(off);
            var dayKey = DateOnly.FromDateTime(day);
            foreach (var rid in universe)
            {
                var hasSlice = sliceMap.TryGetValue((rid, dayKey), out var scList);
                var hasCal = calByResourceDay.TryGetValue((rid, dayKey), out var cal);
                var sched = hasSlice ? scList!.Sum(x => x.ScheduledHours) : 0m;
                var execDepts = hasSlice
                    ? scList!.Where(x => x.ExecDeptId > 0)
                        .GroupBy(x => (x.ExecDeptId, x.ExecDeptCode, x.ExecDeptName))
                        .OrderByDescending(g => g.Sum(y => y.TaskCount))
                        .Select(g => new LPS.APS.Core.Dto.ResourceLoadExecDeptDto
                        {
                            ProductionDepartmentId = g.Key.ExecDeptId,
                            DepartmentCode = g.Key.ExecDeptCode,
                            DepartmentName = g.Key.ExecDeptName
                        }).ToList()
                    : new List<LPS.APS.Core.Dto.ResourceLoadExecDeptDto>();
                resMeta.TryGetValue(rid, out var meta);

                decimal? rate1 = null;
                string? naReason = null;
                if (hasCal && cal.Hours > 0)
                    rate1 = Math.Round(sched / cal.Hours * 100m, 1);
                else
                    naReason = hasCal
                        ? "当日合法可用小时=0（日历当日 OFF/无 WORK 片）——不适用，禁当 0 负荷"
                        : (resolvedIds.Contains(rid)
                            ? "当日未解析出合法 Calendar 窗口——不适用（严禁按 8h/全天假设）"
                            : "该设备被日历解析件按授权范围剔除或无登记——分母未判定");

                rows.Add(new LPS.APS.Core.Dto.ResourceLoadRowDto
                {
                    ResourceId = rid,
                    ResourceCode = meta?.ResourceCode,
                    ResourceName = meta?.ResourceName,
                    ProductionDepartmentId = meta?.ProductionDepartmentId,
                    DepartmentCode = meta?.DepartmentCode,
                    DepartmentName = meta?.DepartmentName,
                    BusinessDate = day,
                    ScheduledHours = sched,
                    TaskCount = hasSlice ? scList!.Sum(x => x.TaskCount) : 0,
                    ExecutingDepartments = execDepts,
                    SetupHours = null,                                   // Q-b：Solver 落库产物缺，不代算
                    CalendarLoadRatePct = rate1,
                    Fixed16LoadRatePct = Math.Round(sched / 16m * 100m, 1),
                    SetupLossRatePct = null,                              // 未具备数据条件（SetupHoursAvailable=false 全表统一）
                    CalendarAvailableHours = hasCal ? Math.Round(cal.Hours, 2) : null,
                    CalendarSource = hasCal ? cal.Source : null,
                    NotApplicableReason = naReason
                });
            }
        }

        return new LPS.APS.Core.Dto.ResourceLoadResultDto
        {
            PlanVersionId = planVersionId,
            DomainKey = header.DomainKey,
            PlanVersionStatus = header.PlanVersionStatus,
            DataCutoffTime = header.DataCutoffTime,
            From = fromDay,
            To = toDay,
            ResourceCount = universe.Count,
            ResourcesTruncated = truncated,
            ResourceTotal = resourceTotal,
            ResourceOffset = resourceIds is not null ? 0 : effOffset,
            ResourceLimit = effLimit,
            Rows = rows,
            SetupHoursAvailable = false
        };
    }

    /// <summary>P12 内部投影。</summary>
    private sealed class ResourceLoadPvHeader
    {
        public int Id { get; init; }
        public string DomainKey { get; init; } = string.Empty;
        public string? PlanVersionStatus { get; init; }
        public DateTime? DataCutoffTime { get; init; }
    }

    private sealed class ResourceLoadSliceRow
    {
        public int ResourceId { get; init; }
        public DateTime BusinessDate { get; init; }
        public int ExecDeptId { get; init; }
        public string? ExecDeptCode { get; init; }
        public string? ExecDeptName { get; init; }
        public decimal ScheduledHours { get; init; }
        public int TaskCount { get; init; }
    }

    private sealed class ResourceLoadResMeta
    {
        public int ResourceId { get; init; }
        public string? ResourceCode { get; init; }
        public string? ResourceName { get; init; }
        public int? ProductionDepartmentId { get; init; }
        public string? DepartmentCode { get; init; }
        public string? DepartmentName { get; init; }
    }
    // ─────────────────────────────── A6/A7 段结束 ───────────────────────────────

    public async Task<GanttDataDto> GetGanttAsync(
        int userId,
        int planVersionId,
        DateTime? from = null,
        DateTime? to = null,
        IReadOnlyList<int>? resourceIds = null,
        IReadOnlyList<int>? departmentIds = null,
        string? orderNo = null,
        int? limit = null,
        int? afterResourceId = null,
        DateTime? afterStartAt = null,
        long? afterTaskId = null,
        CancellationToken cancellationToken = default)
    {
        // 10-29 分页契约（4号位 三步走·第 1 步；复函定稿）：单次上限恒存在。
        // ⚠ 不传 limit ≠ 全量——默认 8,000；「裸调压百万」这条路径就此终结。
        const int DefaultLimit = 8000;
        const int MaxLimit = 20000;
        // 游标/排序的 NULL 时刻归一下界：SQL datetime 下限 1753-01-01（实库无更早日期，语义与 0001 等同）
        var sqlDateFloor = new DateTime(1753, 1, 1);
        var effectiveLimit = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);

        var allowed = await ResolveAllowedDomainKeysAsync(userId, cancellationToken);
        var departmentCodes = await ResolveAllowedDepartmentCodesAsync(userId, cancellationToken);
        var hasResources = resourceIds is { Count: > 0 };
        var hasUserDepts = departmentIds is { Count: > 0 };
        var ganttOrderNo = string.IsNullOrWhiteSpace(orderNo) ? null : orderNo.Trim();
        // 11-06 排序改时间序（B 案裁决）：游标=二元组(归一start, taskId)。
        // afterResourceId **保留入参但被忽略**——旧前端原样回传三参不报错（软兼容，不要求前后端同批上线）；
        // 有 afterTaskId 即视为翻页（afterStartAt 缺省按 1753 归一下界）。
        var hasCursor = afterTaskId.HasValue;

        // 1. 版本信息（含 DomainKey 做范围校验；同时取 Status / BasePlanVersionId 供前端区分版本类型）
        var version = await _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<(int Id, string VersionCode, string DomainKey, DateTime PlanHorizonStart, DateTime PlanHorizonEnd, string Status, int? BasePlanVersionId)>(
            @"SELECT pv.Id, pv.VersionCode, pv.DomainKey, pv.PlanHorizonStart, pv.PlanHorizonEnd,
                     pv.Status,
                     CASE WHEN pv.VersionCategory = 'CANDIDATE' OR pv.Status = 'ARCHIVED'
                          THEN (
                              SELECT TOP 1 b.Id
                              FROM PlanVersion b
                              WHERE b.DomainKey = pv.DomainKey
                                AND b.Status = 'ARCHIVED'
                                AND b.ActivatedAt <= pv.CreatedAt
                              ORDER BY b.ActivatedAt DESC, b.Id DESC
                          )
                          ELSE NULL
                     END AS BasePlanVersionId
              FROM PlanVersion pv WHERE pv.Id = @Id",
            new { Id = planVersionId },
            db: DatabaseId.APS);

        if (version.Id == 0)
        {
            // 版本不存在：VersionExists=false（显式位，不靠 versionCode 空串隐式判断）
            return new GanttDataDto { PlanVersionId = planVersionId, VersionExists = false, IsEmpty = true };
        }

        if (!IsDomainAllowed(allowed, version.DomainKey))
        {
            // 越权（fail-closed）：ScopeDenied=true，前端据此显示"无权限"而非"无数据"
            return new GanttDataDto { PlanVersionId = planVersionId, VersionExists = true, ScopeDenied = true, IsEmpty = true };
        }

        // 2. 资源行（仅返回该版本里被 Task 使用到的资源，减少前端噪声）
        //    F-G4：资源 DomainKey 不再以 FACTORY_{id} 命名规则推导，改用 PlanVersion.DomainKey（版本唯一权威域）
        //    factoryName / productionDepartmentName / stage 由域主数据 JOIN 投影
        // 12-03（甘特三发并发定因）：以下三条**互不依赖**，池化后各走各的连接 ⇒ 并发发起，
        // 墙钟≈最慢一条，而不是三条相加（串行和约 1.7s）。异常由 Task.WhenAll 统一抛出。
        var resourcesTask = _connectionManager.QueryPooledHeavyAsync<GanttResourceDto>(
            $@"SELECT DISTINCT
                r.Id AS ResourceId,
                r.ResourceCode,
                r.ResourceName,
                r.FactoryId,
                r.ProductionDepartmentId,
                @DomainKey AS DomainKey,
                f.Name AS FactoryName,
                pd.DeptName AS ProductionDepartmentName,
                pd.StageCode AS Stage,
                N'EQUIPMENT' AS ResourceKind   -- P04 H3
              FROM Resource r
              INNER JOIN [Task] t ON t.ResourceId = r.Id
              LEFT JOIN Factory f ON f.Id = r.FactoryId
              LEFT JOIN ProductionDepartment pd ON pd.Id = r.ProductionDepartmentId
              WHERE t.PlanVersionId = @Id
                -- 与任务条同口径过滤：资源行只保留过滤后仍可见的任务所用资源
                AND (@From IS NULL OR t.PlannedEndTime IS NULL OR t.PlannedEndTime >= @From)
                AND (@To IS NULL OR t.PlannedStartTime IS NULL OR t.PlannedStartTime <= @To)
                AND (@HasResources = 0 OR t.ResourceId IN @ResourceIds){DepartmentPredicate("t")}{GanttUserFilterTail}
              -- 10-31 4号位 缺陷修复：资源行排序必须与任务游标同一把尺（资源 Id 升序）。
              -- 前端照抄 resources[] 顺序摆泳道、任务流按游标序 → 两序不一致时首屏泳道全空。
              -- INNER JOIN 保证本清单无 NULL ResourceId，故与游标键 ISNULL(t.ResourceId,-1) 完全等价；
              -- 桶体本来就是尺②（ORDER BY g.ResourceId），改后同页三层（泳道/任务/负荷带）同序。
              ORDER BY ResourceId",
            WithDepartmentScope(new
            {
                Id = planVersionId,
                DomainKey = version.DomainKey,
                From = from,
                To = to,
                HasResources = hasResources,
                ResourceIds = resourceIds,
                HasUserDepts = hasUserDepts,
                UserDeptIds = departmentIds,
                HasGanttOrderNo = ganttOrderNo is not null,
                GanttOrderNo = ganttOrderNo
            }, departmentCodes),
            db: DatabaseId.APS);

        // 3. 任务条
        //    G2-b 档①：DomainKey = COALESCE(Order.DomainKey, PlanVersion.DomainKey)
        //              netQty = Task.Quantity（落盘即净合格产出 NetOutputQty）
        //              plannedProcessQty 取 Task.PlannedProcessQty（DDL 08:4319，2号位已落盘）；
        //              mesEligible / crossDomainBlocked 仍无落盘来源，保持保守默认
        //              （4号位 2026-10-17 R2/R3/R4/R6 已落实；R5 DelayReasons 待事实粒度对齐）
        // 3b. 过滤口径总数（同谓词 COUNT、不带游标）——分页器/护栏用；
        //     实测 121 万行域 COUNT 毫秒级（IX_Task_Query 首列 PlanVersionId）。
        var totalCountTask = _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<int>(
            $@"SELECT COUNT(*)
                FROM [Task] t
                WHERE t.PlanVersionId = @Id{GanttWindowPredicate}{DepartmentPredicate("t")}{GanttUserFilterTail}",
            WithDepartmentScope(new
            {
                Id = planVersionId,
                From = from,
                To = to,
                HasResources = hasResources,
                ResourceIds = resourceIds,
                HasUserDepts = hasUserDepts,
                UserDeptIds = departmentIds,
                HasGanttOrderNo = ganttOrderNo is not null,
                GanttOrderNo = ganttOrderNo
            }, departmentCodes),
            db: DatabaseId.APS);

        var tasksTask = _connectionManager.QueryPooledHeavyAsync<GanttTaskDto>(
            $@"SELECT TOP (@Fetch)
                t.Id                AS TaskId,
                t.TaskNo,
                t.OrderId,
                o.OrderNo,
                t.MaterialId,
                m.MaterialCode,
                m.MaterialName,
                t.ResourceId,
                t.OperationCode,
                t.OperationName               AS OperationName,     -- R1（12-02 4号位件）：与 P05 清单同名同义
                sd.StageName                  AS StageName,         -- R1：大工艺中文名（ext_MES_StageDict；缺码=null）
                t.OperationSeq,
                t.Quantity,
                t.UOM,
                t.PlannedStartTime,
                t.PlannedEndTime,
                t.Status,
                t.SetupSource                 AS SetupSource,
                t.MESWorkOrderNo              AS MESWorkOrderNo,   -- B2①(11-05) 07:3687 透传；JSON 键=mESWorkOrderNo
                t.ProductionDepartmentId      AS ProductionDepartmentId,
                pdn.DeptName                  AS DepartmentName,
                t.StageCode                   AS StageCode,
                t.TaskType                    AS TaskType,
                t.RouteCode                   AS RouteCode,
                t.PathId                      AS PathId,
                t.ManualSlotId                AS ManualSlotId,
                ms.SlotCode                   AS ManualSlotCode,
                t.MTS_InstructionNo           AS MTS_InstructionNo,
                t.StageExecutionBatchDraftKey AS StageExecutionBatchKey,
                t.StageExecutionBatchQty      AS StageExecutionBatchQty,
                -- 2026-11-21 改：原 CAST(NULL AS BIT)（B5 未判定）会让「即使 DB 有真值、前端仍恒显示未判定」。
                --   1号位 2026-11-21 来件 §5.2 指出读侧是对称的第二处（写侧在 PeggingOrchestrator）。
                --   现直读 Task.IsCriticalPath（非空 bool）；语义由 1号位 定死：
                --   false = 算过且不在关键链上，不是「未算」。
                t.IsCriticalPath              AS IsCriticalPath,
                -- Duration 库值单位=小时，与冻结 07 字段说明 `:3696`「单位：小时」一致（v5.1.16 `:3703` 同位同文）。
                --   落库口径（2号位 PeggingOrchestrator，`Duration-2` 2026-10-26 起）：
                --   命中＝`(EffectiveProcessMinutes + SetupTime) / 60`（工时，不含跨日历中断）；
                --   缺值＝回落 `PlannedEnd-Start` 的 TotalMinutes / 60（**不再加 Setup**，跨度本就含）。
                --   ⇒ 该列是「工时」而非墙钟跨度；跨窗 Task 的值会比 PlannedEnd-Start 小（少了中断段）。
                -- 读取侧**不得再 /60**（0号位 2026-10-26 正式回复 §:60 明确要求）。由前端按小时展示（4号位 R6/Q3）。
                t.Duration                    AS Duration,
                o.CustomerDueDate             AS CustomerDueDate,
                -- 延期判定按【日期】比较：CustomerDueDate 为 DATE，PlannedEndTime 为 DATETIME2，
                -- 直接比较会隐式提升为「完工时刻 vs 交日零点」，导致交期当天完工被判延期（4号位 Q1）。
                CAST(CASE
                    WHEN t.PlannedEndTime IS NOT NULL
                     AND o.CustomerDueDate IS NOT NULL
                     AND {DelayedOnDate("t.PlannedEndTime", "o.CustomerDueDate")}
                    THEN 1 ELSE 0
                END AS BIT) AS IsDelayed,
                CAST(CASE
                    WHEN t.PlannedEndTime IS NOT NULL
                     AND o.CustomerDueDate IS NOT NULL
                     AND {DelayedOnDate("t.PlannedEndTime", "o.CustomerDueDate")}
                    THEN DATEDIFF(MINUTE, CAST(o.CustomerDueDate AS datetime2), t.PlannedEndTime) / 60.0
                    ELSE NULL
                END AS DECIMAL(18,4)) AS DelayHours,
                COALESCE(o.DomainKey, pv.DomainKey) AS DomainKey,
                t.Quantity          AS NetQty,
                t.PlannedProcessQty AS PlannedProcessQty,
                CAST(NULL AS BIT)   AS MesEligible,   -- 未判定（资格判定未接入）；不是表列，纯占位。改可空以区分「判定为否」
                CAST(NULL AS NVARCHAR(4000)) AS MesIneligibleReasons,
                CAST(NULL AS BIT)   AS CrossDomainBlocked,   -- 未判定；不是表列，纯占位。改可空以区分「判定为否」
                CAST(NULL AS NVARCHAR(4000)) AS CrossDomainBlockReason
              FROM [Task] t
              LEFT JOIN [Order] o ON o.Id = t.OrderId
              LEFT JOIN Material m ON m.Id = t.MaterialId
              LEFT JOIN ProductionDepartment pdn ON pdn.Id = t.ProductionDepartmentId
              LEFT JOIN PlanVersion pv ON pv.Id = @Id
              LEFT JOIN ManualCapacitySlot ms ON ms.ManualSlotId = t.ManualSlotId
              LEFT JOIN ext_MES_StageDict sd ON sd.StageCode = t.StageCode   -- R1：大工艺名
              WHERE t.PlanVersionId = @Id{GanttWindowPredicate}{DepartmentPredicate("t")}{GanttUserFilterTail}
                -- 11-06 B 案：全序键=（归一计划开始时刻, TaskId）——人工/设备按时间穿插，首屏即见双视图
                -- （实测 44,702 无资源任务全部=人工槽、真未分配=0，「垫底/置顶 -1 桶」任一固定法都会把一边埋没）；
                -- 未排(NULL 开始)归一 1753-01-01 排最前，同 buckets 未排桶行口径；游标谓词与排序键同式。
                -- ⚠ 游标时刻必须 CONVERT(datetime2(7),字符串)：Dapper 把 DateTime 参数绑成 SQL datetime
                -- （百纳秒被毫秒舍入），等值比较会失配、页边界重复/漏行（11-06 E2E 抓到并修复）
                AND (@HasCursor = 0
                     OR ISNULL(t.PlannedStartTime, '17530101') > CONVERT(datetime2(7), @CurStartS, 121)
                     OR (ISNULL(t.PlannedStartTime, '17530101') = CONVERT(datetime2(7), @CurStartS, 121) AND t.Id > @CurTask))
              ORDER BY ISNULL(t.PlannedStartTime, '17530101'), t.Id",
            WithDepartmentScope(new
            {
                Id = planVersionId,
                From = from,
                To = to,
                HasResources = hasResources,
                ResourceIds = resourceIds,
                HasUserDepts = hasUserDepts,
                UserDeptIds = departmentIds,
                HasGanttOrderNo = ganttOrderNo is not null,
                GanttOrderNo = ganttOrderNo,
                Fetch = effectiveLimit + 1,          // 多取1行判溢出：hasMore 零额外查询、永不撒谎
                HasCursor = hasCursor,
                CurStartS = (afterStartAt ?? sqlDateFloor).ToString("yyyy-MM-dd HH:mm:ss.fffffff"),   // Dapper 将 DateTime 默认绑定为 SQL datetime（下限1753），MinValue 会 SqlTypeException 溢出
                CurTask = afterTaskId ?? 0L
            }, departmentCodes),
            db: DatabaseId.APS);

        // 12-03：三条独立只读查询并发（资源行/过滤总数/任务条）——池化连接各走各的，不再按 SQL 串行。
        await Task.WhenAll(resourcesTask, totalCountTask, tasksTask);
        var resources = await resourcesTask;
        var totalCount = await totalCountTask;
        var tasks = await tasksTask;

        // 溢出裁剪：SQL 多取了 1 行——>limit 即还有下一页，裁掉探针行并回游标
        var fetched = tasks.ToList();
        var hasMore = fetched.Count > effectiveLimit;
        var taskList = hasMore ? fetched.Take(effectiveLimit).ToList() : fetched;
        var last = taskList.Count > 0 ? taskList[^1] : null;

        // 3c. 页内富化（2026-10-31 字段饥饿函 A2/A9）：
        //   taskShare  ← AllocationTaskShare（真实数据，IX_ATS_Task 可 seek）
        //   delayReasons ← ScheduleExplanationFact（ObjectType='TASK'；**当前全库 TASK 级事实=0**，写方 2号位 尚未产出，
        //                  接线即生效、有值即透出，不伪造）
        // 传参用 STRING_SPLIT 单参（页内最多 limit 个 TaskId，IN 参数化会撞 SQL Server 2100 上限）
        if (taskList.Count > 0)
        {
            var pageIds = string.Join(",", taskList.Select(t => t.TaskId));

            // 显式 HASH JOIN（实测 1.3s→0.12s）：IN(子查询) 会让 8,000 个 id 逐个 seek，改成等值连接强制一次扫描
            // 12-03：三条页内富化互不依赖（份额/下发/原因），并发发起（串行和约 1.2s → 墙钟≈最慢一条）。
            var shareTask = _connectionManager.QueryPooledHeavyAsync<GanttShareRow>(
                @"SELECT s.TaskId, s.RootOrderId AS OrderId, o.OrderNo, s.ShareQty
                    FROM (SELECT CAST(value AS bigint) AS TaskId FROM STRING_SPLIT(@Ids, ',')) v
                    JOIN AllocationTaskShare s ON s.TaskId = v.TaskId
                    LEFT JOIN [Order] o ON o.Id = s.RootOrderId
                    ORDER BY s.TaskId, s.AllocationSequence
                    OPTION (HASH JOIN)",
                new { Ids = pageIds }, db: DatabaseId.APS);

            var dispatchTask = _connectionManager.QueryPooledHeavyAsync<TaskDispatchRow>(
                @"SELECT d.SourceTaskId, d.DispatchStatus
                    FROM (SELECT CAST(value AS bigint) AS TaskId FROM STRING_SPLIT(@Ids, ',')) v
                    JOIN TaskDispatch d ON d.SourceTaskId = v.TaskId
                    OPTION (RECOMPILE)",
                new { Ids = pageIds },
                CommandType.Text, DatabaseId.APS, commandTimeout: 30);

            var reasonTask = _connectionManager.QueryPooledHeavyAsync<GanttReasonRow>(
                @"SELECT f.TaskId, f.ReasonCode, f.Severity, f.ImpactHours, f.ObjectType
                    FROM (SELECT CAST(value AS bigint) AS TaskId FROM STRING_SPLIT(@Ids, ',')) v
                    JOIN ScheduleExplanationFact f ON f.TaskId = v.TaskId
                    -- 11-05 Q2-a 裁定：放宽为「挂在 Task 上的事实」= TASK 级 ∪ ORDER 级带 TaskId
                    -- （2号位现况把任务号顺挂在 ORDER 级事实：ORDER 589 行含 11 行 TaskId）。
                    -- 这不是新造第二套事实——同表同行原样透传，仅把行级事实层级 objectType 如实带给前端标注；
                    -- F1(01:1927) 的「主要原因」本就是订单语义口径，订单级原因挂任务位不越义。DOMAIN 级无 TaskId 天然不入。
                    WHERE f.ObjectType IN ('TASK', 'ORDER')
                    ORDER BY f.TaskId, f.Severity, f.ReasonCode
                    OPTION (HASH JOIN)",
                new { Ids = pageIds }, db: DatabaseId.APS);

            await Task.WhenAll(shareTask, dispatchTask, reasonTask);
            var shareRows = await shareTask;
            var dispatchRows = await dispatchTask;
            var reasonRows = await reasonTask;

            var dispatchById = dispatchRows
                .GroupBy(d => d.SourceTaskId).ToDictionary(g => g.Key, g => g.Last().DispatchStatus);

            var sharesByTask = shareRows
                .GroupBy(s => s.TaskId)
                .ToDictionary(g => g.Key, g =>
                {
                    // 占比按同任务内份额归一分母（ShareQty/ΣShareQty），不除以 Task 数量——
                    // 实库存在"单份额 50 / 任务 100"形态，除任务量会得出误导性的 0.5
                    var sum = g.Sum(x => x.ShareQty);
                    return (IReadOnlyList<GanttTaskShareDto>)g.Select(x => new GanttTaskShareDto
                    {
                        OrderId = x.OrderId,
                        OrderNo = x.OrderNo,
                        ShareQty = x.ShareQty,
                        ShareRatio = sum == 0 ? 0 : x.ShareQty / sum
                    }).ToList();
                });

            // IssueCategory/Description/RelatedObjectRef 三键在 ScheduleExplanationFact 无载体（只存在于 EvidenceJson），
            // 本期不给（缺键），不以空串占位（4号位 字段饥饿函 A9）。
            var reasonsByTask = reasonRows
                .GroupBy(r => r.TaskId)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<GanttDelayReasonDto>)g.Select(x => new GanttDelayReasonDto
                {
                    ReasonCode = x.ReasonCode,
                    Severity = x.Severity,
                    ImpactHours = x.ImpactHours,
                    ObjectType = x.ObjectType   // 11-05 Q2：'TASK'/'ORDER'，前端据此标注层级
                }).ToList());

            foreach (var task in taskList)
            {
                if (sharesByTask.TryGetValue(task.TaskId, out var shares)) task.TaskShare = shares;
                // R3（12-02）：根订单号——唯一根才有值；多根=null＋count>1（共享 Task 如实表达，不择一冒充）
                if (shares is not null && shares.Count > 0)
                {
                    task.RootOrderCount = shares.Count;
                    var nos = shares.Select(x => x.OrderNo).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
                    task.RootOrderNo = nos.Count == 1 ? nos[0] : null;
                }
                if (reasonsByTask.TryGetValue(task.TaskId, out var reasons)) task.DelayReasons = reasons;
                if (dispatchById.TryGetValue(task.TaskId, out var ds)) task.DispatchStatus = ds;
            }
        }

        // P04 H3（11-23 4号位件）：人工能力槽成资源行——视图②「设备/人工能力槽」的人工侧落地。
        // 键=负槽Id（与设备正 Id 空间天然分隔）；resourceKind=MANUAL_SLOT；Factory 列=null（槽挂部门，非设备域事实）。
        // ⚠resourceIds（设备）筛选生效时槽行整侧退出（设备过滤器不应误显人工行）；窗口/部门/订单谓词与设备行同一文本。
        IReadOnlyList<GanttResourceDto> slotRows = Array.Empty<GanttResourceDto>();
        if (!hasResources)
        {
            slotRows = (await _connectionManager.QueryPooledHeavyAsync<GanttResourceDto>(
                $@"SELECT DISTINCT
                    -ms.ManualSlotId AS ResourceId,
                    ms.SlotCode AS ResourceCode,
                    ms.SlotCode + N' | ' + ISNULL(pd.DeptName, N'')
                        + CASE WHEN ms.OperationName IS NULL THEN N'' ELSE N' | ' + ms.OperationName END AS ResourceName,
                    NULL AS FactoryId,
                    ms.ProductionDepartmentId AS ProductionDepartmentId,
                    @DomainKey AS DomainKey,
                    NULL AS FactoryName,
                    pd.DeptName AS ProductionDepartmentName,
                    pd.StageCode AS Stage,
                    N'MANUAL_SLOT' AS ResourceKind
                  FROM ManualCapacitySlot ms
                  INNER JOIN [Task] t ON t.ManualSlotId = ms.ManualSlotId
                  LEFT JOIN ProductionDepartment pd ON pd.Id = ms.ProductionDepartmentId
                  WHERE t.PlanVersionId = @Id
                    AND (@From IS NULL OR t.PlannedEndTime IS NULL OR t.PlannedEndTime >= @From)
                    AND (@To IS NULL OR t.PlannedStartTime IS NULL OR t.PlannedStartTime <= @To)" + DepartmentPredicate("t") + GanttUserFilterTail + @"
                  ORDER BY ResourceId",
                WithDepartmentScope(new
                {
                    Id = planVersionId,
                    DomainKey = version.DomainKey,
                    From = from,
                    To = to,
                    HasUserDepts = hasUserDepts,
                    UserDeptIds = departmentIds,
                    HasGanttOrderNo = ganttOrderNo is not null,
                    GanttOrderNo = ganttOrderNo
                }, departmentCodes),
                db: DatabaseId.APS)).ToList();
        }

        var resourceList = resources.ToList();
        resourceList = resourceList.Concat(slotRows).ToList();   // P04 H3：设备段（正Id升序）＋人工槽段（负Id升序）

        // B1(11-05)：资源不可用窗口——口径与总览 R6 完全同源（本级 ResourceCalendarSlot AvailableFlag=0，
            // 不含部门/工厂继承 OFF；10-16 已裁口径 b 未采用，两页保持一套，合并口径若需另提）。
            // 窗口取请求 [from,to]（缺省回落版本 PlanHorizon 由资源查询同源，这里用请求值/为空则全版本）。
            var resIds = resourceList.Where(r => r.ResourceId > 0).Select(r => r.ResourceId).ToList();
            if (resIds.Count > 0)
            {
                var offRows = (await _connectionManager.QueryPooledHeavyAsync<ResourceOffWindowRow>(
                    @"SELECT rc.ResourceId, rc.StartTime AS [From], rc.EndTime AS [To], rc.Remark AS Reason
                        FROM ResourceCalendarSlot rc
                       WHERE rc.AvailableFlag = 0
                         AND rc.ResourceId IN @ResIds
                         AND (@From IS NULL OR rc.EndTime > @From)
                         AND (@To IS NULL OR rc.StartTime < @To)
                       ORDER BY rc.ResourceId, rc.StartTime",
                    new { ResIds = resIds, From = from, To = to },
                    CommandType.Text, DatabaseId.APS, commandTimeout: 30)).ToList();
                var offByRes = offRows.GroupBy(w => w.ResourceId).ToDictionary(g => g.Key, g => g.ToList());
                foreach (var res in resourceList)
                {
                    if (!offByRes.TryGetValue(res.ResourceId, out var wins) || wins.Count == 0) continue;
                    res.UnavailableWindows = wins.Select(w => new GanttUnavailableWindowDto
                    {
                        From = w.From, To = w.To, Reason = w.Reason,
                        ImpactedTaskIds = taskList
                            .Where(x => x.ResourceId == res.ResourceId
                                     && x.PlannedStartTime is not null
                                     && x.PlannedStartTime < w.To
                                     && (x.PlannedEndTime ?? x.PlannedStartTime) > w.From)
                            .Select(x => x.TaskId).ToList()
                    }).ToList();
                }
            }


        return new GanttDataDto
        {
            PlanVersionId      = version.Id,
            VersionCode        = version.VersionCode,
            PlanVersionStatus  = version.Status,
            BasePlanVersionId  = version.BasePlanVersionId,
            PlanHorizonStart   = version.PlanHorizonStart,
            PlanHorizonEnd     = version.PlanHorizonEnd,
            Resources          = resourceList,
            Tasks              = taskList,
            ScopeDenied        = false,
            VersionExists      = true,
            // 10-29 分页契约：limit 回显 / 过滤口径总数 / 溢出标志 / 游标（hasMore 时必给）
            Limit              = effectiveLimit,
            TotalTasks         = totalCount,
            HasMore            = hasMore,
            NextAfter          = hasMore && last is not null
                ? new GanttCursorDto
                {
                    ResourceId = last.ResourceId ?? -1,
                    PlannedStartTime = last.PlannedStartTime ?? sqlDateFloor,
                    TaskId = last.TaskId
                }
                : null,
            // 空态标志：区分"该版本（在过滤条件下）确实没有任务"
            IsEmpty            = taskList.Count == 0 && resourceList.Count == 0
        };
    }

    /// <summary>
    /// 甘特「资源×时间桶」聚合（三步走·第 2 步；口径=2026-10-30 复函九条定稿）。
    /// 桶条同源：共用 <see cref="GanttWindowPredicate"/>、naive 比较不转时区；
    /// 钳制归桶（起点早于窗头归首桶）+ 未排桶（bucketStart=null）⇒ **Σ taskCount ≡ totalTasks 恒等**。
    /// 降级三闸：稀疏输出 → >50,000 行 day→week→month → 月桶仍超抛 400（真 400 走全局 Filter，同明细体惯例）。
    /// </summary>
    public async Task<GanttBucketsDto> GetGanttBucketsAsync(
        int userId,
        int planVersionId,
        DateTime? from,
        DateTime? to,
        string? bucket,
        IReadOnlyList<int>? resourceIds,
        CancellationToken cancellationToken = default)
    {
        const int MaxBucketRows = 50000;

        // 入参校验（400 走全局 Filter，同 resourceIds[] 拦截惯例）：from/to 必填、bucket 值域
        if (from is null || to is null)
            throw new InvalidOperationException("buckets 端点要求 from 与 to 均必填（naive 比较，不传时区换算）");
        var requested = (bucket ?? "day").ToLowerInvariant();
        if (requested is not ("day" or "week" or "month"))
            throw new InvalidOperationException($"bucket 仅支持 day|week|month，收到：{bucket}");

        var allowed = await ResolveAllowedDomainKeysAsync(userId, cancellationToken);
        var departmentCodes = await ResolveAllowedDepartmentCodesAsync(userId, cancellationToken);
        var hasResources = resourceIds is { Count: > 0 };

        var version = await _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<(int Id, string VersionCode, string DomainKey)>(
            "SELECT pv.Id, pv.VersionCode, pv.DomainKey FROM PlanVersion pv WHERE pv.Id = @Id",
            new { Id = planVersionId },
            db: DatabaseId.APS);

        if (version.Id == 0)
            return new GanttBucketsDto { PlanVersionId = planVersionId, VersionExists = false, IsEmpty = true,
                                         Bucket = requested, BucketWidth = requested };
        if (!IsDomainAllowed(allowed, version.DomainKey))
            return new GanttBucketsDto { PlanVersionId = planVersionId, VersionCode = version.VersionCode,
                                         VersionExists = true, ScopeDenied = true, IsEmpty = true,
                                         Bucket = requested, BucketWidth = requested };

        var totalTasks = await _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<int>(
            $@"SELECT COUNT(*)
                FROM [Task] t
                WHERE t.PlanVersionId = @Id{GanttWindowPredicate}{DepartmentPredicate("t")}",
            WithDepartmentScope(
                new { Id = planVersionId, From = from, To = to, HasResources = hasResources, ResourceIds = resourceIds },
                departmentCodes),
            db: DatabaseId.APS);

        // 桶表达式：未排（start NULL）→ 独立行(null)；否则**钳制** GREATEST(start,from) 后按自然日历截断
        // 周锚=周一（DATEDIFF 以 1900-01-01 周一为基，与 DATEFIRST 无关）
        static string BucketExpr(string unit, string clamped) => unit switch
        {
            "day" => $"DATEADD(day, DATEDIFF(day, 0, {clamped}), 0)",
            "week" => $"DATEADD(week, DATEDIFF(week, 0, {clamped}), 0)",
            _ => $"DATEADD(month, DATEDIFF(month, 0, {clamped}), 0)",
        };
        var clamped = "(CASE WHEN t.PlannedStartTime < @From THEN @From ELSE t.PlannedStartTime END)";

        IReadOnlyList<GanttBucketRowDto> rows;
        var effective = requested;
        while (true)
        {
            var bucketStartExpr = $"CASE WHEN t.PlannedStartTime IS NULL THEN CAST(NULL AS datetime2) ELSE {BucketExpr(effective, clamped)} END";
            rows = (await _connectionManager.QueryPooledHeavyAsync<GanttBucketRowDto>(
                $@"SELECT g.ResourceId,
                          r.ResourceCode,
                          r.ResourceName,
                          f.Name  AS FactoryName,
                          pd.DeptName AS ProductionDepartmentName,
                          pd.StageCode AS Stage,
                          @DomainKey AS DomainKey,
                          g.BucketStart,
                          g.TaskCount,
                          g.LoadHours,
                          g.FirstStart,
                          g.LastEnd
                     FROM (
                         SELECT ISNULL(t.ResourceId, -1) AS ResourceId,
                                {bucketStartExpr} AS BucketStart,
                                COUNT(*)              AS TaskCount,
                                -- Duration 库值已是小时 ⇒ 直接求和，不再 /60
                                SUM(t.Duration)       AS LoadHours,
                                MIN(t.PlannedStartTime) AS FirstStart,
                                MAX(t.PlannedEndTime)   AS LastEnd
                         FROM [Task] t
                         WHERE t.PlanVersionId = @Id{GanttWindowPredicate}{DepartmentPredicate("t")}
                         GROUP BY ISNULL(t.ResourceId, -1),
                                  {bucketStartExpr}
                     ) g
                     LEFT JOIN Resource r ON r.Id = g.ResourceId
                     LEFT JOIN Factory f ON f.Id = r.FactoryId
                     LEFT JOIN ProductionDepartment pd ON pd.Id = r.ProductionDepartmentId
                     ORDER BY g.ResourceId, g.BucketStart",
                WithDepartmentScope(
                    new { Id = planVersionId, From = from, To = to, HasResources = hasResources,
                          ResourceIds = resourceIds, DomainKey = version.DomainKey },
                    departmentCodes),
                db: DatabaseId.APS)).ToList();

            if (rows.Count <= MaxBucketRows || effective == "month") break;
            effective = effective == "day" ? "week" : "month";   // ②降级链 day→week→month
        }

        if (rows.Count > MaxBucketRows)
            throw new InvalidOperationException(
                $"桶行数 {rows.Count} 仍超上限 {MaxBucketRows}（月桶口径），请用 resourceIds 收窄资源范围后重试");

        return new GanttBucketsDto
        {
            PlanVersionId      = version.Id,
            VersionCode        = version.VersionCode,
            VersionExists      = true,
            ScopeDenied        = false,
            IsEmpty            = rows.Count == 0,
            Bucket             = requested,
            BucketWidth        = effective,
            BucketDowngraded   = effective != requested,
            From               = System.DateTime.SpecifyKind(from.Value, DateTimeKind.Unspecified),  // 回显 naive（无 Z），与明细同款
            To                 = System.DateTime.SpecifyKind(to.Value, DateTimeKind.Unspecified),
            TotalTasks         = totalTasks,
            Items              = rows
        };
    }

    /// <inheritdoc />
    public async Task<ScheduleSummaryDto> GetSummaryAsync(
        int userId,
        int planVersionId,
        CancellationToken cancellationToken = default)
    {
        var allowed = await ResolveAllowedDomainKeysAsync(userId, cancellationToken);
        var departmentCodes = await ResolveAllowedDepartmentCodesAsync(userId, cancellationToken);

        var versionKey = await _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<(int Id, string DomainKey)>(
            "SELECT Id, DomainKey FROM PlanVersion WHERE Id = @Id",
            new { Id = planVersionId },
            db: DatabaseId.APS);

        if (versionKey.Id == 0)
        {
            // 版本不存在：VersionExists=false，调用方可与"存在但无排程结果"区分（4号位 10-17 §六）
            return new ScheduleSummaryDto { PlanVersionId = planVersionId, VersionExists = false };
        }

        if (!IsDomainAllowed(allowed, versionKey.DomainKey))
        {
            // 越权（fail-closed）：ScopeDenied=true
            return new ScheduleSummaryDto { PlanVersionId = planVersionId, VersionExists = true, ScopeDenied = true };
        }

        var summary = await _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<ScheduleSummaryDto>(
            $@"SELECT
                pv.Id                AS PlanVersionId,
                pv.VersionCode,
                pv.Status,
                -- ComputeDurationSeconds 不再取 pv.DurationSeconds：该列只存在于 ScheduleRun，
                -- PlanVersion 无此列（冻结 08 DDL:4020 仅 ScheduleRun.DurationSeconds）。
                -- 原 SQL 引用不存在列 → 端点必然 500（4号位 10-10/10-17 两次报障）。
                -- DTO 字段保留为可空，契约不变；如需「求解耗时」请另走 ScheduleRun 维度端点。

                (SELECT COUNT(*) FROM [Task] t
                    WHERE t.PlanVersionId = @Id{DepartmentPredicate("t")})
                    AS TotalTasks,
                (SELECT COUNT(*) FROM [Task] t
                    WHERE t.PlanVersionId = @Id AND t.PlannedStartTime IS NOT NULL{DepartmentPredicate("t")})
                    AS ScheduledTasks,
                (SELECT COUNT(*) FROM [Task] t
                    WHERE t.PlanVersionId = @Id AND t.PlannedStartTime IS NULL{DepartmentPredicate("t")})
                    AS UnscheduledTasks,
                (SELECT COUNT(*) FROM [Task] t
                    INNER JOIN [Order] o ON o.Id = t.OrderId
                    WHERE t.PlanVersionId = @Id
                      AND t.PlannedEndTime IS NOT NULL
                      AND o.CustomerDueDate IS NOT NULL
                      AND {DelayedOnDate("t.PlannedEndTime", "o.CustomerDueDate")}{DepartmentPredicate("t")})
                    AS DelayedTasks,   -- 10-19 补 Q1 日期判据（原裸 datetime=191，与甘特体 179 分叉 12 条）

                -- ⚠ TotalOrders 是**版本级事实**，不随部门范围收窄（订单本身不带部门）；其余计数均 Task 派生
                (SELECT COUNT(*) FROM [Order] WHERE PlanVersionId = @Id)
                    AS TotalOrders,
                (SELECT COUNT(DISTINCT o.Id) FROM [Order] o
                    INNER JOIN [Task] t ON t.OrderId = o.Id
                    WHERE o.PlanVersionId = @Id
                      AND t.PlannedEndTime IS NOT NULL
                      AND o.CustomerDueDate IS NOT NULL
                      AND {DelayedOnDate("t.PlannedEndTime", "o.CustomerDueDate")}{DepartmentPredicate("t")})
                    AS DelayedOrders,   -- 同上一并补（v2 恰好两口径同值=1，换版本即分叉）

                (SELECT MIN(t.PlannedStartTime) FROM [Task] t
                    WHERE t.PlanVersionId = @Id{DepartmentPredicate("t")})
                    AS FirstTaskStart,
                (SELECT MAX(t.PlannedEndTime) FROM [Task] t
                    WHERE t.PlanVersionId = @Id{DepartmentPredicate("t")})
                    AS LastTaskEnd
              FROM PlanVersion pv
              WHERE pv.Id = @Id",
            WithDepartmentScope(new { Id = planVersionId }, departmentCodes),
            db: DatabaseId.APS);

        if (summary is null)
            return new ScheduleSummaryDto { PlanVersionId = planVersionId, VersionExists = false };

        // 版本存在且未越权：标 VersionExists=true（计数可能全 0 = 该版本确无排程结果，与"版本不存在"可区分）
        summary.VersionExists = true;
        summary.ScopeDenied = false;
        return summary;
    }

    /// <inheritdoc />
    public async Task<CandidateComparisonDto> GetCandidateComparisonAsync(
        int userId,
        int candidatePlanVersionId,
        int basePlanVersionId,
        CancellationToken cancellationToken = default)
    {
        var allowed = await ResolveAllowedDomainKeysAsync(userId, cancellationToken);
        var departmentCodes = await ResolveAllowedDepartmentCodesAsync(userId, cancellationToken);

        // 1. 双版本概要 + 存在性/状态校验（缺失 → 404；候选非 CANDIDATE → 400）
        var versions = (await _connectionManager.QueryPooledHeavyAsync<PlanVersionBriefDto>(
            @"SELECT Id AS PlanVersionId, VersionCode, VersionCategory, Status, ComputedAt
              FROM PlanVersion
              WHERE Id IN (@CandidateId, @BaseId)",
            new { CandidateId = candidatePlanVersionId, BaseId = basePlanVersionId },
            db: DatabaseId.APS)).ToList();

        var candidateSummary = versions.FirstOrDefault(v => v.PlanVersionId == candidatePlanVersionId)
            ?? throw new KeyNotFoundException($"候选计划版本不存在：{candidatePlanVersionId}");
        var baseSummary = versions.FirstOrDefault(v => v.PlanVersionId == basePlanVersionId)
            ?? throw new KeyNotFoundException($"基础计划版本不存在：{basePlanVersionId}");

        if (!string.Equals(candidateSummary.VersionCategory, "CANDIDATE", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"候选版本身份非 CANDIDATE（当前：{candidateSummary.VersionCategory}）");
        }

        // F-G4：业务范围校验（越权视为不存在 → 404，不泄露版本存在性）
        var domainKeys = (await _connectionManager.QueryPooledHeavyAsync<(int Id, string DomainKey)>(
            "SELECT Id, DomainKey FROM PlanVersion WHERE Id IN (@CandidateId, @BaseId)",
            new { CandidateId = candidatePlanVersionId, BaseId = basePlanVersionId },
            db: DatabaseId.APS)).ToList();
        if (domainKeys.Count < 2 || !domainKeys.All(d => IsDomainAllowed(allowed, d.DomainKey)))
        {
            throw new KeyNotFoundException("候选或基础计划版本不存在或超出当前用户业务范围");
        }

        var parameters = WithDepartmentScope(
            new { CandidateId = candidatePlanVersionId, BaseId = basePlanVersionId }, departmentCodes);

        // 2. 任务变化汇总（主键差集：OrderId+MaterialId+OperationSeq+OperationCode+RouteCode+PathId）
        //    ⚠ 部门范围必须**内外一视同仁**（0号位 2026-10-31 R11-3b 裁决）：
        //    内层"另一版本有没有同键任务"的存在性判定，直接决定外层 NOT EXISTS 成不成立，
        //    因此它本身就是可见行计数的一部分 —— 只滤主侧别名会让权限外任务把可见增/减吞掉
        //    （同键任务 A部门→B部门 时，顶层看到 0/0，等于泄漏"另一部门有该任务"）。
        //    @ScopeHasDepartments = 0 时谓词整体短路 ⇒ 未配部门范围的用户行为不变。
        var added = await CountScalarAsync(
            $@"SELECT COUNT(*)
               FROM [Task] t_c
               WHERE t_c.PlanVersionId = @CandidateId{DepartmentPredicate("t_c")}
                 AND NOT EXISTS (
                   SELECT 1 FROM [Task] t_b
                   WHERE t_b.PlanVersionId = @BaseId{TaskKeyMatchFragment}{DepartmentPredicate("t_b")})",
            parameters);

        var removed = await CountScalarAsync(
            $@"SELECT COUNT(*)
               FROM [Task] t_b
               WHERE t_b.PlanVersionId = @BaseId{DepartmentPredicate("t_b")}
                 AND NOT EXISTS (
                   SELECT 1 FROM [Task] t_c
                   WHERE t_c.PlanVersionId = @CandidateId{TaskKeyMatchFragment}{DepartmentPredicate("t_c")})",
            parameters);

        var timeShifted = await CountScalarAsync(
            $@"SELECT COUNT(*)
               FROM [Task] t_c
               WHERE t_c.PlanVersionId = @CandidateId{DepartmentPredicate("t_c")}
                 AND EXISTS (
                   SELECT 1 FROM [Task] t_b
                   WHERE t_b.PlanVersionId = @BaseId{TaskKeyMatchFragment}{DepartmentPredicate("t_b")}
                     AND {NullSafeNeq("t_c", "t_b", "PlannedStartTime")}
                     AND {NullSafeNeq("t_c", "t_b", "PlannedEndTime")})",
            parameters);

        var resourceChanged = await CountScalarAsync(
            $@"SELECT COUNT(*)
               FROM [Task] t_c
               WHERE t_c.PlanVersionId = @CandidateId{DepartmentPredicate("t_c")}
                 AND EXISTS (
                   SELECT 1 FROM [Task] t_b
                   WHERE t_b.PlanVersionId = @BaseId{TaskKeyMatchFragment}{DepartmentPredicate("t_b")}
                     AND {NullSafeNeq("t_c", "t_b", "ResourceId")})",
            parameters);

        var impactedOrders = await CountScalarAsync(
            $@"SELECT COUNT(*)
               FROM (
                 SELECT DISTINCT OrderId FROM (
                   SELECT t_c.OrderId
                   FROM [Task] t_c
                   WHERE t_c.PlanVersionId = @CandidateId{DepartmentPredicate("t_c")}
                     AND (
                       NOT EXISTS (
                         SELECT 1 FROM [Task] t_b
                         WHERE t_b.PlanVersionId = @BaseId{TaskKeyMatchFragment}{DepartmentPredicate("t_b")})
                       OR EXISTS (
                         SELECT 1 FROM [Task] t_b
                         WHERE t_b.PlanVersionId = @BaseId{TaskKeyMatchFragment}{DepartmentPredicate("t_b")}
                           AND {NullSafeNeq("t_c", "t_b", "PlannedStartTime")}
                           AND {NullSafeNeq("t_c", "t_b", "PlannedEndTime")}
                           AND {NullSafeNeq("t_c", "t_b", "ResourceId")})
                     )
                   UNION
                   SELECT t_b.OrderId
                   FROM [Task] t_b
                   WHERE t_b.PlanVersionId = @BaseId{DepartmentPredicate("t_b")}
                     AND NOT EXISTS (
                       SELECT 1 FROM [Task] t_c
                       WHERE t_c.PlanVersionId = @CandidateId{TaskKeyMatchFragment}{DepartmentPredicate("t_c")})
                 ) changed
               ) cnt",
            parameters);

        var newDelays = await CountScalarAsync(
            $@"SELECT COUNT(*)
               FROM [Task] t_c
               INNER JOIN [Order] o ON o.Id = t_c.OrderId
               WHERE t_c.PlanVersionId = @CandidateId{DepartmentPredicate("t_c")}
                 AND t_c.PlannedEndTime IS NOT NULL
                 AND o.CustomerDueDate IS NOT NULL
                 AND {DelayedOnDate("t_c.PlannedEndTime", "o.CustomerDueDate")}
                 AND NOT EXISTS (
                   SELECT 1
                   FROM [Task] t_b
                   INNER JOIN [Order] ob ON ob.Id = t_b.OrderId
                   WHERE t_b.PlanVersionId = @BaseId{TaskKeyMatchFragment}{DepartmentPredicate("t_b")}
                     AND t_b.PlannedEndTime IS NOT NULL
                     AND ob.CustomerDueDate IS NOT NULL
                     AND {DelayedOnDate("t_b.PlannedEndTime", "ob.CustomerDueDate")})",
            parameters);

        // 3. 汇总组装（CAND-01 防误导·0号位 11-09 §4：crossDomain 两计数未落盘 ⇒ 返 null（整键省略），
        //    旧「保守返 0」会把"未计算"冒充"判过且为零"，作废；estimatedOnlyCount 归 2号位 返 null —— v1.2 §三 3.3）
        return new CandidateComparisonDto
        {
            TaskChangeSummary = new TaskChangeSummaryDto
            {
                Added = added,
                Removed = removed,
                TimeShifted = timeShifted,
                ResourceChanged = resourceChanged,
                CrossDomainBlocked = null   // CAND-01：未计算≠0（任务书 §4；完整计数=P1）
            },
            ImpactSummary = new ImpactSummaryDto
            {
                ImpactedOrderCount = impactedOrders,
                NewDelayCount = newDelays,
                CrossDomainImpacted = null,   // CAND-01：未计算≠0（任务书 §4）
                EstimatedOnlyCount = null
            },
            BaseSummary = baseSummary,
            CandidateSummary = candidateSummary
        };
    }

    /// <inheritdoc />
    public async Task<CandidateSummaryDto> GetCandidateSummaryAsync(
        int userId,
        int candidateRunId,
        CancellationToken cancellationToken = default)
    {
        var allowed = await ResolveAllowedDomainKeysAsync(userId, cancellationToken);
        var departmentCodes = await ResolveAllowedDepartmentCodesAsync(userId, cancellationToken);

        var run = await _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<(int Id, string Status)>(
            "SELECT Id, Status FROM ScheduleRun WHERE Id = @Id",
            new { Id = candidateRunId },
            db: DatabaseId.APS);

        if (run.Id == 0)
            throw new KeyNotFoundException($"候选运行不存在：{candidateRunId}");

        var pv = await _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<(int Id, string DomainKey, string CreatedBy, DateTime CreatedAt)>(
            @"SELECT Id, DomainKey, CreatedBy, CreatedAt
              FROM PlanVersion
              WHERE SourceScheduleRunId = @RunId AND VersionCategory = 'CANDIDATE'",
            new { RunId = candidateRunId },
            db: DatabaseId.APS);

        if (pv.Id == 0 || !IsDomainAllowed(allowed, pv.DomainKey))
            throw new KeyNotFoundException($"候选运行不存在或超出当前用户业务范围：{candidateRunId}");

        var counts = await _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<(int OrderCount, int TaskCount)>(
            $@"SELECT
                -- 订单数是版本级事实，不随部门范围收窄；任务数按可见 Task 集合计
                (SELECT COUNT(*) FROM [Order] WHERE PlanVersionId = @PvId) AS OrderCount,
                (SELECT COUNT(*) FROM [Task] t WHERE t.PlanVersionId = @PvId{DepartmentPredicate("t")}) AS TaskCount",
            WithDepartmentScope(new { PvId = pv.Id }, departmentCodes),
            db: DatabaseId.APS);

        return new CandidateSummaryDto
        {
            CandidateId = candidateRunId,
            RunStatus = run.Status,
            OrderCount = counts.OrderCount,
            TaskCount = counts.TaskCount,
            CreatedBy = pv.CreatedBy,
            CreatedAt = pv.CreatedAt
        };
    }

    /// <inheritdoc />
    public async Task<CandidateDiffDto> GetCandidateDiffAsync(
        int userId,
        int candidateRunId,
        CancellationToken cancellationToken = default)
    {
        var allowed = await ResolveAllowedDomainKeysAsync(userId, cancellationToken);
        var departmentCodes = await ResolveAllowedDepartmentCodesAsync(userId, cancellationToken);

        var run = await _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<(int Id, int? BasePlanVersionId)>(
            "SELECT Id, BasePlanVersionId FROM ScheduleRun WHERE Id = @Id",
            new { Id = candidateRunId },
            db: DatabaseId.APS);

        if (run.Id == 0)
            throw new KeyNotFoundException($"候选运行不存在：{candidateRunId}");

        var pv = await _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<(int Id, string DomainKey)>(
            "SELECT Id, DomainKey FROM PlanVersion WHERE SourceScheduleRunId = @RunId AND VersionCategory = 'CANDIDATE'",
            new { RunId = candidateRunId },
            db: DatabaseId.APS);

        if (pv.Id == 0 || !IsDomainAllowed(allowed, pv.DomainKey))
            throw new KeyNotFoundException($"候选运行不存在或超出当前用户业务范围：{candidateRunId}");

        if (run.BasePlanVersionId is not int baseId)
            throw new InvalidOperationException($"候选运行 {candidateRunId} 无基础计划版本（BasePlanVersionId 为空）");

        var parameters = WithDepartmentScope(new { CandidateId = pv.Id, BaseId = baseId }, departmentCodes);

        var addedOrders = (await _connectionManager.QueryPooledHeavyAsync<int?>(
            $@"SELECT DISTINCT t_c.OrderId
               FROM [Task] t_c
               WHERE t_c.PlanVersionId = @CandidateId{DepartmentPredicate("t_c")}
                 AND NOT EXISTS (
                   SELECT 1 FROM [Task] t_b
                   WHERE t_b.PlanVersionId = @BaseId{TaskKeyMatchFragment}{DepartmentPredicate("t_b")})",
            parameters, db: DatabaseId.APS))
            .Where(x => x.HasValue).Select(x => x!.Value).ToList();

        var removedOrders = (await _connectionManager.QueryPooledHeavyAsync<int?>(
            $@"SELECT DISTINCT t_b.OrderId
               FROM [Task] t_b
               WHERE t_b.PlanVersionId = @BaseId{DepartmentPredicate("t_b")}
                 AND NOT EXISTS (
                   SELECT 1 FROM [Task] t_c
                   WHERE t_c.PlanVersionId = @CandidateId{TaskKeyMatchFragment}{DepartmentPredicate("t_c")})",
            parameters, db: DatabaseId.APS))
            .Where(x => x.HasValue).Select(x => x!.Value).ToList();

        var changedTasks = (await _connectionManager.QueryPooledHeavyAsync<ChangedTaskDto>(
            $@"SELECT
                 t_c.OrderId, t_c.MaterialId, t_c.OperationSeq, t_c.OperationCode,
                 t_c.RouteCode, t_c.PathId, t_c.ResourceId,
                 t_c.PlannedStartTime, t_c.PlannedEndTime
               FROM [Task] t_c
               WHERE t_c.PlanVersionId = @CandidateId{DepartmentPredicate("t_c")}
                 AND EXISTS (
                   SELECT 1 FROM [Task] t_b
                   WHERE t_b.PlanVersionId = @BaseId{TaskKeyMatchFragment}{DepartmentPredicate("t_b")}
                     AND {NullSafeNeq("t_c", "t_b", "PlannedStartTime")}
                     AND {NullSafeNeq("t_c", "t_b", "PlannedEndTime")}
                     AND {NullSafeNeq("t_c", "t_b", "ResourceId")})",
            parameters, db: DatabaseId.APS)).ToList();

        return new CandidateDiffDto
        {
            BasePlanVersionId = baseId,
            CandidatePlanVersionId = pv.Id,
            AddedOrders = addedOrders,
            RemovedOrders = removedOrders,
            ChangedTasks = changedTasks
        };
    }

    /// <summary>跨版本 Task 自然主键匹配片段（H1 差集判定：OrderId+MaterialId+OperationSeq+OperationCode+RouteCode+PathId）</summary>
    private const string TaskKeyMatchFragment = @"
        AND t_b.OrderId       = t_c.OrderId
        AND t_b.MaterialId    = t_c.MaterialId
        AND t_b.OperationSeq  = t_c.OperationSeq
        AND t_b.OperationCode = t_c.OperationCode
        AND t_b.RouteCode     = t_c.RouteCode
        AND t_b.PathId        = t_c.PathId";

    /// <summary>
    /// 跨版本「NULL 安全不相等」片段：一空一非空，或两者均非空且值不等；两边都为空 ⇒ 不命中。
    ///
    /// ⚠ 不能用 `(a IS NULL) &lt;&gt; (b IS NULL)` 的直白写法 —— T-SQL **不允许把两个布尔谓词相互比较**，
    ///    该写法在 SQL Server 上是语法错误（报「'&lt;' 附近有语法错误」），整条语句无法编译执行。
    ///    这里必须先把 NULL 与否落成 0/1 整数再比。
    /// </summary>
    private static string NullSafeNeq(string leftAlias, string rightAlias, string column)
        => $@"(
                       (CASE WHEN {leftAlias}.{column} IS NULL THEN 1 ELSE 0 END)
                         <> (CASE WHEN {rightAlias}.{column} IS NULL THEN 1 ELSE 0 END)
                       OR {leftAlias}.{column} <> {rightAlias}.{column})";

    /// <summary>
    /// 解析当前用户有效范围并映射为可落 SQL 的 DomainKey 约束（F-G4）。
    /// 返回 null=全局放行；空集合=拒绝全部；否则 DomainKey ∈ 集合。
    /// 仅 Domain 维度可无损映射到 PlanVersion.DomainKey（DomainDefinition 为唯一权威映射源）。
    /// Factory / ProductFamily / Department 等维度不得靠命名规则（如 FACTORY_{id}）推导权威 DomainKey
    /// （0号位 2026-09-07 F-G4 裁决：Business Scope ≠ Domain Scope 别名）。
    /// 仅授权这些维度而无 Domain 授权时按拒绝处理（fail-closed 安全默认）；
    /// 其正式查询闭环随普通查询迁 5号位 后由 5→2 依据 DomainDefinition / ProductionDepartment 真值落地。
    /// </summary>
    private async Task<IReadOnlySet<string>?> ResolveAllowedDomainKeysAsync(int userId, CancellationToken cancellationToken)
        => ResolveAllowedDomainKeys(await _dataScopeService.ResolveScopeAsync(userId, cancellationToken));

    private static IReadOnlySet<string>? ResolveAllowedDomainKeys(DataScopeContext scope)
    {
        if (scope.IsGlobal)
            return null;
        if (scope.IsEmpty)
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var domain = scope.GetValues(DataScopeTypes.Domain);
        if (domain is { Count: > 0 })
            return new HashSet<string>(domain, StringComparer.OrdinalIgnoreCase);

        // Factory / ProductFamily / Department 无法直接映射为权威 DomainKey（F-G4）——拒绝全部（fail-closed）
        return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsDomainAllowed(IReadOnlySet<string>? allowed, string domainKey)
        => allowed == null || allowed.Contains(domainKey);

    /// <summary>
    /// 部门维度范围解析（F-G4 三维之一；2026-10-30 R11-3b 接线，**本轮只接本维**）。
    ///
    /// 语义：
    ///   - 用户**配置了** Department 范围 ⇒ Task 明细只保留其授权 `ProductionDepartment.DeptCode` 下的行；
    ///   - 用户**未配置**该维度（或 Global）⇒ 不构成约束（返回 null，谓词整体短路）；
    ///   - 授权值两端 Trim 归一（库值可能带前后空格，直接比对会恒判不中），纯空白视同未配置。
    ///
    /// ⚠ 授权值是 **`DeptCode` 字符串**，与 `Task.ProductionDepartmentId`(int) 不同域；这里**按 Code 直接比**
    ///    （`ProductionDepartment` 主档自带 `DeptCode`），不引入 Id↔Code 转换服务，也不新增表/字段。
    /// ⚠ 只作用于 **Task 派生的行/计数**；版本级 `Order` 计数（如 Summary.TotalOrders）保持版本口径 ——
    ///    「订单数是否也按部门收窄」是另一个口径决定，未定前不擅自改。
    /// </summary>
    private async Task<IReadOnlyList<string>?> ResolveAllowedDepartmentCodesAsync(
        int userId, CancellationToken cancellationToken)
    {
        var scope = await _dataScopeService.ResolveScopeAsync(userId, cancellationToken);
        if (scope.IsGlobal)
            return null;

        var codes = scope.GetValues(DataScopeTypes.Department);
        if (codes is null || codes.Count == 0)
            return null;

        var normalized = codes
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return normalized.Count == 0 ? null : normalized;
    }

    /// <summary>
    /// 部门范围谓词片段（**必须与 <see cref="WithDepartmentScope"/> 成对使用**，否则参数缺失会报错）。
    /// `@ScopeHasDepartments = 0` 时整体短路 ⇒ 未配置该维度的用户，行为与本改造前完全一致。
    /// 别名用 `_scpd`，避免与各查询里已有的 `pd`（资源所属部门）别名冲突。
    /// </summary>
    private static string DepartmentPredicate(string taskAlias)
        => $@"
                AND (@ScopeHasDepartments = 0 OR EXISTS (
                        SELECT 1 FROM ProductionDepartment _scpd
                        WHERE _scpd.Id = {taskAlias}.ProductionDepartmentId
                          AND _scpd.DeptCode IN @ScopeDepartmentCodes))";

    /// <summary>把部门范围两个参数并入既有参数对象（Dapper 的 DynamicParameters 可叠加匿名对象）。</summary>
    private static DynamicParameters WithDepartmentScope(object parameters, IReadOnlyList<string>? departmentCodes)
    {
        var dp = new DynamicParameters();
        dp.AddDynamicParams(parameters);
        var hasScope = departmentCodes is { Count: > 0 };
        dp.Add("ScopeHasDepartments", hasScope ? 1 : 0);
        dp.Add("ScopeDepartmentCodes", hasScope ? departmentCodes! : Array.Empty<string>());
        return dp;
    }

    /// <summary>
    /// 「延期」判定单一判据（**本服务所有延期口径 SQL 必须走此方法**）：按**日期**比较。
    /// PlannedEndTime 为 DATETIME2、CustomerDueDate 为 DATE，裸比较会隐式提升为「完工时刻 vs 交日零点」，
    /// 交期当天完工被误判延期（Q1 裁决 2026-10-17；summary×2/candidate×2 漏改于 2026-10-19 补齐，
    /// dev v2 实测裸判据 191 vs 日期判据 179、差额=12 条交期当天完工，4号位 10-19 §五.2）。
    /// </summary>
    private static string DelayedOnDate(string endTimeColumn, string dueDateColumn)
        => $"CAST({endTimeColumn} AS date) > {dueDateColumn}";

    /// <summary>标量 COUNT 查询（只读 APS_Production；T=int 无约束时 T? 仅为注解，须显式 int? 类型参数才能 ?? 0 兜底）</summary>
    private async Task<int> CountScalarAsync(string sql, object parameters)
        => await _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<int?>(sql, parameters, db: DatabaseId.APS) ?? 0;

    /// <summary>TaskDispatch 页内富化行（B2② 下发状态；非契约 DTO）</summary>
    private sealed class TaskDispatchRow
    {
        public long SourceTaskId { get; set; }
        public string DispatchStatus { get; set; } = string.Empty;
    }

    /// <summary>ResourceCalendarSlot 本级 OFF 窗口行（B1；与 Overview 同型；非契约 DTO）</summary>
    private sealed class ResourceOffWindowRow
    {
        public int ResourceId { get; set; }
        public DateTime From { get; set; }
        public DateTime To { get; set; }
        public string? Reason { get; set; }
    }

    /// <summary>AllocationTaskShare 页内富化行（Dapper 映射用；非契约 DTO）</summary>
    private sealed class GanttShareRow
    {
        public long TaskId { get; set; }
        public long OrderId { get; set; }
        public string? OrderNo { get; set; }
        public decimal ShareQty { get; set; }
    }

    /// <summary>ScheduleExplanationFact 页内富化行（ObjectType='TASK'；非契约 DTO）</summary>
    private sealed class GanttReasonRow
    {
        public long TaskId { get; set; }
        public string ReasonCode { get; set; } = string.Empty;
        public string? Severity { get; set; }
        public decimal? ImpactHours { get; set; }
        public string ObjectType { get; set; } = string.Empty;
    }
}
