using LPS.APS.Core.Enum;

namespace LPS.APS.Core.Dto;

/// <summary>
/// Pegging 执行结果（2号位 PeggingOrchestrator 的内存输出，不落库）
/// </summary>
[Obsolete("Use PeggingResult instead.")]
public class PeggingResultVoucher : PeggingResult { }

public class PeggingResult
{
    /// <summary>
    /// 跨厂分型血缘：`LogicalDemandKey` → 命中的跨厂边 `APS_BOM_CROSS_FACTORY_EDGE_RAW.Id`。
    ///
    /// <para>只登记**真命中跨厂边**的两种分型（`PiContinuation` / `ShFulfilment`）；顶层（`bomLevel=0`，
    /// 跨厂性由 SH 订单自身证明）、`NotCrossFactory`、`Unknown`（含 `CROSS_FACTORY_EDGE_SKIP`）一律不入。</para>
    ///
    /// <para><b>为什么要它</b>：`PeggingSupplyAllocation.CrossFactoryEdgeId` 这个列**一直都在**（`bigint NULL`），
    /// 但全仓从未赋值、实测 `999507` 的 760,246 行**全 NULL** ⇒ 分型结论只活在内存与一行计数日志里，
    /// **事后无法回放「这条需求是哪条边判出来的」**。本表即该列的唯一来源。</para>
    /// </summary>
    public Dictionary<string, long> CrossFactoryEdgeIdByDemandKey { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// 凭证ID（用于追踪和关联）
    /// </summary>
    public string VoucherId { get; set; } = Guid.NewGuid().ToString();

    /// <summary>
    /// 计划版本ID
    /// </summary>
    public int PlanVersionId { get; set; }

    /// <summary>
    /// 真实 DomainKey（透传自 PeggingExecutionRequest.DomainKey，供 LogicalProductionDemand 等结果项携带）。
    /// </summary>
    public string DomainKey { get; set; } = string.Empty;

    /// <summary>
    /// 需求侧订单ID
    /// </summary>
    public long OrderId { get; set; }

    /// <summary>
    /// 需求侧物料ID
    /// </summary>
    public int DemandMaterialId { get; set; }

    /// <summary>
    /// 需求数量
    /// </summary>
    public decimal DemandQuantity { get; set; }

    /// <summary>
    /// 单位
    /// </summary>
    public string UOM { get; set; } = string.Empty;

    /// <summary>
    /// 供应分配明细列表
    /// </summary>
    public List<SupplyAllocationItem> SupplyAllocations { get; set; } = new();

    /// <summary>
    /// AllocationSequence计数器（v5.1.2：在供需扣减成功时自增生成）
    /// </summary>
    public long NextAllocationSequence { get; set; } = 1;

    /// <summary>
    /// **DEMAND_PROTECTION 锁草案**（0号位 2026-11-29 §1：影子/只读＝明确功能缺口，须落码）。
    ///
    /// <para>由 Pegging 回路（`PeggingOrchestrator.LogDemandSupplyLockShadow`）填装；持久化段
    /// （`PersistDomainAndPeggingInTransactionAsync`）在**同一业务事务**内按
    /// `(SupplyKey, DemandKey, LockType)` 先查后写。DB 侧 `DemandSupplyHardLock` 无唯一键
    /// （过滤唯一索引 `UX_DSHL_ActiveKey` 脚本已备但未建），故幂等必须由代码保证。</para>
    ///
    /// <para>本集合只影响落库，不参与分配判定；为空时持久化段零动作。</para>
    /// </summary>
    public List<DemandProtectionLockDraft> DemandProtectionLockDrafts { get; } = new();

    /// <summary>
    /// **需求物料 → 供给阈值 Stage** 映射（`RequiredStageCode` 的物料级真值）。
    ///
    /// 来源 = 本次 BOM 边的 `ChildRequiredStageCode`（主源）→ StagePath `EDGE + IsSupplyThreshold=1`（兜底），
    /// 由 `PeggingOrchestrator.FillRequiredStageCodesAsync` **一次算好、两个消费者共用**：
    ///   ① 运行输入 `LogicalProductionDemand.RequiredStageCode`（Solver 消费）；
    ///   ② 追溯列 `PeggingSupplyAllocation.NextRequiredStageCode`（PM 2026-09-28
    ///      《Stage、生产部门、Routing、Dependency、StageLeadTimeParam 接口裁决回复》§十一 第二处保留）。
    ///
    /// **为何必须按物料直查、而不能走 `LogicalProductionDemand.DemandKey` 中转**：
    ///   `LogicalProductionDemand` **只为「有生产缺口」的需求生成**，纯供给承接（库存/在途直接接走）的需求
    ///   根本不在其中 ⇒ 走 DemandKey 关联必然漏掉大部分承接行（实测 PlanVersionId=540：1,205 行只填出 40 行，
    ///   而 BOM 侧有 30,652 个物料带阈值——缺的是取值路径，不是数据）。
    ///
    /// 注：`SupplyAllocationItem` 无需求物料字段，但 `ValidateEligibility` 红线1 保证
    ///   `supply.MaterialId == demand.MaterialId` ⇒ 本映射可直接用落库行的 `MaterialId` 命中，无需扩 DTO。
    /// </summary>
    public Dictionary<int, string> RequiredStageByMaterialId { get; set; } = new();

    /// <summary>
    /// 是否完全满足（true = 供应充足，false = 供应短缺）
    /// </summary>
    public bool IsFullyAllocated { get; set; }

    /// <summary>
    /// 短缺数量
    /// </summary>
    public decimal ShortageQuantity { get; set; }

    /// <summary>
    /// BOM 遍历路径（用于调试和审计）
    /// </summary>
    public List<BomTraversalNode> BomPath { get; set; } = new();

    /// <summary>
    /// 内存账本（BOM 遍历的扣减过程，供调试和5号位内部使用）
    /// </summary>
    public List<PeggingLedgerEntry> LedgerEntries { get; set; } = new();

    /// <summary>
    /// 逻辑生产需求列表（V1.2）
    /// Pegging阶段形成，交给1号位Solver决定FinalTask
    /// 不持久化到数据库，仅运行时内存DTO
    /// </summary>
    public List<LogicalProductionDemand> LogicalProductionDemands { get; set; } = new();

    /// <summary>
    /// 多层 BOM「任务喂任务」血缘输入（PM 2026-09-10 裁决 R2）：父需求 → 子需求运行时关系。
    /// PeggingLoop 遍历 BOM 时产出，随 LogicalProductionDemands 一起透传 1号位。
    /// </summary>
    public List<MaterialRequirementLink> MaterialRequirementLinks { get; set; } = new();

    /// <summary>
    /// 生成的 TaskDraft 列表（待1号位排程，SourceType = NEW_REQUIREMENT 的供给对应此列表）
    /// V1.2：已废弃，使用LogicalProductionDemands代替
    /// </summary>
    [Obsolete("V1.2: Use LogicalProductionDemands instead")]
    public List<TaskDraft> TaskDrafts { get; set; } = new();

    /// <summary>
    /// 物理 Pegging 草稿（Task-to-Task 血缘，统一持久化阶段写库）
    /// </summary>
    public List<PhysicalPeggingDraft> PhysicalPeggingDrafts { get; set; } = new();

    /// <summary>
    /// Pegging 执行时间戳
    /// </summary>
    public DateTime ExecutedAt { get; set; } = DateTime.Now;

    /// <summary>
    /// 执行耗时（毫秒）
    /// </summary>
    public long ExecutionTimeMs { get; set; }

    /// <summary>
    /// 是否成功
    /// </summary>
    public bool IsSuccess { get; set; }

    /// <summary>
    /// 错误信息（如果失败）
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// 警告信息列表
    /// </summary>
    public List<string> Warnings { get; set; } = new();

    /// <summary>
    /// 跨厂未闭合净缺口结果（CFV1-08，2026-11-13）。
    ///
    /// **这不是 Supply / Allocation**，也不是承诺交期 —— 只记录「本该有合法供给、但确实拿不到」的净量，
    /// 供落库段整批写入 `APS_UnresolvedCrossFactorySupplyResult`（同 Run/PV 先删后插）。
    ///
    /// 终态写入保护（CF-04）：Round1 的 `AvailableAt=NULL` 只是运行中状态，**不得预写
    /// `SH_TIME_UNCLOSED`**；只在唯一 Solver 失败／硬依赖无法闭合时才补该分类。
    /// </summary>
    public List<Core.Entities.APS.UnresolvedCrossFactorySupplyResult> UnresolvedCrossFactorySupplyResults { get; set; } = new();

    /// <summary>
    /// O92 第二步（冻结 CFV1-01～05）：跨厂「无 M 且无合法 SH」的净缺口，**不是供给、不是 LPD**。
    /// <para>以 **0 量** MaterialAvailabilitySlice 挂到**父件**的 allocation 上，让 1号位
    /// <c>GetMaterialEarliestTime</c> 的累计量不足 ⇒ <c>isSufficient=false</c>，父件不会把
    /// 「没有子件生产任务」误当成「料已够」而排满额；同时不伪造 NEW_REQUIREMENT / 源厂 Demand / Task。</para>
    /// </summary>
    public List<MaterialAvailabilitySlice> ShortageMaterialConstraints { get; set; } = new();
}

/// <summary>
/// 供应分配明细项（2号位执行扣减后的实际分配结果）
///
/// SourceType 使用定稿口径：
///   INVENTORY / WIP / PIPELINE / INTER_FACTORY_ORDER /
///   PRODUCTION_INSTRUCTION / PURCHASE_ORDER / NEW_REQUIREMENT
///
/// NEW_REQUIREMENT 类型不写入 PeggingSupplyAllocation，
/// 而是通过 TaskDrafts → 1号位排程实例化 Task → 写物理 Pegging 表（Task-to-Task）
/// </summary>
public class SupplyAllocationItem
{
    /// <summary>
    /// 分配序列号（v5.1.2：在供需扣减成功时生成，非持久化时生成）
    /// </summary>
    public long AllocationSequence { get; set; }

    /// <summary>
    /// 需求键（用于AllocationLineage关联LogicalProductionDemand）
    /// </summary>
    public string DemandKey { get; set; } = string.Empty;

    /// <summary>
    /// 该分配对应的需求节点总需求量（DemandBalance.RequiredQty）。
    /// 同一 DemandKey 被多笔供给拆分覆盖时，多行会重复该值；真实覆盖量以 AllocatedQuantity 为准。
    /// </summary>
    public decimal DemandQuantity { get; set; }

    public int SupplyMaterialId { get; set; }
    public long? SupplySourceId { get; set; }
    public decimal AllocatedQuantity { get; set; }

    /// <summary>
    /// 供应来源类型（定稿枚举，见 SupplySourceType）
    /// </summary>
    public SupplySourceType SourceType { get; set; }

    /// <summary>
    /// 供应来源引用（批次号 / 在途单号 / 出荷指示号等）
    /// </summary>
    public string? SourceReference { get; set; }

    /// <summary>
    /// 供给仓库码（`PeggingSupplyAllocation.SupplyWarehouseCode`）。
    /// 源＝供给池台账 `SupplyLedgerEntry.WarehouseCode`：库存/管道有值，WIP/厂间 SH 天然无仓 ⇒ NULL。
    /// </summary>
    public string? WarehouseCode { get; set; }

    /// <summary>
    /// 供给单据类型（`PeggingSupplyAllocation.SupplyDocumentType`，冻结五值：
    /// `STOCK / SHIPPING_INSTRUCTION / PURCHASE_ORDER / PRODUCTION_INSTRUCTION / PIPELINE`）。
    /// 源＝供给入池时按来源事实映射，不是按 PSA `SupplyType` 反推。
    /// </summary>
    public string? SourceDocumentType { get; set; }

    /// <summary>
    /// 出荷指示号（PRODUCTION_INSTRUCTION 类型专用，经5号位 ValidateZpBpDocumentMatch 校验）
    /// </summary>
    public string? ShippingInstructionNo { get; set; }

    public string FactoryCode { get; set; } = string.Empty;

    /// <summary>
    /// 供给工厂的**主键**（`Factory.Id`），与 <see cref="FactoryCode"/> 同源同次取。
    ///
    /// 【为什么单独存一个整数】`FactoryCode` 是文本厂码（`BJ`/`TJ`/`CN`/`CN6厂`/`SH`），
    /// 下游需要 `FactoryId` 时**不能靠 `int.TryParse` 反解**——文本码永远解析失败、静默得 0。
    /// 2026-11-10 前 `BuildMaterialConstraints` 正是这么写的 ⇒ `MaterialAvailabilitySlice.FactoryId`
    /// **100% 为 0**（当时该字段无消费者，属沉默列缺陷，`O62`）。
    /// 现由供给池台账（`SupplyLedgerEntry.FactoryId`）直接透传，不再反解。
    /// </summary>
    public int FactoryId { get; set; }

    /// <summary>
    /// 跨厂 SH 的源厂 Id（`[Order].SourceFactoryId`）；仅 `INTER_FACTORY_ORDER` 有值。
    /// </summary>
    public int? SourceFactoryId { get; set; }

    /// <summary>
    /// 跨厂 SH 的源厂码（`Factory.Code`，由 `SourceFactoryId` 映射）；源厂未得为 null。
    /// 用于 `PeggingSupplyAllocation.SupplyFactoryCode`＝供给方（发货厂）。
    /// </summary>
    public string? SourceFactoryCode { get; set; }

    /// <summary>供给承诺度（COMMITTED/CONFIRMED/ESTIMATED/NOT_COMMITTED），从 SupplyLedgerEntry 透传；落 PSA.CommitmentStatus。</summary>
    public string? Commitment { get; set; }

    /// <summary>供给置信度（CONFIRMED/ESTIMATED），从 SupplyLedgerEntry 透传；供 MaterialAvailabilitySlice。</summary>
    public string? Confidence { get; set; }

    public int BomLevel { get; set; }

    /// <summary>本笔分配所属订单 Id（`DemandBalance.CurrentOrderId`）。R02-O02 T03 建锁时用于取该订单的保护资格。</summary>
    public long OrderId { get; set; }

    /// <summary>
    /// 供给的**物理锁键**（`SupplyLedgerEntry.SupplyKey`，由 `BuildSupplyLockKey` 统一产出）。
    /// 空串 ＝ 该供给无持久物理身份（虚拟供给／无单号在途）⇒ 不建锁。
    /// </summary>
    public string SupplyKey { get; set; } = string.Empty;

    public DateTime? AvailableAt { get; set; }

    /// <summary>
    /// **原预计到达时间**（PSA.`ETA`；仅采购在途类供给有源，其余为 null）。
    ///
    /// <para>【与 <see cref="AvailableAt"/> 的区别】`AvailableAt` 是**归一后可用时点**
    /// （ETA ＋ Arrival-to-Usable Offset，逾期时按重估后 `ETA*` 计算）；本字段是**三级链选中的原预计到达**
    /// （Manual &gt; ERP &gt; ReleaseDate＋DefaultPurchaseLt），**不做重估、不加 Offset**。
    /// 两者成对：一个回答「供应商说什么时候到」，一个回答「我们按什么时间算可用」。</para>
    ///
    /// <para>【来源】`AvailableTimeCalculator.Explain(...).SelectedEta`——装载时已算出，此前在 `pool.Add` 处被丢弃，
    /// 导致 `PeggingSupplyAllocation.ETA` 全表 0/4,058,382（2026-12-02 5号位 核实）。
    /// 只对 `PIPELINE` 赋值；库存/在制/SH/跨域上游生产**无到货语义**，保持 NULL，不拿别的时点顶替。</para>
    /// </summary>
    public DateTime? Eta { get; set; }

    /// <summary>
    /// 是否在系统滑动冻结窗口内（MES_DISPATCHED，由2号位判断）
    /// </summary>
    public bool IsInFrozenZone { get; set; }
    public int Priority { get; set; }
}

/// <summary>
/// BOM 遍历节点（用于审计）
/// </summary>
public class BomTraversalNode
{
    /// <summary>
    /// 节点ID
    /// </summary>
    public string NodeId { get; set; } = Guid.NewGuid().ToString();

    /// <summary>
    /// 父节点ID
    /// </summary>
    public string? ParentNodeId { get; set; }

    /// <summary>
    /// 物料ID
    /// </summary>
    public int MaterialId { get; set; }

    /// <summary>
    /// 物料编码
    /// </summary>
    public string MaterialCode { get; set; } = string.Empty;

    /// <summary>
    /// BOM 层级
    /// </summary>
    public int Level { get; set; }

    /// <summary>
    /// 需求数量
    /// </summary>
    public decimal RequiredQuantity { get; set; }

    /// <summary>
    /// 已分配数量
    /// </summary>
    public decimal AllocatedQuantity { get; set; }

    /// <summary>
    /// 遍历时间戳
    /// </summary>
    public DateTime TraversedAt { get; set; }
}

/// <summary>
/// Task 草稿（2号位构造的纯内存 DTO，通过 DomainSolveRequest 传给1号位，不落盘）
/// </summary>
public class TaskDraft
{
    public string DraftId { get; set; } = Guid.NewGuid().ToString();
    public int MaterialId { get; set; }
    public string StageCode { get; set; } = string.Empty;
    public string OperationCode { get; set; } = string.Empty;
    public string RouteKey { get; set; } = string.Empty;
    public string? ProductionInstructionNo { get; set; }
    public decimal Quantity { get; set; }
    public string UOM { get; set; } = string.Empty;
    public string FactoryCode { get; set; } = string.Empty;
    public string? Department { get; set; }
    public int ProductFamilyId { get; set; }
    public DateTime EarliestAvailableTime { get; set; }
    public DateTime DueTime { get; set; }
    public string TaskPlanningMode { get; set; } = "OPERATION_FINITE"; // OPERATION_FINITE | STAGE_LEAD_TIME
    public bool IsVirtual { get; set; }
    public long? ExistingMESPlanReleaseId { get; set; }
    public long? ExecutionLockId { get; set; }
    public List<string> UpstreamDraftIds { get; set; } = new();
    public List<AllocationComponent> Components { get; set; } = new();
    public int Priority { get; set; }
    public bool IsUrgent { get; set; }
}

/// <summary>
/// 分配组件（AllocationSequence → ComponentQty）
/// </summary>
public sealed record AllocationComponent(long AllocationSequence, decimal ComponentQty);

/// <summary>
/// 物理 Pegging 草稿（Task-to-Task 血缘，统一持久化阶段写库）
/// </summary>
public class PhysicalPeggingDraft
{
    public string UpstreamDraftId { get; set; } = string.Empty;
    public string DownstreamDraftId { get; set; } = string.Empty;
    public int UpstreamMaterialId { get; set; }
    public int DownstreamMaterialId { get; set; }
    public decimal Quantity { get; set; }
    public string UOM { get; set; } = string.Empty;
    public int InheritedPriority { get; set; }
}
