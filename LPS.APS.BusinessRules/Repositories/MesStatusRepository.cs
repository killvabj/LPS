using LPS.APS.Core.Dto;
using LPS.APS.Engine.Data;
using System.Data;

namespace LPS.APS.BusinessRules.Repositories;

/// <summary>
/// P11 状态查询读面（**B6，11-17；0号位 Q-d 裁**）。只读三张表：
/// `TaskDispatch`（APS 下发队列：5号位 入队、2号位 消费——消费环留痕缺口见 DTO 契约注）、
/// `MESWorkOrderSnapshot` / `OperationProgressSnapshot`（2号位 随批快照，本类**从不写**）。
///
/// 单源纪律：批聚合 WHERE/HAVING 文本 = 列表与 COUNT 共用同一常量（<see cref="BatchInsert"/>）；
/// 越权=fail-closed（同订单页家族）；快照三列在 PV 无源 Run（@SrcRun=0）时**恒 null=未提供**，不是零。
/// </summary>
public class MesStatusRepository : IMesStatusRepository
{
    private readonly DatabaseConnectionManager _connectionManager;

    public MesStatusRepository(DatabaseConnectionManager connectionManager)
    {
        _connectionManager = connectionManager ?? throw new ArgumentNullException(nameof(connectionManager));
    }

    private const string BatchTmpSchema = @"
CREATE TABLE #b(
    -- 键宽=实测列长（TaskNo/PI 均 nvarchar(100)，11-17 核）；PK 400B<900B 聚集索引上限，防溢出插入失败
    TaskNo nvarchar(100) NOT NULL,
    PiNo nvarchar(100) NOT NULL,
    StageCode nvarchar(100), InstructionNo nvarchar(200), WorkOrderType nvarchar(50),
    MaterialCode nvarchar(100), DeptCode nvarchar(100),
    OpCount int, PStart datetime2(7), PEnd datetime2(7),
    CreatedCnt int, PendingCnt int, FailedCnt int, OtherCnt int,
    WoCnt int, WoSample nvarchar(100), Uom nvarchar(50),
    PRIMARY KEY (TaskNo, PiNo));";

    /// <summary>批聚合入表段——列表体与 COUNT **共用本文本**（分叉在源头堵死）。</summary>
    private const string BatchInsert = @"
INSERT #b
SELECT d.TaskNo, d.ProductionInstructionNo,
       MAX(d.StageCode), MAX(d.InstructionNo), MAX(d.WorkOrderType),
       MAX(d.MaterialCode), MAX(d.ProductionDepartmentCode),
       COUNT(*), MIN(d.PlannedStartTime), MAX(d.PlannedEndTime),
       SUM(CASE WHEN d.DispatchStatus = 'CREATED' THEN 1 ELSE 0 END),
       SUM(CASE WHEN d.DispatchStatus = 'PENDING' THEN 1 ELSE 0 END),
       SUM(CASE WHEN d.DispatchStatus = 'FAILED' THEN 1 ELSE 0 END),
       SUM(CASE WHEN d.DispatchStatus NOT IN ('CREATED','PENDING','FAILED') THEN 1 ELSE 0 END),
       COUNT(DISTINCT NULLIF(d.MESWorkOrderNo, '')), MAX(NULLIF(d.MESWorkOrderNo, '')),
       MAX(NULLIF(d.UOM, ''))
FROM TaskDispatch d
LEFT JOIN Factory f ON f.Id = d.FactoryId
WHERE d.SourcePlanVersionId = @Pv
  -- 12-09 R1 裁甲（4号位件）：日期窗**不再切行**——四桶计数/计划起止按**整批**聚合；
  --   窗只决定「哪些批入选」（批内≥1 行与窗重叠，NULL 时刻行视同重叠=同原行级语义），见下方 HAVING。
  AND (@HasStages = 0 OR d.StageCode IN @StageCodes)
  AND (@PiNo IS NULL OR d.ProductionInstructionNo = @PiNo)
  -- P11 R6（12-09 4号位件）：真实出荷号筛选（TaskDispatch.InstructionNo 原值等值，同 piNo 纪律）
  AND (@InstrNo IS NULL OR d.InstructionNo = @InstrNo)
  -- P11 R7（12-09）：工序码逗号多值（TaskDispatch.OperationCode 原值）
  AND (@HasOps = 0 OR d.OperationCode IN @OperationCodes)
  AND (@Wo IS NULL OR d.MESWorkOrderNo = @Wo)
  AND (@Kw IS NULL OR d.MaterialCode LIKE @Kw OR d.TaskNo LIKE @Kw OR d.ProductionInstructionNo LIKE @Kw)
  AND (@HasDeptFilter = 0 OR d.ProductionDepartmentCode IN @DepartmentCodes)
  AND (@HasScopeDepts = 0 OR d.ProductionDepartmentCode IN @ScopeDepartments)
  AND (@HasFactories = 0 OR f.Code IN @AllowedFactories)
  -- P11 H3（11-23 4号位件）：设备筛选经同批 Task 行 EXISTS（TaskDispatch 无资源列）；
  -- MES 执行状态筛选=批内任一工单命中（快照按源 Run；SrcRun=0 恒空=未提供，不猜别 Run）。
  AND (@HasResources = 0 OR EXISTS (SELECT 1 FROM Task rt
        WHERE rt.PlanVersionId = d.SourcePlanVersionId AND rt.TaskNo = d.TaskNo AND rt.ResourceId IN @ResourceIds))
  -- 12-09 E 修复（4号位实测 52s）：EXISTS 原只带 (Run, WO#)——UQ 键序为 (Run, PI, WO#, Material)，
  --   **跳列不能 seek** ⇒ 每 dispatch 行扫 72 万行快照。补 PI 等值后三列前缀 seek（语义同时更准：
  --   只匹配「本批本 PI 的工单」，不再跨 PI 撞同号）。预跑同文本见回函 §三。
  AND (@HasWoStatus = 0 OR EXISTS (SELECT 1 FROM MESWorkOrderSnapshot w2
        WHERE w2.ScheduleRunId = @SrcRun AND w2.ProductionInstructionNo = d.ProductionInstructionNo
          AND w2.MESWorkOrderNo = d.MESWorkOrderNo AND w2.WorkOrderStatus IN @WoStatuses))
GROUP BY d.TaskNo, d.ProductionInstructionNo
HAVING (@Status IS NULL OR SUM(CASE WHEN d.DispatchStatus = @Status THEN 1 ELSE 0 END) > 0)
  -- 12-09 裁甲：窗=批**入选**条件（存在一行与窗重叠即入；NULL 时刻行视同重叠）——与旧行级过滤的入选集**恒等**。
  AND (@From IS NULL AND @To IS NULL
       OR SUM(CASE WHEN (@From IS NULL OR d.PlannedEndTime IS NULL OR d.PlannedEndTime >= @From)
                    AND (@To IS NULL OR d.PlannedStartTime IS NULL OR d.PlannedStartTime <= @To)
               THEN 1 ELSE 0 END) > 0)";

    private const string Preamble = "SET NOCOUNT ON;" + BatchTmpSchema + BatchInsert;

    public async Task<MesStatusListResultDto> QueryAsync(
        int planVersionId,
        DateTime? from = null,
        DateTime? to = null,
        IReadOnlyList<string>? stageCodes = null,
        string? piNo = null,
        string? workOrderNo = null,
        string? keyword = null,
        string? dispatchStatus = null,
        IReadOnlyList<string>? departmentCodes = null,
        IReadOnlyList<int>? resourceIds = null,
        IReadOnlyList<string>? workOrderStatuses = null,
        string? instructionNo = null,
        IReadOnlyList<string>? operationCodes = null,
        IReadOnlySet<string>? allowedDomains = null,
        IReadOnlySet<string>? allowedFactories = null,
        IReadOnlySet<string>? allowedDepartments = null,
        int pageIndex = 1,
        int pageSize = 50,
        CancellationToken ct = default)
    {
        if (stageCodes is { Count: 0 } || departmentCodes is { Count: 0 } || resourceIds is { Count: 0 } || workOrderStatuses is { Count: 0 })
            return new MesStatusListResultDto { PlanVersionId = planVersionId, Page = Math.Max(1, pageIndex), PageSize = Math.Clamp(pageSize, 1, 200) };

        var header = await _connectionManager.QueryFirstOrDefaultAsync<MesPvHeader>(
            @"SELECT TOP 1 pv.Id, pv.DomainKey, pv.Status AS PlanVersionStatus, pv.SourceScheduleRunId, sr.DataCutoffTime
              FROM PlanVersion pv
              LEFT JOIN ScheduleRun sr ON sr.Id = pv.SourceScheduleRunId
              WHERE pv.Id = @Pv",
            new { Pv = planVersionId }, CommandType.Text, DatabaseId.APS, commandTimeout: 10);
        if (header is null || header.Id == 0)
            return new MesStatusListResultDto { PlanVersionId = planVersionId, VersionExists = false };
        if (allowedDomains is { Count: 0 })
            return new MesStatusListResultDto { PlanVersionId = planVersionId, ScopeDenied = true };
        if (allowedDomains is not null && !allowedDomains.Contains(header.DomainKey))
            return new MesStatusListResultDto { PlanVersionId = planVersionId, ScopeDenied = true };
        if (allowedFactories is { Count: 0 })
            return new MesStatusListResultDto { PlanVersionId = planVersionId, ScopeDenied = true };

        var page = Math.Max(1, pageIndex);
        var size = Math.Clamp(pageSize <= 0 ? 50 : pageSize, 1, 200);
        var parameters = new
        {
            Pv = planVersionId,
            // 快照按 Run 装载：无源 Run ⇒ 0（join 恒空=未提供，不猜别的 Run）
            SrcRun = header.SourceScheduleRunId ?? 0,
            From = from,
            To = to,
            HasStages = stageCodes is { Count: > 0 },
            StageCodes = stageCodes,
            PiNo = string.IsNullOrWhiteSpace(piNo) ? null : piNo.Trim(),
            InstrNo = string.IsNullOrWhiteSpace(instructionNo) ? null : instructionNo.Trim(),
            HasOps = operationCodes is { Count: > 0 },
            OperationCodes = operationCodes,
            Wo = string.IsNullOrWhiteSpace(workOrderNo) ? null : workOrderNo.Trim(),
            Kw = string.IsNullOrWhiteSpace(keyword) ? null : "%" + keyword.Trim() + "%",
            Status = string.IsNullOrWhiteSpace(dispatchStatus) ? null : dispatchStatus.Trim(),
            HasDeptFilter = departmentCodes is { Count: > 0 },
            DepartmentCodes = departmentCodes,
            HasResources = resourceIds is { Count: > 0 },
            ResourceIds = resourceIds,
            HasWoStatus = workOrderStatuses is { Count: > 0 },
            WoStatuses = workOrderStatuses,
            HasScopeDepts = allowedDepartments is { Count: > 0 },
            ScopeDepartments = allowedDepartments is { Count: > 0 } ? allowedDepartments.ToList() : null,
            HasFactories = allowedFactories is { Count: > 0 },
            AllowedFactories = allowedFactories is { Count: > 0 } ? allowedFactories.ToList() : null,
            Skip = (page - 1) * size,
            Take = size
        };

        var total = await _connectionManager.QueryFirstOrDefaultAsync<int>(
            Preamble + "\nSELECT COUNT(*) FROM #b;\nDROP TABLE #b;",
            parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 30);

        var items = (await _connectionManager.QueryAsync<MesStatusBatchRowDto>(
            Preamble + @"
SELECT b.TaskNo, b.PiNo, b.StageCode, b.InstructionNo, b.WorkOrderType, b.MaterialCode, b.DeptCode,
       b.OpCount AS OperationCount, b.PStart AS PlannedStart, b.PEnd AS PlannedEnd,
       b.Uom, tq.BatchQty,
       blk.FailureCode AS BlockCode, blk.FailureReason AS BlockReason,
       b.CreatedCnt AS CreatedCount, b.PendingCnt AS PendingCount,
       b.FailedCnt AS FailedCount, b.OtherCnt AS OtherCount,
       b.WoCnt AS WorkOrderCount, b.WoSample AS WorkOrderNo,
       w.WorkOrderStatus,
       CASE WHEN b.WoCnt > 1 THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END AS WorkOrderStatusMixed,
       CASE WHEN rep.Present = 1 THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END AS Reported,
       rep.PlannedQtyReported, rep.GoodQty, rep.ScrapQty, rep.ReworkQty, rep.RemainingQty, rep.LastReportTime
FROM #b b
OUTER APPLY (
    SELECT TOP 1 t.StageExecutionBatchQty AS BatchQty
    FROM Task t WHERE t.PlanVersionId = @Pv AND t.TaskNo = b.TaskNo
    ORDER BY t.OperationSeq) tq
-- 12-09 R5：批级权威阻断理由=最早 FAILED 下发行的 FailureCode/Reason 原值（IX_TaskDispatch_TaskNo seek，页≤200 次）
OUTER APPLY (
    SELECT TOP 1 f2.FailureCode, f2.FailureReason
    FROM TaskDispatch f2
    WHERE f2.SourcePlanVersionId = @Pv AND f2.TaskNo = b.TaskNo AND f2.DispatchStatus = 'FAILED'
    ORDER BY f2.Id) blk
OUTER APPLY (
    SELECT TOP 1 w0.WorkOrderStatus
    FROM MESWorkOrderSnapshot w0
    WHERE w0.ScheduleRunId = @SrcRun AND w0.ProductionInstructionNo = b.PiNo AND w0.MESWorkOrderNo = b.WoSample) w
OUTER APPLY (
    SELECT CASE WHEN COUNT(*) > 0 THEN 1 ELSE 0 END AS Present,
           SUM(p.PlannedQty) AS PlannedQtyReported, SUM(p.GoodQty) AS GoodQty,
           SUM(p.ScrapQty) AS ScrapQty, SUM(p.ReworkQty) AS ReworkQty,
           SUM(p.RemainingQty) AS RemainingQty, MAX(p.LastReportTime) AS LastReportTime
    FROM OperationProgressSnapshot p
    WHERE p.ScheduleRunId = @SrcRun AND p.ProductionInstructionNo = b.PiNo AND p.StageCode = b.StageCode) rep
ORDER BY b.PiNo, b.TaskNo
OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY
DROP TABLE #b;",
            parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 30)).ToList();

        var sync = await _connectionManager.QueryFirstOrDefaultAsync<MesSyncTimesRow>(
            @"SELECT (SELECT MAX(w.SourceUpdatedAt) FROM MESWorkOrderSnapshot w WHERE w.ScheduleRunId = @SrcRun) AS WoSrcUpd,
                     (SELECT MAX(p.SourceUpdatedAt) FROM OperationProgressSnapshot p WHERE p.ScheduleRunId = @SrcRun) AS OpsSrcUpd,
                     (SELECT MAX(d.CreatedAt) FROM TaskDispatch d WHERE d.SourcePlanVersionId = @Pv) AS DispatchMaxCreated",
            new { SrcRun = header.SourceScheduleRunId ?? 0, Pv = planVersionId },
            CommandType.Text, DatabaseId.APS, commandTimeout: 30);

        return new MesStatusListResultDto
        {
            PlanVersionId = planVersionId,
            DomainKey = header.DomainKey,
            PlanVersionStatus = header.PlanVersionStatus,
            SourceScheduleRunId = header.SourceScheduleRunId,
            DataCutoffTime = header.DataCutoffTime,
            WoSnapshotSourceUpdatedAt = sync?.WoSrcUpd,
            OpsSnapshotSourceUpdatedAt = sync?.OpsSrcUpd,
            DispatchMaxCreatedAt = sync?.DispatchMaxCreated,
            Items = items,
            Total = total,
            Page = page,
            PageSize = size
        };
    }

    /// <summary>P06 H3（11-23 4号位件）：单任务执行事实（工单状态 + 报工聚合）。
    /// 键与 P11 批读面 OUTER APPLY 完全同构（SrcRun+WO / SrcRun+PI+Stage）；E2 五态如获 0 裁将在此单源派生。
    /// srcRun 空/0 ⇒ 返回 null（未提供——快照按 Run 装载纪律，不猜别的 Run）。</summary>
    public async Task<MesTaskExecFactsDto?> GetTaskExecFactsAsync(
        long? srcRun, string? piNo, string? stageCode, string? workOrderNo, CancellationToken ct = default)
    {
        if (srcRun is null or <= 0) return null;
        var sql = @"
SELECT
    (SELECT TOP 1 w0.WorkOrderStatus FROM MESWorkOrderSnapshot w0
      WHERE w0.ScheduleRunId = @SrcRun AND w0.MESWorkOrderNo = @Wo
        -- 12-09 自纠：PI 必带（缺省跨 PI 撞同号=本批刚修的列表坑同形；调用方恒带 piNo）
        AND w0.ProductionInstructionNo = @Pi) AS WorkOrderStatus,
    CASE WHEN COUNT(*) > 0 THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END AS Reported,
    SUM(p.PlannedQty) AS PlannedQtyReported, SUM(p.GoodQty) AS GoodQty,
    SUM(p.ScrapQty) AS ScrapQty, SUM(p.ReworkQty) AS ReworkQty,
    SUM(p.RemainingQty) AS RemainingQty, MAX(p.LastReportTime) AS LastReportTime
FROM OperationProgressSnapshot p
WHERE p.ScheduleRunId = @SrcRun AND p.ProductionInstructionNo = @Pi AND p.StageCode = @Stage";
        var row = await _connectionManager.QueryFirstOrDefaultAsync<MesTaskExecFactsDto>(
            sql, new { SrcRun = srcRun, Wo = string.IsNullOrWhiteSpace(workOrderNo) ? null : workOrderNo.Trim(),
                       Pi = string.IsNullOrWhiteSpace(piNo) ? null : piNo.Trim(),
                       Stage = string.IsNullOrWhiteSpace(stageCode) ? null : stageCode.Trim() },
            CommandType.Text, DatabaseId.APS, commandTimeout: 10);
        return row;
    }

    public async Task<MesStatusBatchDetailDto> GetBatchDetailAsync(
        int planVersionId,
        string taskNo,
        IReadOnlySet<string>? allowedDomains = null,
        IReadOnlySet<string>? allowedFactories = null,
        CancellationToken ct = default)
    {
        if (allowedDomains is { Count: 0 } || allowedFactories is { Count: 0 })
            return new MesStatusBatchDetailDto { Found = true };   // 空授权=读不到（fail-closed），与"批不存在"用 Found 区分由上层 header 判

        var header = await _connectionManager.QueryFirstOrDefaultAsync<MesPvHeader>(
            @"SELECT TOP 1 pv.Id, pv.DomainKey, pv.Status AS PlanVersionStatus, pv.SourceScheduleRunId, sr.DataCutoffTime
              FROM PlanVersion pv
              LEFT JOIN ScheduleRun sr ON sr.Id = pv.SourceScheduleRunId
              WHERE pv.Id = @Pv",
            new { Pv = planVersionId }, CommandType.Text, DatabaseId.APS, commandTimeout: 10);
        if (header is null || header.Id == 0
            || (allowedDomains is not null && !allowedDomains.Contains(header.DomainKey)))
            return new MesStatusBatchDetailDto { Found = false };

        // 12-09 R4：多取批身份列（PI/Stage/出荷号/类型/物料），用于组内汇总与工单清单 join。
        var raw = (await _connectionManager.QueryAsync<MesBatchDispatchRawRow>(
            @"SELECT d.OperationCode, d.OperationName, d.DispatchStatus, d.MESWorkOrderNo AS MesWorkOrderNo,
                     d.FailureCode, d.FailureReason, d.Quantity, d.UOM,
                     d.PlannedStartTime AS PlannedStart, d.PlannedEndTime AS PlannedEnd, d.ResourceCode,
                     d.ProductionInstructionNo AS PiNo, d.StageCode, d.InstructionNo, d.WorkOrderType,
                     d.MaterialCode, d.ProductionDepartmentCode AS DeptCode, d.Id AS DispatchId,
                     p.GoodQty, p.ScrapQty, p.ReworkQty, p.RemainingQty, p.LastReportTime
              FROM TaskDispatch d
              LEFT JOIN OperationProgressSnapshot p
                ON p.ScheduleRunId = @SrcRun AND p.ProductionInstructionNo = d.ProductionInstructionNo
               AND p.StageCode = d.StageCode AND p.OperationName = d.OperationName
              WHERE d.SourcePlanVersionId = @Pv AND d.TaskNo = @TaskNo
              ORDER BY d.OperationCode",
            new
            {
                Pv = planVersionId,
                TaskNo = taskNo.Trim(),
                SrcRun = header.SourceScheduleRunId ?? 0
            }, CommandType.Text, DatabaseId.APS, commandTimeout: 15)).ToList();

        if (raw.Count == 0)
            return new MesStatusBatchDetailDto { Found = false };

        var ops = raw.Select(r => new MesStatusOperationRowDto
        {
            OperationCode = r.OperationCode, OperationName = r.OperationName,
            DispatchStatus = r.DispatchStatus, MesWorkOrderNo = r.MesWorkOrderNo,
            FailureCode = r.FailureCode, FailureReason = r.FailureReason,
            Quantity = r.Quantity, Uom = r.Uom,
            PlannedStart = r.PlannedStart, PlannedEnd = r.PlannedEnd, ResourceCode = r.ResourceCode,
            GoodQty = r.GoodQty, ScrapQty = r.ScrapQty, ReworkQty = r.ReworkQty,
            RemainingQty = r.RemainingQty, LastReportTime = r.LastReportTime
        }).ToList();

        // ── 12-09 R4：批内全部工单清单——TaskDispatch 去重工单号 × 快照 (Run,PI,WO) 状态/时效；逐个列出不合并 ──
        var woNos = raw.Select(r => r.MesWorkOrderNo)
                       .Where(w => !string.IsNullOrWhiteSpace(w)).Select(w => w!).Distinct().ToList();
        var woStatus = new Dictionary<string, (string? St, DateTime? Upd)>(StringComparer.Ordinal);
        if (woNos.Count > 0 && (header.SourceScheduleRunId ?? 0) > 0)
        {
            var pi = raw.Select(r => r.PiNo).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));
            var snap = (await _connectionManager.QueryPooledAsync<MesWoStatusRow>(
                @"SELECT MESWorkOrderNo AS Wo, MAX(WorkOrderStatus) AS St, MAX(SourceUpdatedAt) AS Upd
                  FROM MESWorkOrderSnapshot
                  WHERE ScheduleRunId = @SrcRun AND (@Pi IS NULL OR ProductionInstructionNo = @Pi)
                    AND MESWorkOrderNo IN @Wos
                  GROUP BY MESWorkOrderNo",
                new { SrcRun = header.SourceScheduleRunId ?? 0, Pi = pi, Wos = woNos },
                CommandType.Text, DatabaseId.APS, commandTimeout: 15)).ToList();
            foreach (var s in snap)
                if (!string.IsNullOrWhiteSpace(s.Wo)) woStatus[s.Wo!] = (s.St, s.Upd);
        }
        var workOrders = woNos.Select(w => new MesStatusWorkOrderDto
        {
            WorkOrderNo = w,
            WorkOrderStatus = woStatus.TryGetValue(w, out var st) ? st.St : null,
            SourceUpdatedAt = woStatus.TryGetValue(w, out var st2) ? st2.Upd : null
        }).OrderBy(w => w.WorkOrderNo, StringComparer.Ordinal).ToList();

        // ── 批汇总（与列表行**同判据**：BatchQty=Task 原值非行求和；报工聚合=同 (Run,PI,Stage) OUTER APPLY 语义；
        //    阻断=最早 FAILED 行原值） ──
        var first = raw[0];
        var batchQtyRow = await _connectionManager.QueryFirstOrDefaultAsync<decimal?>(
            @"SELECT TOP 1 t.StageExecutionBatchQty FROM Task t
              WHERE t.PlanVersionId = @Pv AND t.TaskNo = @TaskNo ORDER BY t.OperationSeq",
            new { Pv = planVersionId, TaskNo = taskNo.Trim() }, CommandType.Text, DatabaseId.APS, commandTimeout: 10);
        var repRow = await _connectionManager.QueryFirstOrDefaultAsync<MesRepAggRow>(
            @"SELECT CASE WHEN COUNT(*) > 0 THEN 1 ELSE 0 END AS Present,
                    SUM(p.PlannedQty) AS PlannedQtyReported, SUM(p.GoodQty) AS GoodQty,
                    SUM(p.ScrapQty) AS ScrapQty, SUM(p.ReworkQty) AS ReworkQty,
                    SUM(p.RemainingQty) AS RemainingQty, MAX(p.LastReportTime) AS LastReportTime
              FROM OperationProgressSnapshot p
              WHERE p.ScheduleRunId = @SrcRun AND p.ProductionInstructionNo = @Pi AND p.StageCode = @Stage",
            new { SrcRun = header.SourceScheduleRunId ?? 0, Pi = first.PiNo, Stage = first.StageCode },
            CommandType.Text, DatabaseId.APS, commandTimeout: 10);
        var blocked = raw.Where(r => r.DispatchStatus == "FAILED" && !string.IsNullOrWhiteSpace(r.FailureCode))
                         .OrderBy(r => r.DispatchId).FirstOrDefault();

        var batch = new MesStatusBatchRowDto
        {
            TaskNo = taskNo.Trim(),
            PiNo = first.PiNo ?? string.Empty,
            StageCode = first.StageCode,
            InstructionNo = first.InstructionNo,
            WorkOrderType = first.WorkOrderType,
            MaterialCode = first.MaterialCode,
            DeptCode = raw.Select(r => r.DeptCode).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)),
            OperationCount = raw.Count,
            PlannedStart = raw.Min(r => r.PlannedStart),
            PlannedEnd = raw.Max(r => r.PlannedEnd),
            BatchQty = batchQtyRow,
            Uom = raw.Select(r => r.Uom).FirstOrDefault(u => !string.IsNullOrWhiteSpace(u)),
            CreatedCount = raw.Count(r => r.DispatchStatus == "CREATED"),
            PendingCount = raw.Count(r => r.DispatchStatus == "PENDING"),
            FailedCount = raw.Count(r => r.DispatchStatus == "FAILED"),
            OtherCount = raw.Count(r => r.DispatchStatus != "CREATED" && r.DispatchStatus != "PENDING" && r.DispatchStatus != "FAILED"),
            WorkOrderCount = woNos.Count,
            WorkOrderNo = woNos.Count > 0 ? woNos.OrderBy(x => x, StringComparer.Ordinal).First() : null,
            WorkOrderStatus = woNos.Count > 0
                && woStatus.TryGetValue(woNos.OrderBy(x => x, StringComparer.Ordinal).First(), out var fs) ? fs.St : null,
            WorkOrderStatusMixed = woNos.Count > 1,
            Reported = repRow?.Present == 1,
            PlannedQtyReported = repRow?.PlannedQtyReported,
            GoodQty = repRow?.GoodQty,
            ScrapQty = repRow?.ScrapQty,
            ReworkQty = repRow?.ReworkQty,
            RemainingQty = repRow?.RemainingQty,
            LastReportTime = repRow?.LastReportTime,
            BlockCode = blocked?.FailureCode,
            BlockReason = blocked?.FailureReason
        };

        return new MesStatusBatchDetailDto { Found = true, Batch = batch, Operations = ops, WorkOrders = workOrders };
    }

    private sealed class MesBatchDispatchRawRow
    {
        public string OperationCode { get; set; } = string.Empty;
        public string? OperationName { get; set; }
        public string DispatchStatus { get; set; } = string.Empty;
        public string? MesWorkOrderNo { get; set; }
        public string? FailureCode { get; set; }
        public string? FailureReason { get; set; }
        public decimal Quantity { get; set; }
        public string Uom { get; set; } = string.Empty;
        public DateTime? PlannedStart { get; set; }
        public DateTime? PlannedEnd { get; set; }
        public string? ResourceCode { get; set; }
        public string? PiNo { get; set; }
        public string? StageCode { get; set; }
        public string? InstructionNo { get; set; }
        public string? WorkOrderType { get; set; }
        public string? MaterialCode { get; set; }
        public string? DeptCode { get; set; }
        public long DispatchId { get; set; }
        public decimal? GoodQty { get; set; }
        public decimal? ScrapQty { get; set; }
        public decimal? ReworkQty { get; set; }
        public decimal? RemainingQty { get; set; }
        public DateTime? LastReportTime { get; set; }
    }

    private sealed class MesWoStatusRow
    {
        public string? Wo { get; set; }
        public string? St { get; set; }
        public DateTime? Upd { get; set; }
    }

    private sealed class MesRepAggRow
    {
        public int Present { get; set; }
        public decimal? PlannedQtyReported { get; set; }
        public decimal? GoodQty { get; set; }
        public decimal? ScrapQty { get; set; }
        public decimal? ReworkQty { get; set; }
        public decimal? RemainingQty { get; set; }
        public DateTime? LastReportTime { get; set; }
    }

    private sealed class MesPvHeader
    {
        public int Id { get; set; }
        public string DomainKey { get; set; } = string.Empty;
        public string? PlanVersionStatus { get; set; }
        public int? SourceScheduleRunId { get; set; }
        public DateTime? DataCutoffTime { get; set; }
    }

    private sealed class MesSyncTimesRow
    {
        public DateTime? WoSrcUpd { get; set; }
        public DateTime? OpsSrcUpd { get; set; }
        public DateTime? DispatchMaxCreated { get; set; }
    }
}
