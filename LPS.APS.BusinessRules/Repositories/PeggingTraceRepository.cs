using LPS.APS.BusinessRules.Services;   // P08-Q1：A34BindingRefMapper（needby 解析单源）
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

    /// <summary>R13（11-30/12-01 4号位件）：**供给来源身份键**——列表行、来源级下钻谓词、归组端点**同一表达式单源**。
    /// 有来源单据号 ⇒ `DOC:类型|厂|单号`；无单据号 ⇒ `MAT:类型|厂|物料码`（实库库存行该列为 NULL，空串一并按"无"）。
    /// 组内字段由键自证（同一键下类型/厂/单号/物料恒定），故归组端点可用 MIN() 取。
    /// ⚠ 表达式含 `p.` 限定 ⇒ 仅在与 `p` 别名的 PeggingSupplyAllocation 同句使用。</summary>
    private const string TraceSourceKeyExpr = @"
    (CASE WHEN p.SupplyDocumentNo IS NULL OR p.SupplyDocumentNo = N''
          THEN CONCAT(N'MAT:', p.SupplyType, N'|', ISNULL(p.SupplyFactoryCode, N''), N'|', p.MaterialCode)
          ELSE CONCAT(N'DOC:', p.SupplyType, N'|', ISNULL(p.SupplyFactoryCode, N''), N'|', p.SupplyDocumentNo) END)";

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
    -- P07 v1.5（12-01 4号位 Q6）：**批量需求口径**——一次请求覆盖多个根订单（列表/需求级共用）：
    -- 来源展开涉及 N 张订单时不再逐单串行（实测 12 单一次聚合 0.18s，对照逐单 2.34s×12≈28s）。
    AND (@HasRootOrders = 0 OR p.RootOrderId IN @RootOrderIds)
    AND (@SupplyDocumentNo IS NULL OR p.SupplyDocumentNo LIKE '%' + @SupplyDocumentNo + '%')
    -- P07 H1/H3（11-23 4号位件）：工厂双侧独立参数（语义不同不合并；合并判据待 0 裁）＋来源单据类型。
    -- ⚠supplyDocumentType 列实库全 NULL（**3,290,383/3,290,383**，11-30 复测）⇒ 谓词合法、现值域任何取值实测空；数据缺口归 0 分派 2号位。
    -- Dapper 列表纪律：Has 标志＋IN，禁 `@X IS NULL OR IN @X`（SQL 4145 教训）。
    AND (@HasDemandFactories = 0 OR p.DemandFactoryCode IN @DemandFactoryCodes)
    AND (@HasSupplyFactories = 0 OR p.SupplyFactoryCode IN @SupplyFactoryCodes)
    AND (@HasDocTypes = 0 OR p.SupplyDocumentType IN @SupplyDocumentTypes)
    -- P07-R9（12-01 4号位件）：**仓库谓词先加、零 DDL**——列现值 0/3,290,383（全库 0 填充，2号位 落值后即生效）；
    -- 列表与 count 同一文本，落值当天前端即可出控件，不必再排一次期。
    AND (@HasWarehouses = 0 OR p.SupplyWarehouseCode IN @SupplyWarehouseCodes)
    -- P07-R13：**来源级下钻**——来源键在 C# 侧分解为 类型/厂/(单号|物料) 三参（索引友好）：
    -- 直接比表达式实测 1.25s/次；分解后走 IX_PSA_Material / IX_PSA_Document，实测 0.17~0.20s（快 6–8 倍）。
    AND (@SrcMode = 0
         OR (@SrcMode = 1 AND p.SupplyType = @SrcType AND ISNULL(p.SupplyFactoryCode, N'') = @SrcFactory
             AND p.MaterialCode = @SrcMaterial AND (p.SupplyDocumentNo IS NULL OR p.SupplyDocumentNo = N''))
         OR (@SrcMode = 2 AND p.SupplyType = @SrcType AND ISNULL(p.SupplyFactoryCode, N'') = @SrcFactory
             AND p.SupplyDocumentNo = @SrcDocument))";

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
LEFT JOIN APS_BOM_CROSS_FACTORY_EDGE_RAW r ON r.Id = p.CrossFactoryEdgeId
LEFT JOIN Material m ON m.Id = p.MaterialId";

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
    m.MaterialName AS MaterialName,   -- R21-④：品名直达（前端逐行查主数据实测 5.35s/次会把后端打满）
    m.UOM AS Uom,                     -- R21-④：单位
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
    NULLIF(p.SupplyDocumentNo, N'') AS SupplyDocumentNo,   -- 实库库存行为 NULL/空串两态：统一按无单据号透出
    " + TraceSourceKeyExpr + @" AS SupplySourceKey,          -- R13：来源身份键（与下钻/归组同一表达式）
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
    -- P07-R12（12-01 4号位件）：**需求侧交期**（零 DDL，复用已有 [Order] JOIN；不可关联=null）
    o.CustomerDueDate AS DemandDueDate,
    o.PromisedDate    AS PromisedDate,
    p.CreatedAt";

    // ── P08-Q1（12-09 4号位件）：逐笔晚到三态 ──
    // needby 权威源＝A34 BindingRefs[].NeedBy 节点最早值（12-04 联合裁决甲口径；节点键 ORDER_{RootOrderId}_{料}_{厂Id}）。
    // ⚠形状＝**#nb 先物化再 join**（11-07 #tc / 12-04 supplies 教训同族）：真库实测（PV 999725，A34 50,962 行）
    //   JSON 派生表**不物化**直接 join＝优化器按行重解析（ETA 剪枝版仍 >300s 被杀）；
    //   `INSERT #nb`（≈0.6s）后：count 233ms、命中集预取（无 ORDER BY）≈0.7s。
    // ⚠过滤模式**不在 SQL 侧 ORDER BY/OFFSET**（v1.7 同坑：join 宽集排序=212s）——取命中集后 C# 排序分页、PK seek 回捞整行。
    private const string NeedByPreamble = @"
CREATE TABLE #nb(DKey nvarchar(200) NOT NULL PRIMARY KEY, NeedBy datetime2 NULL);
INSERT #nb
SELECT t.DemandKey, MIN(TRY_CAST(JSON_VALUE(j.value, N'$.NeedBy') AS datetime2))
FROM APS_DemandStageTimingResult t
CROSS APPLY OPENJSON(t.EvidenceJson, N'$.BindingRefs') j
WHERE t.PlanVersionId = @PlanVersionId AND t.DemandKey IS NOT NULL AND t.DemandKey <> N''
GROUP BY t.DemandKey;";

    private const string NeedByJoins = @"
LEFT JOIN Factory fnd ON fnd.Code = p.DemandFactoryCode
LEFT JOIN #nb nb ON nb.DKey = CONCAT(N'ORDER_', p.RootOrderId, N'_', p.MaterialCode, N'_', fnd.Id)";

    /// <summary>晚到三态表达式（列表投影/count 谓词**单源**）：两侧缺一=UNDETERMINED。</summary>
    private const string LateStateExpr =
        "(CASE WHEN p.ETA IS NULL OR nb.NeedBy IS NULL THEN N'UNDETERMINED' WHEN p.ETA > nb.NeedBy THEN N'LATE' ELSE N'ON_TIME' END)";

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
        IReadOnlySet<string>? allowedFactories = null,
        IReadOnlyList<string>? supplyWarehouseCodes = null,
        string? supplySourceKey = null,
        IReadOnlyList<long>? rootOrderIds = null,
        IReadOnlyList<string>? lateStates = null)
    {
        // Dapper 列表参数只进 IN；@AllowedFactories IS NULL 标量判空会随列表一起扩成 (…) 导致 4145，用 Has 标志替代；空集 fail-closed 返空。
        if (allowedFactories is { Count: 0 })
            return new List<PeggingTraceDto>();
        var hasFactories = allowedFactories is { Count: > 0 };
        var hasDemandFactories = demandFactoryCodes is { Count: > 0 };
        var hasSupplyFactories = supplyFactoryCodes is { Count: > 0 };
        var hasDocTypes = supplyDocumentTypes is { Count: > 0 };
        var hasWarehouses = supplyWarehouseCodes is { Count: > 0 };
        var hasRootOrders = rootOrderIds is { Count: > 0 };
        var src = ParseSourceKey(supplySourceKey);

        var parameters = new
        {
            PlanVersionId = planVersionId,
            MaterialCode = materialCode,
            SupplyType = supplyType,
            CommitmentStatus = commitmentStatus,
            OrderNo = orderNo,
            SupplyDocumentNo = supplyDocumentNo,
            RootOrderId = rootOrderId,
            HasRootOrders = hasRootOrders, RootOrderIds = rootOrderIds,
            HasDemandFactories = hasDemandFactories,
            DemandFactoryCodes = demandFactoryCodes,
            HasSupplyFactories = hasSupplyFactories,
            SupplyFactoryCodes = supplyFactoryCodes,
            HasDocTypes = hasDocTypes,
            SupplyDocumentTypes = supplyDocumentTypes,
            HasWarehouses = hasWarehouses,
            SupplyWarehouseCodes = supplyWarehouseCodes,
            SrcMode = src.Mode, SrcType = src.Type, SrcFactory = src.Factory,
            SrcMaterial = src.Material, SrcDocument = src.Document,
            HasFactories = hasFactories,
            AllowedFactories = allowedFactories,
            Skip = skip,
            Take = take
        };

        // ── P08-Q1 过滤模式（12-09）：lateState ∈ {LATE, ON_TIME} 时走 #nb 预取两段式 ──
        //   UNDETERMINED 不提供列表过滤（占 768k 行的绝大多数＝"常态未判定"，非异常明细；/count 支持三态），
        //   仅请求 UNDETERMINED ⇒ 空列表＋口径见回函；混合请求按其中 LATE/ON_TIME 子集执行（如实并读由前端处理）。
        var wantLate = lateStates?.Any(s => s.Equals("LATE", StringComparison.OrdinalIgnoreCase)) == true;
        var wantOnTime = lateStates?.Any(s => s.Equals("ON_TIME", StringComparison.OrdinalIgnoreCase)) == true;
        if (lateStates is { Count: > 0 } && !wantLate && !wantOnTime)
            return new List<PeggingTraceDto>();
        if (wantLate || wantOnTime)
        {
            var stateCond = wantLate && wantOnTime ? string.Empty
                : wantLate ? @"
    AND p.ETA > nb.NeedBy"
                : @"
    AND p.ETA <= nb.NeedBy";
            var preSql = NeedByPreamble + @"
SELECT p.Id, p.AllocationSequence, p.ETA, nb.NeedBy
FROM PeggingSupplyAllocation p
LEFT JOIN Factory fnd ON fnd.Code = p.DemandFactoryCode
INNER JOIN #nb nb ON nb.DKey = CONCAT(N'ORDER_', p.RootOrderId, N'_', p.MaterialCode, N'_', fnd.Id)"
    + TraceWhereCore + TraceScopePredicate + @"
    AND p.ETA IS NOT NULL AND nb.NeedBy IS NOT NULL" + stateCond + @"
;
DROP TABLE #nb;";
            var pre = (await _connectionManager.QueryPooledHeavyAsync<LatePreRow>(
                preSql, parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 40)).ToList();
            var ordered = pre.OrderBy(r => r.AllocationSequence).ToList();   // ⚠ C# 排序（SQL 侧 join+ORDER 实测 212s）
            var effSkip = Math.Max(0, skip);
            var effTake = take <= 0 ? 100 : Math.Min(take, 500);
            var page = ordered.Skip(effSkip).Take(effTake).ToList();
            if (page.Count == 0)
                return new List<PeggingTraceDto>();
            var ids = page.Select(r => r.Id).ToList();
            var byId = page.ToDictionary(r => r.Id);
            var rows = (await _connectionManager.QueryPooledHeavyAsync<PeggingTraceDto>(
                TraceSelectCols + TraceFromJoins + @"
WHERE p.PlanVersionId = @PlanVersionId AND p.Id IN @Ids",
                new { PlanVersionId = planVersionId, Ids = ids }, CommandType.Text, DatabaseId.APS, commandTimeout: 30)).ToList();
            foreach (var r in rows)
            {
                if (byId.TryGetValue(r.Id, out var pr) && pr.ETA is not null && pr.NeedBy is not null)
                {
                    r.NeedByTime = pr.NeedBy;
                    var late = pr.ETA > pr.NeedBy;
                    r.LateState = late ? "LATE" : "ON_TIME";
                    r.LateDays = late
                        ? (int)Math.Ceiling((pr.ETA!.Value - pr.NeedBy!.Value).TotalSeconds / 86400.0) : null;
                }
                else r.LateState = "UNDETERMINED";   // 防御：预取行理论必两侧齐
            }
            await FillWarehouseNamesAsync(rows, ct);
            return rows.OrderBy(r => r.AllocationSequence).ToList();   // IN 回捞无序，按 seq 复原
        }

        var sql = TraceSelectCols + TraceFromJoins + TraceWhereCore + TraceScopePredicate + @"
ORDER BY p.AllocationSequence
OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY";

        var results = (await _connectionManager.QueryAsync<PeggingTraceDto>(
            sql, parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 30)).ToList();

        await FillWarehouseNamesAsync(results, ct);   // R22：仓名按本批 distinct 码解析（列现值全空 ⇒ 通常零查询）
        await FillWipPlanAvailableAsync(results, planVersionId, ct);   // 12-14 Owner 批准：WIP 行回填 APS 计划完成时点
        await FillLateStatesAsync(results, planVersionId, ct);   // P08-Q1：页内 ≤500 键反查 A34 needby（失败=三列 null，不阻断）
        return results;
    }

    /// <summary>过滤模式预取行（P08-Q1）。</summary>
    private sealed class LatePreRow
    {
        public long Id { get; set; }
        public long AllocationSequence { get; set; }
        public DateTime? ETA { get; set; }
        public DateTime? NeedBy { get; set; }
    }

    /// <summary>
    /// P08-Q1（12-09）：无过滤路径的逐行 needby 富化——按键反查 A34（IN 过滤先行，OPENJSON 只解析命中行），
    /// C# 取 `BindingRefs[].NeedBy` 最早值（与 #nb 同判据、同一 Mapper 解析单源）。失败=静默降级（三列 null）。
    /// </summary>
    private async Task FillLateStatesAsync(List<PeggingTraceDto> rows, int planVersionId, CancellationToken ct)
    {
        if (rows.Count == 0) return;
        try
        {
            var fac = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var f in await _connectionManager.QueryPooledAsync<TraceFactoryCodeRow>(
                "SELECT Code, Id FROM Factory", new { }, CommandType.Text, DatabaseId.APS, commandTimeout: 10))
                if (!string.IsNullOrWhiteSpace(f.Code)) fac[f.Code!] = f.Id;

            var keyByRow = new Dictionary<PeggingTraceDto, string>(rows.Count);
            foreach (var r in rows)
            {
                if (r.MaterialCode is null || r.DemandFactoryCode is null
                    || !fac.TryGetValue(r.DemandFactoryCode, out var fid)) continue;
                keyByRow[r] = $"ORDER_{r.RootOrderId}_{r.MaterialCode}_{fid}";
            }
            if (keyByRow.Count == 0) return;

            var keys = keyByRow.Values.Distinct(StringComparer.Ordinal).ToList();
            var a34 = (await _connectionManager.QueryPooledAsync<A34NeedByRow>(
                @"SELECT DemandKey, EvidenceJson FROM APS_DemandStageTimingResult
                  WHERE PlanVersionId = @Pv AND DemandKey IN @Keys",
                new { Pv = planVersionId, Keys = keys }, CommandType.Text, DatabaseId.APS, commandTimeout: 15)).ToList();

            var needByByKey = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            foreach (var row in a34)
            {
                if (row.DemandKey is null) continue;
                var (refs, invalid) = A34BindingRefMapper.ParseEvidence(row.EvidenceJson);
                if (invalid || refs.Count == 0) continue;
                DateTime? min = null;
                foreach (var b in refs)
                    if (DateTime.TryParse(b.NeedBy, null,
                            System.Globalization.DateTimeStyles.RoundtripKind, out var nb))
                        if (min is null || nb < min) min = nb;
                if (min is not null) needByByKey[row.DemandKey] = min.Value;
            }

            foreach (var r in rows)
            {
                DateTime? needBy = keyByRow.TryGetValue(r, out var k) && needByByKey.TryGetValue(k, out var nbv) ? nbv : null;
                r.NeedByTime = needBy;
                if (r.ETA is null || needBy is null) { r.LateState = "UNDETERMINED"; continue; }
                var late = r.ETA > needBy;
                r.LateState = late ? "LATE" : "ON_TIME";
                r.LateDays = late ? (int)Math.Ceiling((r.ETA!.Value - needBy!.Value).TotalSeconds / 86400.0) : null;
            }
        }
        catch (Exception)
        {
            // 降级＝三列保持 null（LateState null＝"未回填"，页面按"未判定"，≠0≠无需求）——不阻断列表
        }
    }

    private sealed class TraceFactoryCodeRow
    {
        public string? Code { get; set; }
        public int Id { get; set; }
    }

    /// <summary>P08-Q1 富化用 A34 行（键+证据 JSON）。</summary>
    private sealed class A34NeedByRow
    {
        public string? DemandKey { get; set; }
        public string? EvidenceJson { get; set; }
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
        IReadOnlySet<string>? allowedFactories = null,
        IReadOnlyList<string>? supplyWarehouseCodes = null,
        string? supplySourceKey = null,
        IReadOnlyList<long>? rootOrderIds = null,
        IReadOnlyList<string>? lateStates = null)
    {
        if (allowedFactories is { Count: 0 })
            return 0;
        var hasFactories = allowedFactories is { Count: > 0 };
        var hasDemandFactories = demandFactoryCodes is { Count: > 0 };
        var hasSupplyFactories = supplyFactoryCodes is { Count: > 0 };
        var hasDocTypes = supplyDocumentTypes is { Count: > 0 };
        var hasWarehouses = supplyWarehouseCodes is { Count: > 0 };
        var hasRootOrders = rootOrderIds is { Count: > 0 };
        var src = ParseSourceKey(supplySourceKey);

        // P08-Q1（12-09）：lateState 过滤计数（**三态全支持**，含 UNDETERMINED——列表不提供该态）；
        //   谓词与列表预取同一 #nb 物化 + 同一 LateStateExpr（单源）；无 lateState ⇒ 原路径零改动。
        var lateNorm = lateStates is { Count: > 0 }
            ? lateStates.Select(s => s.Trim().ToUpperInvariant())
                        .Where(s => s is "LATE" or "ON_TIME" or "UNDETERMINED").Distinct().ToList()
            : null;
        if (lateNorm is { Count: > 0 })
        {
            var lateSql = NeedByPreamble + "SELECT COUNT(*) FROM PeggingSupplyAllocation p" + NeedByJoins
                + TraceWhereCore + TraceScopePredicate
                + " AND " + LateStateExpr + @" IN @LateStates
;
DROP TABLE #nb;";
            var lateParams = new
            {
                PlanVersionId = planVersionId,
                MaterialCode = materialCode,
                SupplyType = supplyType,
                CommitmentStatus = commitmentStatus,
                OrderNo = orderNo,
                SupplyDocumentNo = supplyDocumentNo,
                RootOrderId = rootOrderId,
                HasRootOrders = hasRootOrders, RootOrderIds = rootOrderIds,
                HasDemandFactories = hasDemandFactories,
                DemandFactoryCodes = demandFactoryCodes,
                HasSupplyFactories = hasSupplyFactories,
                SupplyFactoryCodes = supplyFactoryCodes,
                HasDocTypes = hasDocTypes,
                SupplyDocumentTypes = supplyDocumentTypes,
                HasWarehouses = hasWarehouses,
                SupplyWarehouseCodes = supplyWarehouseCodes,
                SrcMode = src.Mode, SrcType = src.Type, SrcFactory = src.Factory,
                SrcMaterial = src.Material, SrcDocument = src.Document,
                HasFactories = hasFactories,
                AllowedFactories = allowedFactories,
                LateStates = lateNorm
            };
            return await _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<int>(
                lateSql, lateParams, CommandType.Text, DatabaseId.APS, commandTimeout: 40);
        }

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
            HasRootOrders = hasRootOrders, RootOrderIds = rootOrderIds,
            HasDemandFactories = hasDemandFactories,
            DemandFactoryCodes = demandFactoryCodes,
            HasSupplyFactories = hasSupplyFactories,
            SupplyFactoryCodes = supplyFactoryCodes,
            HasDocTypes = hasDocTypes,
            SupplyDocumentTypes = supplyDocumentTypes,
            HasWarehouses = hasWarehouses,
            SupplyWarehouseCodes = supplyWarehouseCodes,
            SrcMode = src.Mode, SrcType = src.Type, SrcFactory = src.Factory,
            SrcMaterial = src.Material, SrcDocument = src.Document,
            HasFactories = hasFactories,
            AllowedFactories = allowedFactories
        };

        return await _connectionManager.QueryFirstOrDefaultAsync<int>(
            sql, parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 30);
    }

    // ── P07-R13（11-30/12-01 4号位件）：**供给清单服务端归组** ──
    // 一行＝一个供给来源（身份表达式 TraceSourceKeyExpr 单源）：有单据号按「类型|厂|单号」，无按「类型|厂|物料」。
    // 与列表**同一 TraceWhereCore/TraceScopePredicate**（筛选参数全同源），所以「页面筛完的来源」与「列表笔数」天然一致。
    // 实测量级（PV 999692，767,999 笔）：来源 **53,429** 个；单次分组聚合 1.26s；单来源最多覆盖 35 种物料。
    /// <inheritdoc />
    public async Task<PeggingSupplyGroupResultDto> QuerySuppliesAsync(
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
        IReadOnlySet<string>? allowedFactories = null)
    {
        if (allowedFactories is { Count: 0 })
            return new PeggingSupplyGroupResultDto { PlanVersionId = planVersionId };
        var hasFactories = allowedFactories is { Count: > 0 };
        var hasDemandFactories = demandFactoryCodes is { Count: > 0 };
        var hasSupplyFactories = supplyFactoryCodes is { Count: > 0 };
        var hasDocTypes = supplyDocumentTypes is { Count: > 0 };
        var hasWarehouses = supplyWarehouseCodes is { Count: > 0 };
        var hasRootOrders = rootOrderIds is { Count: > 0 };
        var src = ParseSourceKey(supplySourceKey);

        // ⚠**排序必须放到外层**（12-01 实测）：在同一 SELECT 内 `ORDER BY SUM(...) DESC, <分组表达式>` 会把计划拖成
        // 11-30 版 25.4s；包一层派生表、外层按别名排序 ⇒ **1.05s**（差 24 倍，同数据同条件）。
        // P07 R5-b（12-03 4号位 选定）：**列表不带 4 个 `COUNT(DISTINCT)`**——真库实测 4 个 distinct 使全量
        // 聚合 22～26s（去 distinct 1.88s）；只在**来源下钻**（`supplySourceKey` 已给 ⇒ src.Mode≠0，单来源 ≤3 千行，
        // 实测 0.25～0.30s）时才算。列表 4 键保留、值=null（4号位 前端已按「点开查看」接，真值走下钻通道）。
        var demandCols = src.Mode != 0
            ? @"COUNT(DISTINCT p.RootOrderId)                            AS DemandCount,
    COUNT(DISTINCT CASE WHEN p.OrderType = N'SALES_ORDER' THEN p.RootOrderId END)            AS SalesOrderCount,
    COUNT(DISTINCT CASE WHEN p.OrderType = N'PRODUCTION_INSTRUCTION' THEN p.RootOrderId END) AS PiOrderCount,"
            : @"CAST(NULL AS int) AS DemandCount, CAST(NULL AS int) AS SalesOrderCount, CAST(NULL AS int) AS PiOrderCount,";
        var materialCountCol = src.Mode != 0
            ? @"COUNT(DISTINCT p.MaterialCode)                           AS MaterialCount,"
            : @"CAST(NULL AS int) AS MaterialCount,";

        var sql = @"
SELECT g.* FROM (
SELECT
    " + TraceSourceKeyExpr + @" AS SupplySourceKey,
    MIN(p.SupplyType)                                        AS SupplyType,
    MIN(p.SupplyFactoryCode)                                 AS SupplyFactoryCode,
    NULLIF(MIN(p.SupplyDocumentNo), N'')                     AS SupplyDocumentNo,
    COUNT(*)                                                 AS AllocationCount,
    SUM(p.AllocatedQty)                                      AS AllocatedQtySum,
    " + demandCols + @"
    MIN(p.KnownAvailableTime)                                AS EarliestAvailableTime,
    CAST(MAX(CASE WHEN p.CrossFactoryEdgeId IS NOT NULL THEN 1 ELSE 0 END) AS bit) AS HasCrossFactoryEdge,
    MIN(p.SupplyWarehouseCode)                               AS SupplyWarehouseCode,
    " + materialCountCol + @"
    MIN(m.MaterialName)                                      AS SingleMaterialName,
    MIN(m.UOM)                                               AS SingleUom,
    COUNT(*) OVER ()                                         AS TotalSources   -- R24：来源总数（翻页不变）
FROM PeggingSupplyAllocation p
LEFT JOIN Material m ON m.Id = p.MaterialId" + TraceWhereCore + TraceScopePredicate + @"
GROUP BY " + TraceSourceKeyExpr + @"
) g
OPTION (RECOMPILE)";   // P07 v1.7（12-02）：**去掉 SQL 侧外层 ORDER BY＋OFFSET/FETCH**——
        //   实测（APS_Production@10.116.2.75，PV999692，本查询全列）：仅"分组聚合"1.28s；
        //   加上 `ORDER BY 聚合列 + OFFSET` 后 21.5~23s（RECOMPILE 与否都一样，非参数嗅探）。
        //   故排序与分页改在**进程内**做（顺序语义不变：AllocatedQtySum DESC, SupplySourceKey ASC），
        //   `COUNT(*) OVER ()` 仍给来源总数（无 ORDER 时实测 ~1.3s）。

        var parameters = new
        {
            PlanVersionId = planVersionId,
            MaterialCode = materialCode,
            SupplyType = supplyType,
            CommitmentStatus = commitmentStatus,
            OrderNo = orderNo,
            SupplyDocumentNo = supplyDocumentNo,
            RootOrderId = rootOrderId,
            HasRootOrders = hasRootOrders, RootOrderIds = rootOrderIds,
            HasDemandFactories = hasDemandFactories,
            DemandFactoryCodes = demandFactoryCodes,
            HasSupplyFactories = hasSupplyFactories,
            SupplyFactoryCodes = supplyFactoryCodes,
            HasDocTypes = hasDocTypes,
            SupplyDocumentTypes = supplyDocumentTypes,
            HasWarehouses = hasWarehouses,
            SupplyWarehouseCodes = supplyWarehouseCodes,
            SrcMode = src.Mode, SrcType = src.Type, SrcFactory = src.Factory,
            SrcMaterial = src.Material, SrcDocument = src.Document,
            HasFactories = hasFactories,
            AllowedFactories = allowedFactories,
            Skip = skip,
            Take = take
        };

        var rows = (await _connectionManager.QueryAsync<SupplyGroupRow>(
            sql, parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 60)).ToList();

        // P07 v1.7：进程内排序＋分页（SQL 侧排序实测会把 1.28s 拖成 21.5~23s）。
        // 来源数 53,429（PV 999692）⇒ 排序在毫秒级；分页语义与旧 OFFSET/FETCH 等价。
        var effSkip = Math.Max(0, skip);
        var effTake = Math.Clamp(take <= 0 ? 200 : take, 1, 500);
        rows = rows
            .OrderByDescending(r => r.AllocatedQtySum)
            .ThenBy(r => r.SupplySourceKey, StringComparer.Ordinal)
            .Skip(effSkip).Take(effTake).ToList();

        var groups = rows.Select(r => new PeggingSupplyGroupDto
        {
            SupplySourceKey = r.SupplySourceKey,
            SupplyType = r.SupplyType,
            SupplyFactoryCode = r.SupplyFactoryCode,
            SupplyDocumentNo = r.SupplyDocumentNo,
            SupplyWarehouseCode = r.SupplyWarehouseCode,
            MaterialCount = r.MaterialCount,
            MaterialName = r.MaterialCount == 1 ? r.SingleMaterialName : null,
            Uom = r.MaterialCount == 1 ? r.SingleUom : null,
            AllocationCount = r.AllocationCount,
            AllocatedQtySum = r.AllocatedQtySum,
            DemandCount = r.DemandCount,
            SalesOrderCount = r.SalesOrderCount,
            PiOrderCount = r.PiOrderCount,
            EarliestAvailableTime = r.EarliestAvailableTime,
            HasCrossFactoryEdge = r.HasCrossFactoryEdge
        }).ToList();
        var totalSources = rows.Count > 0 ? rows[0].TotalSources : 0;

        // 第二段（只对本页 keys）：物料码集合 / 承诺性集合——按 Ix_PSA_Material / Ix_PSA_Document 过滤后分组，实测 <0.2s
        if (groups.Count > 0)
        {
            var docKeys = groups.Where(g => !string.IsNullOrEmpty(g.SupplyDocumentNo))
                                .Select(g => g.SupplyDocumentNo!).Distinct().ToList();
            var matKeys = groups.Where(g => string.IsNullOrEmpty(g.SupplyDocumentNo))
                                .Select(g => MaterialFromSourceKey(g.SupplySourceKey))
                                .Where(m => !string.IsNullOrEmpty(m)).Select(m => m!).Distinct().ToList();
            if (docKeys.Count > 0 || matKeys.Count > 0)
            {
                // R1/R2-①（12-04 4号位件）：页内第二段新增两列聚合——
//   DemandFactoryCodes＝组内 p.DemandFactoryCode 去重（归组键不含需求厂，单值会静默丢厂）；
//   SupplyWarehouseCodes＝组内 p.SupplyWarehouseCode 去重（替代 MIN 取一个的假值；空数组＝该来源无仓）。
// ⚠形状＝**#temp 两阶段**（11-07 #tc 计划退化教训同族）：真库实测（PV 999692、top-200 键页、跑两遍一致）——
//   CTE 单段 9 消费（f 被展开重扫四次）＝**10.6s**；旧 5 消费 CTE＝2.15s；
//   `INSERT #k SELECT DISTINCT`（一次扫）＋从 #k 做四个轻聚合＝**1.10s**（聚合部分仅 25ms）。
//   同批次单命令执行（CREATE/INSERT/SELECT/DROP 一批），池化连接下会话安全（键名同 #tc 纪律：不跨调用）。
var detailSql = @"
SET NOCOUNT ON;
-- 12-11 函三 Q1＋函六 Q1：#k 追加 RID/OT（四计数原料，与单来源下钻同一 distinct 式）与
--   SF/ST（跨厂边源/目标厂——LEFT JOIN 边表同逐笔 TraceFromJoins 的键路）；聚合仍全部从 #k 轻扫。
CREATE TABLE #k(K nvarchar(400) NOT NULL, MC nvarchar(100) NULL, CS nvarchar(50) NULL, DF nvarchar(50) NULL, WH nvarchar(50) NULL,
                RID bigint NOT NULL, OT nvarchar(50) NULL, SF nvarchar(50) NULL, ST nvarchar(50) NULL);
INSERT #k
SELECT DISTINCT " + TraceSourceKeyExpr + @", p.MaterialCode, ISNULL(p.CommitmentStatus, N'UNKNOWN'), ISNULL(p.DemandFactoryCode, N''), ISNULL(p.SupplyWarehouseCode, N''),
       p.RootOrderId, p.OrderType, r.FromFactoryCode, r.ToFactoryCode
FROM PeggingSupplyAllocation p
LEFT JOIN APS_BOM_CROSS_FACTORY_EDGE_RAW r ON r.Id = p.CrossFactoryEdgeId
WHERE p.PlanVersionId = @PlanVersionId
  AND ((@HasDocs = 1 AND p.SupplyDocumentNo IN @Docs) OR (@HasMats = 1 AND p.MaterialCode IN @Mats));
SELECT mc.K AS SupplySourceKey, mc.Codes, cc.Sts, fc.Fs, wc.Ws,
       ct.DCnt, ct.SCnt, ct.PCnt, dg.Dirs
FROM (SELECT K, STRING_AGG(MC, N',') AS Codes FROM (SELECT DISTINCT K, MC FROM #k) a GROUP BY K) mc
LEFT JOIN (SELECT K, STRING_AGG(CS, N',') AS Sts FROM (SELECT DISTINCT K, CS FROM #k) b GROUP BY K) cc ON cc.K = mc.K
LEFT JOIN (SELECT K, STRING_AGG(DF, N',') AS Fs FROM (SELECT DISTINCT K, DF FROM #k WHERE DF <> N'') c GROUP BY K) fc ON fc.K = mc.K
LEFT JOIN (SELECT K, STRING_AGG(WH, N',') AS Ws FROM (SELECT DISTINCT K, WH FROM #k WHERE WH <> N'') d GROUP BY K) wc ON wc.K = mc.K
LEFT JOIN (SELECT K, COUNT(DISTINCT RID) AS DCnt,
                  COUNT(DISTINCT CASE WHEN OT = N'SALES_ORDER' THEN RID END) AS SCnt,
                  COUNT(DISTINCT CASE WHEN OT = N'PRODUCTION_INSTRUCTION' THEN RID END) AS PCnt
           FROM #k GROUP BY K) ct ON ct.K = mc.K
LEFT JOIN (SELECT K, STRING_AGG(PAIR, N',') AS Dirs FROM (SELECT DISTINCT K, (SF + N'>' + ST) AS PAIR FROM #k WHERE SF IS NOT NULL AND ST IS NOT NULL) e GROUP BY K) dg ON dg.K = mc.K;
DROP TABLE #k;";
                var detailRows = (await _connectionManager.QueryAsync<SupplySetRow>(detailSql,
                    new
                    {
                        PlanVersionId = planVersionId,
                        HasDocs = docKeys.Count > 0,
                        Docs = docKeys,
                        HasMats = matKeys.Count > 0,
                        Mats = matKeys
                    }, CommandType.Text, DatabaseId.APS, commandTimeout: 30)).ToList();
                var setByKey = detailRows.ToDictionary(r => r.SupplySourceKey ?? string.Empty, r => r);
                foreach (var g in groups)
                {
                    if (setByKey.TryGetValue(g.SupplySourceKey ?? string.Empty, out var set))
                    {
                        if (!string.IsNullOrEmpty(set.Codes))
                            g.MaterialCodes.AddRange(set.Codes.Split(',', StringSplitOptions.RemoveEmptyEntries));
                        if (!string.IsNullOrEmpty(set.Sts))
                            g.CommitmentStatuses.AddRange(set.Sts.Split(',', StringSplitOptions.RemoveEmptyEntries));
                        // R1：需求厂数组（去重升序；SQL 已滤空串，此处再防御一次）
                        if (!string.IsNullOrEmpty(set.Fs))
                            g.DemandFactoryCodes.AddRange(set.Fs.Split(',', StringSplitOptions.RemoveEmptyEntries)
                                .Select(x => x.Trim()).Where(x => x.Length > 0).Distinct()
                                .OrderBy(x => x, StringComparer.Ordinal));
                        // R2-①：仓码数组（去重升序）；单值键改为**仅唯一仓时给值**（多仓=null，不再 MIN 冒充）
                        if (!string.IsNullOrEmpty(set.Ws))
                        {
                            g.SupplyWarehouseCodes.AddRange(set.Ws.Split(',', StringSplitOptions.RemoveEmptyEntries)
                                .Select(x => x.Trim()).Where(x => x.Length > 0).Distinct()
                                .OrderBy(x => x, StringComparer.Ordinal));
                            g.SupplyWarehouseCode = g.SupplyWarehouseCodes.Count == 1 ? g.SupplyWarehouseCodes[0] : null;
                        }
                        // 函三 Q1（12-11）：列表四计数出值（与单来源下钻同一 distinct 式——同键必同数）；
                        //   MaterialCount 亦以 distinct MC 真数覆盖（R5-b 期间列表曾 null，前端短路判据即此）。
                        g.DemandCount = set.DCnt ?? 0;
                        g.SalesOrderCount = set.SCnt ?? 0;
                        g.PiOrderCount = set.PCnt ?? 0;
                        if (g.MaterialCodes.Count > 0)
                            g.MaterialCount = g.MaterialCodes.Count;
                        // 函六 Q1（12-11）：跨厂方向数组（"SF>ST" 去重对；无跨厂边=空数组——键恒在）
                        if (!string.IsNullOrEmpty(set.Dirs))
                            foreach (var pair in set.Dirs.Split(',', StringSplitOptions.RemoveEmptyEntries))
                            {
                                var ab = pair.Split('>');
                                if (ab.Length == 2 && !string.IsNullOrWhiteSpace(ab[0]) && !string.IsNullOrWhiteSpace(ab[1]))
                                    g.CrossFactoryDirections.Add(new PeggingCrossDirectionDto
                                    {
                                        SourceFactoryCode = ab[0].Trim(),
                                        TargetFactoryCode = ab[1].Trim()
                                    });
                            }
                        g.CrossFactoryDirections = g.CrossFactoryDirections
                            .DistinctBy(x => x.SourceFactoryCode + '>' + x.TargetFactoryCode)
                            .OrderBy(x => x.SourceFactoryCode, StringComparer.Ordinal)
                            .ThenBy(x => x.TargetFactoryCode, StringComparer.Ordinal).ToList();
                    }
                }
            }
        }

        await FillWarehouseNamesForGroupsAsync(groups, ct);

        // 12-14 Owner 批准：DOC 型 WIP 组回填 APS 计划完成时点（组=单 PI；MAT 型组不回填=未提供）。
        {
            var wipPis = groups
                .Where(g => g.EarliestAvailableTime is null
                            && string.Equals(g.SupplyType, "WIP", StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrWhiteSpace(g.SupplyDocumentNo)
                            && (g.SupplySourceKey ?? string.Empty).StartsWith("DOC:", StringComparison.Ordinal))
                .Select(g => g.SupplyDocumentNo!)
                .Distinct(StringComparer.Ordinal).ToList();
            if (wipPis.Count > 0)
            {
                var planByPi = await WipPlanAvailabilityResolver.ResolveAsync(_connectionManager, planVersionId, wipPis, ct);
                foreach (var g in groups)
                    if (g.EarliestAvailableTime is null && !string.IsNullOrWhiteSpace(g.SupplyDocumentNo)
                        && (g.SupplySourceKey ?? string.Empty).StartsWith("DOC:", StringComparison.Ordinal)
                        && planByPi.TryGetValue(g.SupplyDocumentNo, out var pe))
                    {
                        g.EarliestAvailableTime = pe;
                        g.AvailableTimeSource = WipPlanAvailabilityResolver.SourcePlan;
                    }
            }
        }

        return new PeggingSupplyGroupResultDto
        {
            PlanVersionId = planVersionId,
            Total = totalSources > 0 ? totalSources : await CountSuppliesAsync(planVersionId, materialCode, supplyType,
                commitmentStatus, orderNo, supplyDocumentNo, rootOrderId, demandFactoryCodes, supplyFactoryCodes,
                supplyDocumentTypes, supplyWarehouseCodes, supplySourceKey, rootOrderIds, ct, allowedFactories),
            Items = groups
        };
    }

    /// <summary>P07-R13：来源总数（与 <see cref="QuerySuppliesAsync"/> 同一 WHERE 与同一来源身份表达式）。</summary>
    public async Task<int> CountSuppliesAsync(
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
        IReadOnlySet<string>? allowedFactories = null)
    {
        if (allowedFactories is { Count: 0 })
            return 0;
        var hasFactories = allowedFactories is { Count: > 0 };
        var hasDemandFactories = demandFactoryCodes is { Count: > 0 };
        var hasSupplyFactories = supplyFactoryCodes is { Count: > 0 };
        var hasDocTypes = supplyDocumentTypes is { Count: > 0 };
        var hasWarehouses = supplyWarehouseCodes is { Count: > 0 };
        var hasRootOrders = rootOrderIds is { Count: > 0 };
        var src = ParseSourceKey(supplySourceKey);

        var sql = @"SELECT COUNT(*) FROM (
    SELECT " + TraceSourceKeyExpr + @" AS K
    FROM PeggingSupplyAllocation p" + TraceWhereCore + TraceScopePredicate + @"
    GROUP BY " + TraceSourceKeyExpr + @"
) g";

        return await _connectionManager.QueryFirstOrDefaultAsync<int>(sql,
            new
            {
                PlanVersionId = planVersionId,
                MaterialCode = materialCode,
                SupplyType = supplyType,
                CommitmentStatus = commitmentStatus,
                OrderNo = orderNo,
                SupplyDocumentNo = supplyDocumentNo,
                RootOrderId = rootOrderId,
            HasRootOrders = hasRootOrders, RootOrderIds = rootOrderIds,
                HasDemandFactories = hasDemandFactories,
                DemandFactoryCodes = demandFactoryCodes,
                HasSupplyFactories = hasSupplyFactories,
                SupplyFactoryCodes = supplyFactoryCodes,
                HasDocTypes = hasDocTypes,
                SupplyDocumentTypes = supplyDocumentTypes,
                HasWarehouses = hasWarehouses,
                SupplyWarehouseCodes = supplyWarehouseCodes,
                SrcMode = src.Mode, SrcType = src.Type, SrcFactory = src.Factory,
            SrcMaterial = src.Material, SrcDocument = src.Document,
                HasFactories = hasFactories,
                AllowedFactories = allowedFactories
            }, CommandType.Text, DatabaseId.APS, commandTimeout: 60);
    }

    /// <summary>P07-R13：把来源键分解成下钻谓词参数——`MAT:类型|厂|物料` ⇒ Mode=1（要求无单据号）；
    /// `DOC:类型|厂|单号` ⇒ Mode=2；无法识别 ⇒ Mode=0（不筛）。厂段允许为空串。</summary>
    private static (int Mode, string? Type, string? Factory, string? Material, string? Document) ParseSourceKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return (0, null, null, null, null);
        var k = key.Trim();
        var mode = k.StartsWith("MAT:", StringComparison.Ordinal) ? 1
                 : k.StartsWith("DOC:", StringComparison.Ordinal) ? 2 : 0;
        if (mode == 0) return (0, null, null, null, null);
        var rest = k[4..];
        var p1 = rest.IndexOf('|');
        if (p1 < 0) return (0, null, null, null, null);
        var p2 = rest.IndexOf('|', p1 + 1);
        if (p2 < 0) return (0, null, null, null, null);
        var type = rest[..p1];
        var factory = rest[(p1 + 1)..p2];
        var tail = rest[(p2 + 1)..];
        return mode == 1
            ? (1, type, factory, tail, null)
            : (2, type, factory, null, tail);
    }

    /// <summary>P07-R21-③（12-01 v1.4）：**需求级读面**——一行＝一个「根订单 × 物料」需求。
    /// `demandQty=MAX`（同需求在多笔分配上重复，不可求和）、`gapQty=MAX(DemandQty)−SUM(AllocatedQty)`（组级）。
    /// **零承接的需求不在本读面**（PSA 只有已分配行）——需求全域需 0 号裁 Demand 实体（见回执）。
    /// 「口径完整」＝本端点按全 PV 同条件聚合、非窗口截断（`coverageComplete=true`）。</summary>
    public async Task<PeggingDemandLedgerResultDto> QueryDemandsAsync(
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
        IReadOnlySet<string>? allowedFactories = null)
    {
        if (allowedFactories is { Count: 0 })
            return new PeggingDemandLedgerResultDto { PlanVersionId = planVersionId };
        var hasFactories = allowedFactories is { Count: > 0 };
        var hasDemandFactories = demandFactoryCodes is { Count: > 0 };
        var hasSupplyFactories = supplyFactoryCodes is { Count: > 0 };
        var hasDocTypes = supplyDocumentTypes is { Count: > 0 };
        var hasWarehouses = supplyWarehouseCodes is { Count: > 0 };
        var hasRootOrders = rootOrderIds is { Count: > 0 };
        var src = ParseSourceKey(supplySourceKey);

        var sql = @"
SELECT g.* FROM (
SELECT p.RootOrderId AS RootOrderId, MIN(o.OrderNo) AS RootOrderNo, MIN(p.OrderType) AS OrderType,
       p.MaterialCode AS MaterialCode, MIN(m.MaterialName) AS MaterialName, MIN(m.UOM) AS Uom,
       MIN(o.MTS_InstructionNo) AS RootInstructionNo,
       MIN(o.CustomerDueDate) AS DemandDueDate, MIN(o.PromisedDate) AS PromisedDate,
       MIN(p.DemandFactoryCode) AS DemandFactoryCode,
       MAX(p.DemandQty) AS DemandQty, SUM(p.AllocatedQty) AS AllocatedQtySum,
       MAX(p.DemandQty) - SUM(p.AllocatedQty) AS GapQty, COUNT(*) AS AllocationCount,
       COUNT(*) OVER () AS TotalDemands
FROM PeggingSupplyAllocation p
LEFT JOIN [Order] o ON o.Id = p.RootOrderId AND o.PlanVersionId = p.PlanVersionId
LEFT JOIN Material m ON m.Id = p.MaterialId" + TraceWhereCore + TraceScopePredicate + @"
GROUP BY p.RootOrderId, p.MaterialCode
) g
ORDER BY g.GapQty DESC, g.RootOrderId, g.MaterialCode
OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY";

        var rows = (await _connectionManager.QueryAsync<DemandLedgerRow>(sql, new
        {
            PlanVersionId = planVersionId, MaterialCode = materialCode, SupplyType = supplyType,
            CommitmentStatus = commitmentStatus, OrderNo = orderNo, SupplyDocumentNo = supplyDocumentNo,
            RootOrderId = rootOrderId,
            HasRootOrders = hasRootOrders, RootOrderIds = rootOrderIds,
            HasDemandFactories = hasDemandFactories, DemandFactoryCodes = demandFactoryCodes,
            HasSupplyFactories = hasSupplyFactories, SupplyFactoryCodes = supplyFactoryCodes,
            HasDocTypes = hasDocTypes, SupplyDocumentTypes = supplyDocumentTypes,
            HasWarehouses = hasWarehouses, SupplyWarehouseCodes = supplyWarehouseCodes,
            SrcMode = src.Mode, SrcType = src.Type, SrcFactory = src.Factory,
            SrcMaterial = src.Material, SrcDocument = src.Document,
            HasFactories = hasFactories, AllowedFactories = allowedFactories,
            Skip = skip, Take = take
        }, CommandType.Text, DatabaseId.APS, commandTimeout: 60)).ToList();

        var items = rows.Select(r => new PeggingDemandLedgerDto
        {
            RootOrderId = r.RootOrderId, RootOrderNo = r.RootOrderNo, OrderType = r.OrderType,
            MaterialCode = r.MaterialCode, MaterialName = r.MaterialName, Uom = r.Uom,
            RootInstructionNo = r.RootInstructionNo,
            DemandDueDate = r.DemandDueDate, PromisedDate = r.PromisedDate,
            DemandFactoryCode = r.DemandFactoryCode,
            DemandQty = r.DemandQty, AllocatedQtySum = r.AllocatedQtySum, GapQty = r.GapQty,
            AllocationCount = r.AllocationCount
        }).ToList();

        await FillDemandNeedByAsync(items, planVersionId, ct);   // 12-11 函二 Q1：A34 NeedBy 页内批投影（失败=键省略，不阻断）

        return new PeggingDemandLedgerResultDto
        {
            PlanVersionId = planVersionId,
            Total = rows.Count > 0 ? rows[0].TotalDemands : 0,
            Items = items
        };
    }

    /// <summary>12-14（Owner 批准）：WIP 行可用时间回填——`SupplyType=WIP` 且源列空且有单据号(=PI) 的行，
    /// 经 <see cref="WipPlanAvailabilityResolver"/> 取本版排产链尾计划完成时点，
    /// 命中⇒`knownAvailableTime=计划值`＋`availableTimeSource='PLAN'`；未排产/无链⇒维持 null=未提供
    /// （**禁拿 ETA/客户交期回退顶替**）。覆盖现批约 50.6%（另一半=APS 从未排产的纯 ERP 在制事实单）。</summary>
    private async Task FillWipPlanAvailableAsync(List<PeggingTraceDto> rows, int planVersionId, CancellationToken ct)
    {
        var pis = rows.Where(r => r.KnownAvailableTime is null
                        && string.Equals(r.SupplyType, "WIP", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(r.SupplyDocumentNo))
                    .Select(r => r.SupplyDocumentNo!).Distinct(StringComparer.Ordinal).ToList();
        if (pis.Count == 0) return;
        var planByPi = await WipPlanAvailabilityResolver.ResolveAsync(_connectionManager, planVersionId, pis, ct);
        if (planByPi.Count == 0) return;
        foreach (var r in rows)
            if (r.KnownAvailableTime is null
                && string.Equals(r.SupplyType, "WIP", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(r.SupplyDocumentNo)
                && planByPi.TryGetValue(r.SupplyDocumentNo, out var pe))
            {
                r.KnownAvailableTime = pe;
                r.AvailableTimeSource = WipPlanAvailabilityResolver.SourcePlan;
            }
    }

    /// <summary>12-11 函二 Q1：需求行需用日批投影——权威源 A34 `BindingRefs[].NeedBy` 节点最早值，
    /// 节点键 <c>ORDER_{RootOrderId}_{MaterialCode}_{需求厂Id}</c>（12-04 联合裁决甲口径；按行需求厂取，不跨厂混取——
    /// 需求厂码经 Factory 字典换 Id，同 P02 lateById/P08 FillLateStates 一族）。
    /// 无计时行（RAW 原料层等）⇒ NeedBy=null；A34 解析失败静默降级（未提供≠无需求）。</summary>
    private async Task FillDemandNeedByAsync(List<PeggingDemandLedgerDto> rows, int planVersionId, CancellationToken ct)
    {
        if (rows.Count == 0) return;
        try
        {
            var fac = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var f in await _connectionManager.QueryPooledAsync<TraceFactoryCodeRow>(
                "SELECT Code, Id FROM Factory", new { }, CommandType.Text, DatabaseId.APS, commandTimeout: 10))
                if (!string.IsNullOrWhiteSpace(f.Code)) fac[f.Code!] = f.Id;

            var keyByRow = new Dictionary<PeggingDemandLedgerDto, string>(rows.Count);
            foreach (var r in rows)
            {
                if (r.RootOrderId is null || r.MaterialCode is null || r.DemandFactoryCode is null
                    || !fac.TryGetValue(r.DemandFactoryCode, out var fid)) continue;
                keyByRow[r] = $"ORDER_{r.RootOrderId}_{r.MaterialCode}_{fid}";
            }
            if (keyByRow.Count == 0) return;

            var keys = keyByRow.Values.Distinct(StringComparer.Ordinal).ToList();
            var a34 = (await _connectionManager.QueryPooledAsync<A34NeedByRow>(
                @"SELECT DemandKey, EvidenceJson FROM APS_DemandStageTimingResult
                  WHERE PlanVersionId = @Pv AND DemandKey IN @Keys",
                new { Pv = planVersionId, Keys = keys }, CommandType.Text, DatabaseId.APS, commandTimeout: 15)).ToList();

            var needByByKey = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            foreach (var row in a34)
            {
                if (row.DemandKey is null) continue;
                var (refs, invalid) = A34BindingRefMapper.ParseEvidence(row.EvidenceJson);
                if (invalid || refs.Count == 0) continue;
                DateTime? min = null;
                foreach (var b in refs)
                    if (DateTime.TryParse(b.NeedBy, null, System.Globalization.DateTimeStyles.RoundtripKind, out var nb))
                        if (min is null || nb < min) min = nb;
                if (min is not null) needByByKey[row.DemandKey] = min.Value;
            }
            foreach (var r in rows)
                if (keyByRow.TryGetValue(r, out var k) && needByByKey.TryGetValue(k, out var nbv))
                    r.NeedBy = nbv;
        }
        catch (Exception)
        {
            // 降级=NeedBy 全 null（未提供）——不拿客户交期/ETA 顶替，不阻断列表
        }
    }

    /// <summary>P07-R18（12-01）：**物料候选**（编码＋品名＋单位；模糊、limit≤200）——供 P07 F1 可输入下拉。
    /// 实测 Material 表 LIKE 全扫约 1.0s（优于治理端点 5.35s）；只读、不落任何值。</summary>
    public async Task<List<MaterialLookupItemDto>> QueryMaterialsAsync(
        string? search = null, int limit = 50, CancellationToken ct = default)
    {
        var take = Math.Clamp(limit <= 0 ? 50 : limit, 1, 200);
        var sql = @"
SELECT TOP (@Take) MaterialCode AS Code, MaterialName AS Name, UOM AS Uom
FROM Material
WHERE (@Search IS NULL OR MaterialCode LIKE '%' + @Search + '%' OR MaterialName LIKE '%' + @Search + '%')
ORDER BY MaterialCode";
        var rows = await _connectionManager.QueryAsync<MaterialLookupItemDto>(
            sql, new { Take = take, Search = string.IsNullOrWhiteSpace(search) ? null : search!.Trim() },
            CommandType.Text, DatabaseId.APS, commandTimeout: 30);
        return rows.ToList();
    }

    /// <summary>仓名解析（批次）：只取本批出现的 distinct 码；字典＝`ext_MES_ProcessCode_View`（268 行，
    /// 与治理端 `GET /api/governance-query/warehouses` 同源）。列全空时零查询返回。</summary>
    private async Task<Dictionary<string, string>> ResolveWarehouseNamesAsync(IEnumerable<string?> codes, CancellationToken ct)
    {
        var list = codes.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c!.Trim()).Distinct().ToList();
        if (list.Count == 0) return new Dictionary<string, string>();
        var rows = (await _connectionManager.QueryAsync<CodeNamePair>(
            @"SELECT processcode AS Code, MIN(processname) AS Name
              FROM ext_MES_ProcessCode_View
              WHERE processcode IN @Codes
              GROUP BY processcode",
            new { Codes = list }, CommandType.Text, DatabaseId.APS, commandTimeout: 15)).ToList();
        return rows.Where(r => !string.IsNullOrEmpty(r.Code))
                   .ToDictionary(r => r.Code!, r => r.Name ?? string.Empty);
    }

    private async Task FillWarehouseNamesAsync(List<PeggingTraceDto> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return;
        var names = await ResolveWarehouseNamesAsync(rows.Select(r => r.SupplyWarehouseCode), ct);
        if (names.Count == 0) return;
        foreach (var r in rows)
            if (!string.IsNullOrEmpty(r.SupplyWarehouseCode) && names.TryGetValue(r.SupplyWarehouseCode!, out var n))
                r.SupplyWarehouseName = n;
    }

    private async Task FillWarehouseNamesForGroupsAsync(List<PeggingSupplyGroupDto> groups, CancellationToken ct)
    {
        if (groups.Count == 0) return;
        // R2-①（12-04）：按**数组全量**解析仓名（与治理端同一字典 ext_MES_ProcessCode_View.processname）；
        // 单值键的仓名只在"唯一仓且字典命中"时给值——多仓时单值本身=null，名也留 null（不挑一个冒充）。
        var names = await ResolveWarehouseNamesAsync(
            groups.SelectMany(g => g.SupplyWarehouseCodes), ct);
        if (names.Count == 0) return;
        foreach (var g in groups)
        {
            foreach (var code in g.SupplyWarehouseCodes)
                if (names.TryGetValue(code, out var n) && !string.IsNullOrEmpty(n))
                    g.SupplyWarehouseNames.Add(n);
            if (g.SupplyWarehouseCodes.Count == 1
                && names.TryGetValue(g.SupplyWarehouseCodes[0], out var single)
                && !string.IsNullOrEmpty(single))
                g.SupplyWarehouseName = single;
        }
    }

    private sealed class CodeNamePair
    {
        public string? Code { get; set; }
        public string? Name { get; set; }
    }

    /// <summary>归组行（含窗函数 total 与单物料品名）。</summary>
    private sealed class SupplyGroupRow
    {
        public string? SupplySourceKey { get; set; }
        public string? SupplyType { get; set; }
        public string? SupplyFactoryCode { get; set; }
        public string? SupplyDocumentNo { get; set; }
        public string? SupplyWarehouseCode { get; set; }
        public int MaterialCount { get; set; }
        public string? SingleMaterialName { get; set; }
        public string? SingleUom { get; set; }
        public int AllocationCount { get; set; }
        public decimal AllocatedQtySum { get; set; }
        public int DemandCount { get; set; }
        public int SalesOrderCount { get; set; }
        public int PiOrderCount { get; set; }
        public DateTime? EarliestAvailableTime { get; set; }
        public bool HasCrossFactoryEdge { get; set; }
        public int TotalSources { get; set; }
    }

    private sealed class DemandLedgerRow
    {
        public long? RootOrderId { get; set; }
        public string? RootOrderNo { get; set; }
        public string? OrderType { get; set; }
        public string? MaterialCode { get; set; }
        public string? MaterialName { get; set; }
        public string? Uom { get; set; }
        public string? RootInstructionNo { get; set; }
        public DateTime? DemandDueDate { get; set; }
        public DateTime? PromisedDate { get; set; }
        public string? DemandFactoryCode { get; set; }
        public decimal DemandQty { get; set; }
        public decimal AllocatedQtySum { get; set; }
        public decimal GapQty { get; set; }
        public int AllocationCount { get; set; }
        public int TotalDemands { get; set; }
    }

    /// <summary>来源键 `MAT:类型|厂|物料` / `DOC:类型|厂|单号` 的第三段（物料码）。厂可能为空 ⇒ 不能用 Split 跳过。</summary>
    private static string? MaterialFromSourceKey(string? key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        var first = key.IndexOf('|');
        if (first < 0) return null;
        var second = key.IndexOf('|', first + 1);
        if (second < 0) return null;
        var mat = key[(second + 1)..];
        return string.IsNullOrEmpty(mat) ? null : mat;
    }

    /// <summary>R13 第二段的行（来源键 → 物料码集合 / 承诺性集合；12-04 起＋需求厂集合 / 仓码集合）。</summary>
    private sealed class SupplySetRow
    {
        public string? SupplySourceKey { get; set; }
        public string? Codes { get; set; }
        public string? Sts { get; set; }
        public string? Fs { get; set; }
        public string? Ws { get; set; }
        // 12-11 函三 Q1／函六 Q1
        public int? DCnt { get; set; }
        public int? SCnt { get; set; }
        public int? PCnt { get; set; }
        public string? Dirs { get; set; }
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

        var results = (await _connectionManager.QueryAsync<PeggingTraceDto>(
            sql, parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 30)).ToList();

        await FillWarehouseNamesAsync(results, ct);
        await FillWipPlanAvailableAsync(results, planVersionId, ct);   // 12-14：WIP 行计划完成时点回填（同列表口径）
        return results;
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
