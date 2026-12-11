/**
 * APS V1 4号位 — 异常与原因解释 API（按 5号位 2026-10-09 函件 R1 + 10-10 冻结基线收口）
 *
 * @see 4号位文档第 11-12 节（页面 6：异常与原因解释）
 * @see 5号位 lps/LPS.APS.Web/Controllers/ExplanationController.cs（L41-94）
 * @see 5号位 lps/LPS.APS.Web/Controllers/BusinessFactIssueController.cs :60-95（聚合业务事实问题独立端点）
 * @see 5号位 lps/LPS.APS.BusinessRules/Services/ExplanationQueryService.cs
 * @see 5号位 lps/LPS.APS.Core/Dto/ExplanationDtos.cs :48-66
 *
 * 端点契约（5号位 落码）：
 *   GET /api/explanation?planVersionId=  - 列表查询（filter: objectType/reasonCode/severity/skip/take）
 *   GET /api/explanation/summary?planVersionId=  - 汇总（含 items[] + 按 ReasonCode 分组）
 *   GET /api/business-fact-issues?source=&materialCode=&factoryCode=&issueType=&keyword=...  - 业务事实问题（独立聚合）
 *
 * 10-09 改造：
 *  - R1 ReasonCode 字典对齐 v5.1.10 §八.1 15 码全集（@see types/explanation.ts REASON_CODES）
 *  - ObjectType 5 码 / Severity 3 码（@see types/explanation.ts）
 *  - 撤 ScheduleFailureInfo（5号位 关键纠正 3「后端无此实体」）
 *  - 修 400 bug：原 `apsHttp.get({url:'/api/explanation/summary'})` 漏 planVersionId query
 *    → 改 `params: { planVersionId }`（与 controller 签名 [FromQuery] int planVersionId 一致）
 *  - 端点对齐：调用 `/api/explanation/summary`（含 items[]）+ `/api/explanation`（list 备查）
 *
 * 10-10 收口：
 *  - 撤 RescheduleRecommendation / EquipmentFailure DTO（冻结基线无要求）
 *  - 撤 mockRecommendations / mockEquipmentFailures
 *  - 业务事实问题改为独立调用 `/api/business-fact-issues` 聚合（替代原占位 mockBusinessIssues）
 *  - 10-10 撤 .catch(() => []) 降级：5号位 回执确认根因=查错库（DatabaseId.APS→ODS），
 *    表在 ODS/MES_Integration 已存在，端点返 200；前端不再吞真错误（吞错会掩盖未来 DDL 漂移）
 *  - 10-10 business-fact-issues 分页 + total + PageResult 包装：
 *    - getByPlanVersion 调 pageIndex=1 pageSize=20 首查
 *    - 新增 listBusinessFactIssues(opts) 给 store 翻页用
 *    - 后端契约建议改 PageResult<T>（@see ./types/common.ts:62-67，TaskSplitRuleConfig 已用同模式）
 *    - 函件：frontNew/docs/4号位-2026-10-10-business-fact-issues分页severity排序total-给5号位.md
 *
 * 10-12 收口（5号位 — 零契约变更）：
 *  - 后端 BOM Issues 表引用 由 `MES_APS_BOM_Workset_Issues`（DatabaseId.ODS 直连）改为
 *    `ext_MES_APS_BOM_Workset_Issues` 同义词（DatabaseId.APS 单连接，经 linked server [mes] 指向 ODS 源表）
 *  - 单连接简化：仓储两处 BOM 查询 (QueryBomWorksetIssuesAsync + CountBomWorksetIssuesAsync)
 *    不再跨库分连接，端点 URL / PageResult 结构 / severity 排序 / skip 修复行为与 10-10 落地一致
 *  - 2.B 更正：前封 §二"跨服务器不可行"判断不再成立（同义词下单连接可跨表 UNION）；
 *    性能未压测，维持 2.A（保持当前实现），2.B 升级为 V1.5 评估项
 *  - **前端零动作**：E23 静态 / E24 动态契约不变；端点 URL / Query 参数 / 响应 page 字段未动
 *  - **排障注意**：dev 若再报 business-fact-issues / MES_APS_BOM_Workset_Issues 相关错误，
 *    应查 linked server [mes] 与同义词 APS_Production.dbo.ext_MES_APS_BOM_Workset_Issues，
 *    而非 ODS 直连（命名沿用 ext_* 防腐层惯例）
 *  - 函件：frontNew/docs/5号位-2026-10-12-business-fact-issues回执更新-同义词落地2B可行性更正-给4号位.md
 *
 * 2026-11-05 修三处真缺陷（dev 实测 + 源码定位）：
 *  ① KPI 百分比分母错：Summary 端点 `totalCount`（权威总数）前端没接，页面拿「已加载条数」
 *     当分母 ⇒ dev 上出现「错误 538% / 警告 516%」。现 totalCount 进 DTO，作分母。
 *  ② 列表静默截断：后端 `ExplanationQueryRepository.cs:113` 把 Summary.items 写死成
 *     `QueryAsync(..., severity:"ERROR", take:50)` ⇒ 只看得见 50 条 ERROR，258 条 INFO 与
 *     其它 ObjectType 分组全不可见且无任何提示。现改走列表端点 `/api/explanation` 分页加载。
 *  ③ 事实 DTO 字段名对不上：后端返 `id`/`createdAt`/四个来源 Id，前端却按 `factId`/`occurredAt`/
 *     `objectRef` 取 ⇒ 「对象」格恒空、时间恒 `Invalid Date`、`:key` 恒 undefined。
 *     现统一经 `toScheduleExplanationFact()` 映射（objectRef 由需求号/域键/来源 Id 派生）。
 *
 * 2026-11-29：增 **Demand 数量对账（Q/S/U 制造净量账）** 两个端点
 *   —— 依据 5号位-2026-11-29-复函4号位《订单展开工作区六项回执》§一 R3-①（落码 r14536～r14540）：
 *   - `getDemandReconciliation`：列表（skip/take），供 P02/P03 展开工作区的「制造净量账」栏；
 *   - `getDemandReconciliationCount`：**与列表同一 WHERE 单源**的总数，供「已加载 M 行 / 共 N 行」。
 *   ⚠️ **这是第二本账**（制造净量 Q/S/U），与「需求数量账」（Pegging 正式供给）**两本账禁互加**；
 *     前端**不重算 Q/S/U**（后端落库原值，S>Q 时 U=0 而 Q≠S+U 由原值显形）。
 *   ⚠️ 与 PSA 的 `allocationSequence` **不同族** ⇒ 本轮**只按订单级**取，**不做 Demand 级联动**
 *     （共同键待 0 号位裁定）。
 *
 * 2026-11-30：增 `getExplanationCount`（`GET /api/explanation/count?planVersionId=&orderId=`）
 *   —— 依据 5号位-2026-11-30-复函4号位《结构收口五问回执》§二.2（落码 r14545～r14549）：
 *   与列表**同一 `ExpWhere` 单源**，供 P02/P03「异常导航」显示「本单异常 N 条」。
 *
 * 2026-11-30：**订单级收窄**（P08 深链接收 P02/P03 带来的 `?orderId=`）
 *   —— 依据 稿 v0.2 §P08「导航」：从 P03 跳 P08 时要**传入对象身份**（订单），
 *     P08 收到后把「排程解释事实」清单**按这一单收窄**（服务端 `orderId` 参数，列表端点已支持）。
 *   ⚠️ **`/api/explanation/summary` 无 `orderId` 参数** ⇒ 顶部 KPI（错误/警告/提示占比）
 *     与版本下拉里的条数**仍是整版口径**，页面须与「按订单收窄的清单」分开标注，
 *     不把两个口径混在一句话里（§0.2 ②：口径不同就分开说）。
 *   ⇒ 订单级总数另走 `/api/explanation/count?planVersionId=&orderId=`（与列表同一 WHERE 单源）。
 *
 * 2026-12-08（P08 页整页重写）：**只扩参数、不改端点语义**——
 *   - `getExplanationCount` 加 `occurredFrom` / `occurredTo`（后端 `ExplanationController.cs:131-132` 已支持）；
 *   - `getDemandReconciliation` 与 `getDemandReconciliationCount` 加 `logicalDemandKey`（后端 :160/:187 已支持）。
 *   起因：P08 要求「全部条件支持**服务端**筛选、排序」，而这两组端点原先前端只能传 PV/订单。
 *   ⇒ 参数名与后端 `[FromQuery]` 完全一致，未新增任何前端自造筛参。
 */

import { apsHttp, APS_USE_MOCK } from './http'
import type {
  BusinessFactIssue,
  DemandReconciliationRowDto,
  ExplanationEvidence,
  ExplanationViewDto,
  ReasonCodeCount,
  ReasonCodeValue,
  ScheduleExplanationFact
} from './types'

/* ===== 排程解释事实：分页加载常量（2026-11-05） ===== */
/**
 * 后端列表端点单页上限：`ExplanationQueryService.cs:38` — `if (take > 500) take = 500;`
 * ⇒ 前端每页最多拿 500 条，多了会被后端夹住（且不报错，静默截断 ⇒ 必须自己分页）。
 */
export const EXPLANATION_FACT_PAGE_SIZE = 500
/** 首屏最多加载条数（dev 最大版本 190 有 37.4 万条 ⇒ 不能一次全拉） */
export const EXPLANATION_FACT_INITIAL_MAX = 1000
/** 累计加载上限（点「继续加载」最多加到这里，防把浏览器拖死） */
export const EXPLANATION_FACT_LOAD_MAX = 5000

/* ===== Mock 构造器（与 5号位 Summary 端点 DTO 1:1 对齐） ===== */

const ISO_NOW = () => new Date().toISOString()
const ISO_HOUR_AGO = () => new Date(Date.now() - 3600_000).toISOString()
const ISO_4H_AGO = () => new Date(Date.now() - 4 * 3600_000).toISOString()

/** mock 排程解释事实（15 码全覆盖，每码至少 1 条以验证字典完整性） */
const mockFacts = (planVersionId: number): ScheduleExplanationFact[] => [
  // 5号位 实际产出的 5 码（@see PhaseThreeDiagnostics.cs L258/281/291/303/326/347/403/409）
  {
    factId: 1,
    planVersionId,
    objectType: 'TASK',
    objectRef: 'T-1001',
    reasonCode: 'MATERIAL_SHORTAGE',
    severity: 'WARN',
    impactHours: 4.5,
    evidenceJson: JSON.stringify({
      evidenceType: 'MATERIAL',
      summary: '物料 M-005 库存低于安全水位'
    }),
    occurredAt: ISO_NOW()
  },
  {
    factId: 2,
    planVersionId,
    objectType: 'RESOURCE',
    objectRef: 'MC01',
    reasonCode: 'FROZEN_ZONE_LOCK',
    severity: 'ERROR',
    impactHours: 12,
    evidenceJson: JSON.stringify({
      evidenceType: 'LOCK',
      summary: '冻结区 9-5~7 锁定 MC01 产能窗口'
    }),
    occurredAt: ISO_HOUR_AGO()
  },
  {
    factId: 3,
    planVersionId,
    objectType: 'ORDER',
    objectRef: 'ORD-2026-0023',
    reasonCode: 'PRECEDENCE_WAIT',
    severity: 'WARN',
    impactHours: 6,
    evidenceJson: JSON.stringify({
      evidenceType: 'PRECEDENCE',
      summary: '前序任务 T-1001 延期导致开工推迟'
    }),
    occurredAt: ISO_HOUR_AGO()
  },
  {
    factId: 4,
    planVersionId,
    objectType: 'STAGE',
    objectRef: 'STG-AS-02',
    reasonCode: 'RESOURCE_CAPACITY_WAIT',
    severity: 'INFO',
    impactHours: 0,
    evidenceJson: JSON.stringify({
      evidenceType: 'CROSS_DOMAIN_RESOURCE_BLOCK',
      summary: '跨 Domain TEST 占用 STG-AS-02 至 9-4'
    }),
    occurredAt: ISO_4H_AGO()
  },
  {
    factId: 5,
    planVersionId,
    objectType: 'TASK',
    objectRef: 'T-1002',
    reasonCode: 'ROUTING_FALLBACK',
    severity: 'WARN',
    impactHours: 3,
    evidenceJson: JSON.stringify({
      evidenceType: 'ROUTING',
      summary: 'Routing 资格降级到次优资源'
    }),
    occurredAt: ISO_HOUR_AGO()
  },
  // 字典完整性补全：5号位 PhaseThreeDiagnostics 暂不产出但冻结文档列出的 10 码
  {
    factId: 6,
    planVersionId,
    objectType: 'ORDER',
    objectRef: 'ORD-2026-0024',
    reasonCode: 'DUE_DATE_RISK',
    severity: 'WARN',
    impactHours: 8,
    evidenceJson: JSON.stringify({ evidenceType: 'DUE_DATE', summary: '订单交期风险' }),
    occurredAt: ISO_HOUR_AGO()
  },
  {
    factId: 7,
    planVersionId,
    objectType: 'ORDER',
    objectRef: 'ORD-2026-0025',
    reasonCode: 'PRIORITY_LOWER_THAN_OTHERS',
    severity: 'INFO',
    impactHours: 0,
    evidenceJson: JSON.stringify({ evidenceType: 'PRIORITY', summary: '优先级低于 VIP 订单' }),
    occurredAt: ISO_4H_AGO()
  }
]

const mockBusinessIssues = (): BusinessFactIssue[] => [
  {
    issueId: 1,
    source: 'BOM_WORKSET',
    issueType: 'BOM_MISSING',
    severity: 'WARN',
    detail: 'BOM-2026-X 缺 M-008 子件',
    materialCode: 'M-008',
    documentNo: 'BOM-2026-X',
    reviewStatus: 'PENDING',
    occurredAt: ISO_HOUR_AGO()
  },
  {
    issueId: 2,
    source: 'PI_POSITION',
    issueType: 'PI_POSITION_MISMATCH',
    severity: 'WARN',
    detail: 'PI-2026-3320 缺 XC 数量，Stage-3 不可定位',
    documentNo: 'PI-2026-3320',
    stageCode: 'STG-3',
    reviewStatus: 'PENDING',
    occurredAt: ISO_4H_AGO()
  }
]

/**
 * mock ExplanationViewDto（与 lps/LPS.APS.Core/Dto/ExplanationDtos.cs :48 ExplanationSummaryDto 字段对齐）
 *  - scheduleExplanationFacts = items
 *  - totalCount = 权威总数（= errorCount + warnCount + infoCount；2026-11-05 补，KPI 分母靠它）
 *  - errorCount / warnCount / infoCount = Summary 端点权威数
 *  - reasonCodeCounts = Summary 端点按 15 码分布
 *  - businessFactIssues = mockBusinessIssues（mock 模式独立填充）
 */
const mockExplanation = (planVersionId: number): ExplanationViewDto => {
  const facts = mockFacts(planVersionId)
  const errorCount = facts.filter((f) => f.severity === 'ERROR').length
  const warnCount = facts.filter((f) => f.severity === 'WARN').length
  const infoCount = facts.filter((f) => f.severity === 'INFO').length

  // reasonCodeCounts = 按 reasonCode group
  const byCode = new Map<string, { count: number; totalImpactHours: number }>()
  facts.forEach((f) => {
    const cur = byCode.get(f.reasonCode) ?? { count: 0, totalImpactHours: 0 }
    cur.count += 1
    cur.totalImpactHours += f.impactHours ?? 0
    byCode.set(f.reasonCode, cur)
  })
  const reasonCodeCounts = Array.from(byCode.entries()).map(([reasonCode, v]) => ({
    reasonCode: reasonCode as ScheduleExplanationFact['reasonCode'],
    count: v.count,
    totalImpactHours: v.totalImpactHours
  }))

  return {
    planVersionId,
    totalCount: errorCount + warnCount + infoCount,
    scheduleExplanationFacts: facts,
    businessFactIssues: mockBusinessIssues(),
    businessFactIssuesTotal: mockBusinessIssues().length,
    businessFactIssuesPage: 1,
    businessFactIssuesPageSize: 20,
    errorCount,
    warnCount,
    infoCount,
    reasonCodeCounts
  }
}

/** 业务事实问题后端 DTO 原始字段（id 而非 issueId；createdAt 而非 occurredAt） */
interface BusinessFactIssueRawDto {
  id: number
  source: string
  issueType: string
  severity: string
  detail: string
  materialCode?: string
  factoryCode?: string
  documentNo?: string
  stageCode?: string
  affectedQuantity?: number
  degradeAction?: string
  reviewStatus: string
  reviewedBy?: string
  reviewedAt?: string
  createdAt: string
}

/**
 * business-fact-issues 端点响应包装（5号位 10-10 落地版）
 *  - 字段名 page（不是 pageIndex）—— 5号位 落地回执明确告知
 *    （@see frontNew/docs/5号位-2026-10-10-business-fact-issues分页severity排序total已落地-回执-给4号位.md）
 *  - 与 PageResult<T> 通用类型（@see types/common.ts:62-67，pageIndex 字段）不同
 *  - 与 LPS.APS.Core.Dto.PageResult<T>（RBAC/TaskSplitRuleConfig/ManualETA 同源）一致
 *  - 不用改造 PageResult<T> 全局（会触发 13 文件级联），仅在 explanation 模块适配
 */
interface BusinessFactIssueResponsePage {
  items: BusinessFactIssueRawDto[]
  total: number
  page: number
  pageSize: number
}

/** 原始 DTO → 前端 view DTO 转换（id → issueId / createdAt → occurredAt） */
function toBusinessFactIssue(r: BusinessFactIssueRawDto): BusinessFactIssue {
  return {
    issueId: r.id,
    source: r.source as BusinessFactIssue['source'],
    issueType: r.issueType,
    // 后端 4 码（INFO/WARN/ERROR/CRITICAL）→ 前端 view 用 EXPLANATION_SEVERITY_TAG 渲染，未命中走 default
    severity: r.severity as BusinessFactIssue['severity'],
    detail: r.detail,
    materialCode: r.materialCode ?? undefined,
    factoryCode: r.factoryCode ?? undefined,
    documentNo: r.documentNo ?? undefined,
    stageCode: r.stageCode ?? undefined,
    affectedQuantity: r.affectedQuantity ?? undefined,
    degradeAction: r.degradeAction ?? undefined,
    reviewStatus: r.reviewStatus as BusinessFactIssue['reviewStatus'],
    reviewedBy: r.reviewedBy ?? undefined,
    reviewedAt: r.reviewedAt ?? undefined,
    occurredAt: r.createdAt
  }
}

/* ===== 排程解释事实：后端原始 DTO → 前端视图模型（2026-11-05） ===== */
/**
 * 后端 `ExplanationDto` 原始字段（@see lps/LPS.APS.Core/Dto/ExplanationDtos.cs :9-43）。
 *
 * ⚠️ 字段名与前端视图模型**不同**：后端是 `id` / `createdAt`，前端要 `factId` / `occurredAt`，
 * 且 `objectRef` 后端**根本没有**（要前端派生）。此前前端直接把后端 JSON 当视图模型用，
 *   ⇒ 页面「对象」格恒空、时间恒显示 `Invalid Date`。现统一经 `toScheduleExplanationFact()` 映射。
 */
interface ScheduleExplanationFactRawDto {
  id: number
  planVersionId: number
  scheduleRunId?: number
  objectType: string
  orderId?: number
  /** 订单号（**后端列表端点直返**；2026-11-10 实测 996/998 有值） */
  orderNo?: string
  /** 物料编码（后端列表端点直返） */
  materialCode?: string
  taskId?: number
  resourceId?: number
  stageCode?: string
  reasonCode?: string
  severity: string
  impactHours?: number
  evidenceJson?: string
  createdAt: string
}

/** 证据 JSON 解析（形状不统一，解析失败一律当空对象，不抛） */
function parseEvidence(json?: string): Record<string, unknown> {
  if (!json) return {}
  try {
    const o = JSON.parse(json)
    return o && typeof o === 'object' ? (o as Record<string, unknown>) : {}
  } catch {
    return {}
  }
}

/** 证据里取一个键（camelCase / PascalCase 都认 —— 实测两种写法都有） */
function evidenceStr(evidence: Record<string, unknown>, key: string): string {
  const lower = key.charAt(0).toLowerCase() + key.slice(1)
  const upper = key.charAt(0).toUpperCase() + key.slice(1)
  const v = evidence[lower] ?? evidence[upper]
  return typeof v === 'string' && v.trim() ? v.trim() : ''
}

/** 证据里取数值键（同上两种大小写都认；非法值 → undefined） */
function evidenceNum(evidence: Record<string, unknown>, key: string): number | undefined {
  const lower = key.charAt(0).toLowerCase() + key.slice(1)
  const upper = key.charAt(0).toUpperCase() + key.slice(1)
  const v = evidence[lower] ?? evidence[upper]
  if (typeof v === 'number' && Number.isFinite(v)) return v
  if (typeof v === 'string' && v.trim() && Number.isFinite(Number(v))) return Number(v)
  return undefined
}

/** 证据里取字符串数组键（大小写两种写法都认；非数组 / 空 → undefined） */
function evidenceStrList(evidence: Record<string, unknown>, key: string): string[] | undefined {
  const lower = key.charAt(0).toLowerCase() + key.slice(1)
  const upper = key.charAt(0).toUpperCase() + key.slice(1)
  const v = evidence[lower] ?? evidence[upper]
  if (!Array.isArray(v)) return undefined
  const out = v.filter((x): x is string => typeof x === 'string' && !!x.trim())
  return out.length ? out : undefined
}

/** 证据 JSON → 页面要用的业务字段（只取认识的键） */
function toExplanationEvidence(e: Record<string, unknown>): ExplanationEvidence {
  return {
    allocationSequence: evidenceNum(e, 'allocationSequence'),
    domainKey: evidenceStr(e, 'domainKey') || undefined,
    materialId: evidenceNum(e, 'materialId'),
    netOutputQty: evidenceNum(e, 'netOutputQty'),
    scheduledShareQty: evidenceNum(e, 'scheduledShareQty'),
    unscheduledQty: evidenceNum(e, 'unscheduledQty'),
    upstreamReasonCode: evidenceStr(e, 'upstreamReasonCode') || undefined,
    unscheduledSource: evidenceStr(e, 'unscheduledSource') || undefined,
    evidenceType: evidenceStr(e, 'evidenceType') || undefined,
    demandCount: evidenceNum(e, 'demandCount'),
    scheduledDemandCount: evidenceNum(e, 'scheduledDemandCount'),
    unscheduledDemandCount: evidenceNum(e, 'unscheduledDemandCount'),
    missingDemandCount: evidenceNum(e, 'missingDemandCount'),
    underScheduledDemandCount: evidenceNum(e, 'underScheduledDemandCount'),
    demandNetQtyTotal: evidenceNum(e, 'demandNetQtyTotal'),
    unscheduledQtyTotal: evidenceNum(e, 'unscheduledQtyTotal'),
    planningYieldMissingCount: evidenceNum(e, 'planningYieldMissingCount'),
    planningYieldOutOfRangeCount: evidenceNum(e, 'planningYieldOutOfRangeCount'),
    planningYieldDuplicateKeyCount: evidenceNum(e, 'planningYieldDuplicateKeyCount'),
    unreportedRemainderQty: evidenceNum(e, 'unreportedRemainderQty'),
    factCount: evidenceNum(e, 'factCount'),
    certainTrueCount: evidenceNum(e, 'certainTrueCount'),
    certainFalseCount: evidenceNum(e, 'certainFalseCount'),
    certainNullCount: evidenceNum(e, 'certainNullCount'),
    stageTimingSegmentCount: evidenceNum(e, 'stageTimingSegmentCount'),
    missingStageLeadTimeSegmentCount: evidenceNum(e, 'missingStageLeadTimeSegmentCount'),
    productionInstructionNo: evidenceStr(e, 'productionInstructionNo') || undefined,
    quantity: evidenceNum(e, 'quantity'),
    continuationQty: evidenceNum(e, 'continuationQty'),
    excessQty: evidenceNum(e, 'excessQty'),
    kind: evidenceStr(e, 'kind') || undefined,
    scheduledQtyTotal: evidenceNum(e, 'scheduledQtyTotal'),
    unscheduledQtyClosedTotal: evidenceNum(e, 'unscheduledQtyClosedTotal'),
    deltaQty: evidenceNum(e, 'deltaQty'),
    unmatchedScheduledCount: evidenceNum(e, 'unmatchedScheduledCount'),
    planningYieldQueriedCount: evidenceNum(e, 'planningYieldQueriedCount'),
    planningYieldMissingSamples: evidenceStrList(e, 'planningYieldMissingSamples'),
    uncertainSamples: evidenceStrList(e, 'uncertainSamples'),
    gate: evidenceStr(e, 'gate') || undefined,
    notATask: evidenceStr(e, 'notATask') || undefined
  }
}

/**
 * `objectRef` 派生（后端没这列，前端自己算一个**人能看懂**的标签）。
 *
 * 实测（dev 版本 999333，527 行）：
 *  - 514 行证据是 `{LogicalDemandKey, MaterialId, DomainKey, ...}` ⇒ 有**需求号**（如 `999333_35`）
 *  - 11 行证据是 `{evidenceType, summary, details}` ⇒ 无需求号，退到 `orderId`
 *  - 2 行 DOMAIN 证据是 `{EvidenceType, DomainKey, ...}` ⇒ 有**域键**（如 `FAMILY_QT`）
 */
function deriveObjectRef(
  raw: ScheduleExplanationFactRawDto,
  evidence: Record<string, unknown>
): string {
  const demandKey = evidenceStr(evidence, 'LogicalDemandKey')
  const domainKey = evidenceStr(evidence, 'DomainKey')
  const seq = evidenceNum(evidence, 'allocationSequence')
  switch (raw.objectType) {
    case 'ORDER':
      // 2026-11-10：`LogicalDemandKey` 实为 `{PlanVersionId}_{AllocationSequence}`，
      // 前半段对用户无意义（同一页每行都一样）⇒ 只露"需求片 #N"
      if (seq != null) return `需求片 #${seq}`
      return demandKey ? `需求 ${demandKey}` : raw.orderId ? `需求 ${raw.orderId}` : '订单'
    case 'TASK':
      return raw.taskId ? `任务 ${raw.taskId}` : '任务'
    case 'RESOURCE':
      return raw.resourceId ? `资源 ${raw.resourceId}` : '资源'
    case 'STAGE':
      return raw.stageCode || '工段'
    case 'DOMAIN':
      return domainKey ? `分域 ${domainKey}` : '分域'
    default:
      return raw.objectType
  }
}

/** 后端原始 DTO → 前端视图模型 */
function toScheduleExplanationFact(r: ScheduleExplanationFactRawDto): ScheduleExplanationFact {
  const evidence = parseEvidence(r.evidenceJson)
  const summary = evidenceStr(evidence, 'summary')
  return {
    factId: r.id,
    planVersionId: r.planVersionId,
    scheduleRunId: r.scheduleRunId,
    objectType: r.objectType as ScheduleExplanationFact['objectType'],
    objectRef: deriveObjectRef(r, evidence),
    reasonCode: (r.reasonCode ?? '') as ReasonCodeValue,
    severity: r.severity as ScheduleExplanationFact['severity'],
    impactHours: r.impactHours ?? undefined,
    evidenceJson: r.evidenceJson,
    evidenceSummary: summary || undefined,
    occurredAt: r.createdAt,
    orderId: r.orderId,
    orderNo: r.orderNo || undefined,
    materialCode: r.materialCode || undefined,
    taskId: r.taskId,
    resourceId: r.resourceId,
    stageCode: r.stageCode,
    evidence: toExplanationEvidence(evidence),
    domainKey: evidenceStr(evidence, 'DomainKey') || undefined,
    allocationSequence: evidenceNum(evidence, 'AllocationSequence')
  }
}

export const explanationApi = {
  /**
   * 异常与原因解释（页面 6）
   *  - 5号位 Summary 端点：`GET /api/explanation/summary?planVersionId=`
   *  - 后端返 ExplanationSummaryDto（@see lps/LPS.APS.Core/Dto/ExplanationDtos.cs :48-66）
   *  - 4号位 ExplanationViewDto = Summary + 聚合的 businessFactIssues（来自 `/api/business-fact-issues` 独立端点）
   *  - 10-10 收口：撤 rescheduleRecommendations / equipmentFailures（冻结基线无要求）
   *
   * 10-09 修 400 bug：原 `apsHttp.get({url: '/api/explanation/summary'})` 漏 planVersionId query → 改 params
   *
   * 10-10 业务事实问题改分页：pageIndex=1, pageSize=20（对齐 Audit.vue 默认）
   *  - 数据按设计跨版本（@see BusinessFactIssueController.cs:60-67 无 planVersionId 参数）
   *  - 后端建议改 PageResult<T> 包装（@see ./types/common.ts:62-67，TaskSplitRuleConfig 已用同模式）
   *  - 后端落地前 fallback：仍按 List<RawDto> 解析，total = items.length（保证前端 E23 绿）
   *
   * 2026-11-05 修两处真缺陷：
   *  ① **列表不再用 Summary.items**：后端 `ExplanationQueryRepository.cs:113` 把 items 写死成
   *     `QueryAsync(planVersionId, severity:"ERROR", take:50)` ⇒ 页面只看得见 50 条 **ERROR**，
   *     258 条 INFO 与其它 ObjectType 分组**全部不可见**，且**没有任何提示**（静默截断）。
   *     改为走列表端点 `/api/explanation`（skip/take，单页上限 500）**分页加载全部严重度**。
   *  ② **KPI 百分比分母**：Summary 端点的 `totalCount`（权威总数）此前没被前端接收，
   *     页面拿「已加载条数」当分母 ⇒ dev 上出现「错误 538% / 警告 516%」。现由 totalCount 承担。
   */
  async getByPlanVersion(
    planVersionId: number,
    occurred: { occurredFrom?: string; occurredTo?: string } = {},
    scope: { orderId?: number | null; scopedTotal?: number | null } = {}
  ): Promise<ExplanationViewDto> {
    if (APS_USE_MOCK) return mockExplanation(planVersionId)
    const summary = await apsHttp.get<{
      planVersionId: number
      totalCount: number
      errorCount: number
      warnCount: number
      infoCount: number
      reasonCodeCounts: ReasonCodeCount[]
      /** 5号位 2026-11-21 复函 H4（r14345）：按对象类型的权威计数 */
      objectTypeCounts?: Array<{ objectType: string; count: number }>
      items: ScheduleExplanationFactRawDto[]
    }>({
      url: '/api/explanation/summary',
      params: { planVersionId }
    })
    // 排程解释事实：走**列表端点**分页加载（Summary.items 只有 50 条 ERROR，不再使用）
    // ⚠️ 订单级收窄（`scope.orderId`）：列表端点支持 `orderId` ⇒ 服务端收窄；
    //   `scope.scopedTotal` 是该订单的权威总数（来自 /api/explanation/count，与列表同一 WHERE）
    //   ⇒ 拉取目标用它，不再拿整版 totalCount（否则「共 N 条」会与清单不是一个口径）。
    const facts =
      scope.scopedTotal === 0
        ? []
        : await explanationApi.listFactsUpTo(
            planVersionId,
            scope.scopedTotal != null ? scope.scopedTotal : (summary.totalCount ?? 0),
            undefined,
            occurred,
            scope.orderId ?? null
          )
    // 业务事实问题首查（pageIndex=1, pageSize=20；5号位 10-10 落地 PageResult{page} 包装）
    // 注：PageResult<T> 通用类型字段名是 pageIndex（@see types/common.ts:62-67），但
    //   后端 business-fact-issues 实际返字段是 page（5号位 落地回执明确告知，与 RBAC/TaskSplitRuleConfig/ManualETA 同源）
    //   此处用 BusinessFactIssueResponsePage（带 page 字段的子类型）覆盖
    const bizParams: Record<string, string | number> = { pageIndex: 1, pageSize: 20 }
    if (occurred.occurredFrom) bizParams.occurredFrom = occurred.occurredFrom
    if (occurred.occurredTo) bizParams.occurredTo = occurred.occurredTo
    const bizPage = await apsHttp.get<BusinessFactIssueResponsePage>({
      url: '/api/business-fact-issues',
      params: bizParams
    })

    return {
      planVersionId: summary.planVersionId,
      totalCount: summary.totalCount ?? 0,
      scheduleExplanationFacts: facts,
      businessFactIssues: bizPage.items.map(toBusinessFactIssue),
      businessFactIssuesTotal: bizPage.total,
      businessFactIssuesPage: bizPage.page,
      businessFactIssuesPageSize: bizPage.pageSize,
      errorCount: summary.errorCount ?? 0,
      warnCount: summary.warnCount ?? 0,
      infoCount: summary.infoCount ?? 0,
      reasonCodeCounts: summary.reasonCodeCounts ?? [],
      objectTypeCounts: summary.objectTypeCounts ?? []
    }
  },

  /**
   * 排程解释事实：分页加载，直到拿满 `min(total, limit)` 条
   *  - 后端列表端点单页上限 500（`ExplanationQueryService.cs:38`），故按 500 一页一页取
   *  - `total` 传 0（后端没给总数）时至少取第一页，避免明明有数据却显示空
   *  - `orderId` 非空 ⇒ **按订单收窄**（服务端过滤，见 listFactsPage）
   */
  async listFactsUpTo(
    planVersionId: number,
    total: number,
    limit: number = EXPLANATION_FACT_INITIAL_MAX,
    occurred: { occurredFrom?: string; occurredTo?: string } = {},
    orderId: number | null = null
  ): Promise<ScheduleExplanationFact[]> {
    const target = total > 0 ? Math.min(total, limit) : EXPLANATION_FACT_PAGE_SIZE
    const out: ScheduleExplanationFact[] = []
    while (out.length < target) {
      const batch = await explanationApi.listFactsPage(
        planVersionId,
        out.length,
        EXPLANATION_FACT_PAGE_SIZE,
        occurred,
        orderId
      )
      if (!batch.length) break
      out.push(...batch)
      if (batch.length < EXPLANATION_FACT_PAGE_SIZE) break
    }
    return out
  },

  /**
   * 排程解释事实：列表端点单页（skip/take；后端 take 上限 500）
   *  - 端点：`GET /api/explanation?planVersionId=&skip=&take=`（+ 可选 objectType/reasonCode/severity 过滤）
   *    ＋ `orderId`（**后端已支持**：@see lps/LPS.APS.Web/Controllers/ExplanationController.cs:52
   *      ⇒ 订单级收窄是服务端行为，不是前端切片）
   *  - 返回已映射成前端视图模型的数组（不是后端原始 JSON）
   */
  async listFactsPage(
    planVersionId: number,
    skip: number,
    take: number = EXPLANATION_FACT_PAGE_SIZE,
    occurred: { occurredFrom?: string; occurredTo?: string } = {},
    orderId: number | null = null
  ): Promise<ScheduleExplanationFact[]> {
    if (APS_USE_MOCK) {
      const all = mockExplanation(planVersionId).scheduleExplanationFacts.filter((f) =>
        orderId == null ? true : f.orderId === orderId
      )
      return all.slice(skip, skip + take)
    }
    // 发生时间区间（5号位 2026-11-21 复函 H1 已落码 r14345；口径 = 落库 `CreatedAt`，两端都含）
    const params: Record<string, string | number> = {
      planVersionId,
      skip,
      take: Math.min(take, EXPLANATION_FACT_PAGE_SIZE)
    }
    if (occurred.occurredFrom) params.occurredFrom = occurred.occurredFrom
    if (occurred.occurredTo) params.occurredTo = occurred.occurredTo
    if (orderId != null) params.orderId = orderId
    const raw = await apsHttp.get<ScheduleExplanationFactRawDto[]>({
      url: '/api/explanation',
      params
    })
    return (raw ?? []).map(toScheduleExplanationFact)
  },

  /**
   * 业务事实问题分页查询（10-10 新增；store loadMore 用）
   *  - 后端返 BusinessFactIssueResponsePage{page} 包装（5号位 10-10 已落地，字段 page/total/pageSize/items）
   *  - 数据按设计跨版本（不带 planVersionId 参数）
   *
   * 2026-11-10 增三个**后端已支持**的筛选（工厂用户不想一页页翻）：
   *  - severity / source / materialCode ⇒ 后端等值筛选
   *    （@see lps/LPS.APS.Web/Controllers/BusinessFactIssueController.cs:62-69 QueryAll 形参）
   *  - dev 实测：severity=ERROR 4,261 / WARN 98,376 / INFO 5,102；source=BOM_WORKSET 41,143
   *    / MATERIAL_STAGE_CONTEXT 66,596；materialCode 为**精确匹配**（Parent/Child 任一相等即命中）
   *
   * 2026-11-12 增三个（5号位 11-11 复函 §一/§二，后端已落码，dev 11-12 实测可用）：
   *  - issueType：等值（BOM 源与 MSC 源各自 `IssueType=@`；空/不传 = 不过滤）
   *  - keyword：BOM 源打 `Detail`/`BOMNO`/`Parent·ChildMaterialCode` 四列 LIKE；
   *    **MSC 源无单据号列**，只打 `Detail`/`MaterialCode`（两源各查各的、源内先过滤再取 top）
   *  - factoryCode：等值（BOM `COALESCE(ExpectedFactory,ActualFactory)=@`；MSC `pc.FactoryCode=@`）
   *    ⚠️ 此前后端**收而不用**（参数收下、403 校验也在，但值没下推到两源查询与计数）⇒
   *       传了等于没传；5号位 11-11 已一并修复，并让 `CountAllAsync` 参数集与列表对齐
   *       （旧版缺 factoryCode/issueType/keyword 三参 ⇒ 上筛选后 total 会与列表分叉）。
   *    ⚠️ 跨厂行（`COALESCE` 为 NULL）**无单厂归属** ⇒ 选了工厂就看不到它们（31-0 Q5 既有裁决）。
   *  - dev 11-12 实测：全量 82,658 / issueType=CROSS_FACTORY_STAGE_MISSING 6,811
   *    / keyword=worksetid 6,811 / factoryCode=BJ 27,439
   */
  async listBusinessFactIssues(opts: {
    pageIndex: number
    pageSize: number
    severity?: string
    source?: string
    materialCode?: string
    issueType?: string
    keyword?: string
    factoryCode?: string
    /** 发生时间区间（5号位 2026-11-21 复函 H2 已落码 r14347；口径 = 落库 `CreatedAt`，两端都含） */
    occurredFrom?: string
    occurredTo?: string
  }): Promise<{ items: BusinessFactIssue[]; total: number; page: number; pageSize: number }> {
    if (APS_USE_MOCK) {
      let all = mockBusinessIssues()
      if (opts.severity) all = all.filter((i) => i.severity === opts.severity)
      if (opts.source) all = all.filter((i) => i.source === opts.source)
      if (opts.materialCode) all = all.filter((i) => i.materialCode === opts.materialCode)
      if (opts.issueType) all = all.filter((i) => i.issueType === opts.issueType)
      if (opts.factoryCode) all = all.filter((i) => i.factoryCode === opts.factoryCode)
      if (opts.keyword) {
        const k = opts.keyword.toLowerCase()
        all = all.filter(
          (i) =>
            (i.detail ?? '').toLowerCase().includes(k) ||
            (i.documentNo ?? '').toLowerCase().includes(k) ||
            (i.materialCode ?? '').toLowerCase().includes(k)
        )
      }
      const start = (opts.pageIndex - 1) * opts.pageSize
      const items = all.slice(start, start + opts.pageSize)
      return {
        items,
        total: all.length,
        page: opts.pageIndex,
        pageSize: opts.pageSize
      }
    }
    const params: Record<string, string | number> = {
      pageIndex: opts.pageIndex,
      pageSize: opts.pageSize
    }
    if (opts.severity) params.severity = opts.severity
    if (opts.source) params.source = opts.source
    if (opts.materialCode) params.materialCode = opts.materialCode
    if (opts.issueType) params.issueType = opts.issueType
    if (opts.keyword) params.keyword = opts.keyword
    if (opts.factoryCode) params.factoryCode = opts.factoryCode
    if (opts.occurredFrom) params.occurredFrom = opts.occurredFrom
    if (opts.occurredTo) params.occurredTo = opts.occurredTo
    const raw = await apsHttp.get<BusinessFactIssueResponsePage>({
      url: '/api/business-fact-issues',
      params
    })
    return {
      items: raw.items.map(toBusinessFactIssue),
      total: raw.total,
      page: raw.page,
      pageSize: raw.pageSize
    }
  },

  /**
   * 排程解释事实列表（5号位 list 端点，含 filter）
   *  - 深钻 / 备查用；页面主路径走 `listFactsPage` / `listFactsUpTo`
   *  - 5号位 `GET /api/explanation?planVersionId=&objectType=&reasonCode=&severity=&skip=&take=`
   */
  async listFacts(opts: {
    planVersionId: number
    objectType?: string
    reasonCode?: string
    severity?: string
    skip?: number
    take?: number
  }): Promise<ScheduleExplanationFact[]> {
    if (APS_USE_MOCK) {
      const all = mockExplanation(opts.planVersionId).scheduleExplanationFacts
      return all
        .filter((f) => (opts.objectType ? f.objectType === opts.objectType : true))
        .filter((f) => (opts.reasonCode ? f.reasonCode === opts.reasonCode : true))
        .filter((f) => (opts.severity ? f.severity === opts.severity : true))
        .slice(opts.skip ?? 0, (opts.skip ?? 0) + (opts.take ?? 100))
    }
    const raw = await apsHttp.get<ScheduleExplanationFactRawDto[]>({
      url: '/api/explanation',
      params: { ...opts }
    })
    return (raw ?? []).map(toScheduleExplanationFact)
  },

  /**
   * **Demand 数量对账（制造净量账 Q/S/U）**——单页（skip/take）
   *
   * 端点：`GET /api/explanation/demand-reconciliation?planVersionId=&orderId=&skip=&take=`
   * 后端源：`lps/LPS.APS.Web/Controllers/ExplanationController.cs:146`
   *
   * ⚠️ **这是第二本账**（制造净量），与「需求数量账」（Pegging 正式供给）**两本账禁互加**
   *   （v0.2 稿 §4 P02 第 3 条）。本页只按订单级取，**不做 Demand 级联动**
   *   （Q/S/U 与 PSA 的 `allocationSequence` **不同族**，共同键待裁定 ⇒ 禁按同名字段 join）。
   */
  async getDemandReconciliation(opts: {
    planVersionId: number
    orderId?: number | null
    /**
     * 需求身份键（**精确**匹配）—— 后端 `ExplanationController.cs:187` 已支持。
     * 2026-12-08 P08 新增：制造净量 Q/S/U 类**唯一可用的关键词筛选**（该端点无订单号/物料模糊）。
     */
    logicalDemandKey?: string | null
    skip?: number
    take?: number
  }): Promise<DemandReconciliationRowDto[]> {
    if (APS_USE_MOCK) return []
    const params: Record<string, string | number> = { planVersionId: opts.planVersionId }
    if (opts.orderId != null) params.orderId = opts.orderId
    if (opts.logicalDemandKey) params.logicalDemandKey = opts.logicalDemandKey
    if (opts.skip != null) params.skip = opts.skip
    if (opts.take != null) params.take = opts.take
    const raw = await apsHttp.get<DemandReconciliationRowDto[]>({
      url: '/api/explanation/demand-reconciliation',
      params
    })
    return raw ?? []
  },

  /**
   * **按订单的异常事实计数**（P02/P03「异常导航」用；2026-11-30 新增）
   *
   * 端点：`GET /api/explanation/count?planVersionId=&orderId=`
   * 依据 5号位-2026-11-30-复函4号位《结构收口五问回执》§二.2（落码 r14545～r14549）：
   *   与列表**同一 `ExpWhere` 单源**（objectType/orderId/taskId/reasonCode/severity/时间区间同参），
   *   PV 域门同列表（域外 = 0）。
   */
  async getExplanationCount(opts: {
    planVersionId: number
    orderId?: number | null
    taskId?: number | null
    /**
     * 事实落库时间区间（两端都含）—— 后端 `ExplanationController.cs:131-132` 已支持。
     * 2026-12-08 P08 新增：正式排程解释类的**日期范围筛选**（口径＝落库时刻，11-21 复函 H1）。
     */
    occurredFrom?: string | null
    occurredTo?: string | null
  }): Promise<number> {
    if (APS_USE_MOCK) return 0
    const params: Record<string, string | number> = { planVersionId: opts.planVersionId }
    if (opts.orderId != null) params.orderId = opts.orderId
    if (opts.taskId != null) params.taskId = opts.taskId
    if (opts.occurredFrom) params.occurredFrom = opts.occurredFrom
    if (opts.occurredTo) params.occurredTo = opts.occurredTo
    const raw = await apsHttp.get<number>({ url: '/api/explanation/count', params })
    return raw ?? 0
  },

  /**
   * **Demand 数量对账的总数**（与列表**同一 WHERE 单源**）
   *
   * 端点：`GET /api/explanation/demand-reconciliation/count?planVersionId=&orderId=`
   * 后端源：`lps/LPS.APS.Web/Controllers/ExplanationController.cs:119`
   *
   * ⇒ 页面说「已加载 M 行 / 共 N 行」；**不把「已加载」当「全部」**。
   */
  async getDemandReconciliationCount(opts: {
    planVersionId: number
    orderId?: number | null
    /** 需求身份键（与列表**同一 WHERE**）—— 2026-12-08 P08 新增 */
    logicalDemandKey?: string | null
  }): Promise<number> {
    if (APS_USE_MOCK) return 0
    const params: Record<string, string | number> = { planVersionId: opts.planVersionId }
    if (opts.orderId != null) params.orderId = opts.orderId
    if (opts.logicalDemandKey) params.logicalDemandKey = opts.logicalDemandKey
    const raw = await apsHttp.get<number>({
      url: '/api/explanation/demand-reconciliation/count',
      params
    })
    return raw ?? 0
  }
}
