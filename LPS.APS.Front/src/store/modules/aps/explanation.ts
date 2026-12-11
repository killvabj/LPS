/**
 * APS V1 4号位 — 异常与原因解释（P08）状态仓库
 *
 * 2026-12-09：**工厂候选改走主数据工厂字典**（用户报「筛选区的工厂下拉没有数据」）
 *   - 原实现取 `orderApi.getFacets({ planVersionId }).factoryCodes`，而该端点在**大版本**上
 *     SQL 命令超时（HTTP 500「执行超时已过期」）⇒ 异常被 catch 吞掉 ⇒ 下拉恒空、页面零提示。
 *   - 改走 `domainApi.listFactories()`（`GET /api/governance/factories`，与 P02 订单页同源）：
 *     工厂字典与计划版本无关 ⇒ 取一次即可；**授权范围收窄在页面层**做（与 P02 一致）。
 *   - 取不到时写 `factoriesError` ⇒ 页面如实提示，不再给一个「看起来正常」的空下拉。
 *
 * 2026-12-09：**三处「去订单列表」深链补 `planVersionId`**（用户报「地址栏有订单号，列表却不是
 *   那个订单」· 实看复现 ⇒ P02 当时**只读 `?planVersionId=`、从不读 `?orderNo=`** ⇒ 参数被丢弃）：
 *   - 本页是**按计划版本**读的（`planVersionId`）⇒ 那一单就在**这一版**里
 *     ⇒ 「去订单列表」必须带版本过去，否则 P02 会落到**默认版本**上（那一单可能不在那版里）。
 *   - 与同排的「去订单详情」／「去甘特」链接口径一致（都带 `planVersionId`）。
 *   - 后端零改动；P02 侧见 `src/views/Aps/Order.vue`（同日「深链筛选被丢弃」那条）。
 *
 * 2026-12-08：**整页重写**（依据《APS_V1_P08异常与原因解释页_开发落地依据_逐块字段清单_
 *   依据收口核对稿v0.2_20261208.md》＋《APS_V1_P01-P13_全页面业务设计统一收口核对稿_v0.2》
 *   §4 `P08｜计划异常与原因查询【确认】` 241～252 行）。
 *
 * 一页四块（**页面上只有这四块**，两份稿没要求的块一律不做）：
 *   ① 事实口径条（Domain／PV／Run／DataCutoffTime／授权范围）→ 页面层用 scheduleStore 拼
 *   ② 查询条件栏（Domain·PV／工厂／订单·PI·物料／异常类别／日期范围）
 *   ③ 一张异常清单（**一类一次服务端查询**，条件与排序全走服务端）
 *   ④ 行内展开详情（身份／数量·日期·可证证据／正式 Explanation／相关影响对象）
 *
 * ⚠️ 本仓库**只读**：不写库、不推算、不造数；查不到就是「未提供／未判定」（稿 252 行）。
 *
 * 七类异常各自的数据来源（**每类一个权威端点**，条件/排序/计数都走服务端）：
 *   ① 订单预计延期     → `GET /api/order-query?riskLevel=DELAYED`（列表同参 total）
 *   ① 订单交期未判定   → `GET /api/order-query?riskLevel=UNSCHEDULED`（列表同参 total）
 *   ② 制造净量未排     → `GET /api/explanation/demand-reconciliation` ＋ `/count`
 *   ③ 供给晚于需用日   → `GET /api/pegging-trace?lateState=LATE` ＋ `/count`（2026-12-09 起有逐笔读面）
 *   ④ 规划采购占位     → **不落库**（仅内存占位）⇒ 留位置不展示
 *   ⑤ PI 位置未定位    → `GET /api/pi-position?positionType=UNLOCATED`（该端点**无同参 count**）
 *   ⑥ 跨厂未闭合净量   → `GET /api/pegging-trace/unresolved` ＋ `/unresolved/count`
 *   ⑦ 正式排程解释     → `GET /api/explanation` ＋ `/count`
 *
 * ⚠️ 「异常类别」**单选**（一类一次查询）——留白②/④（收口稿未写死「一类一行还是拆多行」
 *   「显示密度」）由前端自定；单选才能让**筛选、排序、总数**三者口径一致（稿 245 行）。
 *
 * 2026-12-09（同日第二轮）：**按 5号位《复4号位抄3号位2号位·P08 三议题》落码**
 *   （后端 r14842～r14845；依据该函 §一 Q1 ＋ §三 Q3 逐格裁决表）：
 *   - **Q1｜第 3 类（逐笔晚到）接上行级读面**：`lateState`（LATE/ON_TIME/UNDETERMINED）、
 *     `lateDays`（自然日、仅 LATE）、`needByTime`；端点新增 `lateState` 过滤。
 *     ⇒ 前端用 `/count?lateState=LATE` **探一次**：>0 ⇒ 这一类自动出现；=0 ⇒ 不出现。
 *     ⚠️ 现批读数 LATE 0 / ON_TIME 0 / UNDETERMINED 767,879 ＝ **结构性空集（事实不是缺码）**
 *       ⇒ 前端**不做人工开关**，2号位把覆盖扩到当天空集自然消失。
 *     ⚠️ **切版本就先探一次**（不等用户点进第 3 类）⇒ 类别下拉里的「（后端暂无结果）」
 *       标注与真值一致（读数 >0 时这一类自动变可查，标注自动消失）。
 *   - **Q3｜逐格说明**（同日第三轮**整块撤除**，见下条）。
 *   - **Q2｜规划采购占位不落库**（仍是占位不持久）⇒ 处置正确，第 4 类继续不展示。
 *
 * 2026-12-09（同日第三轮，**用户要求**）：**不支持的筛选条件整块隐藏**
 *   - 逐格说明字段（`factoryNote`/`keywordNote`/`dateNote`/`sortNote`）**全部撤除**；
 *     页面不再出现逐格「不支持按××」这类文字，改为**按能力隐藏**该条件本身。
 *   - `P08CategoryMeta` 新增 `keywordLabel`（多路关键词时给条件区标题用）。
 *   - ⚠️ 与 5号位 12-09 §三 Q3 的措辞不同（那封要「如实写一句」）：本轮按用户要求改为隐藏
 *     ——隐藏同样不谎报能力（页面上看不到、用不了该条件）。
 *
 * 2026-12-08 前身是 2618 行旧版仓库（排程解释事实 + 业务事实问题 + 排程域体检三块），
 *   **随页面整页重写一并撤除**（那三块不在 P08 两份稿的范围内）。
 *
 * 2026-12-08（同日补）：**订单级收窄**（P02/P03 深链接 `?orderId=` ⇒ 稿 §4 P08 248 行「传入对象身份」）
 *   - `orderScopeId`（null ＝ 整版口径）＋ `setOrderScope()`；
 *   - 收窄一律**服务端**：订单类端点无 `orderId` 参数 ⇒ 按**订单号**收窄；
 *     制造净量与正式排程解释端点原生有 `orderId` ⇒ 直接按 Id 收窄；
 *   - 端点**没有任何订单参数**的类别（PI 位置、跨厂未闭合）⇒ **不收窄**，由页面如实写明。
 */

import { defineStore } from 'pinia'
import { computed, ref } from 'vue'
import {
  ApiError,
  domainApi,
  explanationApi,
  orderApi,
  peggingTraceApi,
  piApi,
  type DemandReconciliationRowDto,
  type OrderListItemDto,
  type PiPositionDto,
  type ScheduleExplanationFact,
  type UnresolvedSupplyResultDto
} from '@/api/aps-v1'
import { commitmentStatusLabel, lateStateLabel, orderTypeLabel } from '@/api/aps-v1/codeLabels'
import {
  EXPLANATION_SEVERITY_LABELS,
  OBJECT_TYPE_LABELS,
  reasonLabelOf,
  unscheduledSourceLabelOf,
  type ExplanationSeverity
} from '@/api/aps-v1/types/explanation'
import type { PeggingTraceDto } from '@/api/aps-v1/types/peggingTrace'
import { stageLabelOf } from '@/api/aps-v1/types/stage'
import { useDomainStore } from './domain'

/* ============================================================
 * 一、类别元数据（页面条件栏 / 列定义都从这里长出来）
 * ============================================================ */

/** 异常类别键（稿 246 行的 7 类；第 1 类按后端单值 riskLevel 拆成两个可筛桶） */
export type P08CategoryKey =
  | 'ORDER_DELAYED'
  | 'ORDER_UNSCHEDULED'
  | 'QSU'
  | 'LATE_SUPPLY'
  | 'PLANNING_PLACEHOLDER'
  | 'PI_UNLOCATED'
  | 'CROSS_FACTORY'
  | 'EXPLANATION'

/** 关键词筛选的三路（稿 245 行「订单/PI/物料」）；各端点支持的路由能力不同 */
export type P08KeywordKind =
  | 'orderNo'
  | 'productionInstructionNo'
  | 'materialCode'
  | 'logicalDemandKey'

export const P08_KEYWORD_LABELS: Record<P08KeywordKind, string> = {
  orderNo: '订单号',
  productionInstructionNo: '生产指示号（PI）',
  materialCode: '物料编码',
  logicalDemandKey: '需求身份键'
}

/** 清单列定义（留白①：列名列序由前端自定） */
export interface P08Column {
  prop: string
  label: string
  width?: number
  minWidth?: number
  align?: 'left' | 'center' | 'right'
}

export interface P08SortOption {
  by: string
  dir: 'asc' | 'desc'
  label: string
}

export interface P08CategoryMeta {
  key: P08CategoryKey
  /** 收口稿里属于第几类（页面显示，让用户知道这一类在稿里的位置） */
  docClass: string
  /** 类别显示名 */
  label: string
  /** 一句话说清这一类看什么 */
  hint: string
  /** 是否有可查询结果（false ⇒ 不出清单，只在条件栏写明为什么没有） */
  usable: boolean
  /** 没有可查询结果时的说明（**业务表述**，不写内部协调痕迹） */
  unavailableNote?: string
  /** 端点是否支持工厂筛选 */
  supportsFactory: boolean
  /** 端点支持的关键词路由（空数组 ＝ 不支持关键词筛选） */
  keywordKinds: P08KeywordKind[]
  /** 关键词条件区的标题（多路时给；单路时页面直接用该路的名称） */
  keywordLabel?: string
  /** 端点是否支持日期范围筛选 */
  supportsDate: boolean
  /** 日期范围的口径名（条件栏标题随类别变） */
  dateScopeLabel?: string
  /** 端点是否支持排序 */
  supportsSort: boolean
  sortOptions: P08SortOption[]
  /** 端点是否提供与列表同参的总数 */
  hasCount: boolean
  /**
   * 端点是否支持**订单级收窄**（P02/P03 深链接带 `?orderId=` 进来时按这一单收窄）。
   *
   * ⚠️ 收窄一律**服务端**：
   *   - 订单类端点（`/api/order-query`）**没有 `orderId` 参数** ⇒ 按**订单号**（`orderNo`，模糊匹配）收窄；
   *   - 制造净量（`/api/explanation/demand-reconciliation`）与正式排程解释（`/api/explanation`）
   *     **原生支持 `orderId`** ⇒ 直接按 Id 收窄。
   * - false ⇒ 端点没有任何订单参数（PI 位置、跨厂未闭合）⇒ **不收窄**，页面必须如实写明。
   */
  supportsOrderScope: boolean
  /** 清单列 */
  columns: P08Column[]
}

/** 订单类两桶共用一套列 */
const ORDER_COLUMNS: P08Column[] = [
  { prop: 'orderNo', label: '根订单号', width: 150 },
  { prop: 'domain', label: '生产域', width: 110 },
  { prop: 'orderType', label: '订单类型', width: 110 },
  { prop: 'fgWip', label: 'FG/WIP 顶层类别', width: 140 },
  { prop: 'material', label: '物料', minWidth: 170 },
  { prop: 'dueDate', label: '要求生产完成日期', width: 150 },
  { prop: 'plannedEnd', label: 'APS 预计生产完成日期', width: 180 },
  { prop: 'delay', label: '预计延期时长', width: 130 },
  { prop: 'risk', label: '交付状态', width: 100 }
]

const ORDER_SORTS: P08SortOption[] = [
  { by: 'dueDate', dir: 'asc', label: '要求生产完成日期 · 由早到晚' },
  { by: 'dueDate', dir: 'desc', label: '要求生产完成日期 · 由晚到早' },
  { by: 'priority', dir: 'desc', label: '优先级 · 由高到低' },
  { by: 'quantity', dir: 'desc', label: '订单数量 · 由大到小' },
  { by: 'orderNo', dir: 'asc', label: '订单号 · 升序' }
]

export const P08_CATEGORIES: P08CategoryMeta[] = [
  {
    key: 'ORDER_DELAYED',
    docClass: '第 1 类 · 订单预计延期',
    label: '订单预计延期',
    hint: '本版本排出来的完成时间晚于客户交期的订单',
    usable: true,
    supportsFactory: true,
    keywordKinds: ['orderNo', 'productionInstructionNo', 'materialCode'],
    keywordLabel: '订单 / PI / 物料',
    supportsDate: true,
    dateScopeLabel: '要求生产完成日期',
    supportsSort: true,
    sortOptions: ORDER_SORTS,
    hasCount: true,
    supportsOrderScope: true,
    columns: ORDER_COLUMNS
  },
  {
    key: 'ORDER_UNSCHEDULED',
    docClass: '第 1 类 · 交期未判定',
    label: '订单交期未判定',
    hint: '本版本判不出交期结果的订单（未排产或缺交期）',
    usable: true,
    supportsFactory: true,
    keywordKinds: ['orderNo', 'productionInstructionNo', 'materialCode'],
    keywordLabel: '订单 / PI / 物料',
    supportsDate: true,
    dateScopeLabel: '要求生产完成日期',
    supportsSort: true,
    sortOptions: ORDER_SORTS,
    hasCount: true,
    supportsOrderScope: true,
    columns: ORDER_COLUMNS
  },
  {
    key: 'QSU',
    docClass: '第 2 类 · 制造净量未排',
    label: '制造净量未排',
    hint: '应排／已排／未排三个净量对不上账的制造需求节点',
    usable: true,
    supportsFactory: false,
    keywordKinds: ['logicalDemandKey'],
    supportsDate: false,
    supportsSort: false,
    sortOptions: [],
    hasCount: true,
    // ⚠️ 2026-12-09（用户要求）：不支持的条件**整块隐藏**（不留灰控件、不留说明文字）
    //   ⇒ 这一类只显示：异常类别 ＋ 关键词（需求身份键，只此一条路 ⇒ 不渲染选路下拉）。
    //   逐格裁决依据：5号位 12-09 §三 Q3（② 订单号/物料模糊＝后续批补；
    //   ② 日期范围＝该维对本类无意义；② 排序＝本批不做，缺省序＝缺口降序）。
    supportsOrderScope: true,
    columns: [
      { prop: 'demandKey', label: '需求身份键', minWidth: 200 },
      { prop: 'material', label: '物料', minWidth: 170 },
      { prop: 'q', label: 'Q 应排', width: 110, align: 'right' },
      { prop: 's', label: 'S 已排', width: 110, align: 'right' },
      { prop: 'u', label: 'U 未排', width: 110, align: 'right' },
      { prop: 'source', label: '未排来源', minWidth: 190 },
      { prop: 'stage', label: '所属阶段', width: 130 }
    ]
  },
  {
    key: 'LATE_SUPPLY',
    docClass: '第 3 类 · 供给晚于需用日',
    label: '供给晚于需用日',
    hint: '供给的可用时间晚于该笔需求需用日',
    // ⚠️ **能不能出数由后端读数决定**（见 `currentMeta`）：现批逐笔晚到是**结构性空集**
    //   （LATE=0）⇒ 这一类不出现；数据覆盖到当天空集消失 ⇒ **自动出现**，前端零改动。
    usable: false,
    unavailableNote:
      '这一类现在查不到逐笔结果：现批逐笔晚到是**空集**（有 ETA 的行与有需用日的行互斥），' +
      '不是缺字段——数据覆盖到当天空集就会消失，这一类届时自动出现。',
    supportsFactory: false,
    keywordKinds: ['orderNo', 'materialCode'],
    keywordLabel: '订单号 / 物料',
    supportsDate: false,
    supportsSort: false,
    sortOptions: [],
    hasCount: true,
    // ⚠️ 5号位 12-09 §一.1：排序仍走**分配序号**，**不给 lateDays 服务端排序**
    //   （join 宽集排序实测 212s）⇒ 这一类的前端排序本批不做（控件整块隐藏）。
    supportsOrderScope: false,
    columns: [
      { prop: 'rootOrderNo', label: '根订单号', width: 150 },
      { prop: 'material', label: '物料', minWidth: 170 },
      { prop: 'needBy', label: '需求需用日', width: 160 },
      { prop: 'available', label: '供给可用时间', width: 170 },
      { prop: 'lateDays', label: '晚到天数（自然日）', width: 150, align: 'right' },
      { prop: 'state', label: '晚到状态', width: 110 }
    ]
  },
  {
    key: 'PLANNING_PLACEHOLDER',
    docClass: '第 4 类 · 规划采购占位',
    label: '规划采购占位',
    hint: '还没有正式采购承诺、只做了规划占位的需求',
    usable: false,
    unavailableNote:
      '这一类现在查不到结果：规划采购占位目前只在排产过程中临时生成，不落库，' +
      '因此没有可查询的占位记录，本页不展示这一类。',
    supportsFactory: false,
    keywordKinds: [],
    supportsDate: false,
    supportsSort: false,
    sortOptions: [],
    hasCount: false,
    supportsOrderScope: false,
    columns: []
  },
  {
    key: 'PI_UNLOCATED',
    docClass: '第 5 类 · PI 位置未定位',
    label: '生产指示位置未定位',
    hint: '生产指示的量在本版排产里落不到任何工序位置',
    usable: true,
    supportsFactory: false,
    keywordKinds: ['productionInstructionNo', 'materialCode'],
    keywordLabel: '生产指示号 / 物料',
    supportsDate: false,
    supportsSort: false,
    sortOptions: [],
    hasCount: false,
    // ⚠️ 5号位 12-09 §三 Q3：⑤ 同参 count＝后续批补（页面总数格如实写「未提供」）；
    //   ⑤ 排序＝本批不做（缺省＝位置时间序）⇒ 工厂/日期/排序三格控件整块隐藏。
    supportsOrderScope: false,
    columns: [
      { prop: 'pi', label: '生产指示号', width: 150 },
      { prop: 'material', label: '物料', minWidth: 170 },
      { prop: 'qty', label: '数量', width: 110, align: 'right' },
      { prop: 'position', label: '位置状态', width: 140 },
      { prop: 'stage', label: '当前阶段', width: 130 },
      { prop: 'createdAt', label: '快照时间', width: 160 }
    ]
  },
  {
    key: 'CROSS_FACTORY',
    docClass: '第 6 类 · 跨厂未闭合净量',
    label: '跨厂未闭合净量',
    hint: '跨厂调拨的量没有闭合，状态是未承诺',
    usable: true,
    supportsFactory: false,
    keywordKinds: ['materialCode'],
    supportsDate: false,
    supportsSort: false,
    sortOptions: [],
    hasCount: true,
    // ⚠️ 5号位 12-09 §三 Q3：⑥ 订单号＝本批不做；⑥ 日期范围＝**该维对本类无意义**
    //   （表内 needByTime 全 NULL ⇒ 有谓词恒空＝假筛选，不做）⇒ 只留物料一条关键词路。
    supportsOrderScope: false,
    columns: [
      { prop: 'rootOrderNo', label: '关联根订单', width: 150 },
      { prop: 'material', label: '物料', minWidth: 170 },
      { prop: 'qty', label: '未闭合数量', width: 130, align: 'right' },
      { prop: 'route', label: '源厂 → 目标厂', minWidth: 180 },
      { prop: 'status', label: '承诺状态', width: 110 },
      { prop: 'needBy', label: '需求时点', width: 160 },
      { prop: 'category', label: '未闭合分类', width: 140 }
    ]
  },
  {
    key: 'EXPLANATION',
    docClass: '第 7 类 · 正式排程解释',
    label: '正式排程解释',
    hint: '排产过程已经落库的正式原因解释',
    usable: true,
    supportsFactory: false,
    keywordKinds: [],
    supportsDate: true,
    dateScopeLabel: '事实落库时间',
    supportsSort: false,
    sortOptions: [],
    hasCount: true,
    // ⚠️ 5号位 12-09 §三 Q3：⑦ 订单号/物料模糊＝本批不做（解释对象身份多类型混合，
    //   文本模糊要按 objectType 分支定义口径）；⑦ 排序＝本批不做
    //   ⇒ 这一类只显示：异常类别 ＋ 日期范围（事实落库时间）。
    supportsOrderScope: true,
    columns: [
      { prop: 'object', label: '原因对象', minWidth: 190 },
      { prop: 'reason', label: '原因', minWidth: 180 },
      { prop: 'severity', label: '严重度', width: 100 },
      { prop: 'impact', label: '影响小时', width: 110, align: 'right' },
      { prop: 'occurred', label: '发生时间', width: 160 },
      { prop: 'orderNo', label: '订单号', width: 150 }
    ]
  }
]

/** 类别键 → 元数据 */
export const P08_CATEGORY_MAP: Record<P08CategoryKey, P08CategoryMeta> = P08_CATEGORIES.reduce(
  (acc, c) => {
    acc[c.key] = c
    return acc
  },
  {} as Record<P08CategoryKey, P08CategoryMeta>
)

/* ============================================================
 * 二、行模型（一行一条异常 ＋ 行内展开四块）
 * ============================================================ */

/** 行内跳转入口 */
export interface P08Nav {
  text: string
  to: string | { path: string; query?: Record<string, string> }
}

/** 详情里的一条「字段：值」 */
export interface P08DetailField {
  label: string
  value: string
  /** true ＝ 未提供／未判定（页面用弱化样式，别当事实读） */
  missing?: boolean
}

/** 行内展开详情（稿 247 行的四块） */
export interface P08Detail {
  /** ① 异常对象身份 */
  identity: P08DetailField[]
  /** ② 数量 / 日期 / 可证证据 */
  facts: P08DetailField[]
  /** ③ 正式 Explanation（没有就写「原因未提供」，不推第二套根因） */
  reason: { text: string; provided: boolean; code?: string }
  /** ④ 相关影响对象 */
  related: P08DetailField[]
}

/** 清单一行 */
export interface P08Row {
  key: string
  /** 单元格文本（键 = 类别元数据里的列 prop） */
  cells: Record<string, string>
  detail: P08Detail
  navs: P08Nav[]
  /** 关联订单 Id（制造净量那本账的行上只有 Id 没有订单号 ⇒ 展开时按需查订单号） */
  orderId?: number
}

/* ============================================================
 * 三、格式化助手（一个都不许自己算口径，只把后端给的值摆出来）
 * ============================================================ */

/** 未提供（不是 0 —— 稿 252 行「不能无依据呈现为 0」） */
const NOT_PROVIDED = '未提供'

/** 数值 → 千分位（最多 3 位小数）；null/undefined → 未提供 */
function fmtNum(v: number | null | undefined): string {
  if (v == null || !Number.isFinite(v)) return NOT_PROVIDED
  return Number(v).toLocaleString('zh-CN', { maximumFractionDigits: 3 })
}

/** 后端给的时间（APS 域本地墙钟）→ 本地直显；空 → 未提供 */
function fmtTime(s: string | null | undefined): string {
  if (!s) return NOT_PROVIDED
  const t = new Date(s)
  if (Number.isNaN(t.getTime())) return NOT_PROVIDED
  const p = (n: number): string => String(n).padStart(2, '0')
  return `${t.getFullYear()}-${p(t.getMonth() + 1)}-${p(t.getDate())} ${p(t.getHours())}:${p(
    t.getMinutes()
  )}`
}

/** 字段条目（value 为空串 ＝ 未提供） */
function fld(label: string, value: string | number | null | undefined): P08DetailField {
  if (value == null || value === '') return { label, value: NOT_PROVIDED, missing: true }
  const s = String(value)
  return { label, value: s, missing: s === NOT_PROVIDED }
}

/**
 * FG/WIP 顶层类别（收口稿 §2.2.1：`FINAL_FG_`／`FINAL_WIP_`，两个正交维度）。
 *
 * 判据＝**物料编码前缀**（后端同款判据：`PeggingOrchestrator.cs:17139`
 * 「成品层判据 = 码前缀 FINAL_FG」，用户 2026-11-10 当面定性）。
 * ⚠️ 两个前缀都不匹配的**单列「其它」**，不静默过滤（§2.2.1「其它合法/未识别身份单列」）。
 * ⚠️ 这是**展示层维度归类**，不参与任何数量计算（稿 §十 红线 2/4：不推算、不并算）。
 */
function fgWipOf(materialCode?: string | null): string {
  const code = (materialCode ?? '').trim().toUpperCase()
  if (!code) return NOT_PROVIDED
  if (code.startsWith('FINAL_FG')) return '成品（FINAL_FG）'
  if (code.startsWith('FINAL_WIP')) return '在制品（FINAL_WIP）'
  return '其它（未归类）'
}

/** PI 位置类型 → 中文（未收录的值原样透出，不臆造） */
const PI_POSITION_LABELS: Record<string, string> = {
  UNLOCATED: '未定位',
  XC: '交叉在制（XC）',
  STAGE_WAITING: '工序在制',
  STAGE_WIP: '工序在制',
  INTERPLANT_TRANSIT: '跨厂在途',
  FIRST_STAGE_PENDING: '首工序待入',
  WAITING_INBOUND: '待入库'
}

function piPositionLabel(v: string | null | undefined): string {
  const raw = (v ?? '').trim()
  if (!raw) return NOT_PROVIDED
  return PI_POSITION_LABELS[raw] ?? raw
}

/**
 * 跨厂未闭合分类码 → 中文（后端值域：`UnresolvedCrossFactorySupplyResult.cs:89`）
 *
 * ⚠️ 后端 DTO 注释写「原值透出，不建词表」⇒ 这里只做**字面直译**并**保留原码**，
 *   后端新增值一律原样透出（不臆造语义）。
 */
const UNRESOLVED_CATEGORY_LABELS: Record<string, string> = {
  SH_MISSING: '跨厂调拨单缺失',
  SH_CROSS_DOMAIN_FUTURE: '跨厂调拨时点未到',
  PI_CROSS_DOMAIN_FUTURE: '跨厂生产指示时点未到',
  SH_TIME_UNCLOSED: '跨厂调拨时限未闭合',
  UNKNOWN: '未分类'
}

/** 未闭合分类 → 中文（带原码；未知值原样透出） */
function unresolvedCategoryLabel(v: string | null | undefined): string {
  const raw = (v ?? '').trim()
  if (!raw) return NOT_PROVIDED
  const zh = UNRESOLVED_CATEGORY_LABELS[raw]
  return zh ? `${zh}（${raw}）` : raw
}

/** 原因对象类型 → 中文（未收录的值按「待核对·<码>」透出，不裸码外露） */
function objectTypeLabel(v: string): string {
  const raw = (v ?? '').trim()
  if (!raw) return NOT_PROVIDED
  return (OBJECT_TYPE_LABELS as Record<string, string>)[raw] ?? `待核对·${raw}`
}

/** 严重度 → 中文（未知值按「待核对·<码>」透出，不裸码外露） */
function severityLabel(v: string | null | undefined): string {
  const raw = (v ?? '').trim()
  if (!raw) return NOT_PROVIDED
  return EXPLANATION_SEVERITY_LABELS[raw as ExplanationSeverity] ?? `待核对·${raw}`
}

/* ============================================================
 * 四、store
 * ============================================================ */

export const useExplanationStore = defineStore('aps.explanation', () => {
  const domainStore = useDomainStore()

  // ===== 查询条件 =====
  const planVersionId = ref<number | null>(null)
  const category = ref<P08CategoryKey>('ORDER_DELAYED')
  const factoryCode = ref<string>('')
  const keyword = ref<string>('')
  const keywordKind = ref<P08KeywordKind>('orderNo')
  const dateFrom = ref<string>('')
  const dateTo = ref<string>('')
  const sortBy = ref<string>('')
  const sortDir = ref<'asc' | 'desc'>('asc')

  // ===== 分页 =====
  const pageIndex = ref<number>(1)
  const pageSize = ref<number>(20)

  // ===== 订单级收窄（P02/P03 深链接带 `?orderId=` 进来）=====
  /**
   * 订单级收窄的订单 Id；null ＝ **整版口径**（该计划版本全部）。
   *
   * ⚠️ 收窄一律**服务端**（稿 245 行「全部条件支持服务端筛选」）：
   *   订单类端点无 `orderId` 参数 ⇒ 按订单号收窄；制造净量与正式排程解释端点原生有 `orderId` ⇒ 直接按 Id 收窄。
   */
  const orderScopeId = ref<number | null>(null)
  /** 收窄订单的根订单号（按需解析一次；空 ＝ 还没解析出来/解析不到） */
  const orderScopeOrderNo = ref<string>('')

  // ===== 结果 =====
  const rows = ref<P08Row[]>([])
  /** 与列表同参的**权威总数**；null ＝ 该端点不提供总数（不是 0） */
  const total = ref<number | null>(null)
  const loading = ref<boolean>(false)
  const error = ref<string | null>(null)

  // ===== 工厂候选（**主数据工厂字典**，与 P02 订单页同源）=====
  const factories = ref<Array<{ value: string; label: string }>>([])
  const factoriesLoading = ref<boolean>(false)
  /** 工厂字典取不到时的原因（页面如实写出来，不静默给一个空下拉） */
  const factoriesError = ref<string>('')

  // ===== 关联根订单号缓存（orderId → orderNo；按需取，不批量拉）=====
  const rootOrderNos = ref<Record<number, string>>({})
  const rootOrderLoading = ref<Record<number, boolean>>({})

  /** 请求序号（切类别/切版本时防串页） */
  let reqSeq = 0

  /**
   * 第 3 类（逐笔晚到）的**探针读数**：本版 `lateState=LATE` 的笔数（null ＝ 取不到）
   *
   * 2026-12-09 5号位 Q1：行级 `lateState`/`lateDays` ＋ `lateState` 过滤**已落码**
   *   （后端 r14842～r14845）⇒ 前端用 `/count?lateState=LATE` 探一次：
   *   > 0 ⇒ 第 3 类自动出现；= 0 ⇒ 现批结构性空集（**事实不是缺码**）⇒ 这一类不出现。
   */
  const lateSupplyCounts = ref<Record<number, number | null>>({})

  /**
   * 类别元数据 ＋ 第 3 类的**探针读数**（能不能出数由后端读数决定，不是前端写死）
   *
   * ⚠️ 2026-12-09 5号位 Q1 §1.2：现批逐笔晚到是**结构性空集**（LATE=0）⇒「空集是事实不是缺码」
   *   ⇒ 探针读数 **>0 时这一类自动出现**，=0 时不出现；前端**不做任何人工开关**。
   */
  function metaWithProbe(key: P08CategoryKey): P08CategoryMeta {
    const base = P08_CATEGORY_MAP[key]
    if (base.key !== 'LATE_SUPPLY') return base
    const pv = planVersionId.value
    const probed = pv != null && pv in lateSupplyCounts.value
    const total = pv == null ? null : (lateSupplyCounts.value[pv] ?? null)
    // ⚠️ **还没探** ⇒ 先按「可查」放行（否则清单永远发不出去，探针也永远跑不到）
    //   ⇒ 探完再按真值收敛：>0 出现；=0 结构性空集；取不到＝读面未上线。
    const usable = !probed || (typeof total === 'number' && total > 0)
    return {
      ...base,
      usable,
      unavailableNote:
        total == null
          ? '这一类的总数暂时取不到（后端未上线这个读面，或请求失败）。'
          : base.unavailableNote
    }
  }

  /**
   * 当前类别的能力说明（第 3 类例外，见下）
   *
   * ⚠️ **第 3 类（逐笔晚到）能不能出数由后端读数决定**（2026-12-09 5号位 Q1）：
   *   后端已给出行级 `lateState`/`lateDays`/`needByTime` ＋ `lateState` 过滤（列表 LATE/ON_TIME、
   *   `/count` 三态全支持），但**现批读数＝LATE 0**（有 ETA 的行与有需用日的行互斥 ⇒ 结构性空集，
   *   **是事实不是缺码**）⇒ 按稿「确有可查询结果才展示」，这一类**现在不出现**；
   *   2号位把计时/需用日覆盖扩到到货型节点当天，`/count?lateState=LATE` > 0 ⇒ **自动出现**。
   */
  const currentMeta = computed<P08CategoryMeta>(() => metaWithProbe(category.value))

  /**
   * 全部类别的元数据（类别下拉用）
   *
   * ⚠️ 第 3 类的「能不能出数」由**探针读数**决定（不是静态写死）⇒ 下拉标注也跟着读数变。
   */
  const categoryMetas = computed<P08CategoryMeta[]>(() =>
    P08_CATEGORIES.map((c) => metaWithProbe(c.key))
  )

  /** 当前类别的关键词路由（切类别后如果原来那一路由不被支持，回落到第一个） */
  const effectiveKeywordKind = computed<P08KeywordKind>(() => {
    const kinds = currentMeta.value.keywordKinds
    if (!kinds.length) return 'orderNo'
    return kinds.includes(keywordKind.value) ? keywordKind.value : kinds[0]
  })

  /* ===== 行构造 ===== */

  function orderRowOf(o: OrderListItemDto, pv: number, delayed: boolean): P08Row {
    const riskText = delayed ? '延期' : '未判定'
    const cells: Record<string, string> = {
      orderNo: o.orderNo || NOT_PROVIDED,
      domain: domainStore.label(o.domainKey as never),
      orderType: orderTypeLabel(o.orderType),
      fgWip: fgWipOf(o.materialCode),
      material: o.materialCode || NOT_PROVIDED,
      dueDate: fmtTime(o.customerDueDate),
      plannedEnd: o.plannedCompletionTime ? fmtTime(o.plannedCompletionTime) : NOT_PROVIDED,
      delay: o.delayHours != null ? `${fmtNum(o.delayHours)} 小时` : NOT_PROVIDED,
      risk: riskText
    }
    const navs: P08Nav[] = []
    if (o.id) {
      navs.push({
        text: '去订单详情',
        to: {
          path: '/aps/order-detail',
          query: { orderId: String(o.id), planVersionId: String(pv), from: 'explanation' }
        }
      })
      navs.push({
        text: '去订单列表',
        to: { path: '/aps/order', query: { orderNo: o.orderNo, planVersionId: String(pv) } }
      })
    }
    return {
      key: `ORD-${o.id}`,
      cells,
      navs,
      detail: {
        identity: [
          fld('根订单号', o.orderNo),
          fld('生产域', domainStore.label(o.domainKey as never)),
          fld('订单类型', orderTypeLabel(o.orderType)),
          fld('FG/WIP 顶层类别', fgWipOf(o.materialCode)),
          fld('物料编码', o.materialCode),
          fld('品名', o.materialName),
          fld('计划版本', `PV ${pv}`)
        ],
        facts: [
          fld('要求生产完成日期', fmtTime(o.customerDueDate)),
          fld(
            'APS 预计生产完成日期',
            o.plannedCompletionTime ? fmtTime(o.plannedCompletionTime) : ''
          ),
          fld('预计延期时长', o.delayHours != null ? `${fmtNum(o.delayHours)} 小时` : ''),
          fld('订单数量', `${fmtNum(o.quantity)}${o.uom ? ' ' + o.uom : ''}`),
          fld('交付状态', riskText),
          fld('主要影响小时数', o.delayHours != null ? fmtNum(o.delayHours) : '')
        ],
        reason: {
          text: o.primaryReasonCode ? reasonLabelOf(o.primaryReasonCode) : '原因未提供',
          provided: !!o.primaryReasonCode,
          code: o.primaryReasonCode
        },
        related: [
          fld('执行部门', (o.execDepartmentCodes ?? []).join('、') || ''),
          fld('仓库类型', o.warehouseCategory ?? ''),
          fld('供给缺口行数', o.supplyGapCount != null ? fmtNum(o.supplyGapCount) : ''),
          fld('供给晚到行数', o.supplyLateCount != null ? fmtNum(o.supplyLateCount) : ''),
          fld(
            '晚到待定行数',
            o.supplyLateUndeterminedCount != null ? fmtNum(o.supplyLateUndeterminedCount) : ''
          )
        ]
      }
    }
  }

  function qsuRowOf(d: DemandReconciliationRowDto, pv: number): P08Row {
    const cells: Record<string, string> = {
      demandKey: d.logicalDemandKey || NOT_PROVIDED,
      material: d.materialCode || NOT_PROVIDED,
      q: fmtNum(d.netOutputQty),
      s: fmtNum(d.scheduledShareQty),
      u: fmtNum(d.unscheduledQty),
      source: unscheduledSourceLabelOf(d.unscheduledSource),
      stage: d.stageCode ? stageLabelOf(d.stageCode) || d.stageCode : NOT_PROVIDED
    }
    const navs: P08Nav[] = []
    if (d.orderId != null) {
      navs.push({
        text: '去订单详情',
        to: {
          path: '/aps/order-detail',
          query: { orderId: String(d.orderId), planVersionId: String(pv), from: 'explanation' }
        }
      })
    }
    const cachedNo = d.orderId != null ? rootOrderNos.value[d.orderId] : undefined
    if (cachedNo) {
      navs.push({
        text: '去订单列表',
        to: { path: '/aps/order', query: { orderNo: cachedNo, planVersionId: String(pv) } }
      })
    }
    return {
      key: `QSU-${d.id}`,
      cells,
      navs,
      orderId: d.orderId ?? undefined,
      detail: {
        identity: [
          fld('需求身份键', d.logicalDemandKey),
          fld('关联根订单', cachedNo ?? ''),
          fld('物料编码', d.materialCode),
          fld('物料名称', d.materialName),
          fld('所属阶段', d.stageCode ? stageLabelOf(d.stageCode) || d.stageCode : ''),
          fld('生产域', domainStore.label(d.domainKey as never)),
          fld('计划版本', `PV ${pv}`)
        ],
        facts: [
          fld('Q 应排（需求净产出量）', fmtNum(d.netOutputQty)),
          fld('S 已排（已排份额）', fmtNum(d.scheduledShareQty)),
          fld('U 未排（未排净量）', fmtNum(d.unscheduledQty)),
          fld('未排来源', unscheduledSourceLabelOf(d.unscheduledSource)),
          fld('严重度', severityLabel(d.severity)),
          fld('落库时间', fmtTime(d.createdAt))
        ],
        reason: {
          text: d.reasonCode ? reasonLabelOf(d.reasonCode) : '原因未提供',
          provided: !!d.reasonCode,
          code: d.reasonCode ?? undefined
        },
        related: [
          fld(
            '上游原因码',
            d.upstreamReasonCode
              ? `${d.upstreamReasonCode}（${reasonLabelOf(d.upstreamReasonCode)}）`
              : ''
          ),
          fld(
            '部分已排却被列为未排',
            d.overlapDetected == null ? '' : d.overlapDetected ? '是' : '否'
          ),
          fld('原因码缺口标记', d.reasonCodeGap == null ? '' : d.reasonCodeGap ? '是' : '否')
        ]
      }
    }
  }

  function piRowOf(p: PiPositionDto): P08Row {
    const cells: Record<string, string> = {
      pi: p.productionInstructionNo || NOT_PROVIDED,
      material: p.materialCode || NOT_PROVIDED,
      qty: fmtNum(p.quantity),
      position: piPositionLabel(p.positionType),
      stage: p.currentStageCode
        ? stageLabelOf(p.currentStageCode) || p.currentStageCode
        : NOT_PROVIDED,
      createdAt: fmtTime(p.createdAt)
    }
    return {
      key: `PI-${p.id}`,
      cells,
      navs: [{ text: '去生产指示位置', to: '/aps/pi' }],
      detail: {
        identity: [
          fld('生产指示号', p.productionInstructionNo),
          fld('物料编码', p.materialCode),
          fld(
            '位置类型',
            p.positionType ? `${piPositionLabel(p.positionType)}（${p.positionType}）` : ''
          ),
          fld('当前阶段', p.currentStageCode),
          fld('计划版本', `PV ${p.planVersionId}`)
        ],
        facts: [
          fld('位置数量', fmtNum(p.quantity)),
          fld('位置状态', piPositionLabel(p.positionType)),
          fld('快照时间', fmtTime(p.createdAt)),
          fld('位置问题码', p.issueCode)
        ],
        reason: {
          text: '原因未提供',
          provided: false
        },
        related: [fld('排产批次', p.scheduleRunId != null ? String(p.scheduleRunId) : '')]
      }
    }
  }

  function unresolvedRowOf(u: UnresolvedSupplyResultDto, pv: number): P08Row {
    const cells: Record<string, string> = {
      rootOrderNo: u.rootOrderNo || NOT_PROVIDED,
      material: u.materialCode || NOT_PROVIDED,
      qty: fmtNum(u.unresolvedQty),
      route: `${u.sourceFactoryCode || NOT_PROVIDED} → ${u.targetFactoryCode || NOT_PROVIDED}`,
      status: u.commitmentStatus ? commitmentStatusLabel(u.commitmentStatus) : NOT_PROVIDED,
      needBy: u.needByTime ? fmtTime(u.needByTime) : NOT_PROVIDED,
      category: unresolvedCategoryLabel(u.unresolvedCategory)
    }
    const navs: P08Nav[] = []
    if (u.rootOrderId != null) {
      navs.push({
        text: '去订单详情',
        to: {
          path: '/aps/order-detail',
          query: { orderId: String(u.rootOrderId), planVersionId: String(pv), from: 'explanation' }
        }
      })
    }
    if (u.materialCode) {
      navs.push({
        text: '去供给追溯',
        to: {
          path: '/aps/pegging-trace',
          query: { materialCode: u.materialCode, planVersionId: String(pv) }
        }
      })
    }
    return {
      key: `UF-${u.id}`,
      cells,
      navs,
      detail: {
        identity: [
          fld('关联根订单', u.rootOrderNo),
          fld('需求侧键', u.rootDemandKey),
          fld('物料编码', u.materialCode),
          fld('源厂', u.sourceFactoryCode),
          fld('目标厂', u.targetFactoryCode),
          fld('生产域', domainStore.label(u.domainKey as never)),
          fld('计划版本', `PV ${pv}`)
        ],
        facts: [
          fld('需求量', fmtNum(u.requiredQty)),
          fld('法定承接量', fmtNum(u.legallyAllocatedQty)),
          fld('未闭合数量', fmtNum(u.unresolvedQty)),
          fld('承诺状态', u.commitmentStatus ? commitmentStatusLabel(u.commitmentStatus) : ''),
          fld('需求时点', u.needByTime ? fmtTime(u.needByTime) : ''),
          fld('证据基础码', u.evidenceBasisCode),
          fld('问题备注', u.issueRemark),
          fld('落库时间', fmtTime(u.createdAt))
        ],
        reason: {
          // ⚠️ 未闭合是**结果**不是根因：稿 247 行「NOT_COMMITTED 未闭合结果不是强行新增的
          //   15 码 Explanation」⇒ 不塞进 15 码，如实写「原因未提供」。
          text: '原因未提供',
          provided: false
        },
        related: [
          fld('实际 SH 单号', u.actualSHOrderNo),
          fld('实际生产指示号', u.actualProductionInstructionNo),
          fld('未闭合分类', unresolvedCategoryLabel(u.unresolvedCategory))
        ]
      }
    }
  }

  function explanationRowOf(f: ScheduleExplanationFact, pv: number): P08Row {
    const cells: Record<string, string> = {
      object: f.objectRef || objectTypeLabel(f.objectType),
      reason: f.reasonCode ? reasonLabelOf(f.reasonCode) : '原因未提供',
      severity: severityLabel(f.severity),
      impact: f.impactHours != null ? fmtNum(f.impactHours) : NOT_PROVIDED,
      occurred: fmtTime(f.occurredAt),
      orderNo: f.orderNo || NOT_PROVIDED
    }
    const navs: P08Nav[] = []
    if (f.orderId != null) {
      navs.push({
        text: '去订单详情',
        to: {
          path: '/aps/order-detail',
          query: { orderId: String(f.orderId), planVersionId: String(pv), from: 'explanation' }
        }
      })
    }
    if (f.objectType === 'TASK' || f.objectType === 'STAGE' || f.objectType === 'RESOURCE') {
      // ⚠️ P04（Gantt）只认 `planVersionId`（收 query.planVersionId）⇒ 带版本过去，别让用户再选一遍
      navs.push({
        text: '去甘特图查任务',
        to: { path: '/aps/gantt', query: { planVersionId: String(pv) } }
      })
    }
    return {
      key: `EXP-${f.factId}`,
      cells,
      navs,
      detail: {
        identity: [
          fld('原因对象', f.objectRef),
          fld('对象类型', objectTypeLabel(f.objectType)),
          fld('订单号', f.orderNo),
          fld('物料编码', f.materialCode),
          fld('工段', f.stageCode ? stageLabelOf(f.stageCode) || f.stageCode : ''),
          fld('计划版本', `PV ${pv}`)
        ],
        facts: [
          fld('原因码', f.reasonCode ? `${f.reasonCode}（${reasonLabelOf(f.reasonCode)}）` : ''),
          fld('严重度', severityLabel(f.severity)),
          fld('影响小时', f.impactHours != null ? fmtNum(f.impactHours) : ''),
          fld('发生时间', fmtTime(f.occurredAt)),
          fld('证据摘要', f.evidenceSummary),
          fld('证据原文', f.evidenceJson)
        ],
        reason: {
          text: f.reasonCode ? reasonLabelOf(f.reasonCode) : '原因未提供',
          provided: !!f.reasonCode,
          code: f.reasonCode || undefined
        },
        related: [
          fld('任务 Id', f.taskId != null ? String(f.taskId) : ''),
          fld('资源 Id', f.resourceId != null ? String(f.resourceId) : ''),
          fld('分配序号', f.allocationSequence != null ? String(f.allocationSequence) : ''),
          fld('排产批次', f.scheduleRunId != null ? String(f.scheduleRunId) : '')
        ]
      }
    }
  }

  /* ===== 各类加载器（**每类一个权威端点**） ===== */

  /**
   * 解析收窄订单的根订单号（**按需一次**，查不到就空）。
   *
   * 订单类端点没有 `orderId` 参数，只能按订单号收窄 ⇒ 先把订单 Id 换成订单号
   * （读面：`GET /api/order-query/{orderId}`，与行内展开补「关联根订单」是同一个端点）。
   */
  async function resolveScopeOrderNo(id: number): Promise<string> {
    const cached = rootOrderNos.value[id]
    if (cached) return cached
    if (planVersionId.value == null) return ''
    try {
      const d = await orderApi.getDetail(id, planVersionId.value)
      const no = d?.order?.orderNo ?? ''
      if (no) rootOrderNos.value = { ...rootOrderNos.value, [id]: no }
      return no
    } catch {
      return ''
    }
  }

  async function loadOrders(
    pv: number,
    meta: P08CategoryMeta
  ): Promise<{ rows: P08Row[]; total: number | null }> {
    const delayed = meta.key === 'ORDER_DELAYED'
    const query: Record<string, string | number> = {
      planVersionId: pv,
      riskLevel: delayed ? 'DELAYED' : 'UNSCHEDULED',
      pageIndex: pageIndex.value,
      pageSize: pageSize.value
    }
    if (factoryCode.value) query.factoryCode = factoryCode.value
    const kw = keyword.value.trim()
    if (kw) {
      if (effectiveKeywordKind.value === 'orderNo') query.orderNo = kw
      else if (effectiveKeywordKind.value === 'productionInstructionNo')
        query.productionInstructionNo = kw
      else query.materialCode = kw
    }
    // ⚠️ 订单级收窄：订单端点**没有 orderId 参数** ⇒ 按订单号收窄（服务端 `orderNo` 模糊匹配）。
    //   与「订单号」关键词是同一个参数 ⇒ 收窄优先（页面已明示关键词不生效，不静默忽略）。
    if (meta.supportsOrderScope && orderScopeId.value != null) {
      const no = orderScopeOrderNo.value || (await resolveScopeOrderNo(orderScopeId.value))
      if (no) query.orderNo = no
    }
    if (dateFrom.value) query.dueDateFrom = dateFrom.value
    if (dateTo.value) query.dueDateTo = dateTo.value
    if (meta.supportsSort && sortBy.value) {
      query.sortBy = sortBy.value
      query.sortDir = sortDir.value
    }
    const res = await orderApi.list(query as never)
    const items = res.items ?? []
    return {
      rows: items.map((o) => orderRowOf(o, pv, delayed)),
      total: res.total ?? null
    }
  }

  async function loadQsU(pv: number): Promise<{ rows: P08Row[]; total: number | null }> {
    const skip = (pageIndex.value - 1) * pageSize.value
    const opts: Record<string, string | number> = {
      planVersionId: pv,
      skip,
      take: pageSize.value
    }
    // ⚠️ 制造净量端点**原生支持 orderId** ⇒ 订单级收窄直接按 Id 走服务端
    if (orderScopeId.value != null) opts.orderId = orderScopeId.value
    const kw = keyword.value.trim()
    if (kw && effectiveKeywordKind.value === 'logicalDemandKey') opts.logicalDemandKey = kw
    const list = await explanationApi.getDemandReconciliation(opts as never)
    const total = await explanationApi.getDemandReconciliationCount({
      planVersionId: pv,
      orderId: orderScopeId.value ?? undefined,
      logicalDemandKey: kw && effectiveKeywordKind.value === 'logicalDemandKey' ? kw : undefined
    })
    return { rows: (list ?? []).map((d) => qsuRowOf(d, pv)), total: total ?? null }
  }

  async function loadPi(pv: number): Promise<{ rows: P08Row[]; total: number | null }> {
    const skip = (pageIndex.value - 1) * pageSize.value
    const opts: Record<string, string | number> = {
      planVersionId: pv,
      positionType: 'UNLOCATED',
      skip,
      take: pageSize.value
    }
    const kw = keyword.value.trim()
    if (kw) {
      if (effectiveKeywordKind.value === 'productionInstructionNo')
        opts.productionInstructionNo = kw
      else opts.materialCode = kw
    }
    const list = await piApi.list(opts as never)
    // ⚠️ PI 位置端点**没有与列表同参的 count**（只有 /summary 按位置类型给全版条数）
    //   ⇒ 有关键词筛选时总数不可知 ⇒ total = null（页面显「未提供」，不拿已加载条数冒充全部）。
    const total = kw ? null : await piUnlocatedTotal(pv)
    return { rows: (list ?? []).map((p) => piRowOf(p)), total }
  }

  /** 本版「未定位」位置条数（来自 /api/pi-position/summary 的按类型计数） */
  const piUnlocatedCounts = ref<Record<number, number | null>>({})
  async function piUnlocatedTotal(pv: number): Promise<number | null> {
    if (pv in piUnlocatedCounts.value) return piUnlocatedCounts.value[pv]
    try {
      const s = await piApi.summary(pv)
      const c = (s.positionTypeCounts ?? []).find((x) => x.positionType === 'UNLOCATED')?.count
      piUnlocatedCounts.value = { ...piUnlocatedCounts.value, [pv]: c ?? null }
      return c ?? null
    } catch {
      piUnlocatedCounts.value = { ...piUnlocatedCounts.value, [pv]: null }
      return null
    }
  }

  async function loadUnresolved(pv: number): Promise<{ rows: P08Row[]; total: number | null }> {
    const skip = (pageIndex.value - 1) * pageSize.value
    const opts: Record<string, string | number> = {
      planVersionId: pv,
      skip,
      take: pageSize.value
    }
    const kw = keyword.value.trim()
    if (kw && effectiveKeywordKind.value === 'materialCode') opts.materialCode = kw
    const list = await peggingTraceApi.unresolved(opts as never)
    const total = await peggingTraceApi.unresolvedCount({
      planVersionId: pv,
      materialCode: kw && effectiveKeywordKind.value === 'materialCode' ? kw : undefined
    })
    return { rows: (list ?? []).map((u) => unresolvedRowOf(u, pv)), total: total ?? null }
  }

  /**
   * 第 3 类：逐笔晚到（`lateState=LATE`）
   *
   * ⚠️ 现批读数＝**LATE 0**（结构性空集：ETA 行与需用日行互斥）⇒ 这一类不出现；
   *   数据覆盖到当天空集消失 ⇒ **自动出现**（前端零改动，2026-12-09 5号位 Q1 §1.2）。
   */
  async function lateSupplyTotal(pv: number): Promise<number | null> {
    if (pv in lateSupplyCounts.value) return lateSupplyCounts.value[pv]
    try {
      const c = await peggingTraceApi.count({ planVersionId: pv, lateState: 'LATE' })
      lateSupplyCounts.value = { ...lateSupplyCounts.value, [pv]: c ?? null }
      return c ?? null
    } catch {
      lateSupplyCounts.value = { ...lateSupplyCounts.value, [pv]: null }
      return null
    }
  }

  async function loadLateSupply(pv: number): Promise<{ rows: P08Row[]; total: number | null }> {
    // ⚠️ 先探总数（=0 ⇒ 结构性空集 ⇒ 不必再拉清单）
    const total = await lateSupplyTotal(pv)
    if (total != null && total <= 0) return { rows: [], total }
    const skip = (pageIndex.value - 1) * pageSize.value
    const opts: Record<string, string | number> = {
      planVersionId: pv,
      // ⚠️ 只取 LATE（ON_TIME/UNDETERMINED 不是异常明细；UNDETERMINED 占全库绝大多数）
      lateState: 'LATE',
      skip,
      take: pageSize.value
    }
    const kw = keyword.value.trim()
    if (kw) {
      if (effectiveKeywordKind.value === 'orderNo') opts.orderNo = kw
      else if (effectiveKeywordKind.value === 'materialCode') opts.materialCode = kw
    }
    const list = await peggingTraceApi.list(opts as never)
    return { rows: (list ?? []).map((t) => lateSupplyRowOf(t, pv)), total }
  }

  /** 第 3 类的行（晚到状态/天数＝后端原值；不自己判晚到） */
  function lateSupplyRowOf(t: PeggingTraceDto, pv: number): P08Row {
    const cells: Record<string, string> = {
      rootOrderNo: t.rootOrderNo || NOT_PROVIDED,
      material: t.materialCode || NOT_PROVIDED,
      needBy: t.needByTime ? fmtTime(t.needByTime) : NOT_PROVIDED,
      available: t.knownAvailableTime
        ? fmtTime(t.knownAvailableTime)
        : t.eta
          ? fmtTime(t.eta)
          : NOT_PROVIDED,
      // ⚠️ 晚到天数**仅 LATE 有值**；其余态 null ⇒ 显「未提供」（不显 0）
      lateDays: typeof t.lateDays === 'number' ? `${t.lateDays} 天` : NOT_PROVIDED,
      state: lateStateLabel(t.lateState)
    }
    const navs: P08Nav[] = []
    if (t.rootOrderId != null) {
      navs.push({
        text: '去订单详情',
        to: {
          path: '/aps/order-detail',
          query: { orderId: String(t.rootOrderId), planVersionId: String(pv), from: 'explanation' }
        }
      })
    }
    if (t.materialCode) {
      navs.push({
        text: '去供给追溯',
        to: {
          path: '/aps/pegging-trace',
          query: { materialCode: t.materialCode, planVersionId: String(pv) }
        }
      })
    }
    return {
      key: `LS-${t.id}`,
      cells,
      navs,
      detail: {
        identity: [
          fld('根订单号', t.rootOrderNo),
          fld('物料编码', t.materialCode),
          fld('计划版本', `PV ${pv}`)
        ],
        facts: [
          fld('需求需用日', t.needByTime ? fmtTime(t.needByTime) : ''),
          fld('供给可用时间', t.knownAvailableTime ? fmtTime(t.knownAvailableTime) : ''),
          fld('ETA', t.eta ? fmtTime(t.eta) : ''),
          fld('晚到状态', t.lateState ?? ''),
          fld('晚到天数', typeof t.lateDays === 'number' ? String(t.lateDays) : '')
        ],
        reason: {
          text: '原因未提供',
          provided: false
        },
        related: [fld('供给类型', t.supplyType)]
      }
    }
  }

  async function loadExplanations(pv: number): Promise<{ rows: P08Row[]; total: number | null }> {
    const skip = (pageIndex.value - 1) * pageSize.value
    // ⚠️ 口径＝**事实落库时刻**（5号位 11-21 复函 H1；两端都含）
    //   ⇒ 页面给的是「日」，这里补成「当日 00:00:00 ~ 当日 23:59:59」。
    const occurredFrom = dateFrom.value ? `${dateFrom.value} 00:00:00` : ''
    const occurredTo = dateTo.value ? `${dateTo.value} 23:59:59` : ''
    // ⚠️ 正式排程解释端点**原生支持 orderId** ⇒ 订单级收窄直接按 Id 走服务端
    const list = await explanationApi.listFactsPage(
      pv,
      skip,
      pageSize.value,
      {
        occurredFrom: occurredFrom || undefined,
        occurredTo: occurredTo || undefined
      },
      orderScopeId.value
    )
    const total = await explanationApi.getExplanationCount({
      planVersionId: pv,
      orderId: orderScopeId.value ?? undefined,
      occurredFrom: occurredFrom || undefined,
      occurredTo: occurredTo || undefined
    })
    return { rows: (list ?? []).map((f) => explanationRowOf(f, pv)), total: total ?? null }
  }

  /* ===== 主入口 ===== */

  async function load(): Promise<void> {
    const meta = currentMeta.value
    if (!meta.usable || planVersionId.value == null) {
      rows.value = []
      total.value = null
      error.value = null
      loading.value = false
      return
    }
    const pv = planVersionId.value
    const seq = ++reqSeq
    loading.value = true
    error.value = null
    try {
      let res: { rows: P08Row[]; total: number | null }
      if (meta.key === 'ORDER_DELAYED' || meta.key === 'ORDER_UNSCHEDULED') {
        res = await loadOrders(pv, meta)
      } else if (meta.key === 'QSU') {
        res = await loadQsU(pv)
      } else if (meta.key === 'PI_UNLOCATED') {
        res = await loadPi(pv)
      } else if (meta.key === 'CROSS_FACTORY') {
        res = await loadUnresolved(pv)
      } else if (meta.key === 'LATE_SUPPLY') {
        res = await loadLateSupply(pv)
      } else {
        res = await loadExplanations(pv)
      }
      if (seq !== reqSeq) return
      rows.value = res.rows
      total.value = res.total
    } catch (err) {
      if (seq !== reqSeq) return
      rows.value = []
      total.value = null
      error.value = describeError(err)
    } finally {
      if (seq === reqSeq) loading.value = false
    }
  }

  /**
   * 工厂候选（**主数据工厂字典**）
   *
   * ⚠️ 2026-12-09（用户报「筛选区的工厂下拉没有数据」· dev 实测定位根因）：
   *   原实现走 `orderApi.getFacets({ planVersionId })` 的 `factoryCodes`，
   *   而该端点在**大版本**上 SQL 命令超时（HTTP 500「Query failed: 执行超时已过期」；
   *   PV 999725 连发两次都超时）⇒ catch 里被吞掉 ⇒ 下拉恒空、页面零提示。
   *   ⇒ 改走**主数据** `GET /api/governance/factories`（3号位主数据，P02 订单页同款）：
   *     工厂字典与计划版本无关，取一次即可；**授权范围收窄在页面层**做（与 P02 一致）。
   *   ⚠️ 候选值 = **工厂编码**（后端 `factoryCode` 筛参收的就是编码），标签给中文名。
   */
  async function loadFactories(): Promise<void> {
    if (factories.value.length) return
    factoriesLoading.value = true
    factoriesError.value = ''
    try {
      const list = await domainApi.listFactories()
      factories.value = list
        .filter((f) => !!f.code)
        .map((f) => ({ value: f.code, label: f.name || f.code }))
    } catch (err) {
      factories.value = []
      factoriesError.value = (err as Error)?.message ?? '加载工厂字典失败'
    } finally {
      factoriesLoading.value = false
    }
  }

  /** 切版本：条件保留，页码归 1 */
  async function setPlanVersion(id: number | null): Promise<void> {
    planVersionId.value = id
    pageIndex.value = 1
    // ⚠️ 2026-12-09：工厂候选改成**主数据字典**（与版本无关）⇒ 切版本**不再清空**它
    //   （清空 ⇒ 每次换版下拉先空一下再回填，用户看着像"没数据"）。
    piUnlocatedCounts.value = {}
    lateSupplyCounts.value = {}
    rootOrderNos.value = {}
    orderScopeOrderNo.value = ''
    void loadFactories()
    // ⚠️ 2026-12-09（5号位 Q1 §1.2）：第 3 类「供给晚于需用日」出不出数由
    //   `/count?lateState=LATE` 的**读数**决定 ⇒ **切版本就先探一次**（不等用户点进这一类）
    //   ⇒ 类别下拉里的「（后端暂无结果）」标注与真值一致（现批 LATE=0 ⇒ 标「暂无结果」；
    //   数据到岗读数 >0 ⇒ 这一类自动变可查，标注自动消失）。
    if (id != null) void lateSupplyTotal(id)
    // 订单级收窄：版本定了才解析得到订单号（解析得到再查，收窄才落到位）
    if (id != null && orderScopeId.value != null) {
      const sid = orderScopeId.value
      const no = await resolveScopeOrderNo(sid)
      if (planVersionId.value !== id || orderScopeId.value !== sid) return
      orderScopeOrderNo.value = no
    }
    void load()
  }

  /** 切异常类别：条件保留（各端点能力不同，页面按能力显示/禁用控件），页码归 1 */
  function setCategory(key: P08CategoryKey): void {
    category.value = key
    pageIndex.value = 1
    sortBy.value = ''
    sortDir.value = 'asc'
    void load()
  }

  /**
   * 设置**订单级收窄**（P02/P03 深链接带 `?orderId=` 进来）。
   *
   * - 传数字 ⇒ 只显示这一单的异常（**服务端**收窄：订单类按订单号、制造净量与正式排程解释按 `orderId`）；
   * - 传 null ⇒ 取消收窄，回到**整版口径**；
   * - 非法值（≤0 / 非数字）⇒ 当 null 处理（不当 0 传下去）。
   */
  async function setOrderScope(orderId: number | null): Promise<void> {
    const next =
      orderId != null && Number.isFinite(orderId) && orderId > 0 ? Math.trunc(orderId) : null
    orderScopeId.value = next
    orderScopeOrderNo.value = ''
    pageIndex.value = 1
    // 版本还没定 ⇒ 等 setPlanVersion 时一起解析（否则查不到订单号）
    if (next == null || planVersionId.value == null) {
      void load()
      return
    }
    const no = await resolveScopeOrderNo(next)
    if (orderScopeId.value !== next) return
    orderScopeOrderNo.value = no
    void load()
  }

  /** 改条件：任一条件变化 ⇒ 回第 1 页重查 */
  function applyFilters(patch: {
    factoryCode?: string
    keyword?: string
    keywordKind?: P08KeywordKind
    dateFrom?: string
    dateTo?: string
    sortBy?: string
    sortDir?: 'asc' | 'desc'
  }): void {
    if (patch.factoryCode !== undefined) factoryCode.value = patch.factoryCode
    if (patch.keyword !== undefined) keyword.value = patch.keyword.trim()
    if (patch.keywordKind !== undefined) keywordKind.value = patch.keywordKind
    if (patch.dateFrom !== undefined) dateFrom.value = patch.dateFrom
    if (patch.dateTo !== undefined) dateTo.value = patch.dateTo
    if (patch.sortBy !== undefined) sortBy.value = patch.sortBy
    if (patch.sortDir !== undefined) sortDir.value = patch.sortDir
    pageIndex.value = 1
    void load()
  }

  function goPage(n: number): void {
    if (n < 1) return
    pageIndex.value = n
    void load()
  }

  function changePageSize(n: number): void {
    if (n === pageSize.value) return
    pageSize.value = n
    pageIndex.value = 1
    void load()
  }

  /** 清空条件（不动版本与类别） */
  function resetFilters(): void {
    factoryCode.value = ''
    keyword.value = ''
    dateFrom.value = ''
    dateTo.value = ''
    sortBy.value = ''
    sortDir.value = 'asc'
    pageIndex.value = 1
    void load()
  }

  /**
   * 取关联根订单号（**按需取**：行展开时才查，不批量拉）。
   *
   * Q/S/U 那本账的行上只有订单 Id（后端 DTO 没投影订单号）⇒ 展开时按订单 Id 查一次订单详情，
   * 查到的订单号缓存起来，展开详情里的「关联根订单」才有值。
   */
  async function ensureRootOrder(orderId: number): Promise<string | undefined> {
    if (rootOrderNos.value[orderId]) return rootOrderNos.value[orderId]
    if (rootOrderLoading.value[orderId]) return undefined
    if (planVersionId.value == null) return undefined
    rootOrderLoading.value = { ...rootOrderLoading.value, [orderId]: true }
    try {
      const d = await orderApi.getDetail(orderId, planVersionId.value)
      const no = d?.order?.orderNo
      if (no) {
        rootOrderNos.value = { ...rootOrderNos.value, [orderId]: no }
        // ⚠️ 制造净量那本账的行上**只有订单 Id**（后端 DTO 不投影订单号）⇒
        //   查到的订单号要**补回行内详情**的「关联根订单」，否则展开后仍是「未提供」。
        rows.value = rows.value.map((r) => {
          if (r.key !== `QSU-${orderId}`) return r
          const identity = r.detail.identity.map((f) =>
            f.label === '关联根订单' ? { label: f.label, value: no } : f
          )
          const navs = r.navs.some((n) => n.text === '去订单列表')
            ? r.navs
            : [
                ...r.navs,
                {
                  text: '去订单列表',
                  to: {
                    path: '/aps/order',
                    query: { orderNo: no, planVersionId: String(planVersionId.value) }
                  }
                }
              ]
          return { ...r, navs, detail: { ...r.detail, identity } }
        })
      }
      return no
    } catch {
      return undefined
    } finally {
      const next = { ...rootOrderLoading.value }
      delete next[orderId]
      rootOrderLoading.value = next
    }
  }

  function describeError(err: unknown): string {
    if (err instanceof ApiError) {
      return `[${err.code}] ${err.message}` + (err.traceId ? `（traceId=${err.traceId}）` : '')
    }
    return (err as Error)?.message ?? '查询失败'
  }

  function reset(): void {
    rows.value = []
    total.value = null
    error.value = null
    loading.value = false
    factories.value = []
    rootOrderNos.value = {}
    rootOrderLoading.value = {}
    piUnlocatedCounts.value = {}
    pageIndex.value = 1
    keyword.value = ''
    factoryCode.value = ''
    dateFrom.value = ''
    dateTo.value = ''
    sortBy.value = ''
    sortDir.value = 'asc'
    orderScopeId.value = null
    orderScopeOrderNo.value = ''
  }

  return {
    // 条件
    planVersionId,
    category,
    factoryCode,
    keyword,
    keywordKind,
    dateFrom,
    dateTo,
    sortBy,
    sortDir,
    pageIndex,
    pageSize,
    orderScopeId,
    orderScopeOrderNo,
    // 结果
    rows,
    total,
    loading,
    error,
    factories,
    factoriesLoading,
    factoriesError,
    rootOrderNos,
    // 派生
    currentMeta,
    categoryMetas,
    effectiveKeywordKind,
    // actions
    load,
    loadFactories,
    setPlanVersion,
    setCategory,
    setOrderScope,
    applyFilters,
    goPage,
    changePageSize,
    resetFilters,
    ensureRootOrder,
    reset
  }
})
