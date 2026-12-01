/**
 * APS V1 4号位 — Supply/Pegging 追溯 Pinia store
 *
 * 数据面（全部来自 5号位 `PeggingTraceController`，无 mock、无前端二次聚合）：
 *  - `versions`  ← GET /api/schedule/versions（计划版本下拉）
 *  - `summary`   ← GET /api/pegging-trace/summary（总分配数 + 供给类型/承诺状态分布）
 *  - `list`      ← GET /api/pegging-trace（服务端分页，ORDER BY AllocationSequence）
 *  - `count`     ← GET /api/pegging-trace/count（筛选后总条数，2026-11-14 落码）
 *
 * ⚠️ 列表端点仍**不返回 total**（bare 数组）⇒ 分页底座仍是 hasMore
 *   （`hasMore = 本页返回条数 === pageSize`）；**总条数**另走 count 端点。
 *
 * ---- 2026-11-14 总条数/总页数口径（换源）----
 *
 * 5号位落了 count 端点（形状 B）并把 summary **收进数据范围**（R2.4 裁定）：
 *  - count 与列表**同一条 WHERE 文本单源**（六个筛选谓词 + 数据范围谓词）
 *    ⇒ ① 筛选后也有真值；② 受限账号读到的是**自己可见**的条数。
 *  - dev 2026-11-14 实测（计划版本 999512）：admin count 73,375 ＝ summary 73,375；
 *    pmc count 17,181 ＝ pmc summary 17,181；pmc count + supplyType=WIP = 4,469。
 *  ⇒ 本模块不再有「翻到末页才确知可见条数」那套口径（`reachableTotal` / `reachablePages`
 *    已撤）：count 给的是真值，翻不翻到末页都一样准。
 *  - count 取不到（端点不可用）⇒ `filteredTotal = null` ⇒ 页面只显示「本页 N 笔」，**不编总数**。
 *
 * ---- 2026-11-13 工厂视角改版 ----
 *
 * 页面改成两种「读法」，由「有没有指定订单」自动切换：
 *  ① **分配明细**（没指定订单）：一行 = 一笔分配（原始事实），分页浏览全量分配。
 *  ② **订单齐套**（指定了订单号 / 订单 ID）：一行 = 一种物料，给出「需求 / 已分配 / 缺口」。
 *
 * ② 为什么能算缺口：同一 (订单, 物料) 的多笔分配，`demandQty` 在组内**恒定**（dev 实测
 *    3000 行、64 个多笔组，组内需求量不一致 0 例）⇒ 需求量取组内值、已分配取组内求和，
 *    缺口 = 需求 − 已分配。（dev 实测缺口真实存在：跨厂订单 30.8%、在制 16.0%、在途 10.4%
 *    的物料组有缺口。）
 *
 * ② 为什么取数是完整的：订单口径（订单号模糊 / 根订单 ID 精确）都走列表端点一次 take=500，
 *    与其它筛选项同一条 WHERE ⇒ 一次请求取全该订单的行，且不分页，组不会被页边界切碎
 *    ⇒ 缺口可信。取到 500 行时（后端上限）页面提示「可能未取全」，不假装完整；
 *    **11-14 起由 count 精确判定**：真总数 > 取回行数 ⇒ 确实被截断（照样提示）；
 *    真总数 ≤ 500 ⇒ 已取全，缺口可信、不再提示。
 *
 * ① 为什么不算缺口：分页取的是**部分**分配行，跨页的订单会被切碎，缺口会算错 ⇒ 不给。
 *
 * ---- 2026-11-26 缺口「跨口径假缺口」止血 ----
 *
 * dev 实看（pmc，计划版本 #999473）发现 P07「缺口」列会算出**假缺口**：
 *   · 按**当前订单号** P17245210 查 ⇒ 物料 ASSY-25A-P36202031A 那组显示「需求量 42 / 已分配 6 / 缺口 36」；
 *   · 按**根订单号** O20673069 查同一物料 ⇒ 「需求量 42 / 已分配 42 / 缺口 —」⇒ **真缺口 = 0**。
 *
 * 根因（后端 `orderNo` LIKE 命中 RootOrderNo **或** CurrentOrderNo）：
 *   `demandQty` 取的是**根订单整条线的需求量**（组内取 max），
 *   而 `allocatedQty` 是**本次筛选命中范围内的分配之和** —— 两个数不是同一个范围，相减必多算。
 *   ⇒ 上面那句「订单口径取数是完整的 ⇒ 缺口才算得对」**只对『按根订单号查』成立**。
 *
 * 前端止血（本次改动）：口径不完整的组**不落缺口数字**（缺口列显示「—」），
 *   「已分配」列注明是「筛选范围内合计」。判定见 `isGroupScopeComplete`。
 *   根治在 5号位：`orderNo` 命中 CurrentOrderNo 时应返回该根订单的**全部分配**，
 *   或 DTO 增「全量已分配」列（**拟出函 5号位，尚未发**）。
 *
 * ---- 2026-11-29 补三个服务端筛选（P07 键面）----
 *
 * 依据 5号位-2026-11-23-复函4号位-九函逐项裁决_下批可落十件 §二 键名逐字清单：
 *   `demandFactoryCode` / `supplyFactoryCode` / `supplyDocumentType`。
 *   - 两个厂码是**两个独立参数**、各自一个谓词 ⇒ 同时给时取**交集**
 *     （回执明令不合成「任一命中」；dev 实测 `demandFactoryCode=BJ` + `supplyFactoryCode=ZZZ`
 *     ⇒ 0 行，单独 `demandFactoryCode=BJ` ⇒ 99,564 行）。
 *   - 三个参数同时进**列表与 count**（`currentFilterParams` 是两者唯一来源 ⇒ 口径天然一致）。
 *   - `supplyDocumentType` 接受参数（含逗号串）但实库存该列**全 NULL** ⇒ 筛出 0 行
 *     （页面需如实说明，不能当成"故障"）。
 *
 * ---- 2026-11-30：按稿 v0.2 §4 P07 补「来源（Supply）承接」读面 ----
 *
 * 依据《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》第 230 行：
 *   「从**真实 Supply 出发**，支持按物料、工厂、仓库代码/名称、来源单据类型/号码、PV 查
 *     **Supply→Allocation→Demand→受影响顶层 SO/PI**；亦可自 P02 节点反向进入，
 *     **支持共享 Supply 的多 Demand 承接核账**。」
 *
 * 我方零后端依赖可落的部分（本次）：
 *  - 齐套行补 `orderType`（顶层 SO/PI）；dev 实测 `orderType` 500/500 有值
 *    （PRODUCTION_INSTRUCTION 453 / SALES_ORDER 47）⇒ 可直接显示，不是恒空列。
 *  - 新增 `supplyGroups`：**按来源单据号（Supply 身份）归组**的承接核账
 *    （一个来源被几笔分配承接、覆盖几种物料、影响几张顶层订单、承接掉多少量）。
 *
 * ⚠️ `supplyGroups` 三条口径（页面必须照此说明，否则就是编数）：
 *  ① **只归组有来源单据号的行**：dev 实测 INVENTORY 409/500 行**没有来源单据号**
 *     ⇒ 归不到具体来源；硬归成一块会造出「一个来源」的假象。
 *  ② 「涉及分配量」＝组内各笔**分配量**之和 ＝ 这一来源**被承接掉**多少；
 *     **不是该来源的可用量**（稿「同一源数量不能重复作为可承接 Supply」，
 *     且后端未提供供给侧可用量 ⇒ 前端不得编）。
 *  ③ 笔数 / 物料数 / 订单数按**当前已加载**的分配行统计（分页浏览时跨页的不在内）
 *     ⇒ 页面须同时给出该筛选命中的**总笔数**（count 端点）说明覆盖范围。
 *
 * ---- 2026-12-01：`supplyGroups` → `supplyList`（**供给清单**主表）----
 *
 * 依据稿 v0.2 §4 P07 第 230 行「从**真实 Supply 出发** …… 支持共享 Supply 的多 Demand 承接核账」
 *   与 5号位 2026-11-30 4号位件 P07-R4/R6/R8 的落码，页面改成 **Supply-first**：
 *  - 一行 = **一个来源（Supply）**；**Source 身份怎么认**：
 *    ① 有来源单据号 ⇒（类型, 工厂, 单据号）—— 一个 PO/PI/订单，可覆盖多种物料、被多笔需求承接；
 *    ② 没有来源单据号 ⇒（类型, 工厂, **物料编码**）—— 库存这类没有单据号，身份只能落到「物料 + 工厂」。
 *    （⚠️ 旧口径「只归组有单据号的行」会把 409/500 的库存行整批剔掉 ⇒ 主表凭空少一大块。）
 *  - 新增字段：`materialCodes` / `demandFactoryCodes` / `crossFactoryFactoryCodes` /
 *    `demandCount`（(顶层订单 × 物料) 去重）/ `rows`（展开行按笔显示追溯链）。
 *  - 新增 **`supplyWindow`**：供给清单另取一个**不分页**的窗口（前 200 笔，同一批筛选条件）
 *    —— 若跟着分页走，来源数会随翻页跳动；取数失败不阻断列表。
 *    `supplyWindowTruncated` ＝ 取满窗口且筛选命中更多 ⇒ 页面须写明「只归组了前 N 笔」。
 *  - 另导出 `supplyWindowTake`（＝200）供页面写明窗口大小，页面不另写死数字。
 *  - 口径三条不变：被承接量≠可用量 / 按窗口行统计 / 跨厂判定只看供给类型。
 */

import { defineStore } from 'pinia'
import { computed, ref } from 'vue'
import {
  ApiError,
  peggingTraceApi,
  scheduleApi,
  type PeggingTraceDto,
  type PeggingTraceQuery,
  type PeggingTraceSummaryDto,
  type PlanVersionSummaryDto
} from '@/api/aps-v1'
import { pickDefaultVersion } from './order'

/** 单页条数上限：后端 `take > 500` 会静默回落 100 ⇒ 前端自夹 200 作双保险 */
const PAGE_SIZE_CAP = 200
const DEFAULT_PAGE_SIZE = 50
/** 订单口径一次取满的行数（后端 take 上限 500） */
const ORDER_SCOPE_TAKE = 500
/**
 * **供给清单**用的取数窗口（2026-12-01）。
 *
 * 供给清单是 **Supply-first 主表**：它按来源归组，若只拿当前分页（默认 50 笔），
 *   归出来的来源数会随翻页跳动 ⇒ 另取一个**不分页**的窗口（按同一批筛选条件）。
 * ⚠️ 后端 `take` 上限 500 ⇒ 这里取 200（够看、又不至于一次拉太多行）。
 * ⚠️ 取到窗口上限 ⇒ 页面须写明「只归组了前 N 笔」，**不假装覆盖全量**。
 */
const SUPPLY_WINDOW_TAKE = 200
/**
 * 供给窗口大小（**ref**，页面要用 `storeToRefs` 取 ⇒ 必须是 ref 才能被解包）。
 */
const supplyWindowTake = ref(SUPPLY_WINDOW_TAKE)
/**
 * 跨厂供给的供给类型码（后端 `SupplySourceType.INTER_FACTORY_ORDER`）。
 * ⚠️ 跨厂判定**只能**看供给类型，不能比「需求工厂码 ≠ 供给工厂码」：
 *   后端落库时两列写的是同一个值（`PeggingOrchestrator` 里
 *   `DemandFactoryCode` 与 `SupplyFactoryCode` 都取 `a.FactoryCode`），
 *   而跨厂出荷指示（SH）入池时取的又是**目标厂**（= 需求厂）⇒ 两码恒等，
 *   dev 实测 PV 999512 前 500 行「两码不同」0 例 ⇒ 旧判定是死逻辑。
 */
const CROSS_SUPPLY_TYPE = 'INTER_FACTORY_ORDER'

/** 按 (订单, 物料) 归并后的一行，供「订单齐套」视图用 */
export interface PeggingGroupRow {
  key: string
  /** 根订单号（后端未回填订单号时回落订单 ID） */
  orderNo: string
  orderId: number | null
  /** 顶层订单类型（`SALES_ORDER` 客户订单 / `PRODUCTION_INSTRUCTION` 生产指示；缺键 ⇒ 未标注） */
  orderType: string | null
  materialCode: string
  /** 需求量（组内取最大；组内恒定故等于该物料在本订单的需求量） */
  demandQty: number
  /** 已分配量（组内各笔求和） */
  allocatedQty: number
  /** 缺口 = max(0, 需求量 − 已分配量)；`gapReliable=false` 时该值无意义（恒 0） */
  shortage: number
  /**
   * 缺口是否可信（口径是否完整）。
   * `false` ⇒ 本次筛选只命中了该根订单该物料的**一部分**分配，
   * 「需求量」是根订单全量、「已分配」是筛选子集 ⇒ 相减出的缺口是**假缺口**。
   * 此时缺口列不落数字（显示「—」），「已分配」注明是筛选范围内合计。
   */
  gapReliable: boolean
  /** 供给来源及笔数 */
  supplyTypes: { supplyType: string; count: number }[]
  /** 来源单据号（去重后原样列出） */
  documentNos: string[]
  demandFactoryCode: string
  supplyFactoryCodes: string[]
  /** 供给工厂中**与需求工厂不同**的部分（后端两厂码同源时恒为空） */
  otherSupplyFactoryCodes: string[]
  /** 跨厂：组内有跨厂订单供给，或供给工厂码 ≠ 需求工厂码 */
  crossFactory: boolean
  /** 已知可用时间（在途/在制才有） */
  knownAvailableTime: string | null
  /** 该物料的各笔分配（抽屉里逐笔看） */
  allocations: PeggingTraceDto[]
}

/**
 * **供给清单**的一行（Supply-first 主表，稿 v0.2 §4 P07 第 230 行）。
 *
 * 一行 = **一个来源（Supply）**：按「来源单据号」归组；没有来源单据号的行
 * （dev 实测 INVENTORY 409/500 属这类）归到「类型 + 工厂」桶，**不丢弃**
 * —— 否则大半个数据面会凭空消失。
 *
 * 口径见文件头 2026-12-01 段（三条：被承接量≠可用量 / 按已加载行统计 / 跨厂判定看供给类型）。
 */
export interface PeggingSupplyListRow {
  key: string
  /** 供给类型 */
  supplyType: string
  /** 供给工厂码 */
  supplyFactoryCode: string
  /** 来源单据号（= Supply 身份）；null ⇒ 该组没有来源单据号 */
  supplyDocumentNo: string | null
  /** 覆盖的物料编码（去重，按首次出现顺序） */
  materialCodes: string[]
  /** 需求工厂码（去重） */
  demandFactoryCodes: string[]
  /** 跨厂：组内有跨厂订单供给，或供给厂码 ≠ 需求厂码 */
  crossFactory: boolean
  /** 跨厂源厂/目标厂（后端边表投影，原值透出） */
  crossFactoryFactoryCodes: string[]
  /** 承接笔数（**当前已加载**的分配行数） */
  allocationCount: number
  /** 需求条目数（(顶层订单 × 物料) 去重） */
  demandCount: number
  /** 受影响的顶层订单数（去重） */
  orderCount: number
  /** 其中客户订单（`SALES_ORDER`）张数 */
  customerOrderCount: number
  /** 其中生产指示（`PRODUCTION_INSTRUCTION`）张数 */
  productionInstructionCount: number
  /** 被承接量（各笔分配量之和 ＝ 这一来源被承接掉多少；**不是该来源的可用量**） */
  allocatedQty: number
  /** 承诺性（组内出现过的取值；空 ⇒ 后端未给） */
  commitmentStatuses: string[]
  /** 最早已知可用时间（后端未给 ⇒ null） */
  earliestAvailableTime: string | null
  /** 组内各笔分配（展开行按笔显示追溯链：供给 → 承接 → 需求 → 顶层订单） */
  rows: PeggingTraceDto[]
}

export const usePeggingTraceStore = defineStore('aps.peggingTrace', () => {
  /* ===== state ===== */
  const versions = ref<PlanVersionSummaryDto[]>([])
  const planVersionId = ref<number | null>(null)
  const versionsLoading = ref(false)

  const summary = ref<PeggingTraceSummaryDto | null>(null)
  const summaryLoading = ref(false)

  const list = ref<PeggingTraceDto[]>([])
  const loading = ref(false)
  const error = ref<string | null>(null)
  /**
   * **供给清单**的取数窗口（2026-12-01）：按同一批筛选条件取、不分页，
   * 供 Supply-first 主表归组用（与分页列表 `list` 分开，互不干扰）。
   */
  const supplyWindow = ref<PeggingTraceDto[]>([])
  /**
   * 当前筛选条件下的总条数（`GET /api/pegging-trace/count`，5号位 2026-11-14 落码）。
   * 与列表**同一条 WHERE 文本**（六个筛选谓词 + 数据范围谓词）⇒ 筛选后也拿得到真值，
   * 且对受限账号也是真的。`null` = 计数没取到（端点不可用/失败）⇒ 页面只显示「本页 N 笔」，不编数。
   */
  const filteredTotal = ref<number | null>(null)
  /** 列表请求序号：并发时只认最后一次请求的结果 */
  let listReqSeq = 0

  const filter = ref({
    /** 订单号（模糊；后端 `orderNo` LIKE 命中 RootOrderNo / CurrentOrderNo） */
    orderNo: '',
    /** 根订单 ID（数字，精确；后端 `RootOrderId = @RootOrderId`） */
    rootOrderId: '',
    /** 物料编码（模糊） */
    materialCode: '',
    /** 来源单据号（模糊） */
    supplyDocumentNo: '',
    /** 供给来源（候选取 summary 的真实分布） */
    supplyType: '',
    /** 承诺状态（候选取 summary 的真实分布） */
    commitmentStatus: '',
    /**
     * 需求工厂码（5号位 2026-11-23 复函 §一.9 P07 键面；后端精确匹配）
     * ⚠️ 与 `supplyFactoryCode` 是**两个独立参数**，各自一个谓词；同时给 ⇒ 取交集
     *   （回执明令**不合成「任一命中」**；dev 实测 BJ+ZZZ ⇒ 0 行）。
     */
    demandFactoryCode: '',
    /** 供给工厂码（同上，独立参数） */
    supplyFactoryCode: '',
    /** 供应单据类型（逗号串；实库存此列全 NULL ⇒ 现值域下筛出 0 行） */
    supplyDocumentType: ''
  })

  const pageIndex = ref(1)
  const pageSize = ref(DEFAULT_PAGE_SIZE)
  const hasMore = ref(false)
  /** 订单口径取数是否被后端上限截断（取满 500 行） */
  const orderScopeTruncated = ref(false)

  /* ===== getters ===== */
  const currentVersion = computed(
    () => versions.value.find((v) => v.id === planVersionId.value) ?? null
  )
  /** 是否处于筛选态 */
  const hasFilter = computed(() => Object.values(filter.value).some((v) => v !== ''))
  /** 是否处于「按订单查」模式（该模式一次取全量，不分页） */
  const isOrderScope = computed(
    () => filter.value.orderNo.trim() !== '' || orderScopeId.value != null
  )
  /** 按订单 ID 查时用的内部 ID（数字） */
  const orderScopeId = computed<number | null>(() => {
    const n = Number(filter.value.rootOrderId)
    return Number.isFinite(n) && n > 0 ? n : null
  })
  /**
   * 分配总笔数（Summary 端点聚合）
   *
   * ⚠️ **null = 未取到**（Summary 失败/未加载），**不是 0**：
   *   §0.2 ②「NULL=未知，不得转 0」——同页下方另有「汇总暂不可用」的提示，
   *   若这里还显「共 0 笔分配」＝ 同时说「取不到」和「确定为零」，口径打架。
   */
  const totalAllocations = computed<number | null>(() => summary.value?.totalAllocations ?? null)

  /**
   * 明细视图的「总页数」——**算得准才显示**。
   *
   * 2026-11-14 起口径变了：5号位落了 `GET /api/pegging-trace/count`（形状 B），
   * 其 WHERE 与列表**同源单源**（`TraceWhereCore` 六个筛选谓词 + `TraceScopePredicate` 数据范围）
   * ⇒ ① 筛选后也能拿到真值；② 受限账号拿到的就是**自己可见**的条数，不再是全厂数。
   * dev 2026-11-14 实测（计划版本 999512）：
   *   admin count 73,375 ＝ summary 73,375；pmc count 17,181 ＝ pmc summary 17,181
   *   （pmc count + supplyType=WIP = 4,469 ＝ pmc 分布里 WIP 计数）。
   *
   * 拿不到计数（端点不可用）⇒ 返回 null ⇒ 页面只说「本页 N 笔」，不编总数。
   */
  const totalPages = computed<number | null>(() => {
    if (isOrderScope.value) return null
    const total = filteredTotal.value
    if (total == null || total <= 0) return null
    return Math.ceil(total / Math.min(pageSize.value, PAGE_SIZE_CAP))
  })
  /** 供给来源候选（来自 summary 的真实分布，带条数） */
  const supplyTypeOptions = computed(() => summary.value?.supplyTypeCounts ?? [])
  /** 承诺状态候选（来自 summary 的真实分布） */
  const commitmentOptions = computed(() => summary.value?.commitmentStatusCounts ?? [])

  /**
   * 该组的「已分配」是否覆盖了根订单该物料的**全部分配**。
   * 只有覆盖了，缺口（需求量 − 已分配）才是真的。
   *
   * 不覆盖的四种情形（任一命中 ⇒ 缺口不落数字）：
   *  ① 取数被后端 500 行上限截断；
   *  ② 订单号命中的是**当前订单**（后端 LIKE 命中 RootOrderNo **或** CurrentOrderNo）
   *     ⇒ 取到的是根订单分配的一部分；
   *  ③ 叠加了**来源 / 承诺状态 / 来源单据号**筛选 ⇒ 组内被切走一部分分配；
   *  ④ 订单号是**部分串**（后端 LIKE 模糊）⇒ 命中多个根订单，各组都只取到一部分。
   */
  function isGroupScopeComplete(groupOrderNo: string): boolean {
    if (orderScopeTruncated.value) return false
    const f = filter.value
    if (f.supplyType || f.commitmentStatus || f.supplyDocumentNo.trim()) return false
    const q = f.orderNo.trim()
    if (q && groupOrderNo !== q) return false
    return true
  }

  /**
   * 按 (订单, 物料) 归并的齐套行。
   * 只在订单口径下使用 —— 那时取数是完整的，缺口才算得对
   * （**按根订单号查**才完整；按当前订单号查是子集 ⇒ 缺口不可信，见文件头 2026-11-26）。
   */
  const groupRows = computed<PeggingGroupRow[]>(() => {
    const map = new Map<string, PeggingGroupRow>()
    for (const row of list.value) {
      const orderNo = row.rootOrderNo ?? (row.rootOrderId != null ? String(row.rootOrderId) : '—')
      const key = `${orderNo}|${row.materialCode}`
      let g = map.get(key)
      if (!g) {
        g = {
          key,
          orderNo,
          orderId: row.rootOrderId ?? null,
          orderType: row.orderType ?? null,
          materialCode: row.materialCode,
          demandQty: 0,
          allocatedQty: 0,
          shortage: 0,
          gapReliable: true,
          supplyTypes: [],
          documentNos: [],
          demandFactoryCode: row.demandFactoryCode ?? '—',
          supplyFactoryCodes: [],
          otherSupplyFactoryCodes: [],
          crossFactory: false,
          knownAvailableTime: null,
          allocations: []
        }
        map.set(key, g)
      }
      // 组内需求量实测恒定，取最大只会更保守（不低报需求）
      g.demandQty = Math.max(g.demandQty, Number(row.demandQty ?? 0))
      g.allocatedQty += Number(row.allocatedQty ?? 0)
      const t = g.supplyTypes.find((s) => s.supplyType === row.supplyType)
      if (t) t.count += 1
      else g.supplyTypes.push({ supplyType: row.supplyType, count: 1 })
      if (row.supplyDocumentNo && !g.documentNos.includes(row.supplyDocumentNo)) {
        g.documentNos.push(row.supplyDocumentNo)
      }
      if (row.supplyFactoryCode && !g.supplyFactoryCodes.includes(row.supplyFactoryCode)) {
        g.supplyFactoryCodes.push(row.supplyFactoryCode)
      }
      if (row.knownAvailableTime) {
        if (!g.knownAvailableTime || row.knownAvailableTime < g.knownAvailableTime) {
          g.knownAvailableTime = row.knownAvailableTime
        }
      }
      g.allocations.push(row)
    }
    for (const g of map.values()) {
      g.gapReliable = isGroupScopeComplete(g.orderNo)
      // 口径不完整时不落缺口数字（跨口径相减出来的必然是假缺口）
      g.shortage = g.gapReliable
        ? Math.max(0, Number((g.demandQty - g.allocatedQty).toFixed(6)))
        : 0
      // 跨厂判定：供给类型里有跨厂订单 **或** 供给厂码真的不同于需求厂码。
      // （后者留作后端修正后的兼容位；当前两列同源，恒为空。）
      g.otherSupplyFactoryCodes = g.supplyFactoryCodes.filter((f) => f !== g.demandFactoryCode)
      g.crossFactory =
        g.supplyTypes.some((s) => s.supplyType === CROSS_SUPPLY_TYPE) ||
        g.otherSupplyFactoryCodes.length > 0
    }
    return [...map.values()]
  })

  /** 是否存在「口径不完整」的齐套行（该屏的缺口不可信，页面须出提示） */
  const hasIncompleteGapScope = computed(() => groupRows.value.some((g) => !g.gapReliable))

  /**
   * **供给清单**（Supply-first 主表；稿 v0.2 §4 P07 第 230 行
   * 「从**真实 Supply 出发** …… **支持共享 Supply 的多 Demand 承接核账**」）。
   *
   * ⚠️ **Supply 身份怎么认**（页面必须照此说明，否则用户看不懂为什么有的行合并、有的不合并）：
   *  ① **有来源单据号** ⇒ 身份 = （供给类型, 供给工厂, **来源单据号**）
   *     ⇒ 一个 PO / PI / 订单 ＝ 一个来源，可覆盖多种物料、被多笔需求承接
   *       （**共享 Supply** 的读面就在这里）；
   *  ② **没有来源单据号**（库存这类；dev 实测 INVENTORY 706,159/767,999 无单据号）
   *     ⇒ 身份 = （供给类型, 供给工厂, **物料编码**）
   *     —— 没有单据号时，供给身份只能落到「物料 + 工厂」这一层。
   *
   * ⚠️ 口径三条（详见文件头 2026-12-01 段）：
   *  ① **被承接量**＝各笔分配量之和（＝ 这一来源被承接掉多少），**不是该来源的可用量**
   *     （稿「同一源数量不能重复作为可承接 Supply」，后端也未提供供给侧可用量 ⇒ 前端不得编）；
   *  ② 计数按**供给窗口**（`supplyWindow`，前 200 笔）统计 ⇒ 页面须给出该筛选命中的总笔数；
   *  ③ 跨厂判定**只看供给类型**（`INTER_FACTORY_ORDER`），不改成比两个厂码
   *     （后端两列同源，比不出来）。
   */
  const supplyList = computed<PeggingSupplyListRow[]>(() => {
    const acc = new Map<
      string,
      {
        g: PeggingSupplyListRow
        materials: Set<string>
        demands: Set<string>
        orders: Set<string>
        customerOrders: Set<string>
        productionInstructions: Set<string>
        demandFactories: Set<string>
        crossCodes: Set<string>
      }
    >()
    for (const row of supplyWindow.value) {
      const docNo = (row.supplyDocumentNo ?? '').trim() || null
      const type = row.supplyType ?? '未标注'
      const factory = row.supplyFactoryCode ?? '未提供'
      // 身份键：有单据号按单据；没有单据号按「物料 + 工厂」（**不丢弃** ⇒ 库存这类来源不会消失）
      const key = docNo
        ? `${type}|${factory}|${docNo}`
        : `${type}|${factory}|物料:${row.materialCode}`
      let it = acc.get(key)
      if (!it) {
        it = {
          g: {
            key,
            supplyType: type,
            supplyFactoryCode: factory,
            supplyDocumentNo: docNo,
            materialCodes: [],
            demandFactoryCodes: [],
            crossFactory: false,
            crossFactoryFactoryCodes: [],
            allocationCount: 0,
            demandCount: 0,
            orderCount: 0,
            customerOrderCount: 0,
            productionInstructionCount: 0,
            allocatedQty: 0,
            commitmentStatuses: [],
            earliestAvailableTime: null,
            rows: []
          },
          materials: new Set<string>(),
          demands: new Set<string>(),
          orders: new Set<string>(),
          customerOrders: new Set<string>(),
          productionInstructions: new Set<string>(),
          demandFactories: new Set<string>(),
          crossCodes: new Set<string>()
        }
        acc.set(key, it)
      }
      const g = it.g
      g.allocationCount += 1
      g.allocatedQty += Number(row.allocatedQty ?? 0)
      it.materials.add(row.materialCode)
      const orderNo = row.rootOrderNo ?? (row.rootOrderId != null ? String(row.rootOrderId) : '')
      if (orderNo) {
        it.orders.add(orderNo)
        if (row.orderType === 'SALES_ORDER') it.customerOrders.add(orderNo)
        else if (row.orderType === 'PRODUCTION_INSTRUCTION') it.productionInstructions.add(orderNo)
      }
      it.demands.add(`${orderNo}|${row.materialCode}`)
      if (row.demandFactoryCode) it.demandFactories.add(row.demandFactoryCode)
      for (const c of [row.crossFactorySourceFactoryCode, row.crossFactoryTargetFactoryCode]) {
        if (c) it.crossCodes.add(c)
      }
      const cs = row.commitmentStatus ?? ''
      if (cs && !g.commitmentStatuses.includes(cs)) g.commitmentStatuses.push(cs)
      if (row.knownAvailableTime) {
        if (!g.earliestAvailableTime || row.knownAvailableTime < g.earliestAvailableTime) {
          g.earliestAvailableTime = row.knownAvailableTime
        }
      }
      g.rows.push(row)
    }
    return [...acc.values()]
      .map((it) => {
        const g = it.g
        g.materialCodes = [...it.materials]
        g.demandFactoryCodes = [...it.demandFactories]
        g.crossFactoryFactoryCodes = [...it.crossCodes]
        g.allocatedQty = Number(g.allocatedQty.toFixed(6))
        g.demandCount = it.demands.size
        g.orderCount = it.orders.size
        g.customerOrderCount = it.customerOrders.size
        g.productionInstructionCount = it.productionInstructions.size
        // 跨厂判定：只看供给类型（两厂码后端同源，比不出来）
        g.crossFactory =
          g.supplyType === CROSS_SUPPLY_TYPE ||
          g.demandFactoryCodes.some((f) => f !== g.supplyFactoryCode)
        return g
      })
      .sort(
        (a, b) =>
          b.allocationCount - a.allocationCount ||
          (a.supplyDocumentNo ?? a.materialCodes.join('、') ?? '').localeCompare(
            b.supplyDocumentNo ?? b.materialCodes.join('、') ?? ''
          )
      )
  })

  /**
   * 供给窗口是否被截断（取满了窗口上限，而筛选命中的总笔数更多）
   * ⇒ 页面须写明「只归组了前 N 笔」，**不假装覆盖全量**。
   */
  const supplyWindowTruncated = computed(
    () =>
      filteredTotal.value != null &&
      filteredTotal.value > supplyWindow.value.length &&
      supplyWindow.value.length >= supplyWindowTake.value
  )

  /* ===== actions ===== */
  async function loadVersions(): Promise<void> {
    versionsLoading.value = true
    try {
      versions.value = await scheduleApi.getVersions(100)
      // 默认取「域内当前生效版本」（复用订单页同一套挑选规则 = ACTIVE 锚表）：
      // 端点按时间倒序返回，最新一条常是 FAILED 的测试版 → 用户一进页面看到空版本，像系统坏了。
      // take 必须是 100：dev 实测最新 30 个版本里没有一条 ACTIVE（矩阵 §0.1：禁 MAX(PV)/MAX(Run) 选版）。
      planVersionId.value = pickDefaultVersion(versions.value)?.id ?? null
    } catch (err) {
      handleError(err)
    } finally {
      versionsLoading.value = false
    }
  }

  async function loadSummary(): Promise<void> {
    const id = planVersionId.value
    if (id == null) {
      summary.value = null
      return
    }
    summaryLoading.value = true
    try {
      summary.value = await peggingTraceApi.summary(id)
    } catch (err) {
      // 汇总失败不阻断列表：分布条整块给空态，列表照常查
      summary.value = null
      handleError(err)
    } finally {
      summaryLoading.value = false
    }
  }

  /** 当前筛选条件（**不含翻页参数**）——列表端点与计数端点共用同一组参数 ⇒ 两者口径天然一致 */
  function currentFilterParams(id: number): PeggingTraceQuery {
    return {
      planVersionId: id,
      materialCode: filter.value.materialCode.trim() || undefined,
      supplyType: filter.value.supplyType || undefined,
      commitmentStatus: filter.value.commitmentStatus || undefined,
      supplyDocumentNo: filter.value.supplyDocumentNo.trim() || undefined,
      demandFactoryCode: filter.value.demandFactoryCode.trim() || undefined,
      supplyFactoryCode: filter.value.supplyFactoryCode.trim() || undefined,
      supplyDocumentType: filter.value.supplyDocumentType || undefined
    }
  }

  async function loadList(resetPage = false): Promise<void> {
    const id = planVersionId.value
    if (id == null) {
      listReqSeq += 1
      list.value = []
      hasMore.value = false
      filteredTotal.value = null
      return
    }
    if (resetPage) pageIndex.value = 1
    loading.value = true
    error.value = null
    orderScopeTruncated.value = false
    // 请求序号：**只认最后一次请求的结果**。
    // 否则「刚打开页面还没加载完就点了来源卡片」时，先发的未筛选请求会后到，
    // 把后发的筛选结果盖掉 ⇒ 用户看到的是没筛选的行（2026-11-14 实看实测到）。
    const seq = ++listReqSeq
    try {
      const orderNo = filter.value.orderNo.trim()
      const orderId = orderScopeId.value
      const base = currentFilterParams(id)
      // 计数（5号位 2026-11-14 落码）：与列表同一条 WHERE ⇒ 筛选后的总条数拿得到真值。
      // 计数失败**不阻断列表**：拿不到就显示「本页 N 笔（总条数暂不可用）」，不编数。
      const countPromise = peggingTraceApi
        .count({ ...base, orderNo: orderNo || undefined, rootOrderId: orderId ?? undefined })
        .catch(() => null)
      // ① 订单口径（订单号模糊 / 根订单 ID 精确）：一次取满（后端上限 500），取满即提示可能未取全
      if (orderNo || orderId != null) {
        const [rows, total] = await Promise.all([
          peggingTraceApi.list({
            ...base,
            orderNo: orderNo || undefined,
            rootOrderId: orderId ?? undefined,
            skip: 0,
            take: ORDER_SCOPE_TAKE
          }),
          countPromise
        ])
        if (seq !== listReqSeq) return
        list.value = rows
        hasMore.value = false
        pageIndex.value = 1
        filteredTotal.value = total
        // 截断判定：有计数时按真值判（真总数 > 取回行数 ⇒ 真被截断）；没计数时退回「取满 500 条」
        orderScopeTruncated.value =
          total != null ? total > rows.length : rows.length >= ORDER_SCOPE_TAKE
        return
      }
      // ② 明细浏览：服务端分页
      const take = Math.min(pageSize.value, PAGE_SIZE_CAP)
      const fetchPage = (skip: number) => peggingTraceApi.list({ ...base, skip, take })
      const [rows, total] = await Promise.all([
        fetchPage((pageIndex.value - 1) * take),
        countPromise
      ])
      // 末页刚好满页时（总条数是每页条数的整数倍），再点「下一页」翻出来的是**空页** ——
      // 空页会被读成「没有符合筛选条件的分配记录」（不实情）⇒ 自动退回上一页，并标记已到末页。
      if (rows.length === 0 && pageIndex.value > 1) {
        pageIndex.value -= 1
        const retry = await fetchPage((pageIndex.value - 1) * take)
        if (seq !== listReqSeq) return
        list.value = retry
        hasMore.value = false
        filteredTotal.value = total
        return
      }
      if (seq !== listReqSeq) return
      list.value = rows
      hasMore.value = rows.length === take
      filteredTotal.value = total
    } catch (err) {
      if (seq !== listReqSeq) return
      list.value = []
      hasMore.value = false
      filteredTotal.value = null
      handleError(err)
    } finally {
      // 过期请求不改 loading：否则旧请求先结束会把 loading 提前清掉，
      // 新请求还在路上时页面已经显示「加载完成」。
      if (seq === listReqSeq) loading.value = false
    }
  }

  /**
   * 取**供给清单窗口**（2026-12-01）：按同一批筛选条件取前 200 笔、不分页。
   *
   * ⚠️ 与 `loadList` 分开取：分页列表给「分配明细 / 订单齐套」用（服务端分页），
   *   供给清单是 Supply-first 主表（按来源归组），若跟着分页走，来源数会随翻页跳动。
   * ⚠️ 取数失败**不阻断**列表（供给清单取不到就空着，页面显示「未取到」）。
   */
  async function loadSupplyWindow(): Promise<void> {
    const id = planVersionId.value
    if (id == null) {
      supplyWindow.value = []
      return
    }
    try {
      const orderNo = filter.value.orderNo.trim()
      const orderId = orderScopeId.value
      supplyWindow.value = await peggingTraceApi.list({
        ...currentFilterParams(id),
        orderNo: orderNo || undefined,
        rootOrderId: orderId ?? undefined,
        skip: 0,
        take: supplyWindowTake.value
      })
    } catch {
      supplyWindow.value = []
    }
  }

  /** 切版本：清筛选、回第 1 页、重取汇总与列表 */
  async function setPlanVersion(id: number): Promise<void> {
    if (!Number.isFinite(id) || id <= 0) return
    planVersionId.value = id
    resetFilterState()
    pageIndex.value = 1
    await Promise.all([loadSummary(), loadList(), loadSupplyWindow()])
  }

  function resetFilterState(): void {
    filter.value = {
      orderNo: '',
      rootOrderId: '',
      materialCode: '',
      supplyDocumentNo: '',
      supplyType: '',
      commitmentStatus: '',
      demandFactoryCode: '',
      supplyFactoryCode: '',
      supplyDocumentType: ''
    }
  }

  /** 筛选生效：回第 1 页重取（列表 + 供给清单窗口一起重取） */
  async function applyFilter(): Promise<void> {
    await Promise.all([loadList(true), loadSupplyWindow()])
  }

  /** 点供给来源卡片：同一个来源再点一次 = 取消该筛选 */
  async function toggleSupplyType(supplyType: string): Promise<void> {
    filter.value.supplyType = filter.value.supplyType === supplyType ? '' : supplyType
    await loadList(true)
  }

  async function resetFilter(): Promise<void> {
    resetFilterState()
    await Promise.all([loadList(true), loadSupplyWindow()])
  }

  async function setPageSize(size: number): Promise<void> {
    pageSize.value = size
    await loadList(true)
  }

  async function nextPage(): Promise<void> {
    if (!hasMore.value) return
    pageIndex.value += 1
    await loadList()
  }

  async function prevPage(): Promise<void> {
    if (pageIndex.value <= 1) return
    pageIndex.value -= 1
    await loadList()
  }

  function handleError(err: unknown): void {
    if (err instanceof ApiError) {
      error.value =
        `[${err.code}] ${err.message}` + (err.traceId ? ` (traceId=${err.traceId})` : '')
    } else {
      error.value = (err as Error)?.message ?? '未知错误'
    }
  }

  function reset(): void {
    listReqSeq += 1
    versions.value = []
    planVersionId.value = null
    summary.value = null
    list.value = []
    supplyWindow.value = []
    error.value = null
    pageIndex.value = 1
    hasMore.value = false
    filteredTotal.value = null
    orderScopeTruncated.value = false
  }

  return {
    // state
    versions,
    planVersionId,
    versionsLoading,
    summary,
    summaryLoading,
    list,
    loading,
    error,
    supplyWindow,
    filter,
    pageIndex,
    pageSize,
    hasMore,
    filteredTotal,
    orderScopeTruncated,
    // getters
    currentVersion,
    hasFilter,
    isOrderScope,
    orderScopeId,
    totalAllocations,
    totalPages,
    supplyTypeOptions,
    commitmentOptions,
    groupRows,
    hasIncompleteGapScope,
    supplyList,
    supplyWindowTruncated,
    supplyWindowTake,
    // actions
    loadVersions,
    loadSummary,
    loadList,
    loadSupplyWindow,
    setPlanVersion,
    applyFilter,
    toggleSupplyType,
    resetFilter,
    setPageSize,
    nextPage,
    prevPage,
    reset
  }
})
