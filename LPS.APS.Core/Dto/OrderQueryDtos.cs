namespace LPS.APS.Core.Dto;

/// <summary>
/// 订单查询列表DTO
///
/// ⚠️ JSON 键名（跨语言调用方必读）：`Program.cs` 全局使用 <c>JsonNamingPolicy.CamelCase</c>
/// + <c>WhenWritingNull</c>（null 字段**整个键省略**，不是返回 null）。
/// CamelCase 策略按「词」切分，**全大写缩写段只小写首字母**，故：
///   <c>MTS_InstructionNo</c> → <c>mtS_InstructionNo</c>（**不是** mts_InstructionNo）
///   <c>BOMNO</c> → <c>bomno</c>；<c>UOM</c> → <c>uom</c>
/// 新增任何 MTS_/ERP_/APS_ 前缀属性都会遵循同一规律，请同步更新本文档与前端类型。
/// </summary>
public sealed class OrderListItemDto
{
    public long Id { get; init; }
    public int PlanVersionId { get; init; }

    /// <summary>订单规范化 ID（v5.0.34；跨 PlanVersion/Domain 稳定，EXPEDITE §10A.1 D00 需求订单标识，B4 补齐透传）。JSON: orderCanonicalId</summary>
    public long? OrderCanonicalId { get; init; }

    /// <summary>JSON: orderNo</summary>
    public string OrderNo { get; init; } = string.Empty;

    /// <summary>JSON: orderType（实库值 PRODUCTION_INSTRUCTION / SALES_ORDER，非受控枚举）</summary>
    public string OrderType { get; init; } = string.Empty;

    /// <summary>JSON: materialCode</summary>
    public string MaterialCode { get; init; } = string.Empty;

    /// <summary>JSON: materialId</summary>
    public int MaterialId { get; init; }

    /// <summary>A6（11-21 4号位件）：标准 Material 分类原值（FINISHED_GOOD/SEMI_FINISHED/ASSY/RAW_MATERIAL/MFG）；
    /// 禁由品番前缀推断（0号位 11-20 裁）；主数据缺行 ⇒ null=未提供。JSON: materialType</summary>
    public string? MaterialType { get; init; }

    /// <summary>OR3 丙（11-24 3号位 裁）：该订单窗内各工序执行部门 DeptCode 去重集合（多值、序稳定；无 Task=空）。
    /// 排产事实侧（Task.ProductionDepartmentId→DeptCode）；**可见性不收窄（丙）**，本列仅告知。
    /// 可变属性=两段式富化写入（同 plannedCompletionTime 族）。JSON: execDepartmentCodes</summary>
    public List<string> ExecDepartmentCodes { get; set; } = new();

    // ── 仓库类型分类（Owner 11-29 指令）：Order.SourceMasterID→Master(MasterID).Warehouse→ProcessCode。
    // FG/WIP 的"物料大分类"显示口径由此替代（materialType 原键保留不动，本组为新增）。──
    /// <summary>ERP 主数据仓码（Master.Warehouse）。JSON: warehouseCode</summary>
    public string? WarehouseCode { get; init; }
    /// <summary>仓属性原值 AC/M/ZP/BP/XC/KS/BS/ST…（ProcessCode.ERPProperty）。JSON: erpProperty</summary>
    public string? ErpProperty { get; init; }
    /// <summary>仓角色原值（ProcessCode.WarehouseRole，如 原材料库/现场库/出口库…）。JSON: warehouseRole</summary>
    public string? WarehouseRole { get; init; }
    /// <summary>分类显示串：AC→中间库/M→M库/ZP→出口制品库/BP→出口部品库，其余=WarehouseRole；两段皆空=null=未提供。JSON: warehouseCategory</summary>
    public string? WarehouseCategory { get; init; }

    /// <summary>P02 R4（11-29 4号位件）：品名（Material.MaterialName；已有 JOIN 上多投影一列）。JSON: materialName</summary>
    public string? MaterialName { get; init; }

    // ── P02 R1（11-29）：行级摘要三组（页级批量聚合写入；R3 两态——事实为零给 0、无该类数据省略键）──
    /// <summary>供给缺口行数＝该根订单 PSA 行中 DemandQty&gt;AllocatedQty 的行数；PV 无 PSA 批⇒null=未提供。JSON: supplyGapCount</summary>
    public int? SupplyGapCount { get; set; }
    /// <summary>供给缺口量＝Σ(DemandQty−AllocatedQty)（仅缺口行）。JSON: supplyGapQty</summary>
    public decimal? SupplyGapQty { get; set; }
    /// <summary>**晚到行数**（12-07 R1 甲口径）：承接行 `ETA IS NOT NULL` 且该需求节点需用日可得
    /// （A34 `BindingRefs[].NeedBy` 按节点键 `ORDER_{RootOrderId}_{MaterialCode}_{需求厂Id}` 取**最早值**）
    /// 且 `ETA &gt; NeedBy` 的行数。PV 无 PSA 批⇒null。⚠️ 须与 <see cref="SupplyLateUndeterminedCount"/>
    /// 并读：当前批 judged≈0（ETA 集中在原料层、A34 无原料行⇒不可判），**late=0 且 undet&gt;0 时页面须显"待定"**，
    /// 不得渲染成"全量准时"。原注（ETA 全空/需用日全库无源，D05-03）自新批 999725 起前提已变：ETA 17,123/767,879、
    /// A34 BindingRefs 50,962/50,962 全有值。JSON: supplyLateCount</summary>
    public int? SupplyLateCount { get; set; }
    /// <summary>晚到**不可判定行数**＝承接行数 − 在库即用 − 判晚 − 判准（单侧缺/两侧皆缺计入）。
    /// **12-16 Owner 裁（P17073969 案）**：库存（INVENTORY）承接行=在库即用、无"到货"概念，
    /// **划出待定分母**改由 <see cref="SupplyStockOnHandCount"/> 单列——显示建议「0 笔迟到（N 笔在库即用 · M 笔暂无法判断）」
    /// （M=本键）。JSON: supplyLateUndeterminedCount</summary>
    public int? SupplyLateUndeterminedCount { get; set; }
    /// <summary>12-16 Owner 裁：**在库即用行数**（SupplyType=INVENTORY 的承接行，货已在库、不参与迟到判定）。
    /// 键随晚到两键同出（订单无承接行⇒整组省略=未提供≠0）。JSON: supplyStockOnHandCount</summary>
    public int? SupplyStockOnHandCount { get; set; }

    // ── 12-14 P02「排产问题概要」（Owner 批准乙案：源=ScheduleExplanationFact，1/2号位 不改码）──
    /// <summary>该订单**未排净问题记录数**（`ObjectType=ORDER ∧ Severity=ERROR` 行数；ERROR 现语义=
    /// **确有未排净量 U&gt;0，业务未排≠系统错误**——1号位 12-14 澄清）。本单在解释账无行⇒null=未提供（≠0）。
    /// 跳转明细= P08 异常解释页（既有接口）。JSON: schedulingErrorCount</summary>
    public int? SchedulingErrorCount { get; set; }
    /// <summary>警告级条数（同族 WARN）。JSON: schedulingWarnCount</summary>
    public int? SchedulingWarnCount { get; set; }
    /// <summary>主因存储码（双源：`ReasonCode` 列优先，空则 `EvidenceJson.$.UpstreamReasonCode`——乙案闸下
    /// 域外码本就留备注，§5.3 在案；`ObjectType=DOMAIN` 对账行不入）。多码取优先级首见；
    /// 全空⇒null。词表与显示名映射在 5号位 读面（存储码不动）。JSON: schedulingPrimaryReasonCode</summary>
    public string? SchedulingPrimaryReasonCode { get; set; }
    /// <summary>主因中文显示名（13 码映射表，P02/P08/导出共用单源；12-14 晚 Owner 令全口语化，
    /// 如「一开始就没排进生产计划」「在等机台腾出时间」）。JSON: schedulingPrimaryReason</summary>
    public string? SchedulingPrimaryReason { get; set; }
    /// <summary>12-14 晚 Owner 批准：该单未排记录中**属于订单自身成品物料**（判定=解释行 evidence 物料 Id＝
    /// `[Order].MaterialId`，**按订单本体认、不按 FINAL_ 前缀猜**——11-10 前缀非判据定案）的未排合计量。
    /// &gt;0 时页面追加警示段「（含成品 X 件）」——成品没排上=交期直接悬着，比件未排重；
    /// 无此类行⇒键省略（不是 0）。JSON: schedulingFinishedGoodUnscheduledQty</summary>
    public decimal? SchedulingFinishedGoodUnscheduledQty { get; set; }

    /// <summary>Stage 数＝该订单物料生效 RoutingStage 阶段集去重数；无路由行⇒null=未提供（550/3,513 料实证）。JSON: stageCount</summary>
    public int? StageCount { get; set; }
    /// <summary>已排 Stage 数——**12-16 口径对齐（P17073969 案）**：只数**路由内**的任务阶段去重
    /// （旧=Task 全集，路由外跨厂任务混入致"共1道｜已排2"）；恒等式 总=已排+未排 恒成立；
    /// 无路由⇒null（与 stageCount 同进退）。路由外阶段见 outRouteStageNames。JSON: scheduledStageCount</summary>
    public int? ScheduledStageCount { get; set; }
    /// <summary>未排 Stage 数＝路由阶段集与已排集之差集大小；stageCount null⇒null。JSON: unscheduledStageCount</summary>
    public int? UnscheduledStageCount { get; set; }
    /// <summary>12-16 Owner 令：**已排阶段中文名**（ext_MES_StageDict 单源，同 P05 stageName；字典未命中回显原码；
    /// 码升序稳定）。页面用名字替代裸码渲染。JSON: scheduledStageNames</summary>
    public List<string>? ScheduledStageNames { get; set; }
    /// <summary>12-16：未排阶段中文名数组；无路由⇒null。JSON: unscheduledStageNames</summary>
    public List<string>? UnscheduledStageNames { get; set; }
    /// <summary>12-16：**路由外任务阶段**中文名（跨厂协作/挂起路由等，恒等式外的信息不丢；空数组=无）。
    /// 页面建议折叠显示「另有 N 道路由外任务」+悬停列名。JSON: outRouteStageNames</summary>
    public List<string> OutRouteStageNames { get; set; } = new();

    /// <summary>客户名称（v24 有值率 59.9%；缺失源于 ERP 源头未带）。JSON: customerName</summary>
    public string? CustomerName { get; init; }

    /// <summary>JSON: customerSegment</summary>
    public string? CustomerSegment { get; init; }

    /// <summary>JSON: factoryCode</summary>
    public string? FactoryCode { get; init; }

    /// <summary>JSON: factoryId</summary>
    public int FactoryId { get; init; }

    /// <summary>JSON: productFamilyCode</summary>
    public string? ProductFamilyCode { get; init; }

    /// <summary>JSON: domainKey</summary>
    public string? DomainKey { get; init; }

    /// <summary>JSON: quantity</summary>
    public decimal Quantity { get; init; }

    /// <summary>JSON: uom</summary>
    public string UOM { get; init; } = string.Empty;

    /// <summary>客户交期（现要求完成入成品仓日期）。JSON: customerDueDate</summary>
    public DateTime CustomerDueDate { get; init; }

    /// <summary>12-15 Owner 拆列：<c>[Order].OriginalDueDate</c>＝原始纳期（客户最初要求交期，冻结 07:2835；
    /// MTS 单=customerDueDate；销售单填充 100%）——页面列「原纳期（入物流日）」，与 customerDueDate 并排，
    /// 不同即代表接单后改期（999725 实测 15,337 单）。无值⇒null=未提供。JSON: originalDueDate</summary>
    public DateTime? OriginalDueDate { get; init; }

    /// <summary>
    /// APS 承诺交期（冻结 07:3608，属 APS 计算产物）。
    /// ⚠️ 当前无写入方，实库恒 NULL ⇒ 受 WhenWritingNull 影响，**该键在响应中不出现**。JSON: promisedDate
    /// </summary>
    public DateTime? PromisedDate { get; init; }

    /// <summary>JSON: priority</summary>
    public int Priority { get; init; }

    /// <summary>
    /// 订单状态（<c>[Order].Status</c>）。两表属不同语义层，各按自身冻结值域：
    /// 07:3506/§4.1（<c>Order_Canonical</c>，ERP 准入）= 三值 <c>OPEN/CLOSED/CANCELLED</c>；
    /// 07:3611/§4.3（<c>[Order]</c>，APS 订单生命周期）= 六值 <c>NEW/PLANNED/CONFIRMED/IN_PROGRESS/COMPLETED/CANCELLED</c>。
    /// 07:3521 的禁令限定于 <c>Order_Canonical</c> 的当前准入判断，不约束 <c>[Order]</c> 六值域。
    /// 写入：<c>sp_SyncOrdersToPartitionTable</c> 只搬 <c>WHERE oc.Status='OPEN'</c> 的行，并显式写 <c>N'PLANNED'</c>（不再透传 oc.Status）；
    /// 其余五值当前无产出路径 ⇒ 筛选按 <c>PLANNED</c> 与历史 <c>Open</c> 渲染，勿为未实现状态建下拉。
    /// 实库事实：新行 <c>PLANNED</c>；PV2/PV5/PV24 历史行 <c>Open</c>（CI 等价，不再批量改写）；PV157 一行 <c>CONFIRMED</c>（集成测试夹具残留）。
    /// JSON: status
    /// </summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>延迟状态。冻结 07:2666 值域 ON_TIME/FIRST_DELAY/REPEATED_DELAY（V1 超期均记 FIRST_DELAY）。JSON: delayStatus</summary>
    public string? DelayStatus { get; init; }

    /// <summary>
    /// 需求成熟度。冻结 07:244 明确 **V1 严格 NULL：禁止从任何字段临时推断**。
    /// ⇒ 实库恒 NULL，该键在响应中**永不出现**，调用方勿据此建列。JSON: demandMaturityStatus
    /// </summary>
    public string? DemandMaturityStatus { get; init; }

    /// <summary>
    /// 生产指示号（PI 物理身份）。
    /// ⚠️ JSON 键为 <c>mtS_InstructionNo</c>（CamelCase 对 MTS_ 前缀只小写首字母），**不是** mts_InstructionNo。
    /// </summary>
    public string? MTS_InstructionNo { get; init; }

    /// <summary>BOM 号。JSON: bomno</summary>
    public string? BOMNO { get; init; }

    /// <summary>
    /// APS 预计完成时间 = 该订单在当前版本全部 Task 的 MAX(PlannedEndTime)（后端算，冻结 01:1908 第 2 项；
    /// 13 §十一 前端禁算排程）。无 Task/未排 → null（WhenWritingNull 下键省略）。JSON: plannedCompletionTime。
    /// 10-31 性能改造（4号位 R2-b 两段式）：本字段与 DelayHours/PrimaryReasonCode 由「分页后批量富化」赋值，
    /// 故三属性由 init 改为 set（仍只在本 Repository 内赋值，无外部写入点）。
    /// </summary>
    public DateTime? PlannedCompletionTime { get; set; }

    /// <summary>
    /// 延期时长（自然小时）：仅当 预计完成日期 > CustomerDueDate（Q1 日期口径，与甘特/summary/candidate 同判据家族）
    /// 时有值；未延期/未排 = null（两态不混）。JSON: delayHours
    /// </summary>
    public decimal? DelayHours { get; set; }

    /// <summary>
    /// 主要原因码 = 该订单 Explanation 事实中 ImpactHours 最大、且**属于冻结 07:4937 权威 15 码白名单**的 ReasonCode
    /// （4号位 10-19 U2：库内存在 BATCH_POLICY_MISSING/中文Phase 等非冻结形态，07:4935 门禁不作正式原因——
    /// 白名单外一律不透出）。null = 无可用原因（≠无问题）。前端可去掉「待核对」降级（后端已把门）。JSON: primaryReasonCode
    /// </summary>
    public string? PrimaryReasonCode { get; set; }

    /// <summary>
    /// 计划派生延期判定（冻结 01 §64 唯一业务判定；4号位 11-02 口径函 Q1 定稿）。JSON: riskLevel
    /// `DELAYED` = 本版本有 Task 且 MAX(PlannedEndTime) 的**日期** > CustomerDueDate（Q1 日期口径，与 delayHours 同判据家族）；
    /// `ON_TRACK` = 本版本有 Task 且未超交期（按期/提前同归此值；"提前 N 天"是展示文案非第二判定）；
    /// **缺键 = 本版本无 Task（未排产/不可判定）⇒ 前端不得渲染成"未延迟"**。
    /// `AT_RISK`（07 §八.2 三值之一）V1 无权威源**不出**——风险判定属 OrderScheduleSummary 实体（该表当前空、写方未产出），不造假。
    /// ⚠ 与 delayStatus 无关：delayStatus=订单入库期 ERP 独立维度（07:2688），与计划派生判定同屏必打架（11-02 函根因）；本字段由富化赋值（set 同前三字段理由）。
    /// </summary>
    public string? RiskLevel { get; set; }
}

/// <summary>
/// 订单详情DTO（含Pegging和生产计划）
/// </summary>
public sealed class OrderDetailDto
{
    /// <summary>订单基本信息</summary>
    public OrderListItemDto Order { get; init; } = new();

    /// <summary>Pegging承接列表</summary>
    public List<OrderPeggingDto> Pegging { get; init; } = new();

    /// <summary>生产计划（FinalTask）列表</summary>
    public List<OrderTaskDto> Tasks { get; init; } = new();
}

/// <summary>
/// 订单Pegging承接DTO
/// </summary>
public sealed class OrderPeggingDto
{
    public long AllocationSequence { get; init; }
    public string MaterialCode { get; init; } = string.Empty;
    public decimal AllocatedQty { get; init; }
    public string SupplyType { get; init; } = string.Empty;
    public string? SupplyFactoryCode { get; init; }
    public string? SupplyWarehouseCode { get; init; }
    /// <summary>P07（12-01）：**仓名**——`SupplyWarehouseCode → ext_MES_ProcessCode_View.processname`
    /// 只读解析（与供给追溯页同一字典/同一解析口径，268 条、治理端同源）；码空或字典未命中=null（页面「未提供」）。
    /// **不是从订单仓/物料仓推断**（订单侧仓类型分类另走 OrderQuery 的 WarehouseCategory 口径，勿混用）。</summary>
    public string? SupplyWarehouseName { get; set; }
    public string? ERPProperty { get; init; }
    public string? SupplyDocumentNo { get; init; }
    public string? SupplyDocumentType { get; init; }
    public DateTime? ETA { get; init; }
    /// <summary>12-14 起 WIP 行由 APS 排产计划回填（见 AvailableTimeSource）。</summary>
    public DateTime? KnownAvailableTime { get; set; }
    /// <summary>可用时间来源标：`PLAN`=WIP 计划完成时点（非承诺）；null=源列原值。</summary>
    public string? AvailableTimeSource { get; set; }
    public string? CommitmentStatus { get; init; }
    public string? SupplyMode { get; init; }
}

/// <summary>
/// 订单生产计划（FinalTask）DTO
/// </summary>
public sealed class OrderTaskDto
{
    public long TaskId { get; init; }
    public string TaskNo { get; init; } = string.Empty;
    public string? OperationCode { get; init; }
    public int OperationSeq { get; init; }
    /// <summary>工序名（`Task.OperationName` 原值；O34 三元唯一命中才落，未命中=NULL）。
    /// **不是** OperationCode 的中文名推断。</summary>
    public string? OperationName { get; init; }
    /// <summary>大工艺码（`Task.StageCode`，与 P02/P05 同一 `StageDict` 命名空间）。</summary>
    public string? StageCode { get; init; }
    /// <summary>大工艺名（`ext_MES_StageDict.StageName`，只读解析；未命中=NULL）。</summary>
    public string? StageName { get; init; }
    /// <summary>物料编码（`Task.MaterialId → Material.MaterialCode`）。</summary>
    public string? MaterialCode { get; init; }
    /// <summary>物料品名（`Material.MaterialName`）。</summary>
    public string? MaterialName { get; init; }
    /// <summary>设备资源码（`Task.ResourceId → Resource.ResourceCode`）。
    /// **空=该行不是设备工序**（人工槽 S3c：合成 ResourceId 已拆回 `ResourceId=NULL`+`ManualSlotId`），
    /// 见 <see cref="ResourceKind"/>；≠「未分配资源」。</summary>
    public string? ResourceCode { get; init; }
    /// <summary>设备资源名（`Resource.ResourceName`）。</summary>
    public string? ResourceName { get; init; }
    /// <summary>人工槽槽号（`Task.ManualSlotId`；设备工序=NULL）。</summary>
    public int? ManualSlotId { get; init; }
    /// <summary>人工槽槽码（`ManualCapacitySlot.SlotCode`）。</summary>
    public string? ManualSlotName { get; init; }
    /// <summary>资源配置三态：`DEVICE`（有 `ResourceId`）/`MANUAL_SLOT`（人工槽）/
    /// `NONE`（两者皆无）。**恒有值**，供页面决定"资源列"渲染哪一列（Code 还是槽码）。</summary>
    public string ResourceKind { get; init; } = string.Empty;
    /// <summary>C 桶 Stage 执行批键（`Task.StageExecutionBatchDraftKey`；A/B 桶=NULL）。</summary>
    public string? StageExecutionBatchKey { get; init; }
    /// <summary>Stage 执行批数量（`Task.StageExecutionBatchQty`；可空列原值）。</summary>
    public decimal? StageExecutionBatchQty { get; init; }
    public decimal Quantity { get; init; }
    public decimal? PlannedProcessQty { get; init; }
    public DateTime? PlannedStartTime { get; init; }
    public DateTime? PlannedEndTime { get; init; }
    public decimal? Duration { get; init; }
    public string Status { get; init; } = string.Empty;
    /// <summary>关键路径（`Task.IsCriticalPath`，EX-T05 绑定链回溯产物）。
    /// **非空 bool**：`false`=已判定且不在关键链，不是"未判定"、更不是空值。</summary>
    public bool IsCriticalPath { get; init; }
    /// <summary>锁定（`Task.IsLocked`）。当前写侧恒 <c>false</c>（人工保护/锁定能力在 V1.1），
    /// `false` 表示"该能力尚未启用"，不是"未锁定判定"。</summary>
    public bool IsLocked { get; init; }
    public string? MTS_InstructionNo { get; init; }
}

/// <summary>
/// 订单口径可选值（facets）——**R4，11-12 4号位《订单需求计划页改版》件**：
/// 与列表同一套筛选参数+同一范围收窄，返回各维「可选值→命中条数」，供下拉显示「北京工厂（4,081）」。
/// 编码↔中文名不在本端点职责（工厂/产品族用 3号位 governance 既有端点，避免两处真相）。
/// </summary>
public sealed class OrderFacetsDto
{
    public int PlanVersionId { get; init; }
    public List<OrderFacetItemDto> CustomerNames { get; init; } = new();
    public List<OrderFacetItemDto> FactoryCodes { get; init; } = new();
    public List<OrderFacetItemDto> ProductFamilyCodes { get; init; } = new();
    /// <summary>[Order].Status 六值（07:3611）。</summary>
    public List<OrderFacetItemDto> Statuses { get; init; } = new();
    /// <summary>ERP 交付维度（07:2688）——**非**计划派生 riskLevel（01 §64）。</summary>
    public List<OrderFacetItemDto> DelayStatuses { get; init; } = new();
    /// <summary>计划派生桶：ON_TRACK/DELAYED/UNSCHEDULED（UNSCHEDULED=列表缺键行的筛选名，响应永不自称该值）。</summary>
    public List<OrderFacetItemDto> RiskLevels { get; init; } = new();


    /// <summary>R3（11-29 4号位件）：订单类型候选（值为原始 PRODUCTION_INSTRUCTION/SALES_ORDER）。JSON: orderTypes</summary>
    public List<OrderFacetItemDto> OrderTypes { get; init; } = new();
    /// <summary>R3：仓库类型候选——**只给显示串**（现场库/追加工现场库/出口制品库…；与 warehouseCategory 筛参同一命名空间）。JSON: warehouseCategories</summary>
    public List<OrderFacetItemDto> WarehouseCategories { get; init; } = new();

    /// <summary>12-15 Owner 令：执行部门候选——**本域（该 PV）排产任务实际用到的部门**
    /// （Value=DeptCode，Count=该部门承接的去重订单数；按域全集统计、**不随其它文本筛选联动**——
    /// 部门是"本域存在的选择域"，联动版有 223s 大 join 计划教训、已裁不采），替代生产部门总表全量下拉；
    /// 空列表=本域暂无排产任务（如实）。与 `departmentCode` 筛参同一命名空间。JSON: execDepartments</summary>
    public List<OrderFacetItemDto> ExecDepartments { get; init; } = new();}

/// <summary>facets 单值项。</summary>
public sealed class OrderFacetItemDto
{
    public string Value { get; init; } = string.Empty;
    public int Count { get; init; }
}
