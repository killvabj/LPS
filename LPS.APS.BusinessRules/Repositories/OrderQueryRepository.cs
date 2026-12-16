using LPS.APS.BusinessRules.Services;
using LPS.APS.Core.Dto;
using LPS.APS.Engine.Data;
using System.Data;

namespace LPS.APS.BusinessRules.Repositories;

/// <summary>
/// 订单查询Repository实现
/// 直接读取[Order]、PeggingSupplyAllocation、Task表
/// </summary>
public class OrderQueryRepository : IOrderQueryRepository
{
    private readonly DatabaseConnectionManager _connectionManager;

    /// <summary>冻结 07:4937 权威 15 码白名单（PrimaryReasonCode 只透出白名单内的码；白名单外=null）</summary>
    private const string DeliveryReasonWhitelist = @"'RESOURCE_CAPACITY_WAIT','MATERIAL_SHORTAGE','PRECEDENCE_WAIT','FROZEN_ZONE_LOCK','ROUTING_FALLBACK','STAGE_LEADTIME_FALLBACK','BOM_DEGRADE','CROSS_ORG_HANDOFF','PRIORITY_LOWER_THAN_OTHERS','DUE_DATE_RISK','LOGISTICS_DELAY','PRIORITY_INHERITANCE','CROSS_DOMAIN_VERSION_MISMATCH_RISK','MANUAL_COMPLETED_SHORT','EQUIPMENT_BREAKDOWN_RISK'";

    public OrderQueryRepository(DatabaseConnectionManager connectionManager)
    {
        _connectionManager = connectionManager ?? throw new ArgumentNullException(nameof(connectionManager));
    }

    // ── 11-12（4号位《订单需求计划页改版》R2/R3/R4）：FROM/WHERE/risk 判定 **类级单源** ──
    // 列表、COUNT、summary、facets 四处必须逐字同一谓词文本（total/列表/KPI 分叉在源头堵死；
    // 同「FROM+WHERE 逐字一致」10-19 纪律的跨方法延伸）。
    /// <summary>P03 H2（11-23 4号位件）：订单树上游闭包 CTE——边查询与关键词检索**同一文本单源**；
    /// 种子=本订单 Task ∪ 份额行；前沿=COALESCE(Parent,Child)（11-17 两版弯路教训内嵌注释）。</summary>
    private const string TreeClosureCte = @"
;WITH seed AS (
    SELECT t.Id AS TaskId FROM Task t WHERE t.PlanVersionId = @Pv AND t.OrderId = @Or
    UNION
    SELECT s.TaskId FROM AllocationTaskShare s WHERE s.PlanVersionId = @Pv AND s.RootOrderId = @Or
),
closure AS (
    SELECT CAST(NULL AS bigint) AS ParentTaskId, sd.TaskId AS ChildTaskId, 0 AS Depth,
           CONVERT(varchar(max), CONCAT(',', sd.TaskId, ',')) AS Path
    FROM seed sd
    UNION ALL
    -- 前沿=本行距种子最远的端点：种子行（Parent 为 NULL）前沿在 Child；其后行前沿在 Parent。
    -- （两版弯路 11-17 预跑抓出：①续走 Child＝原地只出 1 跳；②只认 Parent＝种子行断扩。COALESCE 才对。）
    SELECT p.UpstreamTaskId, COALESCE(c.ParentTaskId, c.ChildTaskId), c.Depth + 1,
           CONVERT(varchar(max), CONCAT(c.Path, p.UpstreamTaskId, ','))
    FROM closure c
    JOIN Pegging p ON p.PlanVersionId = @Pv
       AND p.DownstreamTaskId = COALESCE(c.ParentTaskId, c.ChildTaskId)
    WHERE c.Depth < 10
      AND c.Path NOT LIKE CONCAT('%,', p.UpstreamTaskId, ',%')
)
";

    // ── 仓库类型分类（Owner 11-29 指令；替代 FG/WIP 的物料大分类显示口径）──
    // 链路（12-15 Owner 更正字段·认账）：Order.OrderNo → 本地 ERP_Order_Staging.**FactoryCode** 判仓库类型——
    //   ERP 订单的工厂码即工艺码形态（980202=CN_出口部品→BP、980201=CN_出口制品→ZP、510498=M 工号库…），
    //   实测 999725：BP 出口部品库 20,563 单（CN13,303/BJ3,687/TJ3,573）此前恒空＝我方 11-29 方案二拿
    //   SourceWarehouseProcessCode（发货仓，另一义）当判据的字段错配，**不是数据没有**。
    //   ⚠ 全文/LIKE 匹配这两个码空间会撞号（工厂码=BP 仓码同形），按列取，勿按报文文本搜。
    //   原链路（11-29 终稿·Owner 定方案二）：Order.OrderNo → 本地 ERP_Order_Staging.SourceWarehouseProcessCode（订单级仓码）
    //   → 268 行小字典 ext_MES_ProcessCode_View（ProcessCode→ERPProperty/WarehouseRole）。
    // ⚠原 Master 链（ext_ERP_Master_View 264 万行跨服务器同义词、MasterID 无 seek）已弃用：进类级 FromJoin 后列表 62ms→47s（r14512 回归实证）。
    // 映射（12-15 Owner 新规替代 11-29"其余按 WarehouseRole"）：ERPProperty 四类 AC→中间库／M→M库／
    //   ZP→出口制品库／BP→出口部品库；**字典有行但不在四集 ⇒ 一律归「其他」**（不再露出 现场库/原材料库
    //   等角色名，KPI 生产指示块与行内列/筛选同步收窄为 四类+其他）；
    //   **无仓码/字典无此行 ⇒ null=未提供**（键省略，"其他"不含"未知"——缺数据≠第五类）。
    // 消费四处同一常量：行投影 selectCols / 筛选 WherePart / KPI 分区 / facets base（禁抄第二份）。
    private const string WarehouseCategoryExpr = @"CASE WHEN wpc.ProcessCode IS NOT NULL THEN
             CASE wpc.ERPProperty WHEN N'AC' THEN N'中间库' WHEN N'M' THEN N'M库'
                  WHEN N'ZP' THEN N'出口制品库' WHEN N'BP' THEN N'出口部品库'
                  ELSE N'其他' END
        END";

    // ── 12-16 片段化（深翻页/risk 超时纠偏的地基）：JOIN 与 WHERE 拆片段，FromJoin/WherePart=全片段拼接
    //   （summary/facets/KPI 消费方语义逐字不变）；列表 id 段与计数按需拼接——未用到的 JOIN 不进查询。──
    private const string JoinFactory = "\nLEFT JOIN Factory f ON f.Id = o.FactoryId";
    private const string JoinProductFamily = "\nLEFT JOIN ProductFamily pf ON pf.Id = o.ProductFamilyId";
    // A6（11-21 4号位件）：标准 Material 分类直投（Id 唯一 1:1 无扇出）；KPI 已按同列分区（r14318）。
    private const string JoinMaterial = "\nLEFT JOIN Material m ON m.Id = o.MaterialId";
    // 仓库类型链（12-15 Owner 更正：**判据字段=Staging.FactoryCode**，工厂码即工艺码；SourceWarehouseProcessCode
    // 是发货仓另一义、不再作分类）。⚠原 Master 视图链（264 万行跨服务器同义词）已弃用（r14512 回归实证）。
    private const string JoinWarehouse = @"
LEFT JOIN ERP_Order_Staging s ON s.OrderNo = o.OrderNo
LEFT JOIN ext_MES_ProcessCode_View wpc ON wpc.ProcessCode = s.FactoryCode";

    private const string FromJoin = "\nFROM [Order] o" + JoinFactory + JoinProductFamily + JoinMaterial + JoinWarehouse;

    // 仅涉 o 列的基础谓词（任何路径都带）
    private const string WhereBaseO = @"
WHERE o.PlanVersionId = @PlanVersionId
    AND (@OrderNo IS NULL OR o.OrderNo LIKE '%' + @OrderNo + '%')
    AND (@MaterialCode IS NULL OR o.MaterialCode LIKE '%' + @MaterialCode + '%')
    AND (@CustomerName IS NULL OR o.CustomerName LIKE '%' + @CustomerName + '%')
    AND (@DomainKey IS NULL OR o.DomainKey = @DomainKey)
    AND (@DelayStatus IS NULL OR o.DelayStatus = @DelayStatus)
    AND (@Status IS NULL OR o.Status = @Status)
    AND (@ProductionInstructionNo IS NULL OR o.MTS_InstructionNo LIKE '%' + @ProductionInstructionNo + '%')
    AND (@DueDateFrom IS NULL OR o.CustomerDueDate >= @DueDateFrom)
    AND (@DueDateTo IS NULL OR o.CustomerDueDate <= @DueDateTo)
    AND (@HasDomains = 0 OR o.DomainKey IN @AllowedDomains)
    -- A5（11-21 4号位件）：统计卡回筛两参——与 KPI 分区行字面值同源；缺省=不过滤（全部消费方同文本）
    AND (@OrderType IS NULL OR o.OrderType = @OrderType)
    -- OR3 丙（11-24 3号位 裁）：按执行部门筛选（EXISTS 不扇出；可见性不收窄，仅查询条件）
    AND (@HasExecDepts = 0 OR EXISTS (SELECT 1 FROM [Task] _t
        JOIN ProductionDepartment _pd ON _pd.Id = _t.ProductionDepartmentId
        WHERE _t.PlanVersionId = o.PlanVersionId AND _t.OrderId = o.Id AND _pd.DeptCode IN @ExecDeptCodes))";

    private const string WhereFactory = @"
    AND (@FactoryCode IS NULL OR f.Code = @FactoryCode)
    AND (@HasFactories = 0 OR f.Code IN @AllowedFactories)";
    private const string WhereProductFamily = "\n    AND (@ProductFamilyCode IS NULL OR pf.Code = @ProductFamilyCode)";
    private const string WhereMaterial = "\n    AND (@MaterialType IS NULL OR m.MaterialType = @MaterialType)";
    // Owner 11-29 筛选·12-15 新规：值域=四类中文库名或「其他」（表达式常量单源，两侧同式）
    private const string WhereWarehouse = "\n    AND (@WarehouseCategory IS NULL OR " + WarehouseCategoryExpr + @" = @WarehouseCategory)";

    private const string WherePart = WhereBaseO + WhereFactory + WhereProductFamily + WhereMaterial + WhereWarehouse;

    /// <summary>12-16 列表按需拼接：返回（额外 JOIN 段，额外 WHERE 段）——片段与全量 WherePart 同一常量，
    /// 语义零分叉；未触发的筛选不引 JOIN（默认路径=零 JOIN 纯 [Order]，深翻页从 27.7s 落回秒内）。</summary>
    private static (string Join, string Where) BuildListFilterTail(
        string? factoryCode, bool hasFactories, string? productFamilyCode, string? materialType, string? warehouseCategory)
    {
        var j = new System.Text.StringBuilder();
        var w = new System.Text.StringBuilder();
        if (hasFactories || !string.IsNullOrWhiteSpace(factoryCode)) { j.Append(JoinFactory); w.Append(WhereFactory); }
        if (!string.IsNullOrWhiteSpace(productFamilyCode)) { j.Append(JoinProductFamily); w.Append(WhereProductFamily); }
        if (!string.IsNullOrWhiteSpace(materialType)) { j.Append(JoinMaterial); w.Append(WhereMaterial); }
        if (!string.IsNullOrWhiteSpace(warehouseCategory)) { j.Append(JoinWarehouse); w.Append(WhereWarehouse); }
        return (j.ToString(), w.ToString());
    }

    /// <summary>
    /// 计划派生交付判定（冻结 01 §64 / 07 §八.2）——与列表富化 C# 式逐语等价：
    /// 无 Task 行 / MAX(PlannedEndTime) NULL / 无交期 ⇒ 'UNSCHEDULED'（**仅筛选域值**：响应里 riskLevel
    /// 缺键省略纪律不变、永不回显该词）；日期口径与 DelayedOnDate/summary 三桶同族。
    /// 仅当语句引用 #tc(tc.OrderId/tc.MaxEnd) 时使用；#tc 与 summary 同型两段式（11-07 计划退化教训）。
    /// </summary>
    private const string RiskCaseExpr = @"CASE WHEN tc.OrderId IS NULL OR tc.MaxEnd IS NULL OR o.CustomerDueDate IS NULL
             THEN 'UNSCHEDULED'
             WHEN CAST(tc.MaxEnd AS date) > o.CustomerDueDate THEN 'DELAYED'
             ELSE 'ON_TRACK' END";

    /// <summary>两段式 #tc 前置文本**类级单源**（11-17 B2 收编：原列表/summary/facets 三处散本，
    /// 逐字同式属"同一口径"要件，第四处新用法（delivery-kpi）禁止再抄——11-07 计划退化教训的文本面）。</summary>
    private const string TcPreamble = @"SET NOCOUNT ON;
CREATE TABLE #tc(OrderId bigint PRIMARY KEY, MaxEnd datetime2(7));
INSERT #tc SELECT OrderId, MAX(PlannedEndTime) FROM [Task] WHERE PlanVersionId = @PlanVersionId GROUP BY OrderId;";

    public async Task<PageResult<OrderListItemDto>> QueryOrdersAsync(
        int planVersionId,
        string? orderNo = null,
        string? materialCode = null,
        string? customerName = null,
        string? factoryCode = null,
        string? domainKey = null,
        string? delayStatus = null,
        string? status = null,
        string? productionInstructionNo = null,
        string? productFamilyCode = null,
        string? orderType = null,
        string? materialType = null,
        IReadOnlyList<string>? execDepartmentCodes = null,
        string? warehouseCategory = null,
        DateTime? dueDateFrom = null,
        DateTime? dueDateTo = null,
        string? riskLevel = null,
        string? sortBy = null,
        string? sortDir = null,
        int skip = 0,
        int take = 50,
        CancellationToken ct = default,
        IReadOnlySet<string>? allowedFactories = null,
        IReadOnlySet<string>? allowedDomains = null)
    {
        // Dapper 列表参数只能出现在 IN 内；@X IS NULL(标量) 会随 @X 一起扩成 (@p1,@p2) → "(@p1,@p2) IS NULL" 非法 SQL 4145。
        // 用 Has 标志替代标量判空；空集 fail-closed 返空，避免空集传入 IN ()。
        if (allowedFactories is { Count: 0 } || allowedDomains is { Count: 0 })
            return new PageResult<OrderListItemDto> { Items = Array.Empty<OrderListItemDto>(), Total = 0, Page = 1, PageSize = take };
        var hasFactories = allowedFactories is { Count: > 0 };
        var hasDomains = allowedDomains is { Count: > 0 };

        // FROM / WHERE 单源常量见类级（11-12 R3：列表/COUNT/summary/facets 同一文本）。

        // 冻结 01:1908 第 2 项：预计完成时间 / 延期时长 / 主要原因（后端算，前端不得自算）。
        // 延期判定走 Q1 日期口径。
        // ⚠️ PrimaryReasonCode 必须过 07:4937 冻结 15 码白名单（4号位 10-19 U2：v2 前200行 78/79 为非冻结码
        // ——BATCH_POLICY_MISSING/中文Phase/MISSING_PRODUCTION_DEPARTMENT_CONTEXT，源头=1号位 ExplanationFactDraft
        //   产出+2号位透传落库，07:4935 门禁"不作正式原因验收"）。库内历史行保留不动（10-12 裁决各侧维持姿态），
        // 但**不得经本端点透出给用户**：白名单外的码按"无可用原因"（null）处理，不造假也不代 0号位 洗白。
        // 10-31 性能改造（4号位 R2-b）：三字段改为「分页后再批量富化」。
        // 原实现把两个 OUTER APPLY 挂在带 ORDER BY+OFFSET/FETCH 的 SELECT 上，
        // 实测优化器退化为逐行 0.25s（200 行 50s，前端 30s 超时）。APPLY 单独执行是 0ms，
        // 只有与 ORDER BY/OFFSET 同句才退化 ⇒ 拆两段：先取本页 200 行（无富化），再按 OrderId 批量聚合。
        // 语义逐字保留：MAX(PlannedEndTime)；原因码=15 码白名单内 ImpactHours 最大者（并列处理与原 TOP 1 相同，
        // 均为无序并列，未新增 tiebreaker——4号位 R4 要求语义变化须回执，本处无变化）。
        // 15 码白名单见类级常量 DeliveryReasonWhitelist（以下富化查询引用）。

        const string selectCols = @"
SELECT
    o.Id,
    o.PlanVersionId,
    o.OrderCanonicalId,
    o.OrderNo,
    o.OrderType,
    o.MaterialCode,
    o.MaterialId,
    o.CustomerName,
    o.CustomerSegment,
    f.Code AS FactoryCode,
    o.FactoryId,
    pf.Code AS ProductFamilyCode,
    o.DomainKey,
    o.Quantity,
    o.UOM,
    o.CustomerDueDate,
    -- 12-15 Owner 拆列：原纳期=客户最初要求交期(冻结07:2835，MTS时=DueDate；999725填充100%)
    o.OriginalDueDate,
    o.PromisedDate,
    o.Priority,
    o.Status,
    o.DelayStatus,
    o.DemandMaturityStatus,
    o.MTS_InstructionNo,
    o.BOMNO,
    m.MaterialType,
    m.MaterialName,
    -- 12-15 Owner 更正：仓码列与分类同键=Staging.FactoryCode（发货仓码退出读面展示，
    -- 若业务仍要看发货仓，另加键上报，勿混回本列）。r15057 后由 4号位 500 案纠注释符
    --（// 系 C# 注释落进 SQL 逐字串=语法炸，教训：入串注释一律 --）。
    s.FactoryCode AS WarehouseCode,
    wpc.ERPProperty,
    wpc.WarehouseRole,
    " + WarehouseCategoryExpr + " AS WarehouseCategory";

        // 12-16 R2 快路径（4号位件）：RiskCaseExpr 现口径**永不产出 AT_RISK**（三值判定式无该分支，
        //   OR3 定案；AT_RISK 依赖的 OrderScheduleSummary 空表在案）——筛选该值恒 0 命中，直接短路返回，
        //   不再让宽表跑 30s 只为得到空集。若 0/3 将来裁 AT_RISK 产出，本短路随之撤（单点位）。
        if (string.Equals(riskLevel?.Trim(), "AT_RISK", StringComparison.OrdinalIgnoreCase))
            return new PageResult<OrderListItemDto> { Items = Array.Empty<OrderListItemDto>(), Total = 0, Page = take > 0 ? (skip / take) + 1 : 1, PageSize = take };

        // R1（11-12 4号位件）：sortBy 白名单——**缺省排序逐字保留全链清扫原式**；每个自定义排序尾挂 o.Id 保分页确定性。
        // dir 仅二值（service 已校验；仓储防御性二值化，杜绝注入）。非法 sortBy 抛 ArgumentException→400（不静默忽略，R2 教训）。
        var dir = string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase) ? "DESC" : "ASC";
        var orderBy = (sortBy ?? "") switch
        {
            ""           => "ORDER BY o.Priority DESC, o.CustomerDueDate, o.Id",   // 现排序原样（4号位 10-19 §二；全链清扫 8 处之一）
            "dueDate"    => $"ORDER BY o.CustomerDueDate {dir}, o.Priority DESC, o.Id",
            "priority"   => $"ORDER BY o.Priority {dir}, o.CustomerDueDate ASC, o.Id",
            "orderNo"    => $"ORDER BY o.OrderNo {dir}, o.Id",
            "quantity"   => $"ORDER BY o.Quantity {dir}, o.Id",
            "riskLevel"  => $"ORDER BY CASE {RiskCaseExpr} WHEN 'DELAYED' THEN 0 WHEN 'ON_TRACK' THEN 1 ELSE 2 END {dir}, o.Id",
            _            => throw new ArgumentException($"非法 sortBy：{sortBy}（允许：dueDate/priority/orderNo/riskLevel/quantity 或缺省）")
        };

        // R2：riskLevel 筛选/排序 ⇒ 引用 #tc（11-07：Task 聚合先落临时表再关联）。
        var needsRisk = !string.IsNullOrEmpty(riskLevel)
                        || string.Equals(sortBy, "riskLevel", StringComparison.OrdinalIgnoreCase);
        var tcJoin = needsRisk ? "\nLEFT JOIN #tc tc ON tc.OrderId = o.Id" : "";
        var riskPred = needsRisk && !string.IsNullOrEmpty(riskLevel)
            ? $"\n    AND ({RiskCaseExpr}) = @RiskLevel"
            : "";
        var tcPreamble = TcPreamble;   // 11-17 类级单源收编（原文本逐字入 TcPreamble，行为零变化）

        // ⚠12-16 深翻页纠偏（4号位 两案同源：OFFSET≥2.8万 实测 31.3s 贴 30s 超时线；risk 无窗 40s+）：
        //   ①**同批两段式**（10-31 订单列表 50s→1s 同族）：第一段窄（SELECT o.Id）过滤+排序+OFFSET 落 #page，
        //   第二段按 ≤200 个 Id 取宽列（PK seek，无 OFFSET）；
        //   ②**按需 JOIN**（BuildListFilterTail）：未触发的筛选不进查询——默认路径 id 段＝纯 [Order]。
        //   计数与 id 段同 scope（同一片段拼接），全链 WherePart 语义逐字等价。
        var (ftJoin, ftWhere) = BuildListFilterTail(factoryCode, hasFactories, productFamilyCode, materialType, warehouseCategory);
        var scopeFrom = "\nFROM [Order] o" + ftJoin + tcJoin;
        var scopeWhere = WhereBaseO + ftWhere + riskPred;
        var idPage = (needsRisk ? tcPreamble : "SET NOCOUNT ON;")
            + "\nSELECT o.Id INTO #page" + scopeFrom + scopeWhere
            + $"\n{orderBy}\nOFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY;";
        // 数据段：宽列按 #page 回捞；orderBy 若引用 tc（sortBy=riskLevel）需带 tcJoin；
        //   注意数据段用全量 FromJoin（selectCols 依赖 f/pf/m/s/wpc 投影），但已被 Id IN #page 限到 ≤200 行——seek 成本可忽略。
        var dataSql = idPage + "\n" + selectCols + FromJoin + tcJoin
            + "\nWHERE o.Id IN (SELECT Id FROM #page)"
            + $"\n{orderBy}"
            + (needsRisk ? "\nDROP TABLE #page;\nDROP TABLE #tc;" : "\nDROP TABLE #page;");
        var countSql = (needsRisk ? tcPreamble : "SET NOCOUNT ON;")
            + "SELECT COUNT(*)" + scopeFrom + scopeWhere
            + (needsRisk ? "\nDROP TABLE #tc;" : "");

        var parameters = new
        {
            PlanVersionId = planVersionId,
            OrderType = orderType,
            MaterialType = materialType,
            HasExecDepts = execDepartmentCodes is { Count: > 0 },
            ExecDeptCodes = execDepartmentCodes,
            WarehouseCategory = string.IsNullOrWhiteSpace(warehouseCategory) ? null : warehouseCategory.Trim(),
            OrderNo = orderNo,
            MaterialCode = materialCode,
            CustomerName = customerName,
            FactoryCode = factoryCode,
            DomainKey = domainKey,
            DelayStatus = delayStatus,
            Status = status,
            ProductionInstructionNo = productionInstructionNo,
            ProductFamilyCode = productFamilyCode,
            DueDateFrom = dueDateFrom,
            DueDateTo = dueDateTo,
            RiskLevel = string.IsNullOrWhiteSpace(riskLevel) ? null : riskLevel,
            HasFactories = hasFactories,
            HasDomains = hasDomains,
            AllowedFactories = allowedFactories,
            AllowedDomains = allowedDomains,
            Skip = skip,
            Take = take
        };

        // 12-03（2号位 Engine 只读池化入口，P02 试点）：纯读语句走池化连接，不再占进程级单连接信号量。
        // Heavy 入口＝额外过本库重查询闸门（默认 8 槽）；SQL/参数/超时逐字不变。
        var results = await _connectionManager.QueryPooledHeavyAsync<OrderListItemDto>(
            dataSql, parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 30);

        var total = await _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<int>(
            countSql, parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 30);

        var items = results.ToList();

        // 10-31 R2-b 两段式富化：先取本页（无 APPLY），再按 OrderId 批量聚合。
        // 原「APPLY 挂 ORDER BY+OFFSET」实测逐行 0.25s（200 行 50s → 前端 30s 超时）；
        // 拆后实测：Task 聚合 ~0.3s、原因码 ~0.01s（20 万单量级版本）。
        if (items.Count > 0)
        {
            var ids = string.Join(",", items.Select(i => i.Id));

            var plannedRows = await _connectionManager.QueryPooledHeavyAsync<OrderPlannedCompletionRow>(
                @"SELECT t.OrderId, MAX(t.PlannedEndTime) AS PlannedCompletion
                    FROM [Task] t
                    WHERE t.PlanVersionId = @PlanVersionId
                      AND t.OrderId IN (SELECT CAST(value AS bigint) FROM STRING_SPLIT(@Ids, ','))
                    GROUP BY t.OrderId
                    OPTION (RECOMPILE)",
                new { PlanVersionId = planVersionId, Ids = ids },
                CommandType.Text, DatabaseId.APS, commandTimeout: 30);

            // 与原 TOP 1 ORDER BY ImpactHours DESC 同语义（并列均为无序，未新增 tiebreaker）
            var reasonRows = await _connectionManager.QueryPooledHeavyAsync<OrderReasonRow>(
                $@"SELECT x.OrderId, x.ReasonCode
                     FROM (SELECT f.OrderId, f.ReasonCode,
                                  ROW_NUMBER() OVER (PARTITION BY f.OrderId ORDER BY f.ImpactHours DESC) AS rn
                             FROM ScheduleExplanationFact f
                            WHERE f.PlanVersionId = @PlanVersionId
                              AND f.OrderId IN (SELECT CAST(value AS bigint) FROM STRING_SPLIT(@Ids, ','))
                              AND f.ReasonCode IN ({DeliveryReasonWhitelist})) x
                    WHERE x.rn = 1",
                new { PlanVersionId = planVersionId, Ids = ids },
                CommandType.Text, DatabaseId.APS, commandTimeout: 30);

            var plannedById = plannedRows.ToDictionary(r => r.OrderId, r => r.PlannedCompletion);
            var reasonById = reasonRows.ToDictionary(r => r.OrderId, r => r.ReasonCode);

            // OR3 丙：行级执行部门集合富化——两段式（当前页订单 Id 批次查，禁逐行子查询）。
            var deptRows = await _connectionManager.QueryPooledHeavyAsync<OrderExecDeptRow>(
                @"SELECT t.OrderId, pd.DeptCode
                    FROM [Task] t
                    JOIN ProductionDepartment pd ON pd.Id = t.ProductionDepartmentId
                    WHERE t.PlanVersionId = @PlanVersionId
                      AND t.OrderId IN (SELECT CAST(value AS bigint) FROM STRING_SPLIT(@Ids, ','))
                      AND pd.DeptCode IS NOT NULL
                    GROUP BY t.OrderId, pd.DeptCode
                    OPTION (RECOMPILE)",
                new { PlanVersionId = planVersionId, Ids = ids },
                CommandType.Text, DatabaseId.APS, commandTimeout: 30);
            var deptById = deptRows.GroupBy(r => r.OrderId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.DeptCode!).OrderBy(x => x, StringComparer.Ordinal).ToList());

            // ── P02 R1（11-29 4号位件）：行级摘要三组——页级批量（IN @Ids），**非 N+1**；0/未提供两态按 R3 纪律。
            // 供给侧（PSA 按根订单聚合）：缺口=DemandQty>AllocatedQty 行数与缺口量；晚到/未承诺无源（ETA 全空、CommitmentStatus 全 NULL，
            //   需用日无源——D05-03/11-23 无源登记在案），**不出键**（=未提供），不以他值顶替）。
            // 阶段侧：stageCount=物料生效 RoutingStage 的阶段集去重数（无路由行⇒null=未提供，含 550/3,513 料实证）；
            //   scheduledStageCount=已排 Task 阶段去重；unscheduledStageCount=路由集与已排集差集（无路由⇒null）。
            var psaBatchPresent = await _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<int>(
                "SELECT CASE WHEN EXISTS (SELECT 1 FROM PeggingSupplyAllocation WHERE PlanVersionId = @PlanVersionId) THEN 1 ELSE 0 END",
                new { PlanVersionId = planVersionId }, CommandType.Text, DatabaseId.APS, commandTimeout: 30) == 1;
            var gapById = psaBatchPresent
                ? (await _connectionManager.QueryPooledHeavyAsync<OrderSupplyGapRow>(
                    @"SELECT RootOrderId AS OrderId,
                             SUM(CASE WHEN DemandQty > AllocatedQty THEN 1 ELSE 0 END) AS GapCount,
                             SUM(CASE WHEN DemandQty > AllocatedQty THEN DemandQty - AllocatedQty ELSE 0 END) AS GapQty
                      FROM PeggingSupplyAllocation
                      WHERE PlanVersionId = @PlanVersionId
                        AND RootOrderId IN (SELECT CAST(value AS bigint) FROM STRING_SPLIT(@Ids, ','))
                      GROUP BY RootOrderId
                      OPTION (RECOMPILE)",
                    new { PlanVersionId = planVersionId, Ids = ids },
                    CommandType.Text, DatabaseId.APS, commandTimeout: 30))
                  .ToDictionary(r => r.OrderId)
                : null;

            // P02 R1（12-07 4号位件）：**晚到三态**——甲口径：承接行 ETA × 需求节点需用日
            //   （A34 `BindingRefs[].NeedBy` 按节点键 ORDER_{RootOrderId}_{物料}_{厂Id} 取最早值；12-04 联合裁决节点键，
            //   2号位 12-05 r14755 投影起新批有值）。ETA=到位源值、**不用 KnownAvailableTime**（后者含 Offset 重算，语义另立，
            //   0号位 若改判对照列，只换本谓词、键不变）。
            //   分母（12-11 函一 Q2 裁甲，替换 12-07"两侧皆缺不入分母"旧口径）：**待定=未被判定的全部承接行**
            //   （含两侧皆缺——纯库存单不再"晚到0/待定0"伪装全部准时；O20613066 案：16 行全缺⇒待定=16）。
            //   认账：旧分母规则让 12-07 合同自己的"只显晚到0=错误渲染"守卫在库存支被绕过——合同缺陷，非实现缺陷。
            //   真库预跑（PV 999725）：2 单 0.19~0.23s；200 单页 **0.21~0.25s**、late=0、undet=44——judged≈0 系
            //   账本边界（A34 无 RAW 层行，12-07《首读回记录》§三.1 交集 0.23%），**非本谓词缺陷**；前端须 late+undet 并读。
            var lateById = psaBatchPresent
                ? (await _connectionManager.QueryPooledHeavyAsync<OrderLateRow>(
                    @"SELECT p.RootOrderId AS OrderId,
                             SUM(CASE WHEN p.ETA IS NOT NULL THEN 1 ELSE 0 END) AS EtaN,
                             -- 12-16 Owner 裁（P17073969 案，替代 12-15「待3号位背书」挂账）：
                             --   库存(INVENTORY)承接行=在库即用、无到货概念，**划出待定分母**、单列计数（StockN）；
                             --   晚/准判定只在非库存行上做（防异常 ETA 双计）；晚+准+库存+待定=行数恒等。
                             SUM(CASE WHEN p.SupplyType = N'INVENTORY' THEN 1 ELSE 0 END) AS StockN,
                             SUM(CASE WHEN p.SupplyType <> N'INVENTORY' AND p.ETA IS NOT NULL AND a.NeedBy IS NOT NULL AND p.ETA > a.NeedBy THEN 1 ELSE 0 END) AS LateN,
                             -- 12-11 裁甲：待定=全部承接行−库存−判晚−判准（单侧缺/两侧皆缺计入；恒等式）
                             COUNT(*)
                               - SUM(CASE WHEN p.SupplyType = N'INVENTORY' THEN 1 ELSE 0 END)
                               - SUM(CASE WHEN p.SupplyType <> N'INVENTORY' AND p.ETA IS NOT NULL AND a.NeedBy IS NOT NULL AND p.ETA > a.NeedBy THEN 1 ELSE 0 END)
                               - SUM(CASE WHEN p.SupplyType <> N'INVENTORY' AND p.ETA IS NOT NULL AND a.NeedBy IS NOT NULL AND p.ETA <= a.NeedBy THEN 1 ELSE 0 END) AS UndetN
                      FROM PeggingSupplyAllocation p
                      LEFT JOIN Factory f ON f.Code = p.DemandFactoryCode
                      OUTER APPLY (
                          SELECT MIN(TRY_CAST(JSON_VALUE(j.value, N'$.NeedBy') AS datetime2)) AS NeedBy
                          FROM APS_DemandStageTimingResult t
                          CROSS APPLY OPENJSON(t.EvidenceJson, N'$.BindingRefs') j
                          WHERE t.PlanVersionId = p.PlanVersionId AND t.OrderId = p.RootOrderId
                            AND t.DemandKey = CONCAT(N'ORDER_', p.RootOrderId, N'_', p.MaterialCode, N'_', f.Id)
                      ) a
                      WHERE p.PlanVersionId = @PlanVersionId
                        AND p.RootOrderId IN (SELECT CAST(value AS bigint) FROM STRING_SPLIT(@Ids, ','))
                      GROUP BY p.RootOrderId
                      OPTION (RECOMPILE)",
                    new { PlanVersionId = planVersionId, Ids = ids },
                    CommandType.Text, DatabaseId.APS, commandTimeout: 30))
                  .ToDictionary(r => r.OrderId)
                : null;

            // ── 12-14 P02「排产问题概要」（Owner 批准乙案）：查询段抽私有件（列表/详情共用，口径单源）──
            var issueMaps = await QueryScheduleIssueMapsAsync(planVersionId, ids, ct);

            var schedStageRows = await _connectionManager.QueryPooledHeavyAsync<OrderStagePairRow>(
                @"SELECT t.OrderId, t.StageCode
                    FROM [Task] t
                    WHERE t.PlanVersionId = @PlanVersionId
                      AND t.OrderId IN (SELECT CAST(value AS bigint) FROM STRING_SPLIT(@Ids, ','))
                      AND t.StageCode IS NOT NULL
                    GROUP BY t.OrderId, t.StageCode
                    OPTION (RECOMPILE)",
                new { PlanVersionId = planVersionId, Ids = ids },
                CommandType.Text, DatabaseId.APS, commandTimeout: 30);
            var schedStagesById = schedStageRows.GroupBy(r => r.OrderId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.StageCode!).ToHashSet(StringComparer.Ordinal));

            var routeStageRows = await _connectionManager.QueryPooledHeavyAsync<OrderStagePairRow>(
                @"SELECT o.Id AS OrderId, rs.StageCode
                    FROM [Order] o
                    JOIN RoutingStage rs ON rs.MaterialId = o.MaterialId AND rs.IsActive = 1
                    WHERE o.PlanVersionId = @PlanVersionId
                      AND o.Id IN (SELECT CAST(value AS bigint) FROM STRING_SPLIT(@Ids, ','))
                      AND rs.StageCode IS NOT NULL
                    GROUP BY o.Id, rs.StageCode
                    OPTION (RECOMPILE)",
                new { PlanVersionId = planVersionId, Ids = ids },
                CommandType.Text, DatabaseId.APS, commandTimeout: 30);
            var routeStagesById = routeStageRows.GroupBy(r => r.OrderId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.StageCode!).ToHashSet(StringComparer.Ordinal));

            // 12-16 Owner 令：「工艺阶段/未排概要」列回中文阶段名数组——字典 ext_MES_StageDict（31 行，
            //   与 P05 任务清单 stageName 同一字典/同一解析姿势）；字典未命中回显原码（不空不猜）。
            var stageCodes = schedStageRows.Select(r => r.StageCode)
                .Concat(routeStageRows.Select(r => r.StageCode))
                .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!)
                .Distinct(StringComparer.Ordinal).ToList();
            var stageNameByCode = new Dictionary<string, string>(StringComparer.Ordinal);
            if (stageCodes.Count > 0)
            {
                foreach (var sr in await _connectionManager.QueryPooledHeavyAsync<StageNameRow>(
                    @"SELECT StageCode, StageName FROM ext_MES_StageDict WHERE StageCode IN @Codes",
                    new { Codes = stageCodes }, CommandType.Text, DatabaseId.APS, commandTimeout: 10))
                    if (!string.IsNullOrWhiteSpace(sr.StageCode))
                        stageNameByCode[sr.StageCode!] = string.IsNullOrWhiteSpace(sr.StageName) ? sr.StageCode! : sr.StageName!;
            }
            string StageNameOf(string code) => stageNameByCode.TryGetValue(code, out var nm) ? nm : code;

            foreach (var item in items)
            {
                plannedById.TryGetValue(item.Id, out var completion);
                item.PlannedCompletionTime = completion;
                item.PrimaryReasonCode = reasonById.TryGetValue(item.Id, out var code) ? code : null;
                item.DelayHours = CalcDelayHours(completion, item.CustomerDueDate);
                // 冻结 01 §64 计划派生延期判定（riskLevel，11-02 口径函 Q1）：无 Task 或无交期 ⇒ 缺键=不可判定（≠未延迟）；
                // 日期口径与 delayHours 同判据家族（Q1/DelayedOnDate 族）。AT_RISK 无源不出（OrderScheduleSummary 空表）。
                // OR3：执行部门集合（无 Task=空列表——事实为空，不是未提供）。
                item.ExecDepartmentCodes = deptById.TryGetValue(item.Id, out var deptCodes) ? deptCodes : new List<string>();
                // P02 R1 摘要三组（R3 两态：事实为零⇒0；无该类数据⇒省略键=未提供）。
                // 12-11 函一 Q1 裁甲：**订单级**统一门控——lateById 按承接行 GROUP BY ⇒ 含键⇔该订单有承接行；
                //   零承接行订单**缺口/晚到两行一并省略键**（旧实现用页级 psaBatchPresent 门控，把"本单无承接记录"
                //   误记为"缺口 0"——与 12-07 合同「无承接行⇒两键都不出」相违，同格口径打架根因，认账修）。
                LPS.APS.BusinessRules.Repositories.OrderQueryRepository.OrderLateRow? lateRow = null;
                lateById?.TryGetValue(item.Id, out lateRow);
                bool hasPsaRows = lateRow is not null;
                LPS.APS.BusinessRules.Repositories.OrderQueryRepository.OrderSupplyGapRow? gapRow = null;
                gapById?.TryGetValue(item.Id, out gapRow);
                item.SupplyGapCount = hasPsaRows ? (gapRow?.GapCount ?? 0) : (int?)null;
                item.SupplyGapQty = hasPsaRows ? (gapRow?.GapQty ?? 0m) : (decimal?)null;
                // 晚到（12-07 R1 甲口径＋12-11 Q2 甲分母）：有承接行才出键；
                //   待定=未被判定行（含两侧皆缺）⇒ 纯库存单显「晚到 0（判不出 16）」而非伪装全部准时。
                item.SupplyLateCount = lateRow?.LateN;
                item.SupplyLateUndeterminedCount = lateRow?.UndetN;
                // 12-16 Owner 裁：库存承接行=在库即用（不计迟到、不计待定），单列供显示「N 笔在库即用」
                item.SupplyStockOnHandCount = lateRow?.StockN;
                // 12-14 P02 排产问题概要（乙案）：赋值段抽私有件（列表/详情共用）。
                ApplyScheduleIssue(item, issueMaps);
                schedStagesById.TryGetValue(item.Id, out var schedSet);
                routeStagesById.TryGetValue(item.Id, out var routeSet);
                item.StageCount = routeSet?.Count;
                // 12-16 Owner 令（P17073969「共1道｜已排2未排0」案）：**恒等式对齐**——
                //   已排数只数**路由内**的任务阶段（旧口径数 Task 全集，路由外跨厂任务混入致 已排>总）；
                //   路由外阶段单列 outRouteStageNames 呈现（不丢信息、不撑爆恒等）；
                //   共 = 已排 + 未排 恒成立；无路由行⇒已排/未排/名称数组全 null=未提供。
                var schedIn = routeSet is null ? null : (schedSet ?? new HashSet<string>(StringComparer.Ordinal))
                    .Where(routeSet.Contains).ToHashSet(StringComparer.Ordinal);
                item.ScheduledStageCount = schedIn?.Count;
                item.UnscheduledStageCount = routeSet is null ? null : routeSet.Count(s => !(schedSet?.Contains(s) ?? false));
                item.ScheduledStageNames = schedIn is null
                    ? null
                    : schedIn.OrderBy(s => s, StringComparer.Ordinal).Select(StageNameOf).ToList();
                item.UnscheduledStageNames = routeSet is null
                    ? null
                    : routeSet.Where(s => !(schedSet?.Contains(s) ?? false))
                        .OrderBy(s => s, StringComparer.Ordinal).Select(StageNameOf).ToList();
                item.OutRouteStageNames = schedSet is null || schedSet.Count == 0
                    ? new List<string>()
                    : schedSet.Where(s => routeSet is null || !routeSet.Contains(s))
                        .OrderBy(s => s, StringComparer.Ordinal).Select(StageNameOf).ToList();
                item.RiskLevel = completion is null || item.CustomerDueDate == default
                    ? null
                    : completion.Value.Date > item.CustomerDueDate.Date ? "DELAYED" : "ON_TRACK";
            }
        }

        return new PageResult<OrderListItemDto>
        {
            Items = items,
            Total = total,
            Page = take > 0 ? (skip / take) + 1 : 1,
            PageSize = take
        };
    }

    public async Task<OrderDetailDto?> GetOrderDetailAsync(
        int planVersionId,
        long orderId,
        CancellationToken ct = default)
    {
        // 1. 查询订单基本信息
        var orderSql = @"
SELECT
    o.Id,
    o.PlanVersionId,
    o.OrderCanonicalId,
    o.OrderNo,
    o.OrderType,
    o.MaterialCode,
    o.MaterialId,
    o.CustomerName,
    o.CustomerSegment,
    f.Code AS FactoryCode,
    o.FactoryId,
    pf.Code AS ProductFamilyCode,
    o.DomainKey,
    o.Quantity,
    o.UOM,
    o.CustomerDueDate,
    -- 12-15 Owner 拆列：原纳期=客户最初要求交期(冻结07:2835，MTS时=DueDate；999725填充100%)
    o.OriginalDueDate,
    o.PromisedDate,
    o.Priority,
    o.Status,
    o.DelayStatus,
    o.DemandMaturityStatus,
    o.MTS_InstructionNo,
    o.BOMNO
FROM [Order] o
LEFT JOIN Factory f ON f.Id = o.FactoryId
LEFT JOIN ProductFamily pf ON pf.Id = o.ProductFamilyId
WHERE o.PlanVersionId = @PlanVersionId AND o.Id = @OrderId";

        var orderParams = new { PlanVersionId = planVersionId, OrderId = orderId };
        var order = (await _connectionManager.QueryAsync<OrderListItemDto>(
            orderSql, orderParams, CommandType.Text, DatabaseId.APS, commandTimeout: 10))
            .FirstOrDefault();

        if (order == null) return null;

        // 12-15 Q1（4号位件，Owner 裁①补齐）：详情端点 order 投影补排产问题五键——与列表**同一查询件
        //   同一赋值件**（QueryScheduleIssueMapsAsync/ApplyScheduleIssue，口径零分叉；单键走同参数化形状）。
        {
            var issueMaps = await QueryScheduleIssueMapsAsync(planVersionId, orderId.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
            ApplyScheduleIssue(order, issueMaps);
        }

        // 2. 查询Pegging承接
        var peggingSql = @"
SELECT
    AllocationSequence,
    MaterialCode,
    AllocatedQty,
    SupplyType,
    SupplyFactoryCode,
    NULLIF(SupplyWarehouseCode, N'') AS SupplyWarehouseCode,
    ERPProperty,
    SupplyDocumentNo,
    SupplyDocumentType,
    ETA,
    KnownAvailableTime,
    CommitmentStatus,
    SupplyMode
FROM PeggingSupplyAllocation
WHERE PlanVersionId = @PlanVersionId
    AND (RootOrderId = @OrderId OR CurrentOrderId = @OrderId)
ORDER BY AllocationSequence";

        var peggingParams = new { PlanVersionId = planVersionId, OrderId = orderId };
        var pegging = (await _connectionManager.QueryAsync<OrderPeggingDto>(
            peggingSql, peggingParams, CommandType.Text, DatabaseId.APS, commandTimeout: 30))
            .ToList();

        // P07（12-01）：仓名批次解析——只取本单出现的 distinct 码（通常 0 个：PSA 该列现值全空），
        // 字典＝ext_MES_ProcessCode_View（268 行，与供给追溯/治理端同源）；码空或未命中=null，不推断。
        var whCodes = pegging.Where(x => !string.IsNullOrWhiteSpace(x.SupplyWarehouseCode))
                             .Select(x => x.SupplyWarehouseCode!.Trim()).Distinct().ToList();
        if (whCodes.Count > 0)
        {
            var whRows = (await _connectionManager.QueryAsync<WarehouseCodeNameRow>(
                @"SELECT processcode AS Code, MIN(processname) AS Name
                  FROM ext_MES_ProcessCode_View
                  WHERE processcode IN @Codes
                  GROUP BY processcode",
                new { Codes = whCodes }, CommandType.Text, DatabaseId.APS, commandTimeout: 15)).ToList();
            var whByName = whRows.Where(r => !string.IsNullOrEmpty(r.Code))
                                 .ToDictionary(r => r.Code!, r => r.Name ?? string.Empty);
            foreach (var row in pegging)
                if (!string.IsNullOrEmpty(row.SupplyWarehouseCode)
                    && whByName.TryGetValue(row.SupplyWarehouseCode!, out var wname))
                    row.SupplyWarehouseName = wname;
        }

        // 12-14（Owner 批准）：WIP 承接行可用时间回填 APS 计划完成时点（源标 PLAN；未排产⇒维持未提供，禁顶替）。
        {
            var wipPis = pegging.Where(x => x.KnownAvailableTime is null
                    && string.Equals(x.SupplyType, "WIP", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(x.SupplyDocumentNo))
                .Select(x => x.SupplyDocumentNo!).Distinct(StringComparer.Ordinal).ToList();
            if (wipPis.Count > 0)
            {
                var planByPi = await WipPlanAvailabilityResolver.ResolveAsync(_connectionManager, planVersionId, wipPis);
                foreach (var row in pegging)
                    if (row.KnownAvailableTime is null
                        && string.Equals(row.SupplyType, "WIP", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(row.SupplyDocumentNo)
                        && planByPi.TryGetValue(row.SupplyDocumentNo, out var pe))
                    {
                        row.KnownAvailableTime = pe;
                        row.AvailableTimeSource = WipPlanAvailabilityResolver.SourcePlan;
                    }
            }
        }

        // 3. 查询生产计划（FinalTask）
        // ⚠12-02（Owner 令）：行内补「大工艺 / 物料 / 工序名 / 执行批 / 人工槽」五组键。
        //   `[Task]` 无 ResourceCode/ResourceName 列 ⇒ 设备资源走 Resource 左连（原样）；
        //   人工槽行 ResourceId=NULL（S3c 拆回）+ ManualSlotId ⇒ 资源列须有可显示身份，否则页面只能空。
        var taskSql = @"
SELECT
    t.Id AS TaskId,
    t.TaskNo,
    t.OperationCode,
    t.OperationSeq,
    t.OperationName,
    t.StageCode,
    sd.StageName,
    m.MaterialCode,
    m.MaterialName,
    r.ResourceCode,
    r.ResourceName,
    t.ManualSlotId,
    ms.SlotCode AS ManualSlotName,
    CASE WHEN t.ResourceId IS NOT NULL THEN 'DEVICE'
         WHEN t.ManualSlotId IS NOT NULL THEN 'MANUAL_SLOT'
         ELSE 'NONE' END AS ResourceKind,
    t.StageExecutionBatchDraftKey AS StageExecutionBatchKey,
    t.StageExecutionBatchQty,
    t.Quantity,
    t.PlannedProcessQty,
    t.PlannedStartTime,
    t.PlannedEndTime,
    t.Duration,
    t.Status,
    t.IsCriticalPath,
    t.IsLocked,
    t.MTS_InstructionNo
FROM Task t
LEFT JOIN Resource r ON r.Id = t.ResourceId
LEFT JOIN Material m ON m.Id = t.MaterialId
LEFT JOIN ext_MES_StageDict sd ON sd.StageCode = t.StageCode
LEFT JOIN ManualCapacitySlot ms ON ms.ManualSlotId = t.ManualSlotId
WHERE t.PlanVersionId = @PlanVersionId AND t.OrderId = @OrderId
ORDER BY t.OperationSeq, t.PlannedStartTime, t.Id";

        var taskParams = new { PlanVersionId = planVersionId, OrderId = orderId };
        var tasks = (await _connectionManager.QueryAsync<OrderTaskDto>(
            taskSql, taskParams, CommandType.Text, DatabaseId.APS, commandTimeout: 30))
            .ToList();

        return new OrderDetailDto
        {
            Order = order,
            Pegging = pegging,
            Tasks = tasks
        };
    }

    /// <summary>
    /// summary（R3，11-12 4号位件）：接受与列表**同名同义**的全部筛选参数 + riskLevel，
    /// FROM/WHERE 用类级单源常量 ⇒ KPI 与列表 total 天然同口径。
    /// **全部参数为空时行为与旧版逐字一致**（谓词全部短路；999472/999464 两版桶数已预跑对照）。
    /// </summary>
    public async Task<OrderSummaryDto> GetSummaryAsync(
        int planVersionId,
        string? orderNo = null,
        string? materialCode = null,
        string? customerName = null,
        string? factoryCode = null,
        string? domainKey = null,
        string? delayStatus = null,
        string? status = null,
        string? productionInstructionNo = null,
        string? productFamilyCode = null,
        string? orderType = null,
        string? materialType = null,
        IReadOnlyList<string>? execDepartmentCodes = null,
        string? warehouseCategory = null,
        DateTime? dueDateFrom = null,
        DateTime? dueDateTo = null,
        string? riskLevel = null,
        IReadOnlySet<string>? allowedFactories = null,
        IReadOnlySet<string>? allowedDomains = null,
        CancellationToken ct = default)
    {
        // Dapper 列表参数只进 IN；空集 fail-closed 返空摘要。
        if (allowedFactories is { Count: 0 } || allowedDomains is { Count: 0 })
            return new OrderSummaryDto { PlanVersionId = planVersionId };
        var hasFactories = allowedFactories is { Count: > 0 };
        var hasDomains = allowedDomains is { Count: > 0 };

        // 口径史：2026-10-17 ①NULL≠按期 ②RiskCount 改从 OrderScheduleSummary 取（该表现空⇒恒 0，不造假）。
        // ⚠ 2026-11-02 口径函 Q2 定稿（4号位 发现同页打架，本函数为根因之一）：
        //   OnTime/Delayed **不再按 o.DelayStatus**——它是订单入库期 ERP 独立维度（07:2688），与本版本排产无关
        //   （dev 实证：999328 的 5,490 单 FIRST_DELAY 全无 Task；999333 计划超期单反而挂 ON_TIME）。
        //   冻结 01 §64：计划延期唯一判定 = 本版本 MAX(PlannedEndTime) 日期 vs CustomerDueDate。
        //   UnscheduledCount（原"无权威口径⇒0"撤销）：本版本无 Task 行即未排产——§64 判定自带该判据，
        //   与列表富化同一批数据，**未排产单列、不得混入"未延迟"**。RiskCount 维持从 OrderScheduleSummary（空表⇒0）。
        // 11-07 修复（4号位 缺陷函「数据范围过滤致订单摘要超时」）：
        //   原把 Task 聚合写成内联派生表；带范围过滤时**首次编译**改走嵌套循环，Task 聚合被逐组重扫
        //   （实测 7,953 次 / 445,131 逻辑读 / 12.4s 撞 10s 超时；无过滤与缓存复用均为百毫秒级）。
        //   ⇒ 改两段式临时表：Task 聚合先落 #tc（一次扫描、主键基数明确），再与订单范围过滤关联。
        //   两参数域（无过滤 / Factory+Domain 过滤）实测均 ~90–110ms，确定性不靠提示。
        //   ⚠ 与订单列表的 RECOMPILE 病**方向相反**：此处坏在「新编译本身」，加 RECOMPILE 反而必现 12.2s；
        //   全局 OPTION(HASH JOIN) 也不可用——riskCount 子查询下提示会导致「无法生成计划」500（11-07 实测）。
        var sql = TcPreamble + @"
SELECT
    @PlanVersionId AS PlanVersionId,   -- 回填入参（此前漏挑该列 → Dapper 填默认 0，4号位 10-14 R5 报）
    COUNT(*) AS TotalCount,
    SUM(CASE WHEN tc.OrderId IS NOT NULL AND o.CustomerDueDate IS NOT NULL
              AND CAST(tc.MaxEnd AS date) <= o.CustomerDueDate THEN 1 ELSE 0 END) AS OnTimeCount,
    SUM(CASE WHEN tc.OrderId IS NOT NULL AND o.CustomerDueDate IS NOT NULL
              AND CAST(tc.MaxEnd AS date) >  o.CustomerDueDate THEN 1 ELSE 0 END) AS DelayedCount,
    (SELECT COUNT(*)
       FROM OrderScheduleSummary s
       INNER JOIN [Order] o2 ON o2.Id = s.OrderId AND o2.PlanVersionId = s.PlanVersionId
       LEFT JOIN Factory f2 ON f2.Id = o2.FactoryId
      WHERE s.PlanVersionId = @PlanVersionId
        AND s.RiskLevel IN ('AT_RISK', 'DELAYED')
        AND (@HasFactories = 0 OR f2.Code IN @AllowedFactories)
        AND (@HasDomains = 0 OR o2.DomainKey IN @AllowedDomains)) AS RiskCount,
    SUM(CASE WHEN tc.OrderId IS NULL OR o.CustomerDueDate IS NULL THEN 1 ELSE 0 END) AS UnscheduledCount"
            // R3：FROM/WHERE 接类级单源（与列表逐字同谓词）+ 可选 riskLevel（同 RiskCaseExpr 单源）。
            + FromJoin + "\nLEFT JOIN #tc tc ON tc.OrderId = o.Id" + WherePart
            + (string.IsNullOrWhiteSpace(riskLevel) ? "" : $"\n    AND ({RiskCaseExpr}) = @RiskLevel")
            + @";
DROP TABLE #tc;";

        var parameters = new
        {
            PlanVersionId = planVersionId,
            OrderType = orderType,
            MaterialType = materialType,
            HasExecDepts = execDepartmentCodes is { Count: > 0 },
            ExecDeptCodes = execDepartmentCodes,
            WarehouseCategory = string.IsNullOrWhiteSpace(warehouseCategory) ? null : warehouseCategory.Trim(),
            OrderNo = orderNo,
            MaterialCode = materialCode,
            CustomerName = customerName,
            FactoryCode = factoryCode,
            DomainKey = domainKey,
            DelayStatus = delayStatus,
            Status = status,
            ProductionInstructionNo = productionInstructionNo,
            ProductFamilyCode = productFamilyCode,
            DueDateFrom = dueDateFrom,
            DueDateTo = dueDateTo,
            RiskLevel = string.IsNullOrWhiteSpace(riskLevel) ? null : riskLevel,
            HasFactories = hasFactories,
            HasDomains = hasDomains,
            AllowedFactories = allowedFactories,
            AllowedDomains = allowedDomains
        };

        var result = await _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<OrderSummaryDto>(
            sql, parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 10);

        return result ?? new OrderSummaryDto { PlanVersionId = planVersionId };
    }

    /// <summary>
    /// R4（11-12 4号位件）：订单口径可选值+命中条数。**与列表同一 FROM/WHERE/同一范围收窄**（类级单源），
    /// 六维一次 GROUPING SETS 扫描；riskLevel 维与三桶同式（RiskCaseExpr）。
    /// Val=NULL 组（如 DelayStatus 空值行）不回显（前端无从按值过滤），仅计不进下拉。
    /// 每维按条数降序截 200（超限维在回执中说明，当前 dev 最大客户数远小于）。
    /// </summary>
    public async Task<OrderFacetsDto> GetFacetsAsync(
        int planVersionId,
        string? orderNo = null,
        string? materialCode = null,
        string? customerName = null,
        string? factoryCode = null,
        string? domainKey = null,
        string? delayStatus = null,
        string? status = null,
        string? productionInstructionNo = null,
        string? productFamilyCode = null,
        string? orderType = null,
        string? materialType = null,
        IReadOnlyList<string>? execDepartmentCodes = null,
        string? warehouseCategory = null,
        DateTime? dueDateFrom = null,
        DateTime? dueDateTo = null,
        string? riskLevel = null,
        IReadOnlySet<string>? allowedFactories = null,
        IReadOnlySet<string>? allowedDomains = null,
        CancellationToken ct = default)
    {
        if (allowedFactories is { Count: 0 } || allowedDomains is { Count: 0 })
            return new OrderFacetsDto { PlanVersionId = planVersionId };
        var hasFactories = allowedFactories is { Count: > 0 };
        var hasDomains = allowedDomains is { Count: > 0 };

        var sql = TcPreamble + @"
WITH base AS (
    SELECT o.Id, o.CustomerName, f.Code AS FactoryCode, pf.Code AS ProductFamilyCode,
           o.Status AS OrderStatus, o.DelayStatus, o.OrderType AS Ot,
           " + WarehouseCategoryExpr + @" AS WarehouseCat,
           " + RiskCaseExpr + @" AS RiskLevel"
            + FromJoin + "\n    LEFT JOIN #tc tc ON tc.OrderId = o.Id" + WherePart
            + (string.IsNullOrWhiteSpace(riskLevel) ? "" : $"\n    AND ({RiskCaseExpr}) = @RiskLevel")
            + @")
SELECT
    CASE WHEN GROUPING(CustomerName)=0      THEN 'customerName'
         WHEN GROUPING(FactoryCode)=0       THEN 'factoryCode'
         WHEN GROUPING(ProductFamilyCode)=0 THEN 'productFamilyCode'
         WHEN GROUPING(OrderStatus)=0       THEN 'status'
         WHEN GROUPING(DelayStatus)=0       THEN 'delayStatus'
         WHEN GROUPING(Ot)=0                THEN 'orderType'
         WHEN GROUPING(WarehouseCat)=0      THEN 'warehouseCategory'
         ELSE 'riskLevel' END AS Dim,
    COALESCE(CustomerName, FactoryCode, ProductFamilyCode, OrderStatus, DelayStatus, RiskLevel, Ot, WarehouseCat) AS Val,
    COUNT(*) AS Cnt
FROM base
GROUP BY GROUPING SETS ((CustomerName),(FactoryCode),(ProductFamilyCode),(OrderStatus),(DelayStatus),(RiskLevel),(Ot),(WarehouseCat))
ORDER BY Dim, Cnt DESC;
DROP TABLE #tc;";

        var parameters = new
        {
            PlanVersionId = planVersionId,
            OrderType = orderType,
            MaterialType = materialType,
            HasExecDepts = execDepartmentCodes is { Count: > 0 },
            ExecDeptCodes = execDepartmentCodes,
            WarehouseCategory = string.IsNullOrWhiteSpace(warehouseCategory) ? null : warehouseCategory.Trim(),
            OrderNo = orderNo,
            MaterialCode = materialCode,
            CustomerName = customerName,
            FactoryCode = factoryCode,
            DomainKey = domainKey,
            DelayStatus = delayStatus,
            Status = status,
            ProductionInstructionNo = productionInstructionNo,
            ProductFamilyCode = productFamilyCode,
            DueDateFrom = dueDateFrom,
            DueDateTo = dueDateTo,
            RiskLevel = string.IsNullOrWhiteSpace(riskLevel) ? null : riskLevel,
            HasFactories = hasFactories,
            HasDomains = hasDomains,
            AllowedFactories = allowedFactories,
            AllowedDomains = allowedDomains
        };

        var rows = (await _connectionManager.QueryPooledHeavyAsync<OrderFacetRow>(
            sql, parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 30)).ToList();

        // 12-15 Owner 令：执行部门候选=本域（PV）排产任务实际用到的部门——下拉从生产部门总表全量
        //   收窄到"本域有活的"。⚠第一版把本段并进 facets 主查询（base JOIN Task ON OrderId）实测
        //   **223s 执行计划爆炸**（119k 单 ×477k Task 大 join+DISTINCT），改独立单表聚合走
        //   IX_Task_Query(PlanVersionId 前导)：PV 即域，无需再联订单。**口径差异明记**：本候选按
        //   **域内任务全集**计（不随当前文本筛选联动——部门是"本域存在的选择域"而非结果统计；联动版
        //   若业务要再议，代价是回到大 join 形状，需另设计）。
        var deptRows = (await _connectionManager.QueryPooledHeavyAsync<OrderFacetRow>(
            @"SELECT 'execDepartment' AS Dim, pd.DeptCode AS Val, COUNT(DISTINCT t.OrderId) AS Cnt
              FROM [Task] t
              JOIN ProductionDepartment pd ON pd.Id = t.ProductionDepartmentId
              WHERE t.PlanVersionId = @PlanVersionId AND pd.DeptCode IS NOT NULL
              GROUP BY pd.DeptCode",
            new { PlanVersionId = planVersionId },
            CommandType.Text, DatabaseId.APS, commandTimeout: 30))
            .Where(r => !string.IsNullOrWhiteSpace(r.Val))
            .ToList();
        rows.AddRange(deptRows);

        static List<OrderFacetItemDto> Pick(List<OrderFacetRow> all, string dim) =>
            all.Where(r => r.Dim == dim && r.Val is not null)
               .Select(r => new OrderFacetItemDto { Value = r.Val, Count = r.Cnt })
               .Take(200)
               .ToList();

        return new OrderFacetsDto
        {
            PlanVersionId = planVersionId,
            CustomerNames = Pick(rows, "customerName"),
            FactoryCodes = Pick(rows, "factoryCode"),
            ProductFamilyCodes = Pick(rows, "productFamilyCode"),
            Statuses = Pick(rows, "status"),
            OrderTypes = Pick(rows, "orderType"),
            WarehouseCategories = Pick(rows, "warehouseCategory"),
            DelayStatuses = Pick(rows, "delayStatus"),
            RiskLevels = Pick(rows, "riskLevel"),
            ExecDepartments = Pick(rows, "execDepartment"),
        };
    }

    /// <summary>facets 行（非契约 DTO）。</summary>
    private sealed class OrderFacetRow
    {
        public string Dim { get; set; } = string.Empty;
        public string? Val { get; set; }
        public int Cnt { get; set; }
    }

    /// <summary>
    /// B2（11-17，0号位 Q-c 裁）：P02 交付 KPI 分区聚合——**判定唯一复用 RiskCaseExpr**（计划派生、日期级、
    /// 当天完成=按期；禁 ERP `DelayStatus` 桶代——那是 summary 现口径，语义另一本账；禁1号位内存 OnTimeRate；
    /// `OrderScheduleSummary` 空表不当硬依赖）。分母=分区全部授权去重根订单**含未判定**（"不得偷偷换分母"）。
    /// 与列表/COUNT/summary/facets 同 WHERE+同 #tc 文本（类级单源，GROUPING SETS 两层：() 总计行 + (OrderType) SO/PI 分区）。
    /// FG/WIP 维度**当前无权威映射**（ProductFamily 无此属性、订单物料含 SEMI_FINISHED、FINAL_ 前缀禁作判据，
    /// 实库 11-17 核）⇒ FgWipDimensionAvailable=false，该层分区等待源（最小问题已列复函）。
    /// </summary>
    public async Task<DeliveryKpiResultDto> GetDeliveryKpiAsync(
        int planVersionId,
        string? orderNo = null,
        string? materialCode = null,
        string? customerName = null,
        string? factoryCode = null,
        string? domainKey = null,
        string? delayStatus = null,
        string? status = null,
        string? productionInstructionNo = null,
        string? productFamilyCode = null,
        string? orderType = null,
        string? materialType = null,
        IReadOnlyList<string>? execDepartmentCodes = null,
        string? warehouseCategory = null,
        DateTime? dueDateFrom = null,
        DateTime? dueDateTo = null,
        string? riskLevel = null,
        string? partitionBy = null,
        IReadOnlySet<string>? allowedFactories = null,
        IReadOnlySet<string>? allowedDomains = null,
        CancellationToken ct = default)
    {
        if (allowedFactories is { Count: 0 } || allowedDomains is { Count: 0 })
            return new DeliveryKpiResultDto { PlanVersionId = planVersionId };
        var hasFactories = allowedFactories is { Count: > 0 };
        var hasDomains = allowedDomains is { Count: > 0 };

        var header = await _connectionManager.QueryFirstOrDefaultPooledHeavyAsync<KpiPlanVersionRow>(
            "SELECT TOP 1 Id, DomainKey, Status FROM PlanVersion WHERE Id = @Pv",
            new { Pv = planVersionId }, CommandType.Text, DatabaseId.APS, commandTimeout: 10);
        if (header is null || header.Id == 0)
            return new DeliveryKpiResultDto { PlanVersionId = planVersionId, VersionExists = false };

        var riskPred = string.IsNullOrWhiteSpace(riskLevel)
            ? ""
            : $"\n    AND ({RiskCaseExpr}) = @RiskLevel";


        var parameters = new
        {
            PlanVersionId = planVersionId,
            OrderType = orderType,
            MaterialType = materialType,
            HasExecDepts = execDepartmentCodes is { Count: > 0 },
            ExecDeptCodes = execDepartmentCodes,
            WarehouseCategory = string.IsNullOrWhiteSpace(warehouseCategory) ? null : warehouseCategory.Trim(),
            OrderNo = orderNo,
            MaterialCode = materialCode,
            CustomerName = customerName,
            FactoryCode = factoryCode,
            DomainKey = domainKey,
            DelayStatus = delayStatus,
            Status = status,
            ProductionInstructionNo = productionInstructionNo,
            ProductFamilyCode = productFamilyCode,
            DueDateFrom = dueDateFrom,
            DueDateTo = dueDateTo,
            RiskLevel = string.IsNullOrWhiteSpace(riskLevel) ? null : riskLevel,
            HasFactories = hasFactories,
            HasDomains = hasDomains,
            AllowedFactories = allowedFactories,
            AllowedDomains = allowedDomains
        };

        // 12-15 Owner 双块令：一趟查询出两套分区——(物料类型×单型) 供客户订单块、(仓库类型×单型) 供生产指示块，
        //   另保留 按单型小计 与 总计（三均值/桶口径全不动）。partitionBy 参数退役（不再改变返回内容）。
        var sql = TcPreamble + @"
SELECT
    GROUPING(o.OrderType) AS IsGrandTotal,
    GROUPING(m.MaterialType) AS IsMatDim,
    GROUPING(" + WarehouseCategoryExpr + @") AS IsWhDim,
    o.OrderType,
    CASE WHEN GROUPING(m.MaterialType)=0 THEN m.MaterialType
         WHEN GROUPING(" + WarehouseCategoryExpr + @")=0 THEN " + WarehouseCategoryExpr + @"
    END AS PartitionValue,
    COUNT(*) AS TotalOrders,
    SUM(CASE WHEN " + RiskCaseExpr + @" = 'ON_TRACK' THEN 1 ELSE 0 END) AS OnTimeOrders,
    SUM(CASE WHEN " + RiskCaseExpr + @" = 'DELAYED' THEN 1 ELSE 0 END) AS LateOrders,
    SUM(CASE WHEN " + RiskCaseExpr + @" = 'UNSCHEDULED' THEN 1 ELSE 0 END) AS UndeterminedOrders"
            // A7（11-21 4号位件）：三均值＝**候选口径**（起点=IssueDate；APS完成=同PV Task MAX(PlannedEnd)；
            // 延期均值仅延期单；四列实库填充 100%）。同段 WHERE/筛选单源；行级 GROUPING 下**只取总计行**回填。
            + @"
    ,AVG(CAST(DATEDIFF(day, o.IssueDate, o.CustomerDueDate) AS decimal(18,2))) AS AvgCustomerExpectDays
    ,AVG(CAST(DATEDIFF(day, o.IssueDate, tc.MaxEnd) AS decimal(18,2))) AS AvgApsLeadDays
    ,AVG(CASE WHEN tc.MaxEnd IS NOT NULL AND CAST(tc.MaxEnd AS date) > o.CustomerDueDate
              THEN CAST(DATEDIFF(day, o.CustomerDueDate, tc.MaxEnd) AS decimal(18,2)) END) AS AvgDelayDays"
            + FromJoin + "\nLEFT JOIN #tc tc ON tc.OrderId = o.Id"
            // 0号位 11-20 裁：FG/WIP=标准 Material 分类（MaterialType），GROUPING SETS 逐行出全、不合并。
            // ⚠m 的 JOIN 已随 A6 并入类级 FromJoin 单源——此处**严禁再加**（11-23 重复别名' m' 500 回归：
            // 手写等价 SQL 预跑测不出拼接文本错误，预跑必须跑"代码拼出的同一段文本"）。
            + WherePart + riskPred + @"
GROUP BY GROUPING SETS ((o.OrderType), (m.MaterialType, o.OrderType), (" + WarehouseCategoryExpr + @", o.OrderType), ())
ORDER BY IsGrandTotal DESC, IsMatDim DESC, IsWhDim DESC, PartitionValue, o.OrderType
DROP TABLE #tc;";

        var raw = (await _connectionManager.QueryPooledHeavyAsync<KpiRow>(
            sql, parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 30)).ToList();

        return new DeliveryKpiResultDto
        {
            PlanVersionId = planVersionId,
            DomainKey = header.DomainKey,
            Caliber = "计划预计按期率（非实际交付准交率）；日期级判定、当天完成=按期（0号位裁）；"
                      + "计划完成=同PV Task MAX(PlannedEndTime) 读模型计算；分母=去重根订单含未判定",
            PlannedCompletionSource = "readmodel_task_max",
            FgWipDimensionAvailable = true,   // 0号位 11-20 裁：标准 MaterialType 为唯一判据（禁前缀/ERP属性/Routing 推断）
            PartitionBy = "dual",   // 12-15 Owner 双块令：恒返两套分区（materialType×客户订单 ＋ warehouseCategory×生产指示），旧参数退役
            AvgCustomerExpectDays = raw.FirstOrDefault(x => x.IsGrandTotal == 1 && x.IsMatDim == 1 && x.IsWhDim == 1)?.AvgCustomerExpectDays,
            AvgApsLeadDays = raw.FirstOrDefault(x => x.IsGrandTotal == 1 && x.IsMatDim == 1 && x.IsWhDim == 1)?.AvgApsLeadDays,
            AvgDelayDays = raw.FirstOrDefault(x => x.IsGrandTotal == 1 && x.IsMatDim == 1 && x.IsWhDim == 1)?.AvgDelayDays,
            TargetPercent = null,   // 待 3号位 合同核对（Q-c：我方不自选配置源）
            // 行集裁剪（12-15 双块）：物料维只留**客户订单**、仓库维只留**生产指示**；
            //   按单型小计（双维皆卷起）与总计照旧保留——PI×物料、客户订单×仓库 两个未用组合不外发（防误读，需要再加）。
            Rows = raw
                .Where(r => (r.IsMatDim == 0 && string.Equals(r.OrderType, "SALES_ORDER", StringComparison.Ordinal))
                            || (r.IsWhDim == 0 && string.Equals(r.OrderType, "PRODUCTION_INSTRUCTION", StringComparison.Ordinal))
                            || (r.IsMatDim == 1 && r.IsWhDim == 1))
                .Select(r => new DeliveryKpiRowDto
                {
                    OrderType = r.IsGrandTotal == 1 ? null : r.OrderType,
                    PartitionDim = r.IsMatDim == 0 ? "materialType" : r.IsWhDim == 0 ? "warehouseCategory" : null,
                    MaterialType = r.IsMatDim == 0 ? r.PartitionValue : null,
                    WarehouseCategory = r.IsWhDim == 0 ? r.PartitionValue : null,
                    TotalOrders = r.TotalOrders,
                    OnTimeOrders = r.OnTimeOrders,
                    LateOrders = r.LateOrders,
                    UndeterminedOrders = r.UndeterminedOrders,
                    OnTimeRatePct = r.TotalOrders == 0 ? (decimal?)null : Math.Round((decimal)r.OnTimeOrders / r.TotalOrders * 100m, 1),
                    LateRatePct = r.TotalOrders == 0 ? (decimal?)null : Math.Round((decimal)r.LateOrders / r.TotalOrders * 100m, 1)
                }).ToList()
        };
    }

    private sealed class KpiPlanVersionRow
    {
        public int Id { get; set; }
        public string? DomainKey { get; set; }
        public string? Status { get; set; }
    }

    private sealed class KpiRow
    {
        public int IsGrandTotal { get; set; }
        public int IsMatDim { get; set; }
        public int IsWhDim { get; set; }
        public decimal? AvgCustomerExpectDays { get; set; }
        public decimal? AvgApsLeadDays { get; set; }
        public decimal? AvgDelayDays { get; set; }
        public string? OrderType { get; set; }
        public string? MaterialType { get; set; }
        public string? PartitionValue { get; set; }   // B 修复（11-29）：分区列统一别名，warehouse 口径按列名可映射
        public int TotalOrders { get; set; }
        public int OnTimeOrders { get; set; }
        public int LateOrders { get; set; }
        public int UndeterminedOrders { get; set; }
    }

    // ───────────── B3/B4（11-17）：订单完整树（P02 行展开＝P03 深链同一端点，不建第二套） ─────────────
    // 结构真相=2号位 Pegging 图（按 PV 隔离）；种子=Task.OrderId 直挂 ∪ share.RootOrderId 两路（D05-12：
    // RootOrderNo 列空、RootOrderId 反查 [Order] 100% 命中，两路并集最全）。方向=上游闭包（组件树，
    // 路径表防环，深度≤10=workset 展开上限 R? 冻结 10 层同族）。数量账=PSA 行原值；Q/S/U 走既有
    // demand-reconciliation 出口（本方法**不重复**）；StageTimingNode 可证性挂 Q03 ⇒ 固定"未提供"注。
    // 截断三态独立（edges 1500/nodes 500/demands 500 缺省）——"已加载≠全部"做进结构。

    public async Task<OrderTreeResultDto> GetOrderTreeAsync(
        int planVersionId,
        long orderId,
        string? keyword = null,
        IReadOnlySet<string>? allowedDomains = null,
        IReadOnlySet<string>? allowedFactories = null,
        int nodeLimit = 500,
        int edgeLimit = 1500,
        int demandLimit = 500,
        int skipNodes = 0,
        int takeNodes = 0,
        string? groupBy = null,
        string? groupKey = null,
        CancellationToken ct = default)
    {
        if (allowedDomains is { Count: 0 } || allowedFactories is { Count: 0 })
            return new OrderTreeResultDto { PlanVersionId = planVersionId, OrderId = orderId, Found = true, ScopeDenied = true };
        var hasD = allowedDomains is { Count: > 0 };
        var hasF = allowedFactories is { Count: > 0 };

        var header = await _connectionManager.QueryFirstOrDefaultAsync<TreeHeaderRow>(
            @"SELECT TOP 1 o.Id, o.OrderNo, o.OrderType, o.MaterialCode, o.MaterialId, o.OrderCanonicalId, o.CustomerDueDate, o.Status,
                     o.DomainKey, pv.Status AS PlanVersionStatus, sr.DataCutoffTime, f.Code AS FactoryCode
              FROM [Order] o
              INNER JOIN PlanVersion pv ON pv.Id = o.PlanVersionId
              LEFT JOIN ScheduleRun sr ON sr.Id = pv.SourceScheduleRunId
              LEFT JOIN Factory f ON f.Id = o.FactoryId
              WHERE o.PlanVersionId = @Pv AND o.Id = @Or",
            new { Pv = planVersionId, Or = orderId }, CommandType.Text, DatabaseId.APS, commandTimeout: 10);
        if (header is null || header.Id == 0)
            return new OrderTreeResultDto { PlanVersionId = planVersionId, OrderId = orderId, Found = false };
        if ((hasD && allowedDomains!.Contains(header.DomainKey ?? "") is false)
            || (hasF && header.FactoryCode is not null && allowedFactories!.Contains(header.FactoryCode) is false))
            return new OrderTreeResultDto { PlanVersionId = planVersionId, OrderId = orderId, Found = true, ScopeDenied = true };

        // ① 交付结论四键（11-30 4号位件）：与列表 OrderListItemDto **同名同义**（同一判据族：MAX(PlannedEnd) 日期级 + 白名单主因）。
        var plannedCompletion = await _connectionManager.QueryFirstOrDefaultAsync<DateTime?>(
            "SELECT MAX(t.PlannedEndTime) FROM [Task] t WHERE t.PlanVersionId = @Pv AND t.OrderId = @Or",
            new { Pv = planVersionId, Or = orderId }, CommandType.Text, DatabaseId.APS, commandTimeout: 15);
        var primaryReason = await _connectionManager.QueryFirstOrDefaultAsync<string>(
            $@"SELECT x.ReasonCode FROM (
                   SELECT f.ReasonCode, ROW_NUMBER() OVER (ORDER BY f.ImpactHours DESC) AS rn
                   FROM ScheduleExplanationFact f
                   WHERE f.PlanVersionId = @Pv AND f.OrderId = @Or
                     AND f.ReasonCode IN ({DeliveryReasonWhitelist})) x
               WHERE x.rn = 1",
            new { Pv = planVersionId, Or = orderId }, CommandType.Text, DatabaseId.APS, commandTimeout: 15);
        var treeDelayHours = header.CustomerDueDate is null ? (decimal?)null
            : CalcDelayHours(plannedCompletion, header.CustomerDueDate.Value);
        var treeRiskLevel = plannedCompletion is null || header.CustomerDueDate is null
            ? null
            : plannedCompletion.Value.Date > header.CustomerDueDate.Value.Date ? "DELAYED" : "ON_TRACK";

        var seedIds = (await _connectionManager.QueryAsync<long>(
            @"SELECT DISTINCT t.Id FROM Task t WHERE t.PlanVersionId = @Pv AND t.OrderId = @Or
              UNION
              SELECT s.TaskId FROM AllocationTaskShare s WHERE s.PlanVersionId = @Pv AND s.RootOrderId = @Or",
            new { Pv = planVersionId, Or = orderId }, CommandType.Text, DatabaseId.APS, commandTimeout: 15)).ToList();

        var edgeRows = new List<TreeEdgeRow>();
        if (seedIds.Count > 0)
        {
            edgeRows = (await _connectionManager.QueryAsync<TreeEdgeRow>(TreeClosureCte + @"
-- 11-30 异常2 修：同一 (Parent,Child) 边在不同层出现多条路径 → 按最小 Depth 去重（一对边一条）。
SELECT TOP (@EdgeCap) x.ParentTaskId, x.ChildTaskId, x.Depth,
       x.Quantity, x.Uom, x.PeggingType, x.LeadTimeDays, x.IsCrossDomain, x.AllocationReason
FROM (
    SELECT c.ParentTaskId, c.ChildTaskId, c.Depth,
           p.Quantity, p.UOM AS Uom, p.PeggingType, p.LeadTimeDays, p.IsCrossDomain, p.AllocationReason,
           ROW_NUMBER() OVER (PARTITION BY c.ParentTaskId, c.ChildTaskId ORDER BY c.Depth) AS rn
    FROM closure c
    JOIN Pegging p ON p.PlanVersionId = @Pv
       AND p.UpstreamTaskId = c.ParentTaskId AND p.DownstreamTaskId = c.ChildTaskId
    WHERE c.ParentTaskId IS NOT NULL
) x
WHERE x.rn = 1
ORDER BY x.Depth, x.ChildTaskId, x.ParentTaskId
OPTION (MAXRECURSION 12);",
                new { Pv = planVersionId, Or = orderId, EdgeCap = edgeLimit + 1 },
                CommandType.Text, DatabaseId.APS, commandTimeout: 30)).ToList();
        }
        var edgesTruncated = edgeRows.Count > edgeLimit;
        if (edgesTruncated) edgeRows = edgeRows.Take(edgeLimit).ToList();

        // 节点全集=种子∪边两端；深度=距种子最小值（父=该边 Depth，子=Depth−1，种子恒 0）
        var depthMap = new Dictionary<long, int>();
        foreach (var id in seedIds) depthMap[id] = 0;
        foreach (var e in edgeRows)
        {
            if (!depthMap.TryGetValue(e.ParentTaskId, out var pd) || e.Depth < pd) depthMap[e.ParentTaskId] = e.Depth;
            var cd = Math.Max(0, e.Depth - 1);
            if (!depthMap.TryGetValue(e.ChildTaskId, out var ex) || cd < ex) depthMap[e.ChildTaskId] = cd;
        }
        var nodeIds = depthMap.Keys.ToList();

        // R8（11-30 4号位件）：**分组级计数与按分组分页**。groupBy 白名单三选一（不传=零成本，行为与旧版逐字一致）；
        // 计数取**服务端全闭包**（不受 hash/边/节点 cap 影响），分页在分组内做（skipNodes/takeNodes 语义不变）。
        // 分组键材料型/Stage 取自节点行属性；depth 取闭包深度（内存）。null 分组键=属性缺失（如无 Material 行的 Stage null），如实行存在。
        var nodeGroupBy = string.IsNullOrWhiteSpace(groupBy) ? null : groupBy!.Trim().ToLowerInvariant();
        if (nodeGroupBy is not (null or "materialtype" or "stagecode" or "depth"))
            throw new ArgumentException($"非法 groupBy：{groupBy}（允许：materialType/stageCode/depth）");
        var filteredGroupKey = string.IsNullOrWhiteSpace(groupKey) ? null : groupKey.Trim();
        Dictionary<long, string?>? groupKeyMap = null;
        if (nodeGroupBy != "depth" && nodeGroupBy is not null && nodeIds.Count > 0)
        {
            var attr = nodeGroupBy == "materialtype" ? "m.MaterialType" : "t.StageCode";
            groupKeyMap = (await _connectionManager.QueryAsync<NodeGroupRow>(
                TreeClosureCte + @"
SELECT x.TaskId, " + attr + @" AS GroupKey
FROM (SELECT TaskId FROM seed
      UNION SELECT ParentTaskId FROM closure WHERE ParentTaskId IS NOT NULL
      UNION SELECT ChildTaskId FROM closure) x
JOIN Task t ON t.Id = x.TaskId AND t.PlanVersionId = @Pv
LEFT JOIN Material m ON m.Id = t.MaterialId",
                new { Pv = planVersionId, Or = orderId }, CommandType.Text, DatabaseId.APS, commandTimeout: 30))
                .GroupBy(r => r.TaskId).ToDictionary(g => g.Key, g => g.First().GroupKey);
        }
        string? NodeGroupOf(long id)
        {
            if (nodeGroupBy is null) return null;
            if (nodeGroupBy == "depth") return depthMap.TryGetValue(id, out var d) ? d.ToString() : null;
            return groupKeyMap is not null && groupKeyMap.TryGetValue(id, out var k) ? k : null;
        }

        // R6-②（11-30 4号位 确认形状）：**节点分页**——深度序全表排序后按 skipNodes/takeNodes 切页；
        // edges/demands 不随节点页码变化（caps 照旧）；nodesTruncated＝本页之外仍有节点（向后兼容旧语义）。
        var depthOrderedAll = nodeIds.OrderBy(i => depthMap[i]).ThenBy(i => i).ToList();
        var depthOrdered = filteredGroupKey is null
            ? depthOrderedAll
            : depthOrderedAll.Where(i => NodeGroupOf(i) == filteredGroupKey).ToList();
        var effSkip = Math.Max(0, skipNodes);
        var effTake = Math.Clamp(takeNodes <= 0 ? nodeLimit : takeNodes, 1, Math.Max(1, nodeLimit));
        nodeIds = depthOrdered.Skip(effSkip).Take(effTake).ToList();
        var nodesTruncated = effSkip + nodeIds.Count < depthOrdered.Count;

        // 分组三件套：total=全闭包计数；loaded=本响应该组节点数；hasMore=本组仍有未返回节点。
        var nodeGroups = new List<LPS.APS.Core.Dto.OrderTreeNodeGroupDto>();
        if (nodeGroupBy is not null)
        {
            // loaded=**累计已加载**（本页右侧之前的深度序前缀，含 skip 已翻过的页）——页按顺序翻时与页面计数一致
            var loadedByKey = depthOrdered.Take(effSkip + nodeIds.Count).GroupBy(NodeGroupOf).ToDictionary(g => g.Key, g => g.Count());
            var totalByKey = depthOrderedAll.GroupBy(NodeGroupOf).ToDictionary(g => g.Key, g => g.Count());
            nodeGroups = totalByKey
                .OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => new LPS.APS.Core.Dto.OrderTreeNodeGroupDto
                {
                    GroupKey = kv.Key,
                    Total = kv.Value,
                    Loaded = loadedByKey.TryGetValue(kv.Key, out var l) ? l : 0,
                    HasMore = (loadedByKey.TryGetValue(kv.Key, out var l2) ? l2 : 0) < kv.Value
                }).ToList();
        }

        var nodeRows = nodeIds.Count == 0
            ? new List<TreeNamedRow>()
            : (await _connectionManager.QueryAsync<TreeNamedRow>(
                @"SELECT t.Id AS TaskId, t.TaskNo, t.MaterialId, m.MaterialCode, m.MaterialName, m.MaterialType,
                         t.StageCode, t.OperationSeq, t.OperationName, t.Quantity, t.UOM AS Uom,
                         t.PlannedStartTime AS PlannedStart, t.PlannedEndTime AS PlannedEnd,
                         t.Status, t.IsLocked, t.MESWorkOrderNo AS MesWorkOrderNo,
                         t.MTS_InstructionNo AS InstructionNo,
                         t.ProductionDepartmentId, pd.DeptName AS ProductionDepartmentName,
                         t.ResourceId, r.ResourceCode, r.ResourceName,
                         t.ManualSlotId, ms.SlotCode AS ManualSlotCode,
                         CASE WHEN t.OrderId = @Or THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END AS OwnRootOrder
                  FROM Task t
                  LEFT JOIN Material m ON m.Id = t.MaterialId
                  LEFT JOIN Resource r ON r.Id = t.ResourceId
                  LEFT JOIN ManualCapacitySlot ms ON ms.ManualSlotId = t.ManualSlotId
                  LEFT JOIN ProductionDepartment pd ON pd.Id = t.ProductionDepartmentId
                  WHERE t.PlanVersionId = @Pv AND t.Id IN @Ids",
                new { Pv = planVersionId, Or = orderId, Ids = nodeIds },
                CommandType.Text, DatabaseId.APS, commandTimeout: 20)).ToList();

        // A2（11-18）：链节点的份额解释两列——单查一次按 TaskId 回填（组件链常无份额行 ⇒ null，非 0）。
        var shareRows = nodeIds.Count == 0
            ? new List<TreeShareRow>()
            : (await _connectionManager.QueryAsync<TreeShareRow>(@"
SELECT s.TaskId,
       SUM(CASE WHEN s.RootOrderId = @Or THEN s.ShareQty END) AS OwnShareQty,
       COUNT(DISTINCT s.RootOrderId) AS ShareRootCount
FROM AllocationTaskShare s
WHERE s.PlanVersionId = @Pv AND s.TaskId IN @Ids
GROUP BY s.TaskId",
                new { Pv = planVersionId, Or = orderId, Ids = nodeIds },
                CommandType.Text, DatabaseId.APS, commandTimeout: 20)).ToList();
        var shareMap = shareRows.ToDictionary(r => r.TaskId);

        // P03 H2（11-23 4号位件）：深层节点检索——闭包**全量**（不受 500/1500/500 截断，同一 CTE 单源）
        // 上按 任务号/物料码/物料名/部门名/工单号/PI 六路 LIKE；hitCount=服务端全量命中数（Q05 纪律）。
        List<LPS.APS.Core.Dto.OrderTreeHitDto> hits = new();
        int hitCount = 0;
        var kw = string.IsNullOrWhiteSpace(keyword) ? null : "%" + keyword.Trim() + "%";
        if (kw is not null && seedIds.Count > 0)
        {
            hits = (await _connectionManager.QueryAsync<LPS.APS.Core.Dto.OrderTreeHitDto>(
                TreeClosureCte + @"
SELECT t.Id AS TaskId, t.TaskNo, m.MaterialCode, m.MaterialName,
       pd.DeptName AS DepartmentName, t.MESWorkOrderNo AS WorkOrderNo, t.MTS_InstructionNo AS InstructionNo
FROM (SELECT TaskId FROM seed
      UNION SELECT ParentTaskId FROM closure WHERE ParentTaskId IS NOT NULL
      UNION SELECT ChildTaskId FROM closure) n
JOIN Task t ON t.Id = n.TaskId AND t.PlanVersionId = @Pv
LEFT JOIN Material m ON m.Id = t.MaterialId
LEFT JOIN ProductionDepartment pd ON pd.Id = t.ProductionDepartmentId
WHERE m.MaterialCode LIKE @Kw OR m.MaterialName LIKE @Kw OR t.TaskNo LIKE @Kw
   OR pd.DeptName LIKE @Kw OR t.MESWorkOrderNo LIKE @Kw OR t.MTS_InstructionNo LIKE @Kw
ORDER BY t.Id
OFFSET 0 ROWS FETCH NEXT 201 ROWS ONLY",
                new { Pv = planVersionId, Or = orderId, Kw = kw },
                CommandType.Text, DatabaseId.APS, commandTimeout: 30)).ToList();
            hitCount = await _connectionManager.QueryFirstOrDefaultAsync<int>(
                TreeClosureCte + @"
SELECT COUNT(*)
FROM (SELECT TaskId FROM seed
      UNION SELECT ParentTaskId FROM closure WHERE ParentTaskId IS NOT NULL
      UNION SELECT ChildTaskId FROM closure) n
JOIN Task t ON t.Id = n.TaskId AND t.PlanVersionId = @Pv
LEFT JOIN Material m ON m.Id = t.MaterialId
LEFT JOIN ProductionDepartment pd ON pd.Id = t.ProductionDepartmentId
WHERE m.MaterialCode LIKE @Kw OR m.MaterialName LIKE @Kw OR t.TaskNo LIKE @Kw
   OR pd.DeptName LIKE @Kw OR t.MESWorkOrderNo LIKE @Kw OR t.MTS_InstructionNo LIKE @Kw",
                new { Pv = planVersionId, Or = orderId, Kw = kw },
                CommandType.Text, DatabaseId.APS, commandTimeout: 30);
            if (hits.Count > 200) hits = hits.Take(200).ToList();
        }

        var demandsRaw = (await _connectionManager.QueryAsync<OrderTreeDemandDto>(@"
SELECT TOP (@DemandCap)
    Id,   -- H3：PeggingSupplyAllocation.Id 稳定主键（与 P07 列表 id 同键）
    AllocationSequence, MaterialId, MaterialCode, DemandStageCode,
    DemandQty, AllocatedQty, DemandQty - AllocatedQty AS GapQty,
    SupplyType, SupplyDocumentNo, SupplyFactoryCode, SupplyMode, CommitmentStatus,
    ETA AS Eta, KnownAvailableTime,
    AttachStageCode, CompletedStageCode, NextRequiredStageCode, RemainingStagePathJson
FROM PeggingSupplyAllocation
WHERE PlanVersionId = @Pv AND RootOrderId = @Or
ORDER BY AllocationSequence",
            new { Pv = planVersionId, Or = orderId, DemandCap = demandLimit + 1 },
            CommandType.Text, DatabaseId.APS, commandTimeout: 20)).ToList();
        var demandsTruncated = demandsRaw.Count > demandLimit;

        // 12-14（Owner 批准）：树供给徽标 `eta ?? knownAvailableTime` 的 WIP 行回填计划完成时点（源标 PLAN）。
        {
            var wipPis = demandsRaw.Where(x => x.KnownAvailableTime is null
                    && string.Equals(x.SupplyType, "WIP", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(x.SupplyDocumentNo))
                .Select(x => x.SupplyDocumentNo!).Distinct(StringComparer.Ordinal).ToList();
            if (wipPis.Count > 0)
            {
                var planByPi = await WipPlanAvailabilityResolver.ResolveAsync(_connectionManager, planVersionId, wipPis);
                foreach (var row in demandsRaw)
                    if (row.KnownAvailableTime is null
                        && string.Equals(row.SupplyType, "WIP", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(row.SupplyDocumentNo)
                        && planByPi.TryGetValue(row.SupplyDocumentNo, out var pe))
                    {
                        row.KnownAvailableTime = pe;
                        row.AvailableTimeSource = WipPlanAvailabilityResolver.SourcePlan;
                    }
            }
        }

        var seedSet = seedIds.ToHashSet();
        // R6（11-29 4号位件）：三段全闭包总数（同一 TreeClosureCte 单源；不分页=只报总数，与旗位并存）。
        int nodesTotal = 0, edgesTotal = 0, demandsTotal = 0;
        if (seedIds.Count > 0)
        {
            nodesTotal = await _connectionManager.QueryFirstOrDefaultAsync<int>(
                TreeClosureCte + @"
SELECT COUNT(*)
FROM (SELECT TaskId FROM seed
      UNION SELECT ParentTaskId FROM closure WHERE ParentTaskId IS NOT NULL
      UNION SELECT ChildTaskId FROM closure) n",
                new { Pv = planVersionId, Or = orderId }, CommandType.Text, DatabaseId.APS, commandTimeout: 30);
            edgesTotal = await _connectionManager.QueryFirstOrDefaultAsync<int>(
                TreeClosureCte + "\nSELECT COUNT(*) FROM (SELECT ParentTaskId, ChildTaskId FROM closure WHERE ParentTaskId IS NOT NULL GROUP BY ParentTaskId, ChildTaskId) e",
                new { Pv = planVersionId, Or = orderId }, CommandType.Text, DatabaseId.APS, commandTimeout: 30);
            demandsTotal = await _connectionManager.QueryFirstOrDefaultAsync<int>(
                "SELECT COUNT(*) FROM PeggingSupplyAllocation WHERE PlanVersionId = @Pv AND RootOrderId = @Or",
                new { Pv = planVersionId, Or = orderId }, CommandType.Text, DatabaseId.APS, commandTimeout: 30);
        }

        return new OrderTreeResultDto
        {
            PlanVersionId = planVersionId,
            DomainKey = header.DomainKey,
            PlanVersionStatus = header.PlanVersionStatus,
            DataCutoffTime = header.DataCutoffTime,
            Found = true,
            OrderId = header.Id,
            OrderNo = header.OrderNo,
            OrderType = header.OrderType,
            MaterialCode = header.MaterialCode,
            CustomerDueDate = header.CustomerDueDate,
            Status = header.Status,
            RootHasOwnTasks = seedIds.Count > 0,
            PlannedCompletionTime = plannedCompletion,
            DelayHours = treeDelayHours,
            RiskLevel = treeRiskLevel,
            PrimaryReasonCode = primaryReason,
            Nodes = nodeRows.Select(r => new OrderTreeNodeDto
            {
                TaskId = r.TaskId, TaskNo = r.TaskNo, MaterialId = r.MaterialId,
                MaterialCode = r.MaterialCode, MaterialName = r.MaterialName, MaterialType = r.MaterialType,
                StageCode = r.StageCode, OperationSeq = r.OperationSeq, OperationName = r.OperationName,
                Quantity = r.Quantity, Uom = r.Uom,
                PlannedStart = r.PlannedStart, PlannedEnd = r.PlannedEnd,
                Status = r.Status, IsLocked = r.IsLocked, MesWorkOrderNo = r.MesWorkOrderNo,
                InstructionNo = r.InstructionNo,
                ProductionDepartmentId = r.ProductionDepartmentId, ProductionDepartmentName = r.ProductionDepartmentName,
                ResourceId = r.ResourceId, ResourceCode = r.ResourceCode, ResourceName = r.ResourceName,
                ManualSlotId = r.ManualSlotId, ManualSlotCode = r.ManualSlotCode,
                OwnRootOrder = r.OwnRootOrder, InSeed = seedSet.Contains(r.TaskId),
                MinDepth = depthMap.TryGetValue(r.TaskId, out var d) ? d : 0,
                OwnShareQty = shareMap.TryGetValue(r.TaskId, out var shr) ? shr.OwnShareQty : null,
                ShareRootCount = shareMap.TryGetValue(r.TaskId, out var shr2) ? shr2.ShareRootCount : 0
            }).ToList(),
            Edges = edgeRows.Select(e => new OrderTreeEdgeDto
            {
                ParentTaskId = e.ParentTaskId, ChildTaskId = e.ChildTaskId, Depth = e.Depth,
                Quantity = e.Quantity, Uom = e.Uom, PeggingType = e.PeggingType,
                LeadTimeDays = e.LeadTimeDays, IsCrossDomain = e.IsCrossDomain, AllocationReason = e.AllocationReason
            }).ToList(),
            KeywordHits = hits,
            KeywordHitCount = kw is null ? null : hitCount,
            NodesTotal = nodesTotal,
            EdgesTotal = edgesTotal,
            DemandsTotal = demandsTotal,
            Demands = demandsTruncated ? demandsRaw.Take(demandLimit).ToList() : demandsRaw,
            NodesTruncated = nodesTruncated,
            EdgesTruncated = edgesTruncated,
            DemandsTruncated = demandsTruncated,
            NodeGroupBy = nodeGroupBy,
            NodeGroups = nodeGroups,
            StageTimingNote = "StageTimingNode（无 Routing 的 Stage 时间节点）当前不可证可查（§八 Q03 待 2号位核证）=未提供；页面在完整链对应位如实标注，禁前端自造节点"
        };
    }

    // ───────────── C2（11-18）：P09 选单池（新/老订单按 v0.2 原文判据=ACTIVE PV 参与关系） ─────────────
    // 判据具体化（v0.2 §P09「依据当前真实 FULL/ACTIVE 及合法根订单参与关系」）：
    //   SCHEDULED=订单号∈当前 ACTIVE PV 的 [Order] 装载集（权威=2号位装载；场景5/6 候选）；
    //   NOT_IN_PLAN=Order_Canonical∈、ACTIVE PV∉（场景1/2 候选）。
    // **禁 CreatedAt/单号前缀猜新老**（v0.2 点名禁令）。新单归属估算链=物料→ProductFamily→域族
    // （999473 实测 PV 载体 10,247 行 100% 同族反证；FACTORY_FAMILY 域再叠厂码过滤）。
    // count 与 page 共用同一段 SQL 文本（局部组装，非跨方法复制）。
    public async Task<OrderPoolResultDto> GetOrderPoolAsync(
        int planVersionId,
        string? participation = null,
        string? keyword = null,
        string? orderType = null,
        int pageIndex = 1,
        int pageSize = 50,
        IReadOnlySet<string>? allowedDomains = null,
        IReadOnlySet<string>? allowedFactories = null,
        CancellationToken ct = default)
    {
        var part = string.IsNullOrWhiteSpace(participation) ? "all" : participation.Trim().ToLowerInvariant();
        if (part is not ("all" or "scheduled" or "fresh"))
            throw new ArgumentException($"非法 participation：{participation}（允许：all/scheduled/fresh）");

        var header = await _connectionManager.QueryFirstOrDefaultAsync<PoolPvHeader>(
            @"SELECT TOP 1 pv.Id, pv.DomainKey, pv.Status AS PlanVersionStatus
              FROM PlanVersion pv WHERE pv.Id = @Pv",
            new { Pv = planVersionId }, CommandType.Text, DatabaseId.APS, commandTimeout: 10);
        if (header is null || header.Id == 0)
            return new OrderPoolResultDto { PlanVersionId = planVersionId, VersionExists = false };
        if (allowedDomains is { Count: 0 } || (allowedDomains is not null && !allowedDomains.Contains(header.DomainKey))
            || allowedFactories is { Count: 0 })
            return new OrderPoolResultDto { PlanVersionId = planVersionId, ScopeDenied = true };
        if (!string.Equals(header.PlanVersionStatus, "ACTIVE", StringComparison.OrdinalIgnoreCase))
            return new OrderPoolResultDto
            {
                PlanVersionId = planVersionId,
                DomainKey = header.DomainKey,
                NoActiveNote = "选单池以该域当前 ACTIVE 版本为参照，所传 PV 非 ACTIVE——请走 ACTIVE 六域锚表取数"
            };

        var dom = await _connectionManager.QueryFirstOrDefaultAsync<PoolDomainRow>(
            @"SELECT dd.ProductFamilyId, dd.ScopeType, f.Code AS FactoryCode
              FROM DomainDefinition dd
              LEFT JOIN Factory f ON f.Id = dd.FactoryId
              WHERE dd.DomainKey = @DomainKey",
            new { DomainKey = header.DomainKey }, CommandType.Text, DatabaseId.APS, commandTimeout: 10);
        // 域字典缺归属时不炸：@Fam=0 使 fresh 段自然空，只回装载侧＋注记（装载侧仍是权威数据）。
        string? governanceNote = null;
        if (dom?.ProductFamilyId is null or 0)
            governanceNote = "域字典缺 ProductFamilyId 归属，新单池估算不可判（登记待治理）；本响应只回 ACTIVE 装载侧";

        var page = Math.Max(1, pageIndex);
        var size = Math.Clamp(pageSize <= 0 ? 50 : pageSize, 1, 200);
        var parameters = new
        {
            Pv = planVersionId,
            Fam = dom?.ProductFamilyId ?? 0,
            DomFactory = string.Equals(dom.ScopeType, "FACTORY_FAMILY", StringComparison.OrdinalIgnoreCase) ? dom.FactoryCode : null,
            P = part,
            HasScopeFactories = allowedFactories is { Count: > 0 },
            ScopeFactories = allowedFactories is { Count: > 0 } ? allowedFactories.ToList() : null,
            Kw = string.IsNullOrWhiteSpace(keyword) ? null : "%" + keyword.Trim() + "%",
            Ot = string.IsNullOrWhiteSpace(orderType) ? null : orderType.Trim(),
            Skip = (page - 1) * size,
            Take = size
        };

        var sqlBody = @"
sched AS (
    SELECT o.OrderNo, o.Id AS OrderId, o.OrderCanonicalId,
           o.OrderType, o.MaterialCode, m.MaterialName,
           o.Quantity, o.UOM AS Uom, o.CustomerDueDate AS DueDate,
           NULLIF(o.CustomerName, '') AS CustomerName, o.Status,
           'SCHEDULED' AS Participation,
           CASE WHEN EXISTS (SELECT 1 FROM Task t WHERE t.PlanVersionId = @Pv AND t.OrderId = o.Id)
                THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END AS HasPlanningTasks,
           o.UpdatedAt AS ScheduledTime
    FROM [Order] o
    LEFT JOIN Material m ON m.Id = o.MaterialId
    -- OR 批（11-24 3号位 裁丙随批）：选单池**补 Factory 维**（此前仅 Domain——比列表更宽，我方缺口登记收口）；空集在调用方 fail-closed。
    WHERE o.PlanVersionId = @Pv AND (@P = 'all' OR @P = 'scheduled')
      AND (@HasScopeFactories = 0 OR EXISTS (SELECT 1 FROM Factory sf WHERE sf.Id = o.FactoryId AND sf.Code IN @ScopeFactories))
),
fresh AS (
    SELECT c.OrderNo, CAST(NULL AS bigint) AS OrderId, c.Id AS OrderCanonicalId,
           c.OrderType, c.MaterialCode, m.MaterialName,
           c.Quantity, c.UOM AS Uom, c.DueDate,
           NULLIF(c.CustomerName, '') AS CustomerName, CAST(NULL AS nvarchar(50)) AS Status,
           'NOT_IN_PLAN' AS Participation,
           CAST(NULL AS bit) AS HasPlanningTasks, CAST(NULL AS datetime2(7)) AS ScheduledTime
    FROM Order_Canonical c
    JOIN Material m ON m.MaterialCode = c.MaterialCode
    WHERE m.ProductFamilyId = @Fam
      AND (@DomFactory IS NULL OR c.FactoryCode = @DomFactory)
      AND (@HasScopeFactories = 0 OR c.FactoryCode IN @ScopeFactories)
      AND NOT EXISTS (SELECT 1 FROM [Order] o WHERE o.PlanVersionId = @Pv AND o.OrderNo = c.OrderNo)
      AND (@P = 'all' OR @P = 'fresh')
),
pool AS (
    SELECT * FROM sched
    UNION ALL
    SELECT * FROM fresh
)";
        var sqlFilter = @"
WHERE (@Kw IS NULL OR OrderNo LIKE @Kw OR MaterialCode LIKE @Kw OR ISNULL(CustomerName, '') LIKE @Kw)
  AND (@Ot IS NULL OR OrderType = @Ot)";

        var total = await _connectionManager.QueryFirstOrDefaultAsync<int>(
            "SET NOCOUNT ON; WITH " + sqlBody + "\nSELECT COUNT(*) FROM pool" + sqlFilter,
            parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 30);

        var items = (await _connectionManager.QueryAsync<OrderPoolItemDto>(
            "SET NOCOUNT ON; WITH " + sqlBody + @"
SELECT OrderNo, OrderId, OrderCanonicalId, OrderType, MaterialCode, MaterialName, Quantity, Uom, DueDate, CustomerName, Status,
       Participation, HasPlanningTasks, ScheduledTime
FROM pool" + sqlFilter + @"
ORDER BY DueDate, OrderNo
OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY",
            parameters, CommandType.Text, DatabaseId.APS, commandTimeout: 30)).ToList();

        return new OrderPoolResultDto
        {
            PlanVersionId = planVersionId,
            DomainKey = header.DomainKey,
            NoActiveNote = governanceNote,
            Items = items,
            Total = total,
            Page = page,
            PageSize = size
        };
    }

    private sealed class PoolPvHeader
    {
        public int Id { get; set; }
        public string DomainKey { get; set; } = string.Empty;
        public string? PlanVersionStatus { get; set; }
    }

    private sealed class PoolDomainRow
    {
        public int? ProductFamilyId { get; set; }
        public string? ScopeType { get; set; }
        public string? FactoryCode { get; set; }
    }


    /// <summary>
    /// **0号位 12-01 裁定·层①受控只读**：BOM 结构树（当前计划版本采用）。**不是 Demand 逐层需求树**。
    /// 唯一绑定链：`PV+OrderCanonicalId → OrderBomRequestLink(RESOLVED) → BatchNo+ResolvedBOMNO+RepWorksetId+RequestDetailId
    /// → ext_MES_APS_BOM_Workset（同批次/同请求详情）`。**禁止**回退"最新成功批"、PSA.WorksetId、跨 PV 借批。
    /// 状态严格四类＋两类显性：OK / NO_LINK / NO_BOM / AMBIGUOUS / QUERY_ERROR（结构查询失败单列，不混进 NO_BOM）。
    /// 节点键=`Path`（**结构行定位键**，非 LogicalDemandKey）；`Quantity`=BOM 结构倍率（qtyBasis 固定注记），不参与供需账。
    /// </summary>
    public async Task<LPS.APS.Core.Dto.OrderBomStructureResultDto> GetBomStructureAsync(
        int planVersionId, long orderId,
        IReadOnlySet<string>? allowedDomains = null, IReadOnlySet<string>? allowedFactories = null,
        int skipNodes = 0, int takeNodes = 500, CancellationToken ct = default)
    {
        var hasD = allowedDomains is { Count: > 0 };
        var hasF = allowedFactories is { Count: > 0 };
        var header = await _connectionManager.QueryFirstOrDefaultAsync<TreeHeaderRow>(
            @"SELECT TOP 1 o.Id, o.OrderNo, o.OrderType, o.MaterialCode, o.MaterialId, o.OrderCanonicalId, o.CustomerDueDate, o.Status,
                     o.DomainKey, pv.Status AS PlanVersionStatus, sr.DataCutoffTime, f.Code AS FactoryCode
              FROM [Order] o
              INNER JOIN PlanVersion pv ON pv.Id = o.PlanVersionId
              LEFT JOIN ScheduleRun sr ON sr.Id = pv.SourceScheduleRunId
              LEFT JOIN Factory f ON f.Id = o.FactoryId
              WHERE o.PlanVersionId = @Pv AND o.Id = @Or",
            new { Pv = planVersionId, Or = orderId }, CommandType.Text, DatabaseId.APS, commandTimeout: 10);
        if (header is null || header.Id == 0)
            return new LPS.APS.Core.Dto.OrderBomStructureResultDto { PlanVersionId = planVersionId, OrderId = orderId, Found = false, Status = "NO_LINK" };
        if ((hasD && allowedDomains!.Contains(header.DomainKey ?? "") is false)
            || (hasF && header.FactoryCode is not null && allowedFactories!.Contains(header.FactoryCode) is false))
            return new LPS.APS.Core.Dto.OrderBomStructureResultDto { PlanVersionId = planVersionId, OrderId = orderId, Found = true, ScopeDenied = true, Status = "NO_LINK" };

        // 绑定行（同 PV；按 canonical 命中，另兜 OrderId 直挂）
        var links = (await _connectionManager.QueryAsync<BomLinkRow>(
            @"SELECT OrderNo, BatchNo, ResolvedBOMNO AS ResolvedBomNo, RepWorksetId, RequestDetailId, LinkStatus, ErrorMessage, SyncedAt
              FROM OrderBomRequestLink
              WHERE PlanVersionId = @Pv
                AND ((@Canon IS NOT NULL AND OrderCanonicalId = @Canon) OR OrderId = @Or)
              ORDER BY Id",
            new { Pv = planVersionId, Canon = header.OrderCanonicalId, Or = orderId },
            CommandType.Text, DatabaseId.APS, commandTimeout: 15)).ToList();
        var resolved = links.Where(l => string.Equals(l.LinkStatus, "RESOLVED", StringComparison.OrdinalIgnoreCase)).ToList();

        var baseDto = new LPS.APS.Core.Dto.OrderBomStructureResultDto
        {
            PlanVersionId = planVersionId, OrderId = orderId, Found = true,
            OrderNo = header.OrderNo, OrderCanonicalId = header.OrderCanonicalId, MaterialCode = header.MaterialCode,
            Bindings = links.Select(l => new LPS.APS.Core.Dto.OrderBomBindingDto
            {
                OrderNo = l.OrderNo, BatchNo = l.BatchNo, ResolvedBomNo = l.ResolvedBomNo, RepWorksetId = l.RepWorksetId,
                RequestDetailId = l.RequestDetailId, LinkStatus = l.LinkStatus, ErrorMessage = l.ErrorMessage, SyncedAt = l.SyncedAt
            }).ToList()
        };

        if (links.Count == 0)
            return Copy(baseDto, "NO_LINK", "本PV无该单的 OrderBomRequestLink 行（非查询失败；不回退其它批次/PV）");
        if (resolved.Count == 0)
            return Copy(baseDto, "NO_BOM", "链接行存在但无 RESOLVED（逐行 LinkStatus 原样见 bindings；原因归 2号位 装载侧核证）");
        if (resolved.Count > 1)
            return Copy(baseDto, "AMBIGUOUS", $"同单命中 {resolved.Count} 条 RESOLVED 链接行（不猜，逐行见 bindings）");

        var b = resolved[0];
        if (string.IsNullOrWhiteSpace(b.BatchNo) || b.RequestDetailId is null)
            return Copy(baseDto, "NO_BOM", "RESOLVED 行缺 BatchNo 或 RequestDetailId，无法定位结构边（不猜）");

        int total;
        List<BomWorksetRow> rows;
        int multiParent, multiPath;
        try
        {
            var p = new { Batch = b.BatchNo, Rdid = b.RequestDetailId, Bom = b.ResolvedBomNo };
            total = await _connectionManager.QueryFirstOrDefaultAsync<int>(
                @"SELECT COUNT(*) FROM ext_MES_APS_BOM_Workset
                  WHERE BatchNo = @Batch AND RequestDetailId = @Rdid AND (@Bom IS NULL OR BOMNO = @Bom)",
                p, CommandType.Text, DatabaseId.APS, commandTimeout: 30);
            multiParent = await _connectionManager.QueryFirstOrDefaultAsync<int>(
                @"SELECT COUNT(*) FROM (SELECT ChildMaterialCode FROM ext_MES_APS_BOM_Workset
                    WHERE BatchNo = @Batch AND RequestDetailId = @Rdid AND (@Bom IS NULL OR BOMNO = @Bom)
                    GROUP BY ChildMaterialCode HAVING COUNT(DISTINCT ParentMaterialCode) > 1) x",
                p, CommandType.Text, DatabaseId.APS, commandTimeout: 30);
            multiPath = await _connectionManager.QueryFirstOrDefaultAsync<int>(
                @"SELECT COUNT(*) FROM (SELECT ChildMaterialCode FROM ext_MES_APS_BOM_Workset
                    WHERE BatchNo = @Batch AND RequestDetailId = @Rdid AND (@Bom IS NULL OR BOMNO = @Bom)
                    GROUP BY ChildMaterialCode HAVING COUNT(DISTINCT Path) > 1) y",
                p, CommandType.Text, DatabaseId.APS, commandTimeout: 30);
            var effSkip = Math.Max(0, skipNodes);
            var effTake = Math.Clamp(takeNodes <= 0 ? 500 : takeNodes, 1, 500);
            rows = (await _connectionManager.QueryAsync<BomWorksetRow>(
                @"SELECT Path, ParentMaterialCode, ChildMaterialCode, Quantity, Level,
                         ChildProcRefCode, ChildRequiredStageCode, ChildRequiredFactory
                  FROM ext_MES_APS_BOM_Workset
                  WHERE BatchNo = @Batch AND RequestDetailId = @Rdid AND (@Bom IS NULL OR BOMNO = @Bom)
                  ORDER BY Level, Path, ChildMaterialCode
                  OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY",
                new { Batch = b.BatchNo, Rdid = b.RequestDetailId, Bom = b.ResolvedBomNo, Skip = effSkip, Take = effTake },
                CommandType.Text, DatabaseId.APS, commandTimeout: 30)).ToList();
        }
        catch (Exception)
        {
            // 0号位 层①：技术失败必须与"无 BOM"分列（QUERY_ERROR），不得吞成 NO_BOM
            return Copy(baseDto, "QUERY_ERROR", "结构边查询失败（技术错误；与 NO_BOM 分列，需按日志复核）");
        }

        // 物料名/单位：按本页 distinct 码批次解析（APS Material；未命中=null，不推断）
        var codes = rows.Select(r => r.ChildMaterialCode).Concat(rows.Select(r => r.ParentMaterialCode))
                        .Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c!).Distinct().ToList();
        var names = new Dictionary<string, BomMaterialRow>();
        if (codes.Count > 0)
        {
            var mr = (await _connectionManager.QueryAsync<BomMaterialRow>(
                @"SELECT MaterialCode, MaterialName, UOM AS Uom FROM Material WHERE MaterialCode IN @Codes",
                new { Codes = codes }, CommandType.Text, DatabaseId.APS, commandTimeout: 15)).ToList();
            foreach (var m in mr) if (m.MaterialCode is not null) names[m.MaterialCode] = m;
        }

        // P02/P03 联合裁决 §七职责⑤（12-04）：需求厂解析需主档 code→Id（工厂主档小表；缺则该节点不造关联键，不猜）。
        //   与 [Order].FactoryId / PSA.DemandFactoryCode 同一 Factory 主档（**12-05 实测：CN=2、BJ=3、TJ=6**——
    //   本行原注"BJ=2"系笔误已改），保证拼键与 2号位 A34 `DemandKey` 后缀同构（如 ORDER_…_3＝BJ）。
        var factoryIdByCode = new Dictionary<string, int>(StringComparer.Ordinal);
        try
        {
            foreach (var f in await _connectionManager.QueryAsync<FactoryCodeRow>(
                "SELECT Code, Id FROM Factory", new { }, CommandType.Text, DatabaseId.APS, commandTimeout: 10))
                if (!string.IsNullOrWhiteSpace(f.Code)) factoryIdByCode[f.Code!] = f.Id;
        }
        catch (Exception) { /* 主档查询失败：降级为"无 Id"→MergedDemandKey 全 null，不阻断结构树 */ }

        // ── 2026-12-08（R4，4号位件）：**履约单回溯根**——查询单本身在 PSA 无根单行、但作为 CurrentOrderId
        //   有唯一根 ⇒ 键订单段/承接侧/A34 段一并切到回溯根（同一物理链：该单产品的父边需求按根单名记账，
        //   A34.DemandKey 亦挂根下——12-08 实测 Current≠Root 的订单 16,573 张，本 PV 结构性零命中的成因之一）。
        //   无根单行且多根/无根 ⇒ 保持现单（不择一）。规则单调安全：只影响"现单为根=0 行"的订单。
        long structureRootId = orderId;
        try
        {
            var asRoot = await _connectionManager.QueryFirstOrDefaultPooledAsync<int>(
                @"SELECT CASE WHEN EXISTS (SELECT 1 FROM PeggingSupplyAllocation
                                           WHERE PlanVersionId = @Pv AND RootOrderId = @Or) THEN 1 ELSE 0 END",
                new { Pv = planVersionId, Or = orderId }, CommandType.Text, DatabaseId.APS, commandTimeout: 15);
            if (asRoot == 0)
            {
                var rootRows = (await _connectionManager.QueryPooledAsync<long>(
                    @"SELECT DISTINCT TOP 2 RootOrderId FROM PeggingSupplyAllocation
                      WHERE PlanVersionId = @Pv AND CurrentOrderId = @Or",
                    new { Pv = planVersionId, Or = orderId }, CommandType.Text, DatabaseId.APS, commandTimeout: 15)).ToList();
                if (rootRows.Count == 1) structureRootId = rootRows[0];
            }
        }
        catch (Exception) { /* 降级＝保持现单 */ }

        // ── 2026-12-07（R1，4号位件）：**承接侧需求厂**加载——合并需求键的厂位以 PSA 为准 ──
        //   裁决 §二 节点键=(RootOrderId, MaterialCode, DemandFactoryCode)；结构边值=账面归属厂（另一事实，
        //   07:872），12-07 实测 6 单 9 行两者不一致（边 BJ／承接 CN·TJ）⇒ 键厂位改用承接侧，
        //   归属链仅在承接不可观测时兜底（basis 如实标注）。PV+RootOrderId 单订单查询实测 ≈0.16s；
        //   查询失败＝降级为纯归属链（不阻断结构树）。
        var handoverByMat = new Dictionary<string, (string? Fac, int Nf)>(StringComparer.Ordinal);
        // R2（12-07 4号位件）：同一段顺带取**承接来源仓码集合**（节点级 supplyWarehouseCodes[]；
        //   仓名与承接表/追溯页同一字典 ext_MES_ProcessCode_View 解析，未命中不入列）。
        var warehousesByMat = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        try
        {
            var hr = (await _connectionManager.QueryPooledHeavyAsync<HandoverFacRow>(
                @"SELECT g.MaterialCode, g.Fac, g.Nf, w.Whs
                  FROM (SELECT MaterialCode, MIN(DemandFactoryCode) AS Fac, COUNT(DISTINCT DemandFactoryCode) AS Nf
                        FROM PeggingSupplyAllocation
                        WHERE PlanVersionId = @Pv AND RootOrderId = @Or
                          AND DemandFactoryCode IS NOT NULL AND DemandFactoryCode <> ''
                        GROUP BY MaterialCode) g
                  LEFT JOIN (SELECT MaterialCode, STRING_AGG(WH, N',') AS Whs
                             FROM (SELECT DISTINCT MaterialCode, SupplyWarehouseCode AS WH
                                   FROM PeggingSupplyAllocation
                                   WHERE PlanVersionId = @Pv AND RootOrderId = @Or
                                     AND SupplyWarehouseCode IS NOT NULL AND SupplyWarehouseCode <> '') d
                             GROUP BY MaterialCode) w ON w.MaterialCode = g.MaterialCode
                  OPTION (RECOMPILE)",
                // R4（12-08）：承接侧按**回溯根**取（其产品的需求行挂在根单名下）。
                new { Pv = planVersionId, Or = structureRootId }, CommandType.Text, DatabaseId.APS, commandTimeout: 30)).ToList();
            foreach (var h in hr)
            {
                if (string.IsNullOrWhiteSpace(h.MaterialCode)) continue;
                handoverByMat[h.MaterialCode!] = (h.Fac, h.Nf);
                if (!string.IsNullOrWhiteSpace(h.Whs))
                    warehousesByMat[h.MaterialCode!] = h.Whs!.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(x => x.Trim()).Where(x => x.Length > 0).Distinct()
                        .OrderBy(x => x, StringComparer.Ordinal).ToList();
            }
        }
        catch (Exception) { /* 降级：承接侧不可观测＝行为回退归属链；仓集合为空数组 */ }

        // ── 2026-12-05（联合裁决 §七职责②）：层②父边必要量——A34 `EvidenceJson.BindingRefs` 回填 ──
        //   查询失败 ⇒ 不回填（ParentEdgeBasis 全 null＝"未回填"），不阻断结构树；禁以结构倍率/净量补位（裁决 §五）。
        Dictionary<string, List<A34BindingRefMapper.BindingRef>>? a34RefsByDemandKey = null;
        Dictionary<string, int>? a34RowsByDemandKey = null;
        HashSet<string>? a34InvalidJsonKeys = null;
        try
        {
            var a34Rows = (await _connectionManager.QueryAsync<A34EvidenceRow>(
                @"SELECT DemandKey, EvidenceJson FROM APS_DemandStageTimingResult
                  WHERE PlanVersionId = @Pv AND OrderId = @Or AND DemandKey IS NOT NULL AND DemandKey <> ''",
                // R4（12-08）：A34 行按**回溯根**取（DemandKey 订单段=根单，12-07 记录 §二 已证）。
                new { Pv = planVersionId, Or = structureRootId }, CommandType.Text, DatabaseId.APS, commandTimeout: 20)).ToList();
            a34RefsByDemandKey = new Dictionary<string, List<A34BindingRefMapper.BindingRef>>(StringComparer.Ordinal);
            a34RowsByDemandKey = new Dictionary<string, int>(StringComparer.Ordinal);
            a34InvalidJsonKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var ar in a34Rows)
            {
                var dk = ar.DemandKey!;
                a34RowsByDemandKey[dk] = a34RowsByDemandKey.TryGetValue(dk, out var n) ? n + 1 : 1;
                var (refs, invalidJson) = A34BindingRefMapper.ParseEvidence(ar.EvidenceJson);
                if (invalidJson) a34InvalidJsonKeys.Add(dk);
                if (!a34RefsByDemandKey.TryGetValue(dk, out var bucket))
                    a34RefsByDemandKey[dk] = bucket = new List<A34BindingRefMapper.BindingRef>(2);
                if (refs.Count > 0) bucket.AddRange(refs);
            }
        }
        catch (Exception)
        {
            a34RefsByDemandKey = null; a34RowsByDemandKey = null; a34InvalidJsonKeys = null; // 降级＝未回填
        }

        const string sep = " -> ";
        // 祖先有效厂链（分页内 rows 已按 Level,Path 升序，父先于子 ⇒ 顺序回填即得最近可解析祖先）。
        var effFactoryByPath = new Dictionary<string, string?>(StringComparer.Ordinal);
        var nodes = new List<LPS.APS.Core.Dto.OrderBomNodeDto>(rows.Count);
        foreach (var r in rows)
        {
            var path = r.Path ?? string.Empty;
            var parentPath = ParentPathOf(r.Path, sep);
            // 最近一个"已解析且非 UNKNOWN"的祖先有效厂（裁决：继承父件已解析厂，非直接跳根订单厂）。
            string? ancestorCode = null;
            var walk = parentPath;
            while (walk is not null)
            {
                if (effFactoryByPath.TryGetValue(walk, out var a) && !string.IsNullOrWhiteSpace(a)) { ancestorCode = a; break; }
                walk = ParentPathOf(walk, sep);
            }
            var res = BomDemandKeyResolver.Resolve(r.ChildRequiredFactory, ancestorCode, header.FactoryCode, factoryIdByCode);
            // UNKNOWN_EDGE_VALUE 态：res.Code 仍为祖先/订单的有效值（可被子节点继承），但原始码回显 EdgeRaw。
            //   继承链**保持归属侧语义**（哪造的链传哪造的厂）；键厂位由下方承接侧覆盖决定（两事各归各）。
            effFactoryByPath[path] = res.Basis == BomDemandKeyResolver.BasisNone ? null : res.Code;
            // 12-07 R1：键厂位＝承接侧优先（PSA 唯一需求厂→HANDOVER_PSA；多厂→HANDOVER_MULTI+null 键；
            //   无行/查无→保留归属链）。DTO 的 demandFactoryCode/Id/basis 报**最终值**（页面按 basis 标注口径）。
            string? hoFac = null; var hoNf = 0;
            if (r.ChildMaterialCode is not null && handoverByMat.TryGetValue(r.ChildMaterialCode, out var h)) { hoFac = h.Fac; hoNf = h.Nf; }
            var fin = hoNf == 0 ? res : BomDemandKeyResolver.ApplyHandoverPriority(res, hoFac, hoNf, factoryIdByCode);

            // R4（12-08）：键订单段=回溯根（与 A34/PSA 的记账身份一致；无回溯时=现单，行为不变）。
            var mergedKey = BomDemandKeyResolver.BuildMergedDemandKey(structureRootId, r.ChildMaterialCode, fin.Id);
            // 层②父边必要量回填（裁决 §七职责②）：A34 行按 DemandKey＝mergedKey 归组 → 父件码+BOMNO 匹配 → 唯一才给；
            // 未回填（查询降级）时 Basis=null，页面按"未提供"——≠0、≠无需求。
            decimal? parentEdgeQty = null;
            string? parentEdgeLpd = null;
            string? parentEdgeBasis = null;
            if (a34RowsByDemandKey is not null && mergedKey is not null)
            {
                if (!a34RowsByDemandKey.TryGetValue(mergedKey, out var a34RowCount) || a34RowCount == 0)
                    parentEdgeBasis = A34BindingRefMapper.BasisA34NoRow;
                else if (a34RefsByDemandKey!.TryGetValue(mergedKey, out var a34Refs) && a34Refs.Count > 0)
                {
                    var pe = A34BindingRefMapper.Resolve(a34Refs, r.ParentMaterialCode, b.ResolvedBomNo);
                    parentEdgeQty = pe.Qty;
                    parentEdgeLpd = pe.ConsumerLpd;
                    parentEdgeBasis = pe.Basis;
                }
                else
                    parentEdgeBasis = a34InvalidJsonKeys!.Contains(mergedKey)
                        ? A34BindingRefMapper.BasisInvalidJson : A34BindingRefMapper.BasisNoMatch;
            }

            nodes.Add(new LPS.APS.Core.Dto.OrderBomNodeDto
            {
                Path = path,
                ParentPath = parentPath,
                ParentMaterialCode = r.ParentMaterialCode,
                MaterialCode = r.ChildMaterialCode ?? string.Empty,
                MaterialName = r.ChildMaterialCode is not null && names.TryGetValue(r.ChildMaterialCode, out var nm) ? nm.MaterialName : null,
                Uom = r.ChildMaterialCode is not null && names.TryGetValue(r.ChildMaterialCode, out var nm2) ? nm2.Uom : null,
                Level = r.Level ?? 0,
                Quantity = r.Quantity ?? 0m,
                ChildProcRefCode = r.ChildProcRefCode,
                ChildRequiredStageCode = r.ChildRequiredStageCode,
                ChildRequiredFactory = r.ChildRequiredFactory,
                NodeKey = BomDemandKeyResolver.BuildNodeKey(b.BatchNo, b.RequestDetailId, path),
                SupplyWarehouseCodes = r.ChildMaterialCode is not null
                    && warehousesByMat.TryGetValue(r.ChildMaterialCode, out var whs) ? whs : new List<string>(),
                DemandFactoryCode = fin.Code,
                DemandFactoryId = fin.Id,
                DemandFactoryBasis = fin.Basis,
                DemandFactoryEdgeRaw = fin.EdgeRawCode,
                MergedDemandKey = mergedKey,
                ParentEdgeDemandQty = parentEdgeQty,
                ParentEdgeConsumerLpd = parentEdgeLpd,
                ParentEdgeBasis = parentEdgeBasis
            });
        }

        // R2（12-07 4号位件）：承接仓码→仓名，一次批量解析（与订单承接表/追溯页同一字典 ext_MES_ProcessCode_View、
        //   同一口径：码空或字典未命中=null/不入列；**不从订单仓/物料仓推断**）。
        var allWhCodes = nodes.SelectMany(n => n.SupplyWarehouseCodes).Distinct().ToList();
        if (allWhCodes.Count > 0)
        {
            // 与订单承接表（GetOrderDetailAsync 内 WarehouseCodeNameRow 块）、追溯页同一字典/同一解析：
            // ext_MES_ProcessCode_View.processname、GROUP BY processcode MIN——**不新建第二份口径**、不做推断。
            var whRows = (await _connectionManager.QueryPooledAsync<WarehouseCodeNameRow>(
                @"SELECT processcode AS Code, MIN(processname) AS Name
                  FROM ext_MES_ProcessCode_View
                  WHERE processcode IN @Codes
                  GROUP BY processcode",
                new { Codes = allWhCodes }, CommandType.Text, DatabaseId.APS, commandTimeout: 15)).ToList();
            var whByName = whRows.Where(r => !string.IsNullOrEmpty(r.Code))
                                 .ToDictionary(r => r.Code!, r => r.Name ?? string.Empty);
            foreach (var n in nodes)
                foreach (var c in n.SupplyWarehouseCodes)
                    if (whByName.TryGetValue(c, out var wn) && !string.IsNullOrWhiteSpace(wn)
                        && !n.SupplyWarehouseNames.Contains(wn))
                        n.SupplyWarehouseNames.Add(wn);
        }

        var effSkip2 = Math.Max(0, skipNodes);
        return new LPS.APS.Core.Dto.OrderBomStructureResultDto
        {
            PlanVersionId = planVersionId, OrderId = orderId, Found = true,
            OrderNo = baseDto.OrderNo, OrderCanonicalId = baseDto.OrderCanonicalId, MaterialCode = baseDto.MaterialCode,
            Bindings = baseDto.Bindings,
            Status = total == 0 ? "NO_BOM" : "OK",
            StatusNote = total == 0 ? "链接行为 RESOLVED 但该批次/请求详情下无结构行（不猜、不回退）" : null,
            BatchNo = b.BatchNo, ResolvedBomNo = b.ResolvedBomNo, RepWorksetId = b.RepWorksetId,
            RequestDetailId = b.RequestDetailId, LinkSyncedAt = b.SyncedAt,
            Nodes = nodes, NodesTotal = total,
            NodesTruncated = effSkip2 + nodes.Count < total,
            MultiParentChildCount = multiParent, MultiPathChildCount = multiPath
        };
    }

    private static LPS.APS.Core.Dto.OrderBomStructureResultDto Copy(LPS.APS.Core.Dto.OrderBomStructureResultDto src, string status, string? note)
        => new LPS.APS.Core.Dto.OrderBomStructureResultDto
        {
            PlanVersionId = src.PlanVersionId, OrderId = src.OrderId, Found = src.Found,
            OrderNo = src.OrderNo, OrderCanonicalId = src.OrderCanonicalId, MaterialCode = src.MaterialCode,
            Bindings = src.Bindings, Status = status, StatusNote = note
        };

    private static string? ParentPathOf(string? path, string sep)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var i = path.LastIndexOf(sep, StringComparison.Ordinal);
        return i < 0 ? null : path[..i];
    }

    /// <summary>④（11-30 4号位件）：Stage 级计划行——**后端聚合**（min 计划开始/max 计划结束、单据原号多值、任务数），
    /// 前端不得把 Task 聚合成 Stage（稿第 170 行绝对边界）。粒度=大工艺×生产部门（同 Stage 跨部门分行）。
    /// 无 Routing 的 Stage（A34/TIMING_ONLY）待 2号位 修写后并入（R5），当前不包含、不造行。
    /// </summary>
    public async Task<LPS.APS.Core.Dto.StagePlanResultDto> GetStagePlanAsync(
        int planVersionId, long orderId,
        IReadOnlySet<string>? allowedDomains = null, IReadOnlySet<string>? allowedFactories = null,
        CancellationToken ct = default)
    {
        var hasD = allowedDomains is { Count: > 0 };
        var hasF = allowedFactories is { Count: > 0 };
        var header = await _connectionManager.QueryFirstOrDefaultAsync<TreeHeaderRow>(
            @"SELECT TOP 1 o.Id, o.OrderNo, o.OrderType, o.MaterialCode, o.MaterialId, o.OrderCanonicalId, o.CustomerDueDate, o.Status,
                     o.DomainKey, pv.Status AS PlanVersionStatus, sr.DataCutoffTime, f.Code AS FactoryCode
              FROM [Order] o
              INNER JOIN PlanVersion pv ON pv.Id = o.PlanVersionId
              LEFT JOIN ScheduleRun sr ON sr.Id = pv.SourceScheduleRunId
              LEFT JOIN Factory f ON f.Id = o.FactoryId
              WHERE o.PlanVersionId = @Pv AND o.Id = @Or",
            new { Pv = planVersionId, Or = orderId }, CommandType.Text, DatabaseId.APS, commandTimeout: 10);
        if (header is null || header.Id == 0)
            return new LPS.APS.Core.Dto.StagePlanResultDto { PlanVersionId = planVersionId, OrderId = orderId, Found = false };
        if ((hasD && allowedDomains!.Contains(header.DomainKey ?? "") is false)
            || (hasF && header.FactoryCode is not null && allowedFactories!.Contains(header.FactoryCode) is false))
            return new LPS.APS.Core.Dto.StagePlanResultDto { PlanVersionId = planVersionId, OrderId = orderId, Found = true, ScopeDenied = true };

        var aggs = (await _connectionManager.QueryAsync<StageAggRow>(
            @"SELECT t.StageCode, t.ProductionDepartmentId, pd.DeptName AS ProductionDepartmentName,
                     MIN(t.PlannedStartTime) AS PlannedStart, MAX(t.PlannedEndTime) AS PlannedEnd,
                     COUNT(*) AS TaskCount
              FROM [Task] t
              LEFT JOIN ProductionDepartment pd ON pd.Id = t.ProductionDepartmentId
              WHERE t.PlanVersionId = @Pv AND t.OrderId = @Or
              GROUP BY t.StageCode, t.ProductionDepartmentId, pd.DeptName
              ORDER BY t.StageCode, t.ProductionDepartmentId",
            new { Pv = planVersionId, Or = orderId }, CommandType.Text, DatabaseId.APS, commandTimeout: 20)).ToList();
        var ins = (await _connectionManager.QueryAsync<StageInsRow>(
            @"SELECT t.StageCode, t.ProductionDepartmentId, t.MTS_InstructionNo
              FROM [Task] t
              WHERE t.PlanVersionId = @Pv AND t.OrderId = @Or
                AND t.MTS_InstructionNo IS NOT NULL AND t.MTS_InstructionNo <> ''
              GROUP BY t.StageCode, t.ProductionDepartmentId, t.MTS_InstructionNo",
            new { Pv = planVersionId, Or = orderId }, CommandType.Text, DatabaseId.APS, commandTimeout: 20)).ToList();
        var insByStage = ins.GroupBy(x => (x.StageCode, x.ProductionDepartmentId))
            .ToDictionary(g => g.Key, g => g.Select(x => x.MTS_InstructionNo!).OrderBy(x => x, StringComparer.Ordinal).ToList());

        // R2/R3（11-30 4号位件）：Stage 表=本单**完整工艺链**。
        // 已排 Stage 来自 Task 聚合；链上**未排 Stage**来自 demand-stage 事实（ScheduleExplanationFact，
        // 谓词与 demand-reconciliation 的 ReconWhere **同一三族** UnscheduledSource）。
        // 实测 Task 阶段集 ⊆ 该族阶段集（PV 999679：156/156、PV 999473：5,706/5,706）⇒ 并集可不重不漏。
        // **不取 RoutingStage 作链源**：该族 614 组(单,Stage)中 138 组不在物料生效 RoutingStage（RoutingStage 另有 10 组该族没有）。
        var chainRows = (await _connectionManager.QueryAsync<StageChainRow>(
            @"SELECT f.StageCode,
                     JSON_VALUE(f.EvidenceJson, '$.LogicalDemandKey') AS LogicalDemandKey
              FROM ScheduleExplanationFact f
              WHERE f.PlanVersionId = @Pv AND f.OrderId = @Or
                AND JSON_VALUE(f.EvidenceJson, '$.UnscheduledSource')
                    IN ('UNSCHEDULED_TASK', 'RECONCILIATION_REMAINDER', 'RECONCILIATION_FULLY_SCHEDULED')
                AND f.StageCode IS NOT NULL
              GROUP BY f.StageCode, JSON_VALUE(f.EvidenceJson, '$.LogicalDemandKey')",
            new { Pv = planVersionId, Or = orderId }, CommandType.Text, DatabaseId.APS, commandTimeout: 20)).ToList();
        var demandKeysByStage = chainRows
            .Where(r => r.StageCode is not null)
            .GroupBy(r => r.StageCode!, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => g.Select(x => x.LogicalDemandKey).Where(k => !string.IsNullOrEmpty(k)).Select(k => k!)
                      .Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToList(),
                StringComparer.Ordinal);
        var stageCodesWithTasks = aggs.Where(a => a.StageCode is not null)
            .Select(a => a.StageCode!).ToHashSet(StringComparer.Ordinal);
        var chainOnlyStages = demandKeysByStage.Keys.Where(s => !stageCodesWithTasks.Contains(s)).ToList();

        // 未排 Stage 的生产部门：物料×Stage 默认映射（MaterialStageDeptContext.IsCurrent=1；
        // 实测无重复键、1,314,291 生效行 DefaultProductionDepartmentId 零空；取不到=null 不猜）。
        var chainDeptByStage = new Dictionary<string, (int? Id, string? Name)>(StringComparer.Ordinal);
        if (chainOnlyStages.Count > 0)
        {
            var deptRows = (await _connectionManager.QueryAsync<StageDeptRow>(
                @"SELECT c.StageCode, c.DefaultProductionDepartmentId AS ProductionDepartmentId, pd.DeptName AS ProductionDepartmentName
                  FROM [Order] o
                  JOIN MaterialStageDeptContext c ON c.MaterialId = o.MaterialId AND c.IsCurrent = 1
                  LEFT JOIN ProductionDepartment pd ON pd.Id = c.DefaultProductionDepartmentId
                  WHERE o.PlanVersionId = @Pv AND o.Id = @Or",
                new { Pv = planVersionId, Or = orderId }, CommandType.Text, DatabaseId.APS, commandTimeout: 20)).ToList();
            foreach (var r in deptRows.Where(r => r.StageCode is not null))
                if (!chainDeptByStage.ContainsKey(r.StageCode!))
                    chainDeptByStage[r.StageCode!] = (r.ProductionDepartmentId, r.ProductionDepartmentName);
        }

        var rows = aggs.Where(a => a.StageCode is not null).Select(a =>
        {
            var status = a.PlannedEnd is null ? "UNSCHEDULED"
                : header.CustomerDueDate is null || a.PlannedEnd.Value.Date <= header.CustomerDueDate.Value.Date ? "SCHEDULED"
                : "DELAYED";
            insByStage.TryGetValue((a.StageCode, a.ProductionDepartmentId), out var nos);
            demandKeysByStage.TryGetValue(a.StageCode!, out var keys);
            return new LPS.APS.Core.Dto.StagePlanRowDto
            {
                StageCode = a.StageCode,
                ProductionDepartmentId = a.ProductionDepartmentId,
                ProductionDepartmentName = a.ProductionDepartmentName,
                InstructionNos = nos ?? new List<string>(),
                PlannedStart = a.PlannedStart,
                PlannedEnd = a.PlannedEnd,
                ScheduleStatus = status,
                TaskCount = a.TaskCount,
                StageSource = "TASK",
                DepartmentSource = "TASK",
                DemandKeys = keys ?? new List<string>()
            };
        }).ToList();

        // 链上未排 Stage 出行：计划起止留空＋scheduleStatus=UNSCHEDULED＋taskCount=0（稿第 4 条末句要求完整链）
        foreach (var stage in chainOnlyStages)
        {
            chainDeptByStage.TryGetValue(stage, out var dept);
            demandKeysByStage.TryGetValue(stage, out var keys);
            rows.Add(new LPS.APS.Core.Dto.StagePlanRowDto
            {
                StageCode = stage,
                ProductionDepartmentId = dept.Id,
                ProductionDepartmentName = dept.Name,
                InstructionNos = new List<string>(),
                PlannedStart = null,
                PlannedEnd = null,
                ScheduleStatus = "UNSCHEDULED",
                TaskCount = 0,
                StageSource = "DEMAND_CHAIN",
                DepartmentSource = dept.Id is null ? null : "MATERIAL_STAGE_CONTEXT",
                DemandKeys = keys ?? new List<string>()
            });
        }
        rows = rows.OrderBy(r => r.StageCode, StringComparer.Ordinal)
                   .ThenBy(r => r.ProductionDepartmentId ?? int.MinValue)
                   .ToList();

        return new LPS.APS.Core.Dto.StagePlanResultDto
        { PlanVersionId = planVersionId, OrderId = orderId, Found = true, Rows = rows };
    }

    private sealed class TreeHeaderRow
    {
        public long Id { get; set; }
        public string? OrderNo { get; set; }
        public string? OrderType { get; set; }
        public string? MaterialCode { get; set; }
        public int? MaterialId { get; set; }
        public long? OrderCanonicalId { get; set; }
        public DateTime? CustomerDueDate { get; set; }
        public string? Status { get; set; }
        public string? DomainKey { get; set; }
        public string? PlanVersionStatus { get; set; }
        public DateTime? DataCutoffTime { get; set; }
        public string? FactoryCode { get; set; }
    }

    private sealed class TreeEdgeRow
    {
        public long ParentTaskId { get; set; }
        public long ChildTaskId { get; set; }
        public int Depth { get; set; }
        public decimal Quantity { get; set; }
        public string? Uom { get; set; }
        public string? PeggingType { get; set; }
        public int? LeadTimeDays { get; set; }
        public bool IsCrossDomain { get; set; }
        public string? AllocationReason { get; set; }
    }

    private sealed class TreeShareRow
    {
        public long TaskId { get; set; }
        public decimal? OwnShareQty { get; set; }
        public int ShareRootCount { get; set; }
    }

    private sealed class TreeNamedRow
    {
        public long TaskId { get; set; }
        public string? TaskNo { get; set; }
        public string? InstructionNo { get; set; }
        public int MaterialId { get; set; }
        public string? MaterialCode { get; set; }
        public string? MaterialName { get; set; }
        public string? MaterialType { get; set; }
        public string? StageCode { get; set; }
        public int OperationSeq { get; set; }
        public string? OperationName { get; set; }
        public int? ProductionDepartmentId { get; set; }
        public string? ProductionDepartmentName { get; set; }
        public int? ResourceId { get; set; }
        public string? ResourceCode { get; set; }
        public string? ResourceName { get; set; }
        public int? ManualSlotId { get; set; }
        public string? ManualSlotCode { get; set; }
        public decimal Quantity { get; set; }
        public string Uom { get; set; } = string.Empty;
        public DateTime? PlannedStart { get; set; }
        public DateTime? PlannedEnd { get; set; }
        public string Status { get; set; } = string.Empty;
        public bool IsLocked { get; set; }
        public string? MesWorkOrderNo { get; set; }
        public bool OwnRootOrder { get; set; }
    }

    /// <summary>
    /// 延期小时（与旧 SQL `DATEDIFF(MINUTE, CAST(due AS datetime2), completion)/60.0` 等价）：
    /// 仅当 completion 的**日期** &gt; due 的**日期**时给值（Q1 日期口径）；未排/未延期=null（两态不混）。
    /// DTO 的 CustomerDueDate 为非空 DateTime，库内 NULL 会落成 0001-01-01，此处按 null 处理（等价 SQL 的 IS NOT NULL 判据）。
    /// </summary>
    private static decimal? CalcDelayHours(DateTime? completion, DateTime due)
    {
        if (completion is null) return null;
        if (due == default) return null;
        if (completion.Value.Date <= due.Date) return null;
        var minutes = (long)Math.Floor((completion.Value - due).TotalMinutes);
        return minutes / 60m;
    }

    /// <summary>两段式富化行：订单预计完成（MAX(PlannedEndTime) 按 OrderId 聚合）</summary>
    private sealed class OrderPlannedCompletionRow
    {
        public long OrderId { get; set; }
        public DateTime? PlannedCompletion { get; set; }
    }

    /// <summary>两段式富化行：订单主要原因码（15 码白名单内 ImpactHours 最大者）</summary>
    private sealed class OrderSupplyGapRow
    {
        public long OrderId { get; set; }
        public int GapCount { get; set; }
        public decimal GapQty { get; set; }
    }

    /// <summary>晚到三态聚合行（12-07 R1 甲口径；EtaN 供注释级核对，不进响应）。</summary>
    private sealed class OrderLateRow
    {
        public long OrderId { get; set; }
        public int EtaN { get; set; }
        public int LateN { get; set; }
        public int StockN { get; set; }
        public int UndetN { get; set; }
    }

    /// <summary>12-16 阶段名映射行（ext_MES_StageDict，31 行小字典）。</summary>
    private sealed class StageNameRow
    {
        public string? StageCode { get; set; }
        public string? StageName { get; set; }
    }

    /// <summary>
    /// 12-14 P02「排产问题概要」查询段单源（Owner 批准乙案）：源=ScheduleExplanationFact，三查询走 IX_SEF_Order──
    ///   计数（ERROR=未排净记录/WARN）＋逐单 ERROR 码分布（双源：列优先→备注 UpstreamReasonCode，§5.3 闸设计）
    ///   ＋含成品量（12-14 晚 Owner 批准：evidence 物料=订单本体 MaterialId 认成品，**不按 FINAL_ 前缀猜**）；
    ///   DOMAIN 对账行 ObjectType='ORDER' 天然排除；无解释行的订单⇒键省略=未提供（≠0）。
    /// 列表与详情共用（12-15 Q1 裁①）；`ids` 为逗号单号列表（详情传单值即可）。
    /// </summary>
    private sealed class ScheduleIssueMaps
    {
        public Dictionary<long, OrderIssueCountRow> IssueById = new();
        public Dictionary<long, List<OrderIssueReasonRow>> ReasonByKey = new();
        public Dictionary<long, decimal> FinalQtyById = new();
    }

    private async Task<ScheduleIssueMaps> QueryScheduleIssueMapsAsync(int planVersionId, string ids, CancellationToken ct)
    {
        var maps = new ScheduleIssueMaps();
        if (string.IsNullOrWhiteSpace(ids)) return maps;
        // ⚠12-15 纠偏（P16459080 案认账）：ERROR 行分两族——带 UnscheduledQty>0 的是**真未排净**（B8 闭合账），
        //   无该字段的（RESOURCE_CAPACITY_WAIT 等 45,677 行/版）是**排上了但被顶晚**的原因记录——
        //   「没排上笔数」只数前者；后者属「计划风险」语义（E 段），不混入。
        maps.IssueById = (await _connectionManager.QueryPooledHeavyAsync<OrderIssueCountRow>(
            @"SELECT f.OrderId AS OrderId,
                     SUM(CASE WHEN f.Severity = 'ERROR' AND TRY_CAST(JSON_VALUE(f.EvidenceJson, N'$.UnscheduledQty') AS decimal(18,4)) > 0 THEN 1 ELSE 0 END) AS ErrN,
                     SUM(CASE WHEN f.Severity = 'WARN' AND TRY_CAST(JSON_VALUE(f.EvidenceJson, N'$.UnscheduledQty') AS decimal(18,4)) > 0 THEN 1 ELSE 0 END) AS WarnN
              FROM ScheduleExplanationFact f
              WHERE f.PlanVersionId = @PlanVersionId AND f.ObjectType = 'ORDER'
                AND f.OrderId IN (SELECT CAST(value AS bigint) FROM STRING_SPLIT(@Ids, ','))
              GROUP BY f.OrderId
              OPTION (RECOMPILE)",
            new { PlanVersionId = planVersionId, Ids = ids },
            CommandType.Text, DatabaseId.APS, commandTimeout: 30))
            .Where(r => r.OrderId is not null)
            .ToDictionary(r => r.OrderId!.Value);
        maps.ReasonByKey = (await _connectionManager.QueryPooledHeavyAsync<OrderIssueReasonRow>(
            @"SELECT x.OrderId AS OrderId, x.CODE AS Code, COUNT(*) AS N
              FROM (
                SELECT f.OrderId,
                       CASE WHEN NULLIF(f.ReasonCode, N'') IS NOT NULL THEN f.ReasonCode
                            ELSE NULLIF(JSON_VALUE(f.EvidenceJson, N'$.UpstreamReasonCode'), N'') END AS CODE
                FROM ScheduleExplanationFact f
                WHERE f.PlanVersionId = @PlanVersionId AND f.ObjectType = 'ORDER' AND f.Severity = 'ERROR'
                  AND f.OrderId IN (SELECT CAST(value AS bigint) FROM STRING_SPLIT(@Ids, ','))
                  -- 主因同样只取真未排净族（无 U 字段的顶晚原因不充「没排上主因」）
                  AND TRY_CAST(JSON_VALUE(f.EvidenceJson, N'$.UnscheduledQty') AS decimal(18,4)) > 0) x
              WHERE x.CODE IS NOT NULL
              GROUP BY x.OrderId, x.CODE
              OPTION (RECOMPILE)",
            new { PlanVersionId = planVersionId, Ids = ids },
            CommandType.Text, DatabaseId.APS, commandTimeout: 30))
            .Where(r => r.OrderId is not null && !string.IsNullOrWhiteSpace(r.Code))
            .GroupBy(r => r.OrderId!.Value)
            .ToDictionary(g => g.Key, g => g.ToList());
        maps.FinalQtyById = (await _connectionManager.QueryPooledHeavyAsync<OrderIssueFinalRow>(
            @"SELECT f.OrderId AS OrderId,
                     SUM(ISNULL(TRY_CAST(JSON_VALUE(f.EvidenceJson, N'$.UnscheduledQty') AS decimal(18,4)), 0)) AS Qty
              FROM ScheduleExplanationFact f
              JOIN [Order] oo ON oo.Id = f.OrderId AND oo.PlanVersionId = f.PlanVersionId
              WHERE f.PlanVersionId = @PlanVersionId AND f.ObjectType = 'ORDER' AND f.Severity = 'ERROR'
                AND f.OrderId IN (SELECT CAST(value AS bigint) FROM STRING_SPLIT(@Ids, ','))
                AND TRY_CAST(JSON_VALUE(f.EvidenceJson, N'$.MaterialId') AS int) = oo.MaterialId
              GROUP BY f.OrderId
              OPTION (RECOMPILE)",
            new { PlanVersionId = planVersionId, Ids = ids },
            CommandType.Text, DatabaseId.APS, commandTimeout: 30))
            .Where(r => r.OrderId is not null && r.Qty > 0m)
            .ToDictionary(r => r.OrderId!.Value, r => r.Qty ?? 0m);
        return maps;
    }

    /// <summary>赋值段单源：本单在解释账有无行决定出键；主因双源+优先级单源在 <see cref="ScheduleReasonDisplay"/>。</summary>
    private static void ApplyScheduleIssue(OrderListItemDto item, ScheduleIssueMaps maps)
    {
        if (!maps.IssueById.TryGetValue(item.Id, out var iss)) return;
        item.SchedulingErrorCount = iss.ErrN;
        item.SchedulingWarnCount = iss.WarnN;
        if (maps.ReasonByKey.TryGetValue(item.Id, out var rs) && rs.Count > 0)
        {
            var top = ScheduleReasonDisplay.PickPrimary(rs.Select(x => (x.Code ?? string.Empty, x.N)));
            item.SchedulingPrimaryReasonCode = top;
            item.SchedulingPrimaryReason = ScheduleReasonDisplay.Map(top);
        }
        if (maps.FinalQtyById.TryGetValue(item.Id, out var fq) && fq > 0m)
            item.SchedulingFinishedGoodUnscheduledQty = fq;
    }

    /// <summary>12-14 P02 排产问题概要行（解释账聚合；ErrN=未排净记录数，非"技术错误数"）。</summary>
    private sealed class OrderIssueCountRow
    {
        public long? OrderId { get; set; }
        public int ErrN { get; set; }
        public int WarnN { get; set; }
    }

    private sealed class OrderIssueReasonRow
    {
        public long? OrderId { get; set; }
        public string? Code { get; set; }
        public int N { get; set; }
    }

    /// <summary>12-14 晚：含成品未排量行（evidence 物料=订单本体 MaterialId）。</summary>
    private sealed class OrderIssueFinalRow
    {
        public long? OrderId { get; set; }
        public decimal? Qty { get; set; }
    }

    private sealed class OrderStagePairRow
    {
        public long OrderId { get; set; }
        public string? StageCode { get; set; }
    }

    private sealed class OrderExecDeptRow
    {
        public long OrderId { get; set; }
        public string? DeptCode { get; set; }
    }

    private sealed class OrderReasonRow
    {
        public long OrderId { get; set; }
        public string ReasonCode { get; set; } = string.Empty;
    }
    private sealed class BomLinkRow
    {
        public string? OrderNo { get; set; }
        public string? BatchNo { get; set; }
        public string? ResolvedBomNo { get; set; }
        public long? RepWorksetId { get; set; }
        public int? RequestDetailId { get; set; }
        public string? LinkStatus { get; set; }
        public string? ErrorMessage { get; set; }
        public DateTime? SyncedAt { get; set; }
    }

    private sealed class BomWorksetRow
    {
        public string? Path { get; set; }
        public string? ParentMaterialCode { get; set; }
        public string? ChildMaterialCode { get; set; }
        public decimal? Quantity { get; set; }
        public int? Level { get; set; }
        public string? ChildProcRefCode { get; set; }
        public string? ChildRequiredStageCode { get; set; }
        public string? ChildRequiredFactory { get; set; }
    }

    /// <summary>承接侧需求厂行（12-07 R1：物料 → PSA 需求厂唯一值＋去重数；R2：＋承接仓码集合）。</summary>
    private sealed class HandoverFacRow
    {
        public string? MaterialCode { get; set; }
        public string? Fac { get; set; }
        public int Nf { get; set; }
        public string? Whs { get; set; }
    }

    /// <summary>Factory 主档行（需求厂 code→Id，拼合并需求关联键用；与订单/PSA 同一主档）。</summary>
    private sealed class FactoryCodeRow
    {
        public string? Code { get; set; }
        public int Id { get; set; }
    }

    /// <summary>A34 证据行（层②：DemandKey 组键＋EvidenceJson 原文，JSON 解析交 A34BindingRefMapper）。</summary>
    private sealed class A34EvidenceRow
    {
        public string? DemandKey { get; set; }
        public string? EvidenceJson { get; set; }
    }

    private sealed class BomMaterialRow
    {
        public string? MaterialCode { get; set; }
        public string? MaterialName { get; set; }
        public string? Uom { get; set; }
    }

    /// <summary>仓码→仓名解析行（ext_MES_ProcessCode_View）。</summary>
    private sealed class WarehouseCodeNameRow
    {
        public string? Code { get; set; }
        public string? Name { get; set; }
    }

    private sealed class StageAggRow
    {
        public string? StageCode { get; set; }
        public int? ProductionDepartmentId { get; set; }
        public string? ProductionDepartmentName { get; set; }
        public DateTime? PlannedStart { get; set; }
        public DateTime? PlannedEnd { get; set; }
        public int TaskCount { get; set; }
    }

    private sealed class StageInsRow
    {
        public string? StageCode { get; set; }
        public int? ProductionDepartmentId { get; set; }
        public string? MTS_InstructionNo { get; set; }
    }

    /// <summary>R8（11-30）：分组键映射行（闭包全量 TaskId → 分组属性原值）。</summary>
    private sealed class NodeGroupRow
    {
        public long TaskId { get; set; }
        public string? GroupKey { get; set; }
    }

    /// <summary>R3（11-30）：demand-stage 事实行（一 Stage 可对应多个 LogicalDemandKey）。</summary>
    private sealed class StageChainRow
    {
        public string? StageCode { get; set; }
        public string? LogicalDemandKey { get; set; }
    }

    /// <summary>R2（11-30）：物料×Stage 默认部门（MaterialStageDeptContext.IsCurrent=1）。</summary>
    private sealed class StageDeptRow
    {
        public string? StageCode { get; set; }
        public int? ProductionDepartmentId { get; set; }
        public string? ProductionDepartmentName { get; set; }
    }

}
