namespace LPS.APS.Core.Dto;

/// <summary>
/// P02 行展开 / P03 深链共用「订单完整树」（**B3/B4，11-17**；v0.2 §P02 展开工作区三段式）。
/// 一次请求给全：交付身份头 + BOM/Demand 结构（Pegging 图边闭包） + 供需数量账（PSA 行，含 Stage 链列）。
///
/// **数据真相分界（不做第二本账）**：
/// · 结构/边=2号位 Pegging 图（`Pegging` 表按 PV 隔离，Task 对+物料对+承接量/类型/提前期/跨域位）——
///   自根订单 Task 集（Task.OrderId 直挂 ∪ AllocationTaskShare.RootOrderId）沿**上游方向**闭包展开=组件树；
/// · 数量账=PSA（DemandQty/AllocatedQty/Gap + 供给段原值）；
/// · **内制 Q/S/U 账不在本响应重复**——走既有 `GET /api/explanation/demand-reconciliation`（同一事实唯一出口，
///   v0.2 §2.3.3 两本账禁互加）；
/// · StageTimingNode（无 Routing 但有 Stage LT 的时间节点）当前**不可证可查**（§八 Q03 待 2号位）⇒
///   <see cref="StageTimingNote"/> 恒为"未提供"，页面在完整链对应位如实标注，**禁前端自造节点**。
///
/// 截断三态：Nodes/Edges/Demands 各有上限+truncated 位（"已加载数/总数"红线，v0.2 §P02.2）。
/// 越权/不存在分态：found=false（订单不在该 PV）vs scopeDenied=true（域外/工厂外）。
/// </summary>
public sealed class OrderTreeResultDto
{
    public bool VersionExists { get; init; } = true;
    public bool ScopeDenied { get; init; }
    public bool Found { get; init; }

    public int PlanVersionId { get; init; }
    public string? DomainKey { get; init; }
    public string? PlanVersionStatus { get; init; }
    public DateTime? DataCutoffTime { get; init; }

    // ── 根订单身份（交付结论列沿用列表行口径，此处只给头） ──
    public long OrderId { get; init; }
    public string? OrderNo { get; init; }
    public string? OrderType { get; init; }
    public string? MaterialCode { get; init; }
    public DateTime? CustomerDueDate { get; init; }
    public string? Status { get; init; }

    public List<OrderTreeNodeDto> Nodes { get; init; } = new();
    public List<OrderTreeEdgeDto> Edges { get; init; } = new();
    public List<OrderTreeDemandDto> Demands { get; init; } = new();
    /// <summary>R8（11-30 4号位件）：本次分组维度回显（null=未分组请求）。JSON: nodeGroupBy</summary>
    public string? NodeGroupBy { get; init; }
    /// <summary>R8：各分组「已加载 / 共 M / 还有下一页」三件套（`total`=服务端**全闭包**计数，不受分页影响）。JSON: nodeGroups</summary>
    public List<OrderTreeNodeGroupDto> NodeGroups { get; init; } = new();
    /// <summary>H2：关键词命中的闭包全量前 200 行（keyword 未传=空数组）。JSON: keywordHits</summary>
    public List<OrderTreeHitDto> KeywordHits { get; init; } = new();
    /// <summary>H2：服务端全量命中总数（keyword 未传=键省略 null≠0——三态纪律）。JSON: keywordHitCount</summary>
    public int? KeywordHitCount { get; init; }

    /// <summary>R6（11-29）：三段**全闭包总数**（不设上限；与截断旗位并存——「已加载/总数」两态可分）。JSON: nodesTotal</summary>
    public int NodesTotal { get; init; }
    /// <summary>JSON: edgesTotal</summary>
    public int EdgesTotal { get; init; }
    /// <summary>JSON: demandsTotal（本根订单 PSA 行全量计数）</summary>
    public int DemandsTotal { get; init; }

    public bool NodesTruncated { get; init; }
    public bool EdgesTruncated { get; init; }
    public bool DemandsTruncated { get; init; }

    /// <summary>无 Routing 的 Stage 时间节点的当前可证性说明（固定"未提供"直到 Q03 核证）。</summary>
    public string? StageTimingNote { get; init; }

    /// <summary>根订单无任何 Task/份额行时的如实位（树空=未排/无承接，≠接口失败）。</summary>
    public bool RootHasOwnTasks { get; init; }

    // ① 交付结论（11-30 4号位件）：与 OrderListItemDto 同名同义——P03 独立页只调 tree 即得。
    /// <summary>APS 预计生产完成＝同 PV Task MAX(PlannedEndTime)。JSON: plannedCompletionTime</summary>
    public DateTime? PlannedCompletionTime { get; init; }
    /// <summary>自然小时差（前端折天，A4 已裁口径）。JSON: delayHours</summary>
    public decimal? DelayHours { get; init; }
    /// <summary>DELAYED/ON_TRACK；无任务或交期缺 ⇒ 键省略。JSON: riskLevel</summary>
    public string? RiskLevel { get; init; }
    /// <summary>主因码（15 码白名单、ImpactHours 最大）。JSON: primaryReasonCode</summary>
    public string? PrimaryReasonCode { get; init; }
}

/// <summary>树节点=一个 Operation Task（P06 详情可直接以 taskId 跳）。</summary>
public sealed class OrderTreeNodeDto
{
    public long TaskId { get; init; }
    public string? TaskNo { get; init; }
    /// <summary>R4（11-29）：生产依据单据原值（Task.MTS_InstructionNo；出口组装合法=出荷指示号、空=无——**类型判据未定，发布方不猜**）。JSON: instructionNo</summary>
    public string? InstructionNo { get; init; }
    public int MaterialId { get; init; }
    public string? MaterialCode { get; init; }
    public string? MaterialName { get; init; }
    public string? StageCode { get; init; }
    public int OperationSeq { get; init; }
    public string? OperationName { get; init; }

    // R1（11-18 4号位件·我方 A2 函overstated 认账）：三组投影补齐，命名与 A4 任务清单行逐字一致
    // ——「订单→Stage→部门→Task」三级分组的数据前提；同 Task 表同 JOIN，零 DDL。
    /// <summary>部门（v0.2 原文列；Task.ProductionDepartmentId 直投，缺⇒null）。</summary>
    public int? ProductionDepartmentId { get; init; }
    public string? ProductionDepartmentName { get; init; }
    /// <summary>设备（与人工槽互斥补全，同 A4 语义）。</summary>
    public int? ResourceId { get; init; }
    public string? ResourceCode { get; init; }
    public string? ResourceName { get; init; }
    public int? ManualSlotId { get; init; }
    public string? ManualSlotCode { get; init; }
    /// <summary>R8（11-30 4号位件）：物料大类（`Material.MaterialType` 原值；不可关联=null）——
    /// 供页面按「成品／半成品(WIP)／原材料」分组而不必二次取数。JSON: materialType</summary>
    public string? MaterialType { get; init; }
    public decimal Quantity { get; init; }
    public string Uom { get; init; } = string.Empty;
    public DateTime? PlannedStart { get; init; }
    public DateTime? PlannedEnd { get; init; }
    public string Status { get; init; } = string.Empty;
    public bool IsLocked { get; init; }
    public string? MesWorkOrderNo { get; init; }
    /// <summary>Task.OrderId 直挂本根订单（出口组装合法=出荷指示身份；true≠唯一需求来源——共享 Task 见 edges）。</summary>
    public bool OwnRootOrder { get; init; }
    /// <summary>闭包种子层成员（根订单自身 Task 集）。</summary>
    public bool InSeed { get; init; }
    /// <summary>距种子层最小上游深度（0=种子）。</summary>
    public int MinDepth { get; init; }

    /// <summary>
    /// A2（11-18）本订单在该 Task 的份额量合计（AllocationTaskShare，RootOrderId=本订单）——
    /// **组件链中间 Task 常无份额行 ⇒ null=无直接归属记录（不是 0，更不是不占用）**；
    /// 共享 Task 的"不重复占资源"解释= ownShareQty ≤ quantity，页面按份额占比标注本订单条。
    /// </summary>
    public decimal? OwnShareQty { get; init; }
    /// <summary>该 Task 被几个根订单的份额引用（&gt;1=跨订单共享 Task——999473 实测 33/9,276 例；0=无份额行）。</summary>
    public int ShareRootCount { get; init; }
}

/// <summary>树边=一条 Pegging 承接（父=上游物料 Task，子=下游消费 Task——前端按父子组树）。</summary>
public sealed class OrderTreeEdgeDto
{
    public long ParentTaskId { get; init; }
    public long ChildTaskId { get; init; }
    public int Depth { get; init; }
    public decimal Quantity { get; init; }
    public string? Uom { get; init; }
    public string? PeggingType { get; init; }
    public int? LeadTimeDays { get; init; }
    public bool IsCrossDomain { get; init; }
    public string? AllocationReason { get; init; }
}

/// <summary>
/// Demand 行=PSA 一条分配切片（选中节点的"供需数量账"数据源）：
/// NeedBy 列当前**不存在**（PSA 无需用日期列——如实缺位，前端显示"未提供"，禁拿 ETA 顶替）。
/// GapQty = DemandQty − AllocatedQty（后端算式单点；禁 min/max 掩盖超排——D05 FULL-01 读侧纪律）。
/// </summary>
/// <summary>P03 H2（11-23 4号位件）：深层检索命中行——闭包全量（不受树截断）六路 LIKE 命中。
/// 定位键：taskId（树节点行主键）；前端点命中行即滚动定位。JSON: keywordHits[]</summary>
public sealed class OrderTreeHitDto
{
    public long TaskId { get; set; }
    public string? TaskNo { get; set; }
    public string? MaterialCode { get; set; }
    public string? MaterialName { get; set; }
    public string? DepartmentName { get; set; }
    /// <summary>MES 工单号（命中路之一；可空=未提供）。</summary>
    public string? WorkOrderNo { get; set; }
    /// <summary>PI/出荷指示号（命中路之一）。</summary>
    public string? InstructionNo { get; set; }
}

public sealed class OrderTreeDemandDto
{
    /// <summary>H3（11-23 4号位件）：PeggingSupplyAllocation.Id 稳定主键——跨页定位第一键（与 P07 列表 id 同源同键）。
    /// JSON: id</summary>
    public long Id { get; init; }
    public long AllocationSequence { get; init; }
    public int MaterialId { get; init; }
    public string? MaterialCode { get; init; }
    public string? DemandStageCode { get; init; }
    public decimal DemandQty { get; init; }
    public decimal AllocatedQty { get; init; }
    public decimal GapQty { get; init; }

    public string? SupplyType { get; init; }
    public string? SupplyDocumentNo { get; init; }
    public string? SupplyFactoryCode { get; init; }
    public string? SupplyMode { get; init; }
    public string? CommitmentStatus { get; init; }
    public DateTime? Eta { get; init; }
    /// <summary>12-14 起 WIP 行由 APS 排产计划回填（树供给徽标 `eta ?? knownAvailableTime` 随之出值）。</summary>
    public DateTime? KnownAvailableTime { get; set; }
    /// <summary>`PLAN`=计划完成时点（非承诺）；null=源列原值。</summary>
    public string? AvailableTimeSource { get; set; }

    // Stage 链三段（有则给，PIPELINE 类全空=事实缺，非缺陷——D05-04 实测）
    public string? AttachStageCode { get; init; }
    public string? CompletedStageCode { get; init; }
    public string? NextRequiredStageCode { get; init; }
    /// <summary>剩余路径 JSON 原文透传（结构归 2号位 写侧；前端如需展开按原文解析，后端不二次定义）。</summary>
    public string? RemainingStagePathJson { get; init; }
}

/// <summary>
/// 0号位 12-01 裁定（层①受控只读）——**BOM 结构树（当前计划版本采用）**。**不是** Demand 逐层需求树：
/// 节点身份 `Path` 仅为**结构行定位键**（`BatchNo+RequestDetailId+Path`），**不得认作 LogicalDemandKey**；
/// `Quantity` 是 **BOM 结构倍率**（`qtyBasis` 固定注记），**非本 PV 需求净量/已分配/缺口**，读侧不算供需账、不回写。
/// 绑定链唯一：`PV+OrderCanonicalId → OrderBomRequestLink(RESOLVED) → BatchNo+ResolvedBOMNO+RepWorksetId+RequestDetailId`；
/// **禁止**回退"最新成功批"/PSA.WorksetId/跨 PV 借批。
/// </summary>
public sealed class OrderBomStructureResultDto
{
    public bool Found { get; init; }
    public bool ScopeDenied { get; init; }
    public int PlanVersionId { get; init; }
    public long OrderId { get; init; }
    public string? OrderNo { get; init; }
    public long? OrderCanonicalId { get; init; }
    public string? MaterialCode { get; init; }
    /// <summary>OK／NO_LINK（本PV无该单链接行）／NO_BOM（有行未解析，见 bindings 的 LinkStatus）／AMBIGUOUS（同单多条 RESOLVED，不猜）／QUERY_ERROR（结构查询失败，与技术失败分列）。</summary>
    public string Status { get; init; } = "NO_LINK";
    public string? StatusNote { get; init; }
    /// <summary>链接行原样（NO_BOM/AMBIGUOUS 时逐行可读；OK 时 1 行）</summary>
    public List<OrderBomBindingDto> Bindings { get; init; } = new();
    /// <summary>OK 时的绑定四键（节点继承本批次）</summary>
    public string? BatchNo { get; init; }
    public string? ResolvedBomNo { get; init; }
    public long? RepWorksetId { get; init; }
    public int? RequestDetailId { get; init; }
    public DateTime? LinkSyncedAt { get; init; }
    /// <summary>**固定注记**：`BOM结构倍率（非本PV需求净量）`——页面须原样展示，不得改称需求量/已分配/缺口。</summary>
    public string QtyBasis { get; init; } = "BOM结构倍率（非本PV需求净量）";
    public List<OrderBomNodeDto> Nodes { get; init; } = new();
    /// <summary>**全子树**结构行数（同批次同请求详情；不受本页 take 影响）</summary>
    public int NodesTotal { get; init; }
    public bool NodesTruncated { get; init; }
    /// <summary>同批次/同请求详情下的**多父/多路径**计数（供页面显性呈现正反例，不做顺序近似）</summary>
    public int MultiParentChildCount { get; init; }
    public int MultiPathChildCount { get; init; }

    // ── P02/P03 联合裁决（0号位 12-04 v1.0）三条固定注记（随层① qtyBasis 同法，页面原样展示） ──

    /// <summary>固定注记：节点定位键构成与"WorksetId 不参与定位"约束（裁决 §4.3）。</summary>
    public string NodeKeyBasis { get; init; } = "BatchNo|RequestDetailId|Path（结构行定位键，非需求身份；不含 WorksetId——易失号）";
    /// <summary>固定注记：合并需求关联键构成；null＝不可可靠关联（不造键、不反查）。</summary>
    public string MergedDemandKeyBasis { get; init; } = "ORDER_{orderId}_{物料码}_{需求厂Id}；**厂位=承接侧 PSA 需求厂优先**（basis=HANDOVER_PSA；PSA 无行时退归属链＝EDGE/ANCESTOR/ORDER 推定，多厂=HANDOVER_MULTI 且键 null）——与 A34 DemandKey/PSA 三列同构且同值（12-07 R1 修正）";
    /// <summary>固定注记（裁决 §二层3）：供给账挂**合并节点**共享——同键只计一次；无严格绑定不劈分逐父。</summary>
    public string SupplyLedgerBasis { get; init; } = "合并节点级共享供给（根订单+物料+需求厂）；同键只计一次；无严格绑定不得按比例/均值拆逐父";
    /// <summary>固定注记（层②，裁决 §五）：父边必要量取 A34 BindingRefs 重写前原值——null=未提供（禁倍率/净量补位）。</summary>
    public string ParentEdgeQtyBasis { get; init; } = "A34 BindingRefs 重写前真实父边必要量；null=未提供（禁结构倍率/需求净量补位、禁按边分摊）";
}

/// <summary>绑定行原样（OrderBomRequestLink）。</summary>
public sealed class OrderBomBindingDto
{
    public string? OrderNo { get; init; }
    public string? BatchNo { get; init; }
    public string? ResolvedBomNo { get; init; }
    public long? RepWorksetId { get; init; }
    public int? RequestDetailId { get; init; }
    /// <summary>RESOLVED／NO_BOM（原值透出，不合并）</summary>
    public string? LinkStatus { get; init; }
    public string? ErrorMessage { get; init; }
    public DateTime? SyncedAt { get; init; }
}

/// <summary>结构节点（一行＝一条父→子结构边；`path` 为**结构行定位键**）。</summary>
public sealed class OrderBomNodeDto
{
    /// <summary>结构键（BatchNo+RequestDetailId+Path 内唯一；**不是需求身份**）</summary>
    public string Path { get; init; } = string.Empty;
    /// <summary>父节点 Path（Path 去末段；根=null）</summary>
    public string? ParentPath { get; init; }
    public string? ParentMaterialCode { get; init; }
    public string MaterialCode { get; init; } = string.Empty;
    public string? MaterialName { get; init; }
    public string? Uom { get; init; }
    public int Level { get; init; }
    /// <summary>BOM 结构倍率（原值；**非需求量**）</summary>
    public decimal Quantity { get; init; }
    public string? ChildProcRefCode { get; init; }
    public string? ChildRequiredStageCode { get; init; }
    public string? ChildRequiredFactory { get; init; }

    // ── P02/P03 联合裁决（0号位 12-04 v1.0）§七职责⑤：定位键/关联键全由后端给出 ──

    /// <summary>**节点定位键**＝`BatchNo|RequestDetailId|Path`（12-01 实测三件套子树内唯一）。
    /// **不含 WorksetId**——易失号、夜批重排（裁决 §4.3）。空串＝非 OK 态下绑定四键不全，页面按"不可定位"处理，
    /// 不得改用物料码/名称导航。</summary>
    public string NodeKey { get; init; } = string.Empty;
    /// <summary>本节点**需求厂**（12-07 R1 口径：**承接侧 PSA 需求厂优先**，不可观测时=归属侧推定链；
    /// 判定见 `DemandFactoryBasis`；≠供给厂、≠边值账面归属厂——后者恒在 `childRequiredFactory`）。
    /// null＝不可判定（禁造键）。</summary>
    public string? DemandFactoryCode { get; init; }
    /// <summary>需求厂 `Factory.Id`（主档反查；null＝主档无该码，合并键随之 null，不猜）。</summary>
    public int? DemandFactoryId { get; init; }
    /// <summary>需求厂判定来源：`HANDOVER_PSA`（**承接侧可观测＝权威**，12-07 R1）／`HANDOVER_MULTI`
    /// （PSA 同物料多需求厂，实测全集=0，键=null 不择一）／`EDGE`（边自值=账面归属厂，**推定**）／
    /// `ANCESTOR_INHERITED`（页内最近可解析祖先继承，推定）／`ORDER_FALLBACK`（无祖先退订单厂，推定）／
    /// `UNKNOWN_EDGE_VALUE`（边有值但主档无码，值退祖先/订单、原始码进 `DemandFactoryEdgeRaw`）／`NONE`（不可判定）。
    /// 归属侧事实原值恒在 `childRequiredFactory` 键（07:872 账面归属厂，与承接厂两事分开）。</summary>
    public string? DemandFactoryBasis { get; init; }
    /// <summary>仅 `UNKNOWN_EDGE_VALUE` 态回显的边原始厂码（**不是**判定值，勿当厂用）；其余态 null。</summary>
    public string? DemandFactoryEdgeRaw { get; init; }
    /// <summary>**合并需求关联键**＝`ORDER_{orderId}_{物料码}_{需求厂Id}`，与 A34 `DemandKey`/PSA 三列拼键**同构且同值**
    /// （12-07 R1 修正：厂位取**承接侧**＝PSA `DemandFactoryCode`（basis=HANDOVER_PSA；实测每 (订单,物料) 唯一厂、
    /// 多厂全集=0）；PSA 无行时退归属链=EDGE/ANCESTOR/ORDER **推定**——此时若与承接账并查须按 basis 判别）。
    /// **A-X/B-X 等多父边指向同一键 ⇒ 共享供给账只计一次**（裁决 §二层3）；
    /// null＝无法可靠关联（含 HANDOVER_MULTI），显示"未提供"，禁按物料码反查（§4.3 甲禁用）。</summary>
    public string? MergedDemandKey { get; init; }

    // ── 层②父边必要量（2026-12-05，裁决 §七职责②；A34 EvidenceJson.BindingRefs 回填） ──

    /// <summary>**父边真实必要需求量**（取自 A34 BindingRefs 的 `Qty`＝重写前原值；非 `RequiredQty` 承接份额、
    /// 非需求净量、非结构倍率——裁决 §五）。null＝"未提供"（见 `ParentEdgeBasis`），禁用倍率/净量补位、禁按边分摊。</summary>
    public decimal? ParentEdgeDemandQty { get; init; }
    /// <summary>该父边**真实消费需求实例键**（A34 `ConsumerLogicalDemandKey`；仅唯一才给——多合法消费/不可判定＝null，
    /// **不取首条**，裁决 §4.2）。</summary>
    public string? ParentEdgeConsumerLpd { get; init; }
    /// <summary>**R2（12-07 4号位件）**：该节点需求的**承接来源仓码**（该 (订单,物料) 在 PSA 的
    /// `SupplyWarehouseCode` 去重升序）。空数组＝无仓或未落值（≠未提供键，键恒在）；**不从订单仓/物料仓推断**。</summary>
    public List<string> SupplyWarehouseCodes { get; set; } = new();
    /// <summary>上述仓码的**仓名**（`ext_MES_ProcessCode_View.processname` 同一字典只读解析、与承接表/追溯页同口径；
    /// 未命中的码不入列）。</summary>
    public List<string> SupplyWarehouseNames { get; set; } = new();
    /// <summary>父边量取数状态：`EDGE_REQUIRED`（可用）／`EDGE_NOT_PROVIDED`（A34 有行、该边 Qty 缺）／
    /// `EDGE_MULTI_QTY`（同边多元素数量冲突）／`NO_MATCH`（行有、无该父边元素）／`A34_NO_ROW`（该需求无 A34 行，
    /// 纯供给/无计时）／`INVALID_JSON`（证据 JSON 非法）；**null＝未回填**（该 PV 无 A34 行或查询降级）。</summary>
    public string? ParentEdgeBasis { get; init; }
}

/// <summary>R8（11-30 4号位件）：树分组三件套。「已加载 N / 共 M / 还有下一页」=loaded/total/hasMore。
/// **total 取服务端全闭包计数**（不受 nodeLimit/边 cap/分页影响）；loaded=按深度序前缀的**累计**已返回数；
/// groupKey=材料大类 / Stage 码 / 闭包深度（按请求 nodeGroupBy）；属性缺失组（如无 Material 行）groupKey=null。</summary>
public sealed class OrderTreeNodeGroupDto
{
    public string? GroupKey { get; init; }
    public int Total { get; init; }
    public int Loaded { get; init; }
    public bool HasMore { get; init; }
}

/// <summary>④ Stage 表行（11-30）：后端聚合 min/max 计划起止——**前端不聚合 Task 成 Stage**（稿第 170 行绝对边界）。
/// 粒度=大工艺×生产部门（同 Stage 跨部门时分行，如实）；单据**原号多值**（不判类型，类型待 0 裁）。</summary>
public sealed class StagePlanRowDto
{
    public string? StageCode { get; init; }
    /// <summary>JSON: productionDepartmentId（页面只显示名）</summary>
    public int? ProductionDepartmentId { get; init; }
    public string? ProductionDepartmentName { get; init; }
    /// <summary>生产依据单据**原号**去重集（可为空=无单据；**documentType 待 0 裁，未裁前不提供**）。JSON: instructionNos</summary>
    public List<string> InstructionNos { get; init; } = new();
    public DateTime? PlannedStart { get; init; }
    public DateTime? PlannedEnd { get; init; }
    /// <summary>SCHEDULED／DELAYED／UNSCHEDULED（判据=MaxEnd 日期级 vs 订单交期；全部无计划=UNSCHEDULED）。JSON: scheduleStatus</summary>
    public string? ScheduleStatus { get; init; }
    public int TaskCount { get; init; }
    /// <summary>R2（11-30 4号位件）：**行来源**——`TASK`=已排 Task 聚合；`DEMAND_CHAIN`=demand-stage 事实
    /// （与 demand-reconciliation 同一 `UnscheduledSource` 三族谓词；两 PV 实测 Task 阶段集 ⊆ 该族）。
    /// 链上未排 Stage：plannedStart/PlannedEnd=null、scheduleStatus=UNSCHEDULED、taskCount=0。JSON: stageSource</summary>
    public string? StageSource { get; init; }
    /// <summary>R2：**生产部门来源**——`TASK`=任务行原值；`MATERIAL_STAGE_CONTEXT`=物料×Stage 默认部门映射
    /// （MaterialStageDeptContext.IsCurrent=1，是维护口径**不是排程事实**）；null=未提供（不猜）。JSON: departmentSource</summary>
    public string? DepartmentSource { get; init; }
    /// <summary>R3（11-30 4号位件）：触及本 Stage 的 demand 键（`LogicalDemandKey`，与 demand-reconciliation 同
    /// 命名空间；实测一单内同 Stage 最多 6 个）——**多值数组**，不用单值 demandKey 以免把多对多压成一对一。JSON: demandKeys</summary>
    public List<string> DemandKeys { get; init; } = new();
}

/// <summary>Stage 计划响应（GET /api/order-query/{orderId}/stage-plan）。</summary>
public sealed class StagePlanResultDto
{
    public int PlanVersionId { get; init; }
    public long OrderId { get; init; }
    public bool Found { get; init; }
    public bool ScopeDenied { get; init; }
    public List<StagePlanRowDto> Rows { get; init; } = new();
}
