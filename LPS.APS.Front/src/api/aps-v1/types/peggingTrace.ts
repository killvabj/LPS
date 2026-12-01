/**
 * APS V1 4号位 — Supply/Pegging 追溯 DTO
 *
 * 契约源（逐字段回读，不是自拟）：
 *  - `lps/LPS.APS.Core/Dto/PeggingTraceDtos.cs`（`PeggingTraceDto` / `PeggingTraceSummaryDto`）
 *  - `lps/LPS.APS.Web/Controllers/PeggingTraceController.cs`
 *      GET /api/pegging-trace?planVersionId=&materialCode=&supplyType=&commitmentStatus=
 *                             &orderNo=&supplyDocumentNo=&skip=&take=
 *      GET /api/pegging-trace/order/{orderId}?planVersionId=
 *      GET /api/pegging-trace/summary?planVersionId=
 *    权限 `aps.plan.view`（`PermissionCodes.PlanView`）
 *
 * 冻结依据：
 *  - `06 v1.38 §7.2` 5号位向4号位提供「Supply/Pegging追溯」
 *  - `09 v2.0 §六` 用户输出验收「Supply/Pegging追溯」
 *  - `03 v2.0` 用户输出边界「Supply/Pegging追溯」
 *  - `13 v1.8 §七` 页面展示「Supply/Pegging追溯」
 *  - `01 v1.13:1913` 历史 PlanVersion 下对应 Pegging 关系
 *
 * ⚠️ 后端 `Program.cs` 注册了 `WhenWritingNull` ⇒ **null 字段整个键不出现**（不是 null）。
 *   实测 v2 首行只出现 13 个键，`rootOrderNo` / `commitmentStatus` / `supplyDocumentNo` 等
 *   全部缺键 ⇒ 判空一律用 `== null` / `field ?? '默认'`，**禁止 `=== null`**。
 *
 * 2026-11-29：`PeggingTraceQuery` 补三个服务端筛选参数
 *   （依据 5号位-2026-11-23-复函4号位-九函逐项裁决_下批可落十件 §二 键名逐字清单 P07）：
 *   `demandFactoryCode` / `supplyFactoryCode`（**两参独立**，后端各判各的）
 *   与 `supplyDocumentType`（实库存此列全 NULL ⇒ 筛出 0 行，页面需如实说明）。
 *
 * 2026-12-01：按稿 v0.2 §4 P07「Supply→Allocation→Demand→顶层 SO/PI」补三个字段 + 未闭合结果 DTO
 *   （依据 5号位 2026-11-30 4号位件 P07-R4 / P07-R6 / P07-R8 的落码）：
 *   - `rootInstructionNo`：根订单的 MTS 指令号（**数值**）＝ 与 `GET /api/pi-position`
 *     两侧互认的定位键（PI 位置页用数值指令号，本页 PI 侧订单号是 ERP 单号，两边对不上）。
 *   - `crossFactorySourceFactoryCode` / `crossFactoryTargetFactoryCode`：跨厂 SH 的源厂/目标厂
 *     （只读 JOIN `APS_BOM_CROSS_FACTORY_EDGE_RAW`）。
 *   - `UnresolvedSupplyResultDto` + `PeggingUnresolvedQuery`：`GET /api/pegging-trace/unresolved`
 *     与 `/unresolved/count`（**独立读面**，不与正式 Supply / Allocation 混表）。
 */

import type { IsoDateTime } from './common'

/** 一条 Pegging 分配（PeggingSupplyAllocation 的只读投影） */
export interface PeggingTraceDto {
  id: number
  planVersionId: number
  scheduleRunId: number
  /** 分配顺序（后端 `ORDER BY AllocationSequence` 升序） */
  allocationSequence: number

  // ===== 需求侧 =====
  rootOrderId?: number | null
  rootOrderNo?: string | null
  /**
   * 根订单的 **MTS 指令号（数值）**（5号位 2026-11-30 4号位件 P07-R8 落码）。
   *
   * ⇒ 与 `GET /api/pi-position`（`ProductionInstructionPositionSnapshot.ProductionInstructionNo`）
   *   **两侧互认的定位键**：本页 PI 侧订单号是 ERP 单号（如 `P16397033`），
   *   PI 位置页那边是纯数值（如 `16397033`）⇒ 对不上，只能靠这一列搭桥。
   */
  rootInstructionNo?: string | null
  /** 当前需求所属订单（下阶展开时可能不同于根订单） */
  currentOrderId?: number | null
  currentOrderNo?: string | null
  orderType?: string | null
  materialCode: string
  materialId: number
  demandFactoryCode?: string | null
  demandStageCode?: string | null
  demandQty?: number | null

  // ===== 分配结果 =====
  allocatedQty: number

  // ===== 供给侧 =====
  /**
   * 供给类型。**值域以本次响应为准**，不要套用页面上别处的 9 类枚举：
   * dev v2 实测为 `INVENTORY / PIPELINE / WIP / INTER_FACTORY_ORDER`，
   * 与 `types/common.ts` 的 `SUPPLY_TYPES`（文档第 13 节来源分类）**不是同一集合**。
   */
  supplyType: string
  supplyFactoryCode?: string | null
  supplyWarehouseCode?: string | null
  /** ⚠️ System.Text.Json CamelCase 只压首段 ⇒ 该键名是 `eRPProperty`，不是 `erpProperty` */
  eRPProperty?: string | null
  supplyDocumentType?: string | null
  supplyDocumentNo?: string | null
  supplyMode?: string | null
  crossFactoryEdgeId?: number | null
  /**
   * 跨厂 SH 的**源厂**（5号位 2026-11-30 4号位件 P07-R6 落码；
   * 只读 JOIN `APS_BOM_CROSS_FACTORY_EDGE_RAW.FromFactoryCode`）。
   * ⚠️ 实测全库 `INTER_FACTORY_ORDER` 行的源/目标厂**两列从不互异**
   *   （BJ-BJ 20,054／CN-CN 424／TJ-TJ 100）⇒ 页面照实显示，不改写、不互推。
   */
  crossFactorySourceFactoryCode?: string | null
  /** 跨厂 SH 的**目标厂**（同上，`FromFactoryCode`/`ToFactoryCode` 的目标侧） */
  crossFactoryTargetFactoryCode?: string | null
  transportLeadTimeHours?: number | null

  // ===== 时间 =====
  eta?: IsoDateTime | null
  knownAvailableTime?: IsoDateTime | null
  /** `COMMITTED / CONFIRMED / ESTIMATED / NOT_COMMITTED` 等；dev v2 实测大量缺键（汇总计为 UNKNOWN） */
  commitmentStatus?: string | null

  // ===== Stage 路径 =====
  attachStageCode?: string | null
  completedStageCode?: string | null
  nextRequiredStageCode?: string | null

  createdAt: IsoDateTime
}

/** 按 SupplyType 的汇总行 */
export interface SupplyTypeCountDto {
  supplyType: string
  count: number
  totalAllocatedQty: number
}

/** 按 CommitmentStatus 的汇总行 */
export interface CommitmentStatusCountDto {
  commitmentStatus: string
  count: number
  totalAllocatedQty: number
}

/** `GET /api/pegging-trace/summary` */
export interface PeggingTraceSummaryDto {
  planVersionId: number
  /**
   * 该版本 Pegging 分配总条数。
   *
   * ⚠️ 口径（2026-11-14 5号位 R2.4 裁定）：**收进用户数据范围**（同列表的
   *   `TraceScopePredicate`）⇒ 受限账号读到的是**本账号可见**的笔数，不再是全厂数。
   *   但**仍不随列表筛选变化**（summary 不带六个筛选谓词）⇒ 它是「本版本、本账号可见」的总数。
   */
  totalAllocations: number
  supplyTypeCounts: SupplyTypeCountDto[]
  commitmentStatusCounts: CommitmentStatusCountDto[]
  /**
   * 后端 DTO 里有该字段，但当前实现恒为空数组（dev v2 实测）。
   * ⇒ 列表数据一律走 `GET /api/pegging-trace`，不要指望这里。
   */
  items: PeggingTraceDto[]
  /**
   * 供给事实批次**是否在**（2026-11-17 5号位 r14240/r14241 落码，dev 实测键存在）。
   *
   * 三态，**不是布尔**：
   *  - `true`  ⇒ 供给批次在（本版有可归集的供给事实来源）
   *  - `false` ⇒ **源批缺**：没有可用的供给事实批次 ⇒ 归集不到分配记录
   *  - `null` / 键缺 ⇒ **未判定**：后端没给这一位 ⇒ 页面不得替它下结论
   *
   * ⚠️ 与「版本级 `sourceScheduleRunId` 为空」是**两层判据**，不合并：
   *   前者说「供给事实批次在不在」，后者说「这个计划版本有没有记到来源排程批次」。
   */
  supplyBatchPresent?: boolean | null
  /** 供给事实批次号（`supplyBatchPresent=true` 时给出，如 `PIPELINE_20261117_122517`） */
  supplyBatchNo?: string | null
}

/**
 * `GET /api/pegging-trace/count`（5号位 2026-11-14 落码，形状 B）
 *
 * - 参数与列表端点**完全相同**（planVersionId + 六个筛选谓词，不带 skip/take）。
 * - WHERE 文本与列表**同源单源**（`TraceWhereCore` + `TraceScopePredicate`）
 *   ⇒ total 对受限账号也是真的（dev 实测 pmc 17,181 ＝ 其列表真实行数）。
 * - 沿用统一 `ApiResponse` 信封，`data` 只有 `total` 一个字段。
 */
export interface PeggingTraceCountDto {
  total: number
}

/**
 * **未闭合结果**（5号位 2026-11-30 4号位件 P07-R4 落码）
 *
 * 源＝`APS_UnresolvedCrossFactorySupplyResult`（只读投影；**独立表**，不并入主列表）。
 * ⚠️ 稿 v0.2 §4 P07 第 235 行：这类事实是「**非正式、非承诺**结果」，
 *   只能作**辅助说明 / 未闭合结果显示**，**不得伪装成正式 Supply / Allocation / PI / SH 单据**
 *   ⇒ 前端把它放在**独立页签**，不与供给清单混表。
 * ⚠️ 实测：7 个 PV 共 2,165 行，`unresolvedCategory` 唯一值 `SH_MISSING`，
 *   `commitmentStatus` 唯一值 `NOT_COMMITTED`；PV 999679 = **0 行**（是「明确零」不是「查不到」）。
 */
export interface UnresolvedSupplyResultDto {
  id: number
  planVersionId: number
  scheduleRunId?: number | null
  rootOrderId?: number | null
  /** 根订单号（`[Order]` LEFT JOIN ⇒ 不可关联时为 null） */
  rootOrderNo?: string | null
  /** 需求侧键（写侧原值，形如 `ORDER_13048513_WIP-Y440P-210-02_3`） */
  rootDemandKey?: string | null
  materialId?: number | null
  materialCode?: string | null
  domainKey?: string | null
  /** 源厂（`Factory.Id → Code`；实测源厂列全 NULL ⇒ 常为 null，不猜） */
  sourceFactoryCode?: string | null
  /** 目标厂（同上） */
  targetFactoryCode?: string | null
  /** 需求时点（写侧；实测全 NULL ⇒ 页面按「未提供」显示） */
  needByTime?: IsoDateTime | null
  requiredQty: number
  legallyAllocatedQty: number
  unresolvedQty: number
  /** 未闭合分类码（原值透出，不建词表） */
  unresolvedCategory?: string | null
  /** 实际 SH 单号（写侧；实测全 NULL） */
  actualSHOrderNo?: string | null
  /** 实际 PI 号（写侧；实测全 NULL） */
  actualProductionInstructionNo?: string | null
  evidenceBasisCode?: string | null
  issueRemark?: string | null
  /** 承诺性（实测 `NOT_COMMITTED` ＝ 稿里的「非承诺」事实位） */
  commitmentStatus?: string | null
  createdAt: IsoDateTime
}

/** `GET /api/pegging-trace/unresolved` 与 `/unresolved/count` 的查询参数（两端点同名同义） */
export interface PeggingUnresolvedQuery {
  planVersionId: number
  materialCode?: string
  /** 未闭合分类码（实测唯一值 `SH_MISSING`） */
  category?: string
  skip?: number
  take?: number
}

/** 列表查询（`skip` 从 0 起；`take` 后端 >500 或 <=0 时静默回落 100 ⇒ 前端自夹 ≤200） */
export interface PeggingTraceQuery {
  planVersionId: number
  materialCode?: string
  supplyType?: string
  commitmentStatus?: string
  /** 订单号模糊（后端 LIKE 命中 `RootOrderNo` / `CurrentOrderNo`） */
  orderNo?: string
  /** 根订单 Id 精确（后端 `RootOrderId = @RootOrderId`；实测 100% 非空） */
  rootOrderId?: number
  supplyDocumentNo?: string
  /**
   * 需求工厂码（5号位 2026-11-23 复函 §一.9 键名逐字清单 P07：两厂码是**两个独立参数**）
   *
   * ⚠️ 两参**各自一个谓词**，同时给时按 SQL 取交集（dev 实测：`demandFactoryCode=BJ`
   *   + `supplyFactoryCode=ZZZ` ⇒ 0 行；单独 `demandFactoryCode=BJ` ⇒ 99,564 行）。
   *   回执明令**不合成「任一命中」**（两侧语义不同，混判必误导）⇒ 前端**不做**本地并集。
   */
  demandFactoryCode?: string
  /** 供给工厂码（同上，独立参数） */
  supplyFactoryCode?: string
  /** 供应单据类型（逗号串；后端 `SupplyDocumentType` 列实库全 NULL ⇒ 现值域下筛出 0 行） */
  supplyDocumentType?: string
  skip?: number
  take?: number
}
