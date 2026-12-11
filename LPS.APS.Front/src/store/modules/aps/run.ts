/**
 * APS V1 4号位 — 运行治理 Pinia store（页面 9：运行与 PlanVersion 管理）
 *
 * 2026-12-10：**按 v0.2 收口稿 §4 P10 整页重写，本 store 同步重排**
 *  （唯一依据：《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4 P10
 *    ＋ 本仓《P10运行与PlanVersion管理页_显示内容与字段清单_依据收口核对稿v0.2_20261210.md》）：
 *  - 页面收敛为三层：**Run列表 → 展开各Domain计算结果/PlanVersion → 查看错误、历史或执行有权操作**。
 *  - **数据面从 4 个减为 4 个但职责重划**：
 *      ① Run 列表      `GET /api/governance/runs/paged`      （3号位；含 fallback 数组端点）
 *      ② 排程域状态    `GET /api/domain-status/{runId}`      （5号位）
 *      ③ 当前生效版本  `GET /api/overview/active-plan`       （5号位；**每域至多一行**＝当前 ACTIVE）
 *      ④ 计划版本清单  `GET /api/schedule/versions?take=200` （5号位；**历史正式PV 只读查询面**）
 *  - ④ 是本轮新增的读面，承载三处 v0.2 要求：
 *      「运行列表：产生的计划版本」／「Domain详情：事实口径标注（PlanVersionId＋DataCutoffTime）」
 *      ／「允许查询历史Run、正式PV与关联业务计划」。
 *      ⇒ 由 `sourceScheduleRunId` 反查 Run→PV，由 `id` 反查 PV→Cutoff/Base/来源批次。
 *  - **撤除**：`latestDomainStatuses`（原主视图专用那份域状态；页面已无第二个「最近一次」视图）
 *    与 `strategyProfileVersionCodes`（原「策略包版本」列专用；v0.2 未要求该列）。
 *
 * 2026-12-10：④ 端点的实测口径（dev 2026-12-10，探针 `scripts/probe-p10-readsurface.mjs` 同源）：
 *  - `take` **≤200 时返回全部**（dev 全库 59 条）；**≥201 时反回落 30 条**（要得多反而拿得少）⇒ 前端固定取 200。
 *  - `page` / `pageSize` / `domainKey` / `sourceScheduleRunId` / `status` 参数**后端全部忽略**（实测）。
 *    ⇒ 本 store 的筛选只能在已取回的 200 条内做；已出函请 5号位 补服务端过滤与分页
 *      （@see docs/4号位致5号位_函_P10运行与PlanVersion管理页按v0.2收口稿整页重写完成_版本读面缺服务端过滤分页与逐域Cutoff与版本失败原因_请回执_v1.0_20261210.md）。
 *
 * 2026-10-16 重整（依据《4号位致3号位/5号位·运行页联调缺口回执》）：
 *  - 删掉自拟聚合体 `RunStatusDto`：后端 `GET /api/governance/runs` 只返 `ScheduleRunGov[]` 裸数组
 *  - 状态词表改冻结 07 §4.5 权威四值 `RUNNING / COMPLETED / PARTIAL_SUCCESS / FAILED`
 *  - **MES 下发区块整块下线**：后端无资格查询端点
 *
 * 2026-11-21：`triggerSourceLabel`（触发来源翻中文）由 Run.vue 提到本模块
 *  （依据《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4 P01 逐页核对）：
 *  P01 首页块① 也要显示「触发来源」，两处共用一份词表 ⇒ 避免同一后端码在两页译法不同。
 *  ⚠️ 2026-12-10：P10 按 v0.2 收口后**不再显示触发来源**，但词表保留给 P01 用。
 *
 * 2026-11-23（依据 3号位 2026-11-20《P01-P13收口v0.2回执 H1-H10》H3）：
 *  `recoverFailedRun(payload)` 只向 `runApi` 传 `{ originalRunId }`（端点零请求体）；
 *  `domainKeys` 仅供**本地**范围断言 + `validate-domain-keys` 预校验，**不随恢复请求发送**；
 *  去掉 `reason/actor`（后端不消费，避免"写入审计"假承诺）。
 */

import { defineStore } from 'pinia'
import { computed, ref } from 'vue'
import {
  runApi,
  overviewApi,
  scheduleApi,
  ApiError,
  type ActiveVersionPanel,
  type PlanVersionSummaryDto,
  type RecoverFailedRunResult,
  type RunDomainStatusItem,
  type RunStatus,
  type RunType,
  type ScheduleRunGovDto,
  type DomainKey
} from '@/api/aps-v1'
import { useApsAuthStore } from './auth'
import { assertScope, ScopeViolationError } from './scope'

/** 冻结 07 §4.5 ScheduleRun.Status 权威四值 */
export const RUN_STATUS_LABEL: Record<RunStatus, string> = {
  RUNNING: '运行中',
  COMPLETED: '已完成',
  PARTIAL_SUCCESS: '部分成功',
  FAILED: '失败'
}

export const RUN_STATUS_TAG: Record<RunStatus, 'success' | 'warning' | 'danger' | 'primary'> = {
  RUNNING: 'primary',
  COMPLETED: 'success',
  PARTIAL_SUCCESS: 'warning',
  FAILED: 'danger'
}

/** 冻结 07 §4.5 运行类型五值（含 SIMULATION，后端 DTO 注释列明但此前前端缺） */
export const RUN_TYPE_LABEL: Record<RunType, string> = {
  FULL_SCHEDULE: '全量排产',
  MANUAL_RESCHEDULE: '手工重排',
  LOCAL_RESCHEDULE: '局部重排',
  SIMULATION: '仿真运行',
  INSERT_ORDER_WHATIF: '插单 WhatIf'
}

/**
 * 触发来源：内部码翻中文（2026-11-21 由 Run.vue 提到本模块 —— P01 首页与 P10 共用一份词表）
 * 后端 `ScheduleRunGovDto.TriggeredBy` 声明域：'Hangfire' / UserId / 'API' / 'Agent'
 * ⇒ 除三个固定码外，其余取值都是**触发人标识**（自由文本，如 admin / 用户名 / 备注）。
 */
export const TRIGGER_SOURCE_LABEL: Record<string, string> = {
  Hangfire: '系统定时触发',
  API: '接口触发',
  Agent: '智能体触发'
}

export function triggerSourceLabel(raw?: string | null): string {
  const v = (raw ?? '').trim()
  if (!v) return '—'
  if (TRIGGER_SOURCE_LABEL[v]) return TRIGGER_SOURCE_LABEL[v]
  if (v === 'UserId' || v.startsWith('UserId')) return '人工触发'
  return `人工触发（${v}）`
}

/**
 * ④ 计划版本清单端点的取数上限。
 *
 * ⚠️ dev 实测（2026-12-10）：`take` ≤ 200 时返回全部；**>200 时反回落 30 条**。
 * ⇒ 固定取 200，且用「取回条数 < 200」判定「这次取到的是全量」（见 `versionsCoverAll`）。
 */
export const PLAN_VERSION_TAKE = 200

/** 单个数据面的失败信息（页面按块提示，而不是整页报错） */
export interface RunSectionError {
  section: string
  message: string
}

/** 列表卡片用（已归一，模板不必处理后端省略掉的 null 字段） */
export interface RunListItem extends ScheduleRunGovDto {
  /** 后端给的是 JSON 字符串（如 `["FAMILY_INJECTION"]`）；无值或解析失败为 null */
  expectedDomainKeys: DomainKey[] | null
}

/** 后端给的是 JSON 数组字符串；解析失败不抛，按 null 走「这次排产没登记排程域」 */
function parseDomainKeysJson(raw?: string | null): DomainKey[] | null {
  if (!raw) return null
  try {
    const parsed: unknown = JSON.parse(raw)
    return Array.isArray(parsed) ? (parsed as DomainKey[]) : null
  } catch {
    return null
  }
}

/** 后端行 → 列表项（补解析后的排程域数组） */
function toRunListItem(r: ScheduleRunGovDto): RunListItem {
  return {
    ...r,
    expectedDomainKeys: parseDomainKeysJson(r.expectedDomainKeysJson)
  }
}

/** 分页端点不可用时（后端未部署）从数组端点取的条数 */
const RUNS_FALLBACK_TAKE = 50

export const useRunStore = defineStore('aps.run', () => {
  // ===== state =====
  const runs = ref<RunListItem[]>([])
  /**
   * 分页状态（3号位 2026-11-12 R4：服务端分页端点 `GET /api/governance/runs/paged`）
   *  - `runsTotal` = **过滤后**全量条数（服务端给，与列表同 where）
   *  - `runsPagedAvailable` = 分页端点是否可用；false = 该端点尚未部署，已降级到数组端点
   */
  const runsTotal = ref(0)
  const runsPage = ref(1)
  const runsPageSize = ref(20)
  const runsPagedAvailable = ref(false)
  /** ③ 当前生效版本（每排程域至多一行）—— 「当前 ACTIVE PV」的权威读面 */
  const activeVersions = ref<ActiveVersionPanel[]>([])
  /** ③ 是否取数成功（false ⇒ 页面只能说「未取到」，不能说「无正式生效版本」） */
  const activeVersionsLoaded = ref(false)
  /** ④ 计划版本清单（历史正式PV 只读查询面） */
  const planVersions = ref<PlanVersionSummaryDto[]>([])
  /** ④ 是否取数成功 */
  const planVersionsLoaded = ref(false)
  /** ② 「各排程域计算结果与计划版本」当前展示的域状态（默认 = 最近一次批次；点列表行可切批次） */
  const domainStatuses = ref<RunDomainStatusItem[]>([])
  /** ② 当前对应的批次；null = 尚无可取数的批次 */
  const domainStatusRunId = ref<number | null>(null)
  /**
   * 用户显式选中的批次（域详情跟随它）；null = 跟最近一次批次。
   *
   * 存整行而不是只存 Id：算「这次排产有没有登记排程域」（分母）要用行上的
   * `expectedDomainKeys`，翻页/刷新后列表里可能已没有这一行，只存 Id 会取不到分母。
   */
  const selectedDomainRun = ref<RunListItem | null>(null)
  /**
   * 取数的这次 Run 是否**登记过**预期域（分母）。
   *
   * ⚠️ 5号位 2026-10-19 R3 收口裁定：夹具 Run（TEST_*）的 `ExpectedDomainKeysJson`
   * **不回填**，`/api/domain-status/{runId}` 对其 404 是**正确终态**、不是故障；
   * 但「有真分母的 Run 出现 404」是**新缺陷**。两者在 HTTP 层同为 404，
   * 只有本标志分得开 —— 否则页面会把一次真故障写成「没登记要跑哪些排程域」。
   */
  const domainStatusHasDenominator = ref(false)

  const loading = ref(false)
  const error = ref<string | null>(null)
  const errors = ref<RunSectionError[]>([])
  /** 最近一次 FAILED 恢复结果（U19 验收：原 Run 仍 FAILED + 新 Run 产生） */
  const lastRecover = ref<RecoverFailedRunResult | null>(null)
  const recovering = ref(false)

  // ===== getters =====
  /**
   * P1-15 业务范围：**只用于写操作的前端防御**（后端亦有二次校验）。
   *
   * 批次**可见性**不由前端判 —— 一律以服务端返回为准（3号位 2026-11-12 R4 铁律：
   * 「服务端是唯一裁决方，前端不再自判范围」）。
   */
  const apsAuth = useApsAuthStore()

  /**
   * 可见批次 = **服务端返回的批次**。
   *
   * ⚠️ 2026-11-12：旧写法在前端又按 `dataScope.domainKeys` 过滤一次，且「没登记预期域的批次」
   *    一律放行。3号位 R4 裁定「前端不再自判范围」+ Q2 裁定「没登记排程域的批次仅 Global 可见」
   *    ⇒ 这层前端判定已删除；范围收窄改由服务端负责：
   *    `GET /api/governance/runs` / `runs/paged` 已加 Domain 授权过滤（R1 已落码，
   *    `OPENJSON` EXISTS 精确过滤，total 与列表同 where）。
   */
  const visibleRuns = computed(() => runs.value)

  /**
   * 最近一次排产（= **最近一次「可见」排产**）。
   *
   * 2026-11-12 3号位 R4 追加要求：按「最近可见批次」定位，不取「全局最近批次」——
   * 受限账号不该看到自己无权看的批次。可见性由服务端过滤决定（见 `visibleRuns`）。
   *
   * ⚠️ 2026-11-11：后端 `ScheduleRunRepository.cs:61` 是 `ORDER BY [Id] DESC`，
   *    **不是按启动时间**；Id 与启动时间不同序时（补录历史批次、并发写入）
   *    直接取 `[0]` 会把「最近一次」认错 ⇒ 此处显式按 `startedAt` 倒序。
   */
  const runsByStartedDesc = computed(() =>
    [...visibleRuns.value].sort(
      (a, b) => new Date(b.startedAt).getTime() - new Date(a.startedAt).getTime()
    )
  )

  /**
   * 最近一次排产（= **最近一次「可见」排产**）—— 域详情默认跟随的那一条。
   *
   * ⚠️ 服务端分页后**不能**拿「当前页第一行」当默认选中：翻到第 2 页时不应把域详情换成第 2 页的批次。
   *    ⇒ 默认选中只跟第 1 页走（3号位 2026-11-12 R4 追加要求）。
   */
  const latestRun = ref<RunListItem | null>(null)

  /** 各状态计数（四值齐全，未出现的状态为 0，不开新键） */
  const runStatusCounts = computed(() => {
    const counts: Record<RunStatus, number> = {
      RUNNING: 0,
      COMPLETED: 0,
      PARTIAL_SUCCESS: 0,
      FAILED: 0
    }
    visibleRuns.value.forEach((r) => {
      counts[r.status] = (counts[r.status] ?? 0) + 1
    })
    return counts
  })

  /** 有失败 / 部分成功需要用户关注的 Run */
  const attentionRuns = computed(() =>
    visibleRuns.value.filter((r) => r.status === 'FAILED' || r.status === 'PARTIAL_SUCCESS')
  )

  /* ===== ④ 计划版本清单派生（v0.2 §4 P10 运行列表「产生的计划版本」＋ Domain详情「事实口径」）===== */

  /** 计划版本 Id → 版本行 */
  const versionById = computed(() => {
    const map = new Map<number, PlanVersionSummaryDto>()
    for (const v of planVersions.value) map.set(v.id, v)
    return map
  })

  /**
   * 来源批次 Id → 该批次产生的计划版本列表。
   *
   * v0.2 §4 P10 运行列表要求「产生的计划版本」；`ScheduleRunGovDto` **无该字段**
   * ⇒ 由 ④ 端点的 `sourceScheduleRunId` 反查（实测 dev 命中率高：20 个批次逐一对上）。
   */
  const versionsByRunId = computed(() => {
    const map = new Map<number, PlanVersionSummaryDto[]>()
    for (const v of planVersions.value) {
      if (v.sourceScheduleRunId == null) continue
      const list = map.get(v.sourceScheduleRunId)
      if (list) list.push(v)
      else map.set(v.sourceScheduleRunId, [v])
    }
    return map
  })

  /**
   * ④ 这次取回的是不是**全量**。
   *
   * 取回条数 < 上限 ⇒ 后端已给全部 ⇒ 某批次查不到版本**就是**「这次没产出计划版本」；
   * 取回条数 == 上限 ⇒ 可能被截断 ⇒ 查不到只能说「未取到」，不能断言「未生成」。
   */
  const versionsCoverAll = computed(() => planVersions.value.length < PLAN_VERSION_TAKE)

  /** 当前生效版本：排程域 → 版本行（每域至多一行） */
  const activeVersionByDomain = computed(() => {
    const map = new Map<string, ActiveVersionPanel>()
    for (const v of activeVersions.value) {
      if (v.domainKey) map.set(v.domainKey, v)
    }
    return map
  })

  // ===== actions =====
  /** 单个数据面的失败信息（页面按块提示，而不是整页报错） */
  const failed = (section: string, err: unknown, fallback: string) =>
    errors.value.push({
      section,
      message:
        err instanceof ApiError
          ? `[${err.code}] ${err.message}`
          : ((err as Error)?.message ?? fallback)
    })

  /**
   * 取一个批次的域状态。
   *
   * 后端对「该 Run 没登记 ExpectedDomainKeysJson」的 run 返 404（5号位 R3 裁定：**终态**，不是故障）
   * ⇒ 只有「有分母还 404」才进 errors[]，否则页面会把一次真故障写成「没登记要跑哪些排程域」。
   */
  async function fetchDomainStatus(run: RunListItem): Promise<void> {
    const hasDenominator = Boolean(run.expectedDomainKeys?.length)
    try {
      domainStatuses.value = await overviewApi.getRunDomainStatus(run.id)
    } catch (err) {
      domainStatuses.value = []
      const terminalNoDenominator = err instanceof ApiError && err.code === 404 && !hasDenominator
      if (!terminalNoDenominator) {
        failed('排程域状态', err, `加载批次 #${run.id} 的排程域状态失败`)
      }
    }
  }

  /**
   * 装载「各排程域计算结果与计划版本」当前该显示哪一批：用户显式选中优先，否则跟最近一次。
   *
   * 2026-12-10：原实现分「latest 视图」与「可切换视图」两份域状态；v0.2 收口后页面
   * **只剩一个域详情视图**（Run 列表选中哪一行就看哪一批）⇒ 两份合一，不再重复取数。
   */
  async function loadDomainStatusCard(): Promise<void> {
    const target = selectedDomainRun.value ?? latestRun.value
    if (!target) {
      domainStatuses.value = []
      domainStatusRunId.value = null
      domainStatusHasDenominator.value = false
      return
    }
    domainStatusRunId.value = target.id
    domainStatusHasDenominator.value = Boolean(target.expectedDomainKeys?.length)
    await fetchDomainStatus(target)
  }

  /**
   * 点「运行批次列表」里的某一行 ⇒ 域详情切到该批次的域状态。
   *
   * @param run 选中的批次行；传 null = 回到最近一次
   */
  async function selectDomainRun(run: RunListItem | null): Promise<void> {
    selectedDomainRun.value = run
    await loadDomainStatusCard()
  }

  /**
   * 页面数据装载。
   *
   * @param page 批次记录表要显示的页（1 基）；不传 = 保持当前页（刷新不跳页）
   */
  async function load(page?: number): Promise<void> {
    loading.value = true
    error.value = null
    errors.value = []
    const targetPage = page ?? runsPage.value

    // ---- ① Run 列表（页面主体）----
    try {
      // 优先服务端分页端点（R4，3号位已落码）；取不到时降级到数组端点，
      //   页面照常有数据、只是不能翻页（runsPagedAvailable=false，页面不显示翻页控件）。
      const paged = await runApi
        .listRunsPaged({ page: targetPage, pageSize: runsPageSize.value })
        .catch(() => null)
      if (paged) {
        runs.value = paged.items.map(toRunListItem)
        runsTotal.value = paged.total ?? paged.items.length
        runsPage.value = paged.page ?? targetPage
        runsPagedAvailable.value = true
      } else {
        const rows = await runApi.listRuns(RUNS_FALLBACK_TAKE)
        runs.value = rows.map(toRunListItem)
        runsTotal.value = rows.length
        runsPage.value = 1
        runsPagedAvailable.value = false
      }
      // 默认选中的批次只跟第 1 页走（翻页不应把域详情换成第 2 页的批次）
      if (runsPage.value === 1) {
        latestRun.value = runsByStartedDesc.value[0] ?? null
      }
    } catch (err) {
      runs.value = []
      latestRun.value = null
      failed('排产记录', err, '加载排产记录失败')
    }

    // ---- ② 当前生效版本（5号位；每域至多一行）----
    try {
      activeVersions.value = await overviewApi.getActivePlans()
      activeVersionsLoaded.value = true
    } catch (err) {
      activeVersions.value = []
      activeVersionsLoaded.value = false
      failed('当前生效版本', err, '加载当前生效版本失败')
    }

    // ---- ③ 计划版本清单（5号位；历史正式PV 只读查询面）----
    try {
      planVersions.value = await scheduleApi.getVersions(PLAN_VERSION_TAKE)
      planVersionsLoaded.value = true
    } catch (err) {
      planVersions.value = []
      planVersionsLoaded.value = false
      failed('计划版本清单', err, '加载计划版本清单失败')
    }

    // ---- ④ 排程域状态（5号位）----
    //  跟「当前选中的批次」（默认最近一次）；点列表行可切到别的批次。
    //  没有 runId 就不发请求（路由是 {scheduleRunId:int}）。
    //  后端对「该 Run 没登记 ExpectedDomainKeysJson」的 run 返 404（实测 run 160 如此，
    //  45 条里 37 条属此类）⇒ 走卡片里的空态，不进 errors[]、不弹全局 toast。
    const latest = latestRun.value
    if (!latest) {
      domainStatuses.value = []
      domainStatusRunId.value = null
      domainStatusHasDenominator.value = false
    } else {
      // 选中的批次若还在当前列表里，用新行替换旧行（状态/登记域可能已变）
      if (selectedDomainRun.value) {
        const again = runs.value.find((r) => r.id === selectedDomainRun.value?.id)
        if (again) selectedDomainRun.value = again
      }
      await loadDomainStatusCard()
    }

    loading.value = false
  }

  /**
   * 校验 ScheduleRun.ExpectedDomainKeysJson 冻结规则（v1.4 §十九.2）
   *  - 在 recoverFailedRun 之前调用，避免"空恢复"撞 400
   *  - 返回 { valid, message }；UI 层据此判断是否继续走恢复流程
   *  - v1.4 §十九.2：FULL ≥ 1 Domain / RESCHEDULE 恰 1 Domain
   */
  async function validateDomainKeys(
    scheduleRunId: number
  ): Promise<{ valid: boolean; message: string }> {
    try {
      const res = await runApi.validateDomainKeys(scheduleRunId)
      if (!res.valid) {
        errors.value = [{ section: 'DomainKey 校验', message: res.message }]
      }
      return res
    } catch (err) {
      handleError(err)
      return { valid: false, message: (err as Error)?.message ?? '校验异常' }
    }
  }

  /**
   * FAILED Run 人工恢复（U19：新建 Run，原始 Run 仍 FAILED）
   *  - 4 号位文档第 15 节：FAILED 人工恢复按钮必须调用"新建 ScheduleRun"，不能把 FAILED 直接改回 RUNNING
   *  - 恢复完成后 refresh，新 Run 应出现在 runs 列表顶部，原 Run 仍为 FAILED
   *  - P1-15：payload.domainKeys 中每个 Domain 都必须在当前用户业务范围内
   */
  async function recoverFailedRun(payload: {
    originalRunId: number
    /** 仅用于**前端本地**范围断言与 `validate-domain-keys` 预校验；不随恢复请求发送（3号位 H3：零请求体） */
    domainKeys: DomainKey[]
  }): Promise<RecoverFailedRunResult> {
    // P1-15：业务范围断言（防止"指定 Domain 确认人恢复其它 Domain"—— §二十五.7）
    for (const dk of payload.domainKeys) {
      try {
        assertScope(apsAuth.dataScope, { domainKey: dk })
      } catch (err) {
        if (err instanceof ScopeViolationError) {
          handleError(err)
          throw err
        }
        throw err
      }
    }
    // v1.4 §十九.2：预校验（避免空恢复直接 400）
    const check = await runApi.validateDomainKeys(payload.originalRunId)
    if (!check.valid) {
      const msg = `DomainKey 冻结规则校验失败：${check.message}（请先修正再恢复）`
      handleError(new Error(msg))
      throw new Error(msg)
    }
    recovering.value = true
    error.value = null
    try {
      // 3号位 2026-11-20 H3：recover 零请求体（受影响域由后端按 ExpectedDomainKeysJson 继承）
      lastRecover.value = await runApi.recoverFailedRun({ originalRunId: payload.originalRunId })
      // U19 验收：刷新后原 Run 仍 FAILED + 新 Run 出现在列表
      await load()
      return lastRecover.value
    } catch (err) {
      handleError(err)
      throw err
    } finally {
      recovering.value = false
    }
  }

  /** 翻页 / 改每页条数（页面只走这一个入口；改条数后回到第 1 页） */
  async function changePage(page: number, size?: number): Promise<void> {
    if (size && size !== runsPageSize.value) runsPageSize.value = size
    await load(page)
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
    runs.value = []
    runsTotal.value = 0
    runsPage.value = 1
    runsPagedAvailable.value = false
    latestRun.value = null
    activeVersions.value = []
    activeVersionsLoaded.value = false
    planVersions.value = []
    planVersionsLoaded.value = false
    domainStatuses.value = []
    domainStatusRunId.value = null
    domainStatusHasDenominator.value = false
    selectedDomainRun.value = null
    error.value = null
    errors.value = []
    lastRecover.value = null
  }

  return {
    runs,
    runsTotal,
    runsPage,
    runsPageSize,
    runsPagedAvailable,
    visibleRuns,
    runsByStartedDesc,
    latestRun,
    activeVersions,
    activeVersionsLoaded,
    planVersions,
    planVersionsLoaded,
    versionsCoverAll,
    versionById,
    versionsByRunId,
    activeVersionByDomain,
    domainStatuses,
    domainStatusRunId,
    domainStatusHasDenominator,
    selectedDomainRun,
    loading,
    error,
    errors,
    lastRecover,
    recovering,
    runStatusCounts,
    attentionRuns,
    load,
    changePage,
    selectDomainRun,
    recoverFailedRun,
    validateDomainKeys,
    reset,
    RUN_STATUS_LABEL,
    RUN_STATUS_TAG,
    RUN_TYPE_LABEL
  }
})
