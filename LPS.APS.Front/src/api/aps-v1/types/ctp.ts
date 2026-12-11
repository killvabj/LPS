/**
 * CTP / 插单评估 DTO（占位）
 *
 * @see 4号位文档第 7-8 节（页面 4：CTP / 插单评估 + 跨 Domain CTP）
 * 后端未实现，等 3 号位落地后对齐。
 *
 * 验收场景参考：
 *  - U07（Estimated 采购明显标记 NOT_COMMITTED）
 *  - U08（CTP 可按期，最早日期和原因正确）
 *  - U09（CTP 无法按期，显示根因，不只显示 DUE_DATE_RISK）
 *  - U11（CTP Purpose 永远不能激活 — 此处只做展示，不暴露"采用"按钮）
 *  - U15（MaxImpactedOrders 超阈值：Warning，不表示截断）
 */

import type { DomainKey, IsoDate, IsoDateTime } from './common'
import type { ReasonCode } from './explanation'

/** CTP 输入（插单评估请求） */
export interface CtpInput {
  /** 新订单 CanonicalId（ERP / 内部统一编号） */
  orderCanonicalId: string
  materialCode: string
  quantity: number
  factoryCode: string
  /** 客户请求交期 */
  requestedDueDate: IsoDate
  customerCode?: string
  /** 业务用途标签（CTP / INSERT_IMPACT_ANALYSIS — 后端不允许激活） */
  purpose: 'CTP' | 'INSERT_IMPACT_ANALYSIS'
  /**
   * 业务域键（可选，**2026-11-26 恢复透传**）
   *
   * 2026-09-30 撤下拉时的口径是「前端不再传，由后端按 materialCode+factoryCode 自动 resolve」；
   * 2026-11-26 dev 实看（ws_pmc02 评 P5517788）证明该口径在**范围校验**这一层不成立：
   *  - 后端 resolve 只认 **IsActive=1** 的域（DomainResolver.cs:43）⇒ BJ 的 FRL 族物料解析到
   *    **全厂族域** `FAMILY_FRL`；
   *  - 而 BJ 计划员/车间计划员的授权域是**厂×族域** `BJ_FAMILY_FRL`（该域定义当前 IsActive=false）
   *    ⇒ F-G4 范围二次校验判越界 ⇒ HTTP 403「业务范围越界（Domain）：FAMILY_FRL 不在当前用户授权范围」。
   *  - 契约 §3.2：**显式 domainKey 优先**，缺省才 resolve ⇒ 前端带上
   *    「用户正在看的那个计划版本所属的域」（选单池响应回 `domainKey`），评估即落在该域，
   *    既过得了范围校验，也与用户看的版本是同一个域。
   *  - 拿不到版本域（纯新单、选单池未加载）⇒ **不带该字段** ⇒ 交回后端 resolve。
   *  - 多域歧义 / 无匹配 → 后端 400「无法自动确定 DomainKey」（红线 #4）
   */
  domainKey?: string
}

/** CTP 受影响订单 */
export interface CtpImpactedOrder {
  orderId: number
  orderNo: string
  /** 原完成时间 */
  originalCompletion: IsoDateTime
  /** 新完成时间（若 CTP 插入导致延期） */
  newCompletion?: IsoDateTime
  /**
   * 正式客户交期（**读面未提供** — 2026-12-10 已出函 5号位，见 P09 回执 R3）
   *
   * ⚠️ 缺这一项 ⇒「**加重延期**」（原已延期又被推后）判不出来
   *   ⇒ 前端只显「未提供」，**不拿完成时间与请求交期互相顶替**（§2.3：NULL 是未知，不能转 0）。
   */
  dueDate?: IsoDate
  /** 是否从 On-time 变为 Delayed */
  becomesDelayed: boolean
  /** 是否触发 Protection 冲突 */
  hasProtectionConflict: boolean
}

/** 数量—时间切片（跨域 Quantity-Time 必须保留分段，冻结 01 §76） */
export interface CtpQuantityTimeSegment {
  /** 分段数量 */
  quantity: number
  /** 分段可用时间 */
  availableTime: IsoDateTime
}

/** CTP 单 Domain 结果 */
export interface CtpDomainResult {
  domainKey: DomainKey
  /** 该 Domain 的最早完成时间 */
  earliestCompletion: IsoDateTime
  /** 主要瓶颈描述 */
  mainBottleneck: string
  /** 是否成功 */
  success: boolean
  /** 失败原因 */
  failureReason?: string
  /**
   * 数量—时间切片（冻结 01 §76：跨域必须保留分段，不得只汇总成一个时间点）
   *
   * 2026-12-10：后端 `CtpDomainResultDto.QuantityTimeSegments` **已提供**，前端此前未接
   *   ⇒ 跨域卡补显示（供下游允许分批启动）。
   */
  quantityTimeSegments?: CtpQuantityTimeSegment[]
}

/**
 * CTP 主要原因（根因优先，不只显示 DUE_DATE_RISK）
 *
 * 2026-10-19 更正：`reasonCode` 此前自拟了 **5 码**
 * （`MATERIAL_AVAILABLE / CAPACITY_LIMIT / CROSS_DOMAIN_HANDOFF / DEMAND_PROTECTION_CONFLICT / DUE_DATE_RISK`），
 * 与冻结 `07 v5.1.13 §八.1` 权威 15 码**只有 `DUE_DATE_RISK` 一处重合**，违反
 * 「ReasonCode 不得同义重复创建多个原因码」。改为复用 `types/explanation.ts` 的 `ReasonCode`，
 * 与甘特 / Explanation 页共用**唯一**一份码表。
 *
 * ⚠️ 未知码仍要能显示：后端若返回 15 码之外的受控扩展值，UI 一律原样展示码值
 * （`待核对·<码>`），不得渲染成空白标签（见 `Ctp.vue` 的 `reasonLabelOf`）。
 */
export interface CtpReason {
  reasonCode: ReasonCode
  description: string
  /** 是否 Estimated（4号位文档第 7 节：必须显示徽章） */
  isEstimated: boolean
  /** 关联对象引用 */
  relatedRef?: string
}

/** CtpResultDto — CTP / 插单评估结果 */
export interface CtpResultDto {
  /** 是否能按 RequestedDueDate 完成 */
  meetsRequestedDueDate: boolean
  /** 最早完成日期 */
  earliestCompletion: IsoDateTime
  /** 是否依赖 ESTIMATED 供给（U07） */
  dependsOnEstimatedSupply: boolean
  /** 影响订单数（U15：超阈值时仅 Warning，不表示截断） */
  impactedOrderCount: number
  /** MaxImpactedOrders 阈值（前端比对用） */
  maxImpactedOrdersThreshold: number
  /** 受影响订单明细 */
  impactedOrders: CtpImpactedOrder[]
  /** Protection 冲突列表 */
  protectionConflicts: Array<{
    orderId: number
    orderNo: string
    conflictType: string
    description: string
  }>
  /** 主要瓶颈 */
  mainBottleneck: string
  /** 主要原因（根因优先） */
  reasons: CtpReason[]
  /** 是否单 Domain Candidate（4号位文档第 9 节） */
  isSingleDomain: boolean
  /** 跨 Domain 时是否完成链式 WHATIF（V1 仅汇总展示） */
  isCrossDomainChained: boolean
  /** 各 Domain 结果（跨 Domain 时填充） */
  domainResults?: CtpDomainResult[]
  /**
   * 排程域键（**读面未提供** — 2026-12-10 已出函 5号位，见 P09 回执 R2）
   *
   * 口径标注四件套（§2.1 第 2 条）：`DomainKey ＋ PlanVersionId ＋ RunId ＋ DataCutoffTime`。
   * 后端当前结果 DTO **一项都没有** ⇒ 页面显「未提供」，**不由前端自造**。
   */
  domainKey?: DomainKey
  /** 计划版本 Id（读面未提供；回执 R2） */
  planVersionId?: number
  /** 排产运行 Id（读面未提供；回执 R2） */
  runId?: number
  /** 数据截止时间（读面未提供；回执 R2） */
  dataCutoffTime?: IsoDateTime
}
