using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LPS.APS.Core.Dto;
using LPS.APS.Engine.Data;

namespace LPS.APS.Application.Services.Query;

/// <inheritdoc cref="IDemandResultQueryService"/>
/// <remarks>
/// 纯只读：两条语句都是 `SELECT … WHERE PlanVersionId = @pv`，**不写库、不建临时表**。
/// 参数一律走 Dapper 命名参数，**无裸 `IN @` 超参风险**。
/// 返回上限由调用方 `take` 控制（默认 500，硬上限 5,000）——单域需求可达数万，
/// 不设上限会让一次查询把整表拉回进程。
/// </remarks>
public sealed class DemandResultQueryService : IDemandResultQueryService
{
    private const int MaxTake = 5_000;

    private readonly DatabaseConnectionManager _connectionManager;

    public DemandResultQueryService(DatabaseConnectionManager connectionManager)
        => _connectionManager = connectionManager ?? throw new ArgumentNullException(nameof(connectionManager));

    /// <inheritdoc />
    public async Task<DemandResultPage<DemandStageTimingResultView>> QueryStageTimingAsync(
        int planVersionId,
        string? logicalDemandKey = null,
        int? materialId = null,
        string? resultType = null,
        string? timeStatus = null,
        bool usableOnly = false,
        int skip = 0,
        int take = 500,
        IReadOnlyCollection<string>? domainKeys = null,
        CancellationToken ct = default)
    {
        if (planVersionId <= 0)
            throw new ArgumentOutOfRangeException(nameof(planVersionId), "PlanVersionId 必填且必须 > 0（跨 PV 取数会混时间）");

        // 过滤条件用 `(@X IS NULL OR col = @X)` 而非拼串：Dapper 单命令、无注入面。
        // 域裁剪走 `OPENJSON`（调用方给 JSON 数组），不用裸 `IN @`——域集合虽小，但与全仓口径一致。
        var sql = @"
SELECT Id, PlanVersionId, ScheduleRunId, DomainKey, LogicalDemandKey, DemandKey,
       OrderId, OrderCanonicalId, MaterialId, DemandFactoryId, ResolvedBOMNO, RepWorksetId,
       StageScopeType, DemandNetQty, TimingOnlyQty, ResultType,
       PlanningStartTime, PlannedCompletionTime, CompletionTimeCertain, TimeStatus,
       StageSegmentsJson, InputDigest, EvidenceJson, CreatedAt
  FROM dbo.APS_DemandStageTimingResult
 WHERE PlanVersionId = @Pv
   AND (@Key      IS NULL OR LogicalDemandKey = @Key)
   AND (@Material IS NULL OR MaterialId = @Material)
   AND (@Result   IS NULL OR ResultType = @Result)
   AND (@TimeStat IS NULL OR TimeStatus = @TimeStat)
   AND (@Usable   = 0     OR CompletionTimeCertain = 1)
   AND (@Domains  IS NULL OR DomainKey IN (SELECT [value] FROM OPENJSON(@Domains)))
 ORDER BY LogicalDemandKey
 OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY";

        var rows = await _connectionManager.QueryPooledHeavyAsync<DemandStageTimingResultView>(
            sql,
            new
            {
                Pv = planVersionId,
                Key = string.IsNullOrWhiteSpace(logicalDemandKey) ? null : logicalDemandKey,
                Material = materialId,
                Result = string.IsNullOrWhiteSpace(resultType) ? null : resultType,
                TimeStat = string.IsNullOrWhiteSpace(timeStatus) ? null : timeStatus,
                Usable = usableOnly ? 1 : 0,
                Domains = DomainJson(domainKeys),
                Skip = Math.Max(skip, 0),
                Take = ClampTake(take) + 1   // 多取 1 行探测是否还有下一批
            },
            db: DatabaseId.APS);

        return ToPage(rows, skip, take);
    }

    /// <summary>
    /// 域裁剪参数：`null` ＝ 不裁剪（全量）；非 null ⇒ JSON 数组（**空数组**＝无授权域 ⇒ 查不到任何行）。
    /// 空数组不是 `null`，这是「没授权 ≠ 全部」的落地方式。
    /// </summary>
    private static string? DomainJson(IReadOnlyCollection<string>? domainKeys)
        => domainKeys is null
            ? null
            : System.Text.Json.JsonSerializer.Serialize(
                domainKeys.Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d.Trim()).Distinct(StringComparer.Ordinal));

    /// <inheritdoc />
    public async Task<DemandResultPage<DemandScheduleTechnicalIssueView>> QueryTechnicalIssuesAsync(
        int planVersionId,
        string? logicalDemandKey = null,
        string? issueCode = null,
        int? materialId = null,
        int skip = 0,
        int take = 500,
        IReadOnlyCollection<string>? domainKeys = null,
        CancellationToken ct = default)
    {
        if (planVersionId <= 0)
            throw new ArgumentOutOfRangeException(nameof(planVersionId), "PlanVersionId 必填且必须 > 0（跨 PV 取数会混时间）");

        var sql = @"
SELECT Id, PlanVersionId, ScheduleRunId, DomainKey, LogicalDemandKey, BindingKey, DemandKey,
       OrderId, MaterialId, StageScopeType, ResolvedBOMNO, RepWorksetId,
       IssueCode, Severity, IssueStatus, EvidenceJson, CreatedAt
  FROM dbo.APS_DemandScheduleTechnicalIssue
 WHERE PlanVersionId = @Pv
   AND (@Key      IS NULL OR LogicalDemandKey = @Key)
   AND (@Code     IS NULL OR IssueCode = @Code)
   AND (@Material IS NULL OR MaterialId = @Material)
   AND (@Domains  IS NULL OR DomainKey IN (SELECT [value] FROM OPENJSON(@Domains)))
 ORDER BY IssueCode, LogicalDemandKey
 OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY";

        var rows = await _connectionManager.QueryPooledHeavyAsync<DemandScheduleTechnicalIssueView>(
            sql,
            new
            {
                Pv = planVersionId,
                Key = string.IsNullOrWhiteSpace(logicalDemandKey) ? null : logicalDemandKey,
                Code = string.IsNullOrWhiteSpace(issueCode) ? null : issueCode,
                Material = materialId,
                Domains = DomainJson(domainKeys),
                Skip = Math.Max(skip, 0),
                Take = ClampTake(take) + 1   // 多取 1 行探测是否还有下一批
            },
            db: DatabaseId.APS);

        return ToPage(rows, skip, take);
    }

    /// <inheritdoc />
    public async Task<DemandLineageView?> QueryDemandLineageAsync(
        int planVersionId,
        string demandKey,
        IReadOnlyCollection<string>? domainKeys = null,
        CancellationToken ct = default)
    {
        if (planVersionId <= 0)
            throw new ArgumentOutOfRangeException(nameof(planVersionId), "PlanVersionId 必填且必须 > 0（跨 PV 取数会混时间）");
        if (string.IsNullOrWhiteSpace(demandKey))
            throw new ArgumentOutOfRangeException(nameof(demandKey), "DemandKey 必填（本接口按需求键查，不做全表扫描）");

        // ① 时间支（A34，片级）
        var timing = await _connectionManager.QueryPooledAsync<DemandStageTimingResultView>(
            @"SELECT Id, PlanVersionId, ScheduleRunId, DomainKey, LogicalDemandKey, DemandKey,
                     OrderId, OrderCanonicalId, MaterialId, DemandFactoryId, ResolvedBOMNO, RepWorksetId,
                     StageScopeType, DemandNetQty, TimingOnlyQty, ResultType,
                     PlanningStartTime, PlannedCompletionTime, CompletionTimeCertain, TimeStatus,
                     StageSegmentsJson, InputDigest, EvidenceJson, CreatedAt
                FROM dbo.APS_DemandStageTimingResult
               WHERE PlanVersionId = @Pv AND DemandKey = @Key
                 AND (@Domains IS NULL OR DomainKey IN (SELECT [value] FROM OPENJSON(@Domains)))
               ORDER BY LogicalDemandKey",
            new { Pv = planVersionId, Key = demandKey.Trim(), Domains = DomainJson(domainKeys) },
            db: DatabaseId.APS);
        var timingRows = timing.ToList();

        // ② 任务支（ATS → Task）。ATS 按 DemandKey 直接可查（冻结 07 §4.4b 有该列）。
        var tasks = await _connectionManager.QueryPooledAsync<DemandLineageTaskView>(
            @"SELECT a.AllocationSequence, a.TaskId, a.ShareQty,
                     t.TaskNo, t.StageCode, t.OperationCode, t.RouteCode, t.PathId,
                     t.PlannedStartTime, t.PlannedEndTime, t.MESWorkOrderNo
                FROM dbo.AllocationTaskShare a
                LEFT JOIN dbo.[Task] t ON t.Id = a.TaskId
               WHERE a.PlanVersionId = @Pv AND a.DemandKey = @Key
               ORDER BY a.AllocationSequence, a.TaskId",
            new { Pv = planVersionId, Key = demandKey.Trim() },
            db: DatabaseId.APS);
        var taskRows = tasks.ToList();

        // 查询不存在 ⇒ null（让调用方区分 404 与「存在但两支为空」）
        if (timingRows.Count == 0 && taskRows.Count == 0)
            return null;

        var first = timingRows.FirstOrDefault();
        var orderId = first?.OrderId;
        var orderCanonicalId = first?.OrderCanonicalId;
        var materialId = first?.MaterialId ?? 0;
        var demandFactoryId = first?.DemandFactoryId;

        // ③ BOM 锚点（OBRL）。没有订单身份就留 null，不按键解析反推。
        DemandLineageBomView? bom = null;
        if (orderCanonicalId.HasValue)
        {
            bom = await _connectionManager.QueryFirstOrDefaultPooledAsync<DemandLineageBomView>(
                @"SELECT TOP 1 BatchNo, RequestedBOMNO, ResolvedBOMNO, RepWorksetId, LinkStatus
                    FROM dbo.OrderBomRequestLink
                   WHERE PlanVersionId = @Pv AND OrderCanonicalId = @Oc
                   ORDER BY Id DESC",
                new { Pv = planVersionId, Oc = orderCanonicalId.Value },
                db: DatabaseId.APS);
        }

        var demandNetQtySum = timingRows.Sum(r => r.DemandNetQty);
        var taskShareQty = taskRows.Sum(t => t.ShareQty);
        var gap = demandNetQtySum - taskShareQty;

        var notes = new List<string>();
        if (timingRows.Count == 0)
            notes.Add("无时间结果：旧 PV 未提供明细或本轮未产行，不得反推「没有需求」");
        if (taskRows.Count == 0)
            notes.Add("无任务边：该需求可能全为现成供给承接，或本轮未排；不等同于丢失");
        if (bom is null)
            notes.Add("无 BOM 请求链接：该订单在本 PV 无 OrderBomRequestLink（见 C-3 anti-join 分类）");

        return new DemandLineageView
        {
            DemandKey = demandKey.Trim(),
            OrderId = orderId,
            OrderCanonicalId = orderCanonicalId,
            MaterialId = materialId,
            DemandFactoryId = demandFactoryId,
            Timing = timingRows,
            Tasks = taskRows,
            Bom = bom,
            DemandNetQtySum = demandNetQtySum,
            TaskShareQty = taskShareQty,
            ArithmeticGap = gap,
            // 供给支不可连是**冻结合同**的性质：PSA 全部列无需求身份键。原因固定成文，避免各处各说。
            SupplyLinkNote =
                "PSA（PeggingSupplyAllocation）冻结 DDL 的全部列中无需求身份键 ⇒ 无法按 DemandKey 关联；"
                + "按 (RootOrderId, MaterialId) 模糊拼接实测仅 118/51,009 个(订单,物料)组命中，已禁止。"
                + "供给应按 (订单, 物料) 独立视图展示。",
            EmptyStateNotes = notes
        };
    }

    private static int ClampTake(int take) => take <= 0 ? 500 : Math.Min(take, MaxTake);

    /// <summary>
    /// 把「多取 1 行」的结果切成分页：多余的那行只用于判定 `HasMore`，**不返回给调用方**。
    /// 这样既保住 5,000 的安全上限，又不会静默丢行（0号位 v1.20 §二十四.3）。
    /// </summary>
    private static DemandResultPage<T> ToPage<T>(IEnumerable<T> rowsWithProbe, int skip, int take)
    {
        var effective = ClampTake(take);
        var list = rowsWithProbe as IList<T> ?? rowsWithProbe.ToList();
        var hasMore = list.Count > effective;
        var page = hasMore
            ? list.Take(effective).ToList()
            : list;

        return new DemandResultPage<T>
        {
            Rows = page as IReadOnlyList<T> ?? page.ToList(),
            Skip = Math.Max(skip, 0),
            HasMore = hasMore
        };
    }
}