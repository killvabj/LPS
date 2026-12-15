namespace LPS.APS.Core.Dto;

/// <summary>
/// Pegging供需追溯DTO（5号位提供给4号位）
///
/// 数据来源：PeggingSupplyAllocation表（2号位计算结果）
/// 5号位只读取展示，不重算Allocation
/// </summary>
public sealed class PeggingTraceDto
{
    public long Id { get; init; }
    public int PlanVersionId { get; init; }
    public int ScheduleRunId { get; init; }
    public long AllocationSequence { get; init; }

    // 需求侧
    public long? RootOrderId { get; init; }
    public string? RootOrderNo { get; init; }
    /// <summary>P07-R8（11-30 4号位件）：根订单的 **MTS 指令号（数值）**（`[Order].MTS_InstructionNo`，只读 JOIN）——
    /// 与 `GET /api/pi-position`（`ProductionInstructionPositionSnapshot.ProductionInstructionNo`）**两侧互认的定位键**
    /// （贵方实测 ERP 单号 `P16397033` 在 Position 侧不存在、数值 `16397033` 存在即此因）。
    /// 实测覆盖：PV 999679 全部 540 行有值；PI 类根订单 524/524 行在 Position 快照内。</summary>
    public string? RootInstructionNo { get; init; }
    public long? CurrentOrderId { get; init; }
    public string? CurrentOrderNo { get; init; }
    public string? OrderType { get; init; }
    public string? MaterialCode { get; init; }
    /// <summary>P07-R21-④（12-01 v1.4）：物料品名（`Material.MaterialName`，只读 JOIN；不可关联=null）。
    /// 前端旧做法「逐行查主数据」实测 5.35s/次、24 并发把后端打满（页面跳 500）——改由本读面直接带出。</summary>
    public string? MaterialName { get; init; }
    /// <summary>P07-R21-④：单位（`Material.UOM` 原值；不可关联=null）。</summary>
    public string? Uom { get; init; }
    public int MaterialId { get; init; }
    public string? DemandFactoryCode { get; init; }
    public string? DemandStageCode { get; init; }
    public decimal? DemandQty { get; init; }

    // 分配结果
    public decimal AllocatedQty { get; init; }

    // 供给侧
    public string SupplyType { get; init; } = string.Empty;
    public string? SupplyFactoryCode { get; init; }
    public string? SupplyWarehouseCode { get; init; }
    public string? ERPProperty { get; init; }
    /// <summary>P07-R22：**仓名**（`SupplyWarehouseCode → ext_MES_ProcessCode_View.processname` 只读解析；
    /// 现列全空 ⇒ 常为 null；码有值时按批次解析，不在热路径 JOIN）。</summary>
    public string? SupplyWarehouseName { get; set; }
    public string? SupplyDocumentType { get; init; }
    /// <summary>来源单据号（**库存类为无**：实库该列 NULL/空串，读侧统一按 null 透出）。</summary>
    public string? SupplyDocumentNo { get; init; }
    /// <summary>P07-R13（12-01 4号位件）：**供给来源身份键**——有单据号 `DOC:类型|厂|单号`，无则 `MAT:类型|厂|物料`；
    /// 归组端点 `/supplies` 的 `supplySourceKey` 与本行同一表达式 ⇒ 点一行即可把明细收窄到该来源（库存类也成立）。</summary>
    public string? SupplySourceKey { get; init; }
    /// <summary>P07-R12（12-01 4号位件）：**需求侧交期**（`[Order].CustomerDueDate`，订单级；不可关联=null）。
    /// 与供给侧 `knownAvailableTime/eta` 是两侧事实，晚到判定口径未裁前**只投影、不判定**。</summary>
    public DateTime? DemandDueDate { get; init; }
    /// <summary>P07-R12：承诺交期（`[Order].PromisedDate`；不可关联=null）。</summary>
    public DateTime? PromisedDate { get; init; }

    // ── P08-Q1（12-09 4号位件）：逐笔晚到三态（甲口径，与列表行级 supplyLate* 同源同判据）──
    /// <summary>**需求节点需用日**（A34 `BindingRefs[].NeedBy` 按节点键取最早值；无行/无值=null）。
    /// ≠ `demandDueDate`（那是订单级交期）——两列两义，禁互替。</summary>
    public DateTime? NeedByTime { get; set; }
    /// <summary>晚到三态：`LATE`（ETA&gt;需用日）／`ON_TIME`（两侧齐且不晚）／`UNDETERMINED`
    /// （**两侧缺一即待定**——ETA 无或需用日无；与 `supplyLateUndeterminedCount` 同义）。null＝未回填（降级）。</summary>
    public string? LateState { get; set; }
    /// <summary>晚到**自然日**（不足一天进一，`CEILING(秒差/86400)`）；仅 `LATE` 有值，其余=null（**不显 0**）。</summary>
    public int? LateDays { get; set; }
    public string? SupplyMode { get; init; }
    public int? CrossFactoryEdgeId { get; init; }
    /// <summary>P07-R6（11-30 4号位件）：跨厂 SH 的**源厂/目标厂**（`CrossFactoryEdgeId → APS_BOM_CROSS_FACTORY_EDGE_RAW`
    /// `.FromFactoryCode/.ToFactoryCode`，只读 JOIN，实测 join 100%）。null=非跨厂行/边缺。**注意实测事实**：
    /// 全库 20,578 行 `INTER_FACTORY_ORDER` 的源/目标厂**两列从不互异**（BJ-BJ 20,054／CN-CN 424／TJ-TJ 100）——见回执。</summary>
    public string? CrossFactorySourceFactoryCode { get; init; }
    public string? CrossFactoryTargetFactoryCode { get; init; }
    public int? TransportLeadTimeHours { get; init; }

    // 时间
    public DateTime? ETA { get; init; }
    /// <summary>最早已知可用时间（源=PSA.KnownAvailableTime；**12-14 起 WIP 行由 APS 排产计划回填**——
    /// 见 <see cref="AvailableTimeSource"/>）。</summary>
    public DateTime? KnownAvailableTime { get; set; }
    /// <summary>可用时间来源标：`PLAN`=WIP 行取本版排产末序计划完成（值语义=**计划非承诺**）；
    /// null=源列原值（PIPELINE 的 ETA 族）。页面据此分措辞：「按计划预计可用」vs「供应商承诺」。</summary>
    public string? AvailableTimeSource { get; set; }
    public string? CommitmentStatus { get; init; }

    // Stage路径
    public string? AttachStageCode { get; init; }
    public string? CompletedStageCode { get; init; }
    public string? NextRequiredStageCode { get; init; }

    public DateTime CreatedAt { get; init; }
}

/// <summary>
/// Pegging Trace查询汇总DTO
/// </summary>
public sealed class PeggingTraceSummaryDto
{
    /// <summary>PlanVersionId</summary>
    public int PlanVersionId { get; init; }

    /// <summary>总分配数</summary>
    public int TotalAllocations { get; init; }

    /// <summary>按SupplyType分组统计</summary>
    public List<SupplyTypeCountDto> SupplyTypeCounts { get; init; } = new();

    /// <summary>按CommitmentStatus分组统计</summary>
    public List<CommitmentStatusCountDto> CommitmentStatusCounts { get; init; } = new();

    /// <summary>分配列表</summary>
    public List<PeggingTraceDto> Items { get; init; } = new();

    /// <summary>
    /// 供给事实**现批在否**（Q3，11-17：追溯侧"源批缺"权威显式位，判据 IsActive=现批代理——D05 定稿）：
    /// true=现批在（total=0 时是"明确零"）；false=现批缺（页面写「没有可用的供给事实批次」，非"没数据"）；
    /// null=未判定（探测失败/空授权早退）。**取代 4号位 借版本级 sourceScheduleRunId 的间接判**（口径不同层）。
    /// </summary>
    public bool? SupplyBatchPresent { get; init; }

    /// <summary>现批号（echo，如 PIPELINE_20261114_084221；null=未判定/无现批）。</summary>
    public string? SupplyBatchNo { get; init; }
}

/// <summary>
/// 供需追溯筛选后总数（**R2.1，11-14 4号位件**，形状 B=并列 count 端点）：
/// 与列表端点**同名同义全部筛选参数 + 同一条 WHERE 文本**（含数据范围 DemandFactoryCode），
/// 即「当前账号 + 当前筛选条件下」的准确总条数；与 /summary 的 totalAllocations 同源后二者应相等。
/// </summary>
public sealed class PeggingTraceCountDto
{
    public int Total { get; init; }
}

/// <summary>
/// P07-R13（11-30/12-01 4号位件）：**供给清单一行＝一个供给来源**（服务端归组，一次 GROUP BY）。
/// 来源身份＝`DOC:类型|厂|单号`（有单据号）或 `MAT:类型|厂|物料`（无单据号，实库库存类全属此）。
/// 与列表**同一 WHERE** ⇒ 来源集合覆盖筛选后全部来源，不再是前 200 笔的子集。
/// `allocatedQtySum`＝**该来源已被承接的量**（不是该来源的可用量——可用量口径待 0 裁，见 R11）。
/// </summary>
public sealed class PeggingSupplyGroupDto
{
    public string? SupplySourceKey { get; init; }
    public string? SupplyType { get; init; }
    public string? SupplyFactoryCode { get; init; }
    public string? SupplyDocumentNo { get; init; }
    /// <summary>覆盖物料数（来源级）。**R5-b（12-03）：列表不计算 ⇒ null**（真值走来源下钻）；
    /// 非 null 时＝`COUNT(DISTINCT MaterialCode)` 原值。禁把 null 当 0。**12-11 起列表出值**（第二段 distinct MC 计数回填）。</summary>
    public int? MaterialCount { get; set; }
    /// <summary>覆盖物料码集合（来源级；实测单来源最多 35 种）</summary>
    public List<string> MaterialCodes { get; init; } = new();
    /// <summary>单物料来源的品名（`MaterialCount=1` 时有值；多物料来源=null，页面显示数量）</summary>
    public string? MaterialName { get; init; }
    /// <summary>单物料来源的单位（同上）</summary>
    public string? Uom { get; init; }
    /// <summary>仓码（来源级 `MIN(p.SupplyWarehouseCode)`；列全空时=null）——**保留兼容**，
    /// 新前端请读 <see cref="SupplyWarehouseCodes"/>（多值）。</summary>
    public string? SupplyWarehouseCode { get; set; }
    /// <summary>仓名（`SupplyWarehouseCode → ext_MES_ProcessCode_View.processname`；列全空时=null）。</summary>
    public string? SupplyWarehouseName { get; set; }
    /// <summary>**R2-①（12-04 4号位）**：该来源的**仓码多值**（`SupplyWarehouseCode` 去重、升序）。
    /// 空数组＝该来源无仓（≠未提供，键恒在）；一个来源横跨多仓时**不挑一个冒充**。</summary>
    public List<string> SupplyWarehouseCodes { get; set; } = new();
    /// <summary>**R2-①**：上述仓码对应的仓名（同源解析；字典未命中的码不入列，读侧按码回退显示）。</summary>
    public List<string> SupplyWarehouseNames { get; set; } = new();
    /// <summary>**R1（12-04 4号位）**：该来源被哪些**需求厂**要（`p.DemandFactoryCode` 去重、升序）。
    /// 空数组＝该组没有需求厂；**禁拿 `supplyFactoryCode` 顶替**（供给厂≠需求厂）。</summary>
    public List<string> DemandFactoryCodes { get; set; } = new();
    public int AllocationCount { get; init; }
    public decimal AllocatedQtySum { get; init; }
    /// <summary>需求条数＝被承接的根订单数（distinct RootOrderId）。
    /// **12-11 函三 Q1 升级：列表页也出值**（本页 ≤500 来源第二段 `#k` 批算，与单来源下钻同式同数——
    /// 全表 distinct 慢的老问题由"只算本页键"绕开）；缺算⇒null（未提供≠0）。</summary>
    public int? DemandCount { get; set; }
    /// <summary>受影响顶层客户订单数（`OrderType=SALES_ORDER` 的 distinct 根订单）。12-11 起列表出值。</summary>
    public int? SalesOrderCount { get; set; }
    /// <summary>受影响顶层生产指示数（`OrderType=PRODUCTION_INSTRUCTION` 的 distinct 根订单）。12-11 起列表出值。</summary>
    public int? PiOrderCount { get; set; }
    /// <summary>12-11 函六 Q1：**该来源的跨厂方向集合**（`APS_BOM_CROSS_FACTORY_EDGE_RAW` 经逐笔
    /// `CrossFactoryEdgeId` 反查的 源厂→目标厂 去重对；无跨厂边=空数组）。
    /// 口径（函六 Q3 答）：边表=**BOM 制造链跨厂交接**（EdgeRelationType ∈ {PARENT_CHILD, STAGE_INTERNAL}，
    /// 值域内无 SH 物流语义）——源厂=上游工序段所在厂、目标厂=下游段所在厂；**不是厂间出荷(SH)的物流方向**，
    /// 前端类型注释「跨厂 SH」请随之更正。</summary>
    public List<PeggingCrossDirectionDto> CrossFactoryDirections { get; set; } = new();
    /// <summary>最早可用时间（`MIN(KnownAvailableTime)`；PIPELINE 组=源值；
    /// **12-14 起 DOC 型 WIP 组由 APS 排产计划回填**（组=单 PI）；MAT 型 WIP 组不回填=未提供，见 <see cref="AvailableTimeSource"/>）。</summary>
    public DateTime? EarliestAvailableTime { get; set; }
    /// <summary>同上源标（`PLAN`/null）。</summary>
    public string? AvailableTimeSource { get; set; }
    /// <summary>承诺性集合（来源内出现过的承诺性原值）</summary>
    public List<string> CommitmentStatuses { get; init; } = new();
    /// <summary>该来源下是否存在跨厂边（`CrossFactoryEdgeId` 非空）</summary>
    public bool HasCrossFactoryEdge { get; init; }
}

/// <summary>P07-R24（12-01 v1.4）：归组列表响应——**分页按来源计**，`total`＝**来源数**（不是分配笔数）。</summary>
public sealed class PeggingSupplyGroupResultDto
{
    public int PlanVersionId { get; init; }
    /// <summary>来源总数（同筛选条件；与 items 的条数无关，翻页不变）</summary>
    public int Total { get; init; }
    public List<PeggingSupplyGroupDto> Items { get; init; } = new();
}

/// <summary>
/// P07-R21-③（12-01 v1.4）：**需求级读面**——一行＝一个「根订单 × 物料」需求（PSA 里唯一的需求分组口径）。
/// `demandQty=MAX(DemandQty)`（同一需求在多笔分配上**重复值**，实测 PV 999473 2,080 个多行组 2,080/2,080 重复 ⇒ 不可求和）；
/// `gapQty = MAX(DemandQty) − SUM(AllocatedQty)`（**组级缺口**；行级 gapQty 不可加）。
/// **零承接的需求不在本读面**（PSA 只有已分配行）——需求全域需 0 号位 先裁 Demand 实体，见回执 §三。
/// </summary>
public sealed class PeggingDemandLedgerDto
{
    public long? RootOrderId { get; init; }
    public string? RootOrderNo { get; init; }
    public string? OrderType { get; init; }
    public string? MaterialCode { get; init; }
    public string? MaterialName { get; init; }
    /// <summary>P07 v1.6（12-01 R29）：数量单位（`Material.UOM`；不可关联=null）。</summary>
    public string? Uom { get; init; }
    /// <summary>P07 v1.6（12-01 R26）：根订单 MTS 指示号（`[Order].MTS_InstructionNo`，数值；与 `/api/pi-position` 同空间）。</summary>
    public string? RootInstructionNo { get; init; }
    /// <summary>P07 v1.6（R26/R27）：客户交期（`[Order].CustomerDueDate`；**≠需求时点**）。</summary>
    public DateTime? DemandDueDate { get; init; }
    /// <summary>P07 v1.6（R27）：承诺交期（`[Order].PromisedDate`；本 PV **0/119,106 全空** ⇒ 键不出现，页面「未提供」正确）。</summary>
    public DateTime? PromisedDate { get; init; }
    public string? DemandFactoryCode { get; init; }
    public decimal DemandQty { get; init; }
    public decimal AllocatedQtySum { get; init; }
    public decimal GapQty { get; init; }
    public int AllocationCount { get; init; }
    /// <summary>**口径是否完整**：服务端按全 PV（同筛选条件）聚合 ⇒ true；页面据此可放心显示缺口真值。</summary>
    public bool CoverageComplete { get; init; } = true;
    /// <summary>12-11 函二 Q1：**需用日**＝A34 `EvidenceJson.BindingRefs[].NeedBy` 按节点键
    /// `ORDER_{RootOrderId}_{MaterialCode}_{需求厂Id}` 取**最早值**（MIN，与 P02 晚到键/P08 逐笔三列同一权威源同判据，
    /// 12-04 联合裁决甲口径）——**按本行需求厂取，不跨厂混取**；无计时行/无 NeedBy ⇒ null=未提供。
    /// ⚠ 覆盖面（预跑在回执）：A34 只计 FG/WIP/ASSY 制造节点，**RAW 原料行恒 null**——这是账本边界非缺码；
    /// 客户交期 `demandDueDate` ≠ 本列，禁顶替。</summary>
    public DateTime? NeedBy { get; set; }
}

/// <summary>12-11 函六 Q1：跨厂方向对（制造链交接：源厂→目标厂）。</summary>
public sealed class PeggingCrossDirectionDto
{
    public string SourceFactoryCode { get; init; } = string.Empty;
    public string TargetFactoryCode { get; init; } = string.Empty;
}

/// <summary>P07-R21-③ 列表包装（分页按需求计，`total`＝需求数）。</summary>
public sealed class PeggingDemandLedgerResultDto
{
    public int PlanVersionId { get; init; }
    public int Total { get; init; }
    public List<PeggingDemandLedgerDto> Items { get; init; } = new();
}

/// <summary>P07-R18（12-01 v1.3）：物料候选（编码＋品名＋单位；`aps.plan.view` 下可读）。</summary>
public sealed class MaterialLookupItemDto
{
    public string Code { get; init; } = string.Empty;
    public string? Name { get; init; }
    public string? Uom { get; init; }
}

/// <summary>
/// P07-R4（11-30 4号位件）：**未闭合结果**行（`APS_UnresolvedCrossFactorySupplyResult` 只读投影）。
/// 稿第 235 行「非正式、非承诺结果作为辅助说明/未闭合结果**显示**，不伪装成正式 Supply/Allocation/PI/SH 单据」——
/// 本 DTO 即那一类事实的独立读面（**不与 PSA 行混表**）。实测：7 个 PV 共 2,165 行，`UnresolvedCategory` 全 `SH_MISSING`；
/// 当前 ACTIVE 抽样 PV 999679 = **0 行**（该 PV 确实无未闭合结果，是「明确零」不是「查不到」）。
/// </summary>
public sealed class UnresolvedSupplyResultDto
{
    public long Id { get; init; }
    public int PlanVersionId { get; init; }
    public int? ScheduleRunId { get; init; }
    public long? RootOrderId { get; init; }
    /// <summary>根订单号（`[Order]` LEFT JOIN，不可关联=null；实测 1,399/2,165 可关联）</summary>
    public string? RootOrderNo { get; init; }
    /// <summary>需求侧键（写侧原值，形如 `ORDER_13048513_WIP-Y440P-210-02_3`）</summary>
    public string? RootDemandKey { get; init; }
    public int? MaterialId { get; init; }
    public string? MaterialCode { get; init; }
    public string? DomainKey { get; init; }
    /// <summary>源厂（`Factory.Id → Code`；实测源厂列全 NULL ⇒ 常为 null，不猜）</summary>
    public string? SourceFactoryCode { get; init; }
    /// <summary>目标厂（同上；实测 2,165/2,165 可解析）</summary>
    public string? TargetFactoryCode { get; init; }
    /// <summary>需求时点（写侧；实测全 NULL ⇒ 页面按「未提供」）</summary>
    public DateTime? NeedByTime { get; init; }
    public decimal RequiredQty { get; init; }
    public decimal LegallyAllocatedQty { get; init; }
    public decimal UnresolvedQty { get; init; }
    /// <summary>未闭合分类码（实测唯一值 `SH_MISSING`；原值透出，不建词表）</summary>
    public string? UnresolvedCategory { get; init; }
    /// <summary>实际 SH 单号（写侧；实测全 NULL）</summary>
    public string? ActualSHOrderNo { get; init; }
    /// <summary>实际 PI 号（写侧；实测全 NULL）</summary>
    public string? ActualProductionInstructionNo { get; init; }
    public string? EvidenceBasisCode { get; init; }
    public string? IssueRemark { get; init; }
    /// <summary>承诺性原值（实测 `NOT_COMMITTED`——即稿第 235 行的「非承诺」事实位）</summary>
    public string? CommitmentStatus { get; init; }
    public DateTime CreatedAt { get; init; }
}

/// <summary>
/// SupplyType统计
/// </summary>
public sealed class SupplyTypeCountDto
{
    public string SupplyType { get; init; } = string.Empty;
    public int Count { get; init; }
    public decimal TotalAllocatedQty { get; init; }
}

/// <summary>
/// CommitmentStatus统计
/// </summary>
public sealed class CommitmentStatusCountDto
{
    public string CommitmentStatus { get; init; } = string.Empty;
    public int Count { get; init; }
    public decimal TotalAllocatedQty { get; init; }
}
