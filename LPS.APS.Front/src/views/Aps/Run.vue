<script setup lang="ts">
/**
 * APS V1 4号位 — 运行与 PlanVersion 管理（页面 10 / P10）
 *
 * 2026-12-10：**按 v0.2 收口稿 §4 P10 整页重写**
 *  （唯一依据：《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2_20261114_四项审核修订版.md》§4 P10
 *    ＋《P10运行与PlanVersion管理页_显示内容与字段清单_依据收口核对稿v0.2_20261210.md》）
 *
 * 一句话（稿 §4 P10 首段）：一页跑完
 *   `Run列表 → 展开各Domain计算结果/PlanVersion → 查看错误、历史或执行有权操作`。
 *
 * ⚠️ 本次**整块撤除**（稿未点名要求 ⇒ 按 2026-12-10 指示「文档要求显示的显示，没有要求显示的去掉」）：
 *   1. 「最近一次排产」主视图卡（批次号/时间/类型/触发来源/域数/策略包版本码 + 域状态分布 + 域级失败警示条）
 *   2. 批次统计小字行（共 N 次排产 · 完成/部分成功/失败/运行中 计数）
 *   3. 独立的「当前生效版本」卡（当前 ACTIVE PV 已并入 ② 的「当前生效版本」列，不再单开一块）
 *   4. 运行列表的「触发来源」「策略包版本」「耗时」三列（稿 §4 P10 运行列表只点名 9 项）
 *   5. 域级「计划区间 / 任务数」（稿 §四 Domain 详情 6 项里没有）
 *   6. 域状态 5 分栏布局（异常/待我确认/进行中/已完成/未开始）→ 改为「一张表 + 一行状态计数」
 *
 * ✅ 本次**保留/补齐**（稿点名的 9 项 + 6 项）：
 *   - ① 运行批次列表：批次号 / 运行类型 / 运行状态 / 开始时间 / 结束时间 / 数据截止 /
 *     期望排程域 / 产生的计划版本 / 错误信息 / 操作（人工恢复）
 *   - ② 各排程域计算结果与计划版本：排程域 / 本次状态 / 本次新计划版本 / 当前生效版本 /
 *     事实口径（PV Id + 数据截止 + 来源批次）/ 失败或阻断事实 / 操作
 *   - ③ 历史与版本查询（只读）：版本号 / 排程域 / 版本状态（文字）/ 所属批次 / 数据截止 /
 *     基线版本 / 激活时间 / 操作
 *
 * 红线对齐（稿 §2.1 / §2.2 / §4 P10）：
 *   - D-1 不把旧 ACTIVE 标成本次成功版 ⇒「本次新计划版本」与「当前生效版本」**分列**
 *   - G-2 逐域绑定真实 PV + Cutoff ⇒ 事实口径列逐域给 PlanVersionId / 数据截止 / 来源批次
 *   - G-3 当前正式计划 / 历史正式计划 / WHATIF / 待激活候选 **以文字状态**区分（不靠颜色暗示）
 *   - G-4 日期用真实 Cutoff、本地墙钟直显（治理域本地口径，不制造固定 8 小时偏差）
 *   - G-5 不同 Domain 不混算 ⇒ 本页**不做**任何跨域数量合计（域状态计数不是数量口径）
 *   - N-2/N-4/N-5 无强制激活 / 人工回滚 / PV 字段编辑 / 无证据的「重新发布」按钮
 *   - O-1 失败重算＝新建 ScheduleRun，原 FAILED 记录保持失败（不覆盖）
 *   - N-9 不复制 Candidate Diff；采用动作归 P09（这里只给「去确认」跳转）
 *
 * ⚠️ 数据面事实（dev 2026-12-10 实测，探针 `scripts/probe-p10-readsurface.mjs`）：
 *   - `GET /api/schedule/versions` 的 `page`/`pageSize`/`domainKey`/`sourceScheduleRunId`/`status` 参数
 *     **后端全部忽略**；`take` ≤200 正常、**≥201 反回落 30 条**（要得多反而拿得少）
 *     ⇒ 页面固定取 200，且清单被截断时**不说「未生成」**（只能说「未取到」）。
 *   - `PlanVersionSummaryDto.errorMessage` **恒缺键**（PlanVersion 表无该列，须 2号位 DDL 变更）
 *     ⇒ 本页不渲染该位，也不把「缺键」说成「无失败原因」。
 *   - P10 四个读端点**服务端无 `aps.admin.run` 门禁**（pmc / rule_admin 实测均 200）
 *     ⇒ 前端路由拦一道不够，已出函 3号位补服务端门禁。
 */

import { computed, onMounted, ref } from 'vue'
import { useRouter } from 'vue-router'
import { storeToRefs } from 'pinia'
import { ElMessage, ElMessageBox } from 'element-plus'
import {
  useRunStore,
  RUN_STATUS_LABEL,
  RUN_STATUS_TAG,
  RUN_TYPE_LABEL,
  type RunListItem
} from '@/store/modules/aps/run'
import { useApsAuthStore } from '@/store/modules/aps/auth'
import { useDomainStore } from '@/store/modules/aps/domain'
import type { DomainKey, PlanVersionSummaryDto, RunStatus } from '@/api/aps-v1'
import {
  RUN_DOMAIN_STATUS_LABELS,
  RUN_DOMAIN_STATUS_TAG,
  type RunDomainStatus
} from '@/api/aps-v1/types'
import { formatLocalDateTime, formatLocalMonthDayHM } from '@/utils/datetime'

import {
  ElAlert,
  ElButton,
  ElCard,
  ElEmpty,
  ElOption,
  ElPagination,
  ElSelect,
  ElTable,
  ElTableColumn,
  ElTag,
  ElTooltip
} from 'element-plus'

const runStore = useRunStore()
const apsAuth = useApsAuthStore()
const domainStore = useDomainStore()
const router = useRouter()

const {
  loading,
  error,
  errors,
  visibleRuns,
  runsTotal,
  runsPage,
  runsPageSize,
  runsPagedAvailable,
  latestRun,
  planVersions,
  planVersionsLoaded,
  versionsCoverAll,
  versionById,
  versionsByRunId,
  activeVersionByDomain,
  activeVersionsLoaded,
  domainStatuses,
  domainStatusRunId,
  domainStatusHasDenominator,
  selectedDomainRun,
  recovering
} = storeToRefs(runStore)

/* ===== 名称工具 ===== */
function humanLabel(domainKey: string | undefined | null): string {
  if (!domainKey) return '—'
  return domainStore.label(domainKey)
}

/* ===== 状态标签 ===== */
function runStatusLabel(status: string): string {
  return RUN_STATUS_LABEL[status as RunStatus] ?? status
}

function runStatusTag(status: string): 'success' | 'warning' | 'danger' | 'primary' {
  return RUN_STATUS_TAG[status as RunStatus] ?? 'info'
}

function domainStatusLabel(status: string): string {
  return RUN_DOMAIN_STATUS_LABELS[status as RunDomainStatus] ?? status
}

function domainStatusTag(status: string): 'success' | 'primary' | 'warning' | 'info' | 'danger' {
  return RUN_DOMAIN_STATUS_TAG[status as RunDomainStatus] ?? 'info'
}

/* ===== 域级失败原因分类（3号位 2026-11-12 R3 落码：reasonCode）=====
 * DOMAIN_CALC_FAILED = 该域计算失败（**根因**）
 * BLOCKED_BY_UPSTREAM_DOMAIN = 上游域失败，本次未生成计划版本（**被拖累**）
 * 未给码 / 未知码 ⇒ 不下结论（不猜根因），仍显示后端给的中文 reason 原文。
 */
const DOMAIN_REASON_KIND: Record<
  string,
  { label: string; hint: string; tag: 'danger' | 'warning' }
> = {
  DOMAIN_CALC_FAILED: {
    label: '根因',
    hint: '该排程域自身计算失败。',
    tag: 'danger'
  },
  BLOCKED_BY_UPSTREAM_DOMAIN: {
    label: '被拖累',
    hint: '上游排程域失败，本次没有生成计划版本。',
    tag: 'warning'
  }
}

function domainReasonKind(d: {
  reasonCode?: string | null
}): { label: string; hint: string; tag: 'danger' | 'warning' } | null {
  const code = d.reasonCode
  if (!code) return null
  return DOMAIN_REASON_KIND[code] ?? null
}

/* ===== 业务范围标识 =====
 * 判定一律取后端 `/api/auth/me` 的 `isGlobal`（apsAuth.isGlobalScope），
 * 不再用「维度数组是否为空」推断 —— 那种推断把「全局」和「什么都没配」压成了同一种。
 */
const scopeLabelText = computed(() =>
  apsAuth.isGlobalScope ? '数据范围：全部' : '数据范围：我的范围'
)

const scopeLabelHint = computed(() => {
  if (apsAuth.isGlobalScope) return '当前账号可以查看全部排产记录与排程域。'
  const s = apsAuth.dataScope
  const parts: string[] = []
  if (s.domainKeys.length) {
    const known = s.domainKeys.filter((k) => domainStore.byKey.has(k))
    const unknown = s.domainKeys.length - known.length
    if (known.length) parts.push(`排程域 ${known.map(humanLabel).join(' / ')}`)
    if (unknown) parts.push(`另有 ${unknown} 个排程域未在排程域清单中登记`)
  }
  if (s.factoryCodes.length) parts.push(`工厂 ${s.factoryCodes.join(' / ')}`)
  if (s.productFamilyCodes.length) parts.push(`产品族 ${s.productFamilyCodes.join(' / ')}`)
  if (s.departmentCodes.length) parts.push(`部门 ${s.departmentCodes.length} 个`)
  if (!parts.length) return '当前账号没有配置业务范围，请联系管理员。'
  return `当前账号被限制在：${parts.join('；')}。`
})

/**
 * 可见批次为空时的文案：区分「真没有」与「不在你的范围内」。
 *
 * 服务端按业务范围过滤后列表为空，对受限账号说「还没有排产记录」是**不实**的
 * （记录存在，只是不在范围内）；说「当前业务范围内没有排产记录」既不误导、也不泄露范围外有多少。
 */
const emptyRunsText = computed(() =>
  apsAuth.isGlobalScope ? '还没有排产记录' : '当前业务范围内没有排产记录'
)

/* ===== ① 运行批次列表 ===== */

/** 列表按开始时间倒序（后端已排 Id DESC，前端按 StartedAt 倒序，与 store 的 latestRun 同尺） */
const runsSorted = computed(() =>
  [...visibleRuns.value].sort(
    (a, b) => new Date(b.startedAt).getTime() - new Date(a.startedAt).getTime()
  )
)

/**
 * 本次 Run 产生的计划版本（稿 §4 P10 运行列表第 8 项「产生的计划版本」）。
 *
 * `ScheduleRunGovDto` **无该字段** ⇒ 由 ④ 端点的 `sourceScheduleRunId` 反查。
 * ⚠️ 清单被截断（取回条数 == 上限）时**不能断言「未生成」**，只能说「未取到」。
 */
function producedVersions(runId: number): PlanVersionSummaryDto[] {
  return versionsByRunId.value.get(runId) ?? []
}

const PRODUCED_VERSION_PREVIEW = 3

/** 表格里被选中（域详情正在看）的那一行 */
function runRowClassName({ row }: { row: RunListItem }): string {
  return selectedDomainRun.value?.id === row.id ? 'run-row-selected' : ''
}

/**
 * 点「运行批次列表」里的一行 ⇒ 域详情切到该批次。
 *
 * 点在按钮/链接上不切（否则「人工恢复」会顺带把域详情切走）；点了就等于
 * 「我现在要看这一批的域状态」，这是页面上唯一能查到**非最新批次**域状态的入口。
 */
function handleRunRowClick(row: RunListItem, _column: unknown, event: MouseEvent): void {
  const target = event.target as HTMLElement | null
  if (target?.closest('button, a, .el-tooltip__trigger, .el-switch, .el-select')) return
  void runStore.selectDomainRun(row)
}

/** 域详情回到最近一次批次 */
function resetDomainRun(): void {
  void runStore.selectDomainRun(null)
}

/* ===== ② 各排程域计算结果与计划版本 ===== */

interface DomainRow {
  domainKey: string
  domainLabel: string
  status: string
  statusLabel: string
  statusTag: 'success' | 'primary' | 'warning' | 'info' | 'danger'
  /** 本次新 PV（未生成 ⇒ 空串） */
  newVersionCode: string
  newVersionId: number | null
  /** 当前 ACTIVE PV（可能仍是较早版本；无 ⇒ 空串） */
  activeVersionCode: string
  activeVersionId: number | null
  /** 当前生效版本是否**取数成功**（false ⇒ 只能说「未取到」，不能说「没有」） */
  activeLoaded: boolean
  /** 事实口径（稿 §2.1-2：PlanVersionId ＋ RunId ＋ DataCutoffTime） */
  factPvId: number | null
  factCutoff: string | null
  factRunId: number | null
  reasonKind: { label: string; hint: string; tag: 'danger' | 'warning' } | null
  reason: string | null
}

const domainRows = computed<DomainRow[]>(() =>
  domainStatuses.value.map((d) => {
    const pv = d.planVersionId ? (versionById.value.get(d.planVersionId) ?? null) : null
    const active = d.domainKey ? (activeVersionByDomain.value.get(d.domainKey) ?? null) : null
    return {
      domainKey: d.domainKey,
      domainLabel: humanLabel(d.domainKey),
      status: d.status,
      statusLabel: domainStatusLabel(d.status),
      statusTag: domainStatusTag(d.status),
      newVersionCode: d.planVersionCode || pv?.versionCode || '',
      newVersionId: d.planVersionId ?? pv?.id ?? null,
      activeVersionCode: active?.versionCode ?? '',
      activeVersionId: active?.planVersionId ?? null,
      activeLoaded: activeVersionsLoaded.value,
      factPvId: d.planVersionId ?? pv?.id ?? null,
      factCutoff: pv?.dataCutoffTime ?? null,
      factRunId: pv?.sourceScheduleRunId ?? null,
      reasonKind: domainReasonKind(d),
      reason: d.reason ?? null
    }
  })
)

const hasDomainStatuses = computed(() => domainRows.value.length > 0)

/** 域状态计数条（是「本次真实状态」的计数汇总，不是跨域数量口径 —— 稿 §2.2-2） */
const DOMAIN_STATUS_ORDER: RunDomainStatus[] = [
  'FAILED',
  'BLOCKED',
  'CANDIDATE',
  'RUNNING',
  'COMPLETED',
  'NOT_STARTED'
]

const domainStatusCounts = computed(() =>
  DOMAIN_STATUS_ORDER.map((s) => ({
    key: s,
    label: RUN_DOMAIN_STATUS_LABELS[s],
    tag: RUN_DOMAIN_STATUS_TAG[s],
    count: domainRows.value.filter((r) => r.status === s).length
  })).filter((x) => x.count > 0)
)

/**
 * 域状态空态文案：三态，**不许把取不到说成「没登记」**。
 * - 没取过数 → 还没有排产记录
 * - 取过数、这次 Run 确实没登记预期域 → 5号位 R3 裁定的终态，如实说
 * - 取过数、这次 Run 登记了预期域却没取到 → 取数出了问题，不冒充正常（错误横幅同时会亮）
 */
const domainStatusEmptyText = computed(() => {
  if (domainStatusRunId.value === null) {
    return '还没有排产记录，排产之后这里会显示每个排程域的进展。'
  }
  const who = isShowingLatestRun.value ? '最近这次排产' : `批次 #${domainStatusRunId.value}`
  return domainStatusHasDenominator.value
    ? `${who}登记了要跑的排程域，但各域状态暂时取不到，请稍后再看。`
    : `${who}没有登记要跑哪些排程域，所以暂时看不出各域进展。`
})

/**
 * 域详情当前显示的是否就是最近一次批次。
 *
 * ⚠️ 取 store 的 `latestRun`（**只跟第 1 页走**）而不是「当前页第一行」：
 *   翻到第 2 页时不应把「最近一次」认成第 2 页 newest 的那一行。
 */
const isShowingLatestRun = computed(
  () => domainStatusRunId.value !== null && domainStatusRunId.value === latestRun.value?.id
)

/* ===== ③ 历史与版本查询（只读） ===== */

/**
 * 版本状态的**文字**口径（稿 §2.1-3 / G-3）：
 * 当前正式计划 / 历史正式计划 / WHATIF / 待激活候选 必须以文字区分，不靠颜色暗示。
 */
function versionStateText(v: PlanVersionSummaryDto): string {
  if (v.runType === 'INSERT_ORDER_WHATIF') return '试算（WhatIf，不作正式计划）'
  switch (v.status) {
    case 'ACTIVE':
      return '当前正式计划'
    case 'ARCHIVED':
      return '历史正式计划'
    case 'CANDIDATE':
      return '待激活候选'
    case 'FAILED':
      return '失败'
    case 'BUILDING':
      return '待发令'
    case 'Computing':
      return '计算中'
    default:
      return v.status
  }
}

/** 版本状态标签色（只辅助阅读，**信息本体是上面的文字**） */
function versionStateTag(v: PlanVersionSummaryDto): 'success' | 'warning' | 'danger' | 'info' {
  switch (v.status) {
    case 'ACTIVE':
      return 'success'
    case 'CANDIDATE':
    case 'BUILDING':
    case 'Computing':
      return 'warning'
    case 'FAILED':
      return 'danger'
    default:
      return 'info'
  }
}

/** 筛选下拉的状态选项（与上表同源） */
const VERSION_STATUS_FILTERS = [
  { value: 'ACTIVE', label: '当前正式计划' },
  { value: 'ARCHIVED', label: '历史正式计划' },
  { value: 'CANDIDATE', label: '待激活候选' },
  { value: 'Computing', label: '计算中' },
  { value: 'BUILDING', label: '待发令' },
  { value: 'FAILED', label: '失败' }
]

const versionDomainFilter = ref<string>('')
const versionStatusFilter = ref<string>('')

/** 排程域筛选项：取自**本次取回的计划版本里真实出现过的域**，不臆造域清单 */
const versionDomainOptions = computed(() => {
  const keys = new Set<string>()
  for (const v of planVersions.value) {
    if (v.domainKey) keys.add(v.domainKey)
  }
  return [...keys].sort((a, b) => humanLabel(a).localeCompare(humanLabel(b), 'zh-Hans-CN'))
})

/** 版本清单（只读；查历史**不改变 ACTIVE** —— 稿 §4 P10 第3条） */
const versionRows = computed<PlanVersionSummaryDto[]>(() =>
  planVersions.value
    .filter((v) => (versionDomainFilter.value ? v.domainKey === versionDomainFilter.value : true))
    .filter((v) => (versionStatusFilter.value ? v.status === versionStatusFilter.value : true))
    .slice()
    .sort((a, b) => b.id - a.id)
)

/** 基线版本的显示名（能查到版本号就显版本号，查不到就显内部 Id，不臆造） */
function baseVersionText(v: PlanVersionSummaryDto): string {
  if (v.basePlanVersionId == null) return '—'
  const base = versionById.value.get(v.basePlanVersionId)
  return base ? base.versionCode : `#${v.basePlanVersionId}`
}

/* ===== 加载 ===== */
function refresh(): void {
  void runStore.load()
}
onMounted(refresh)

/* ===== 批次记录翻页（服务端分页，3号位 2026-11-12 R4）===== */
function handlePageChange(page: number): void {
  void runStore.changePage(page)
}
function handlePageSizeChange(size: number): void {
  void runStore.changePage(1, size)
}

/* ===== 出口按钮 =====
 * - 「看异常解释」→ P08 /aps/explanation（只读诊断页）
 * - 「去确认」→ P09 /aps/candidate（需 aps.candidate.confirm，无权限则不显示按钮）
 * - 「关联业务计划」→ P02 /aps/order（带 planVersionId；稿 §5 统一跳转上下文）
 */
const canConfirmCandidate = computed(() => apsAuth.has('aps.candidate.confirm'))

/**
 * 「看异常解释」→ /aps/explanation
 *
 * ⚠️ **必须带上 planVersionId**（2026-11-17）：不带的话解释页只能落回「当前生效版本」，
 *   用户点的域和看到的解释对不上。解释页读 `?planVersionId=` 后自动选中该版本并置顶。
 */
function goExplanation(planVersionId?: number | null): void {
  if (planVersionId) {
    router.push({
      path: '/aps/explanation',
      query: { planVersionId: String(planVersionId) }
    })
    return
  }
  router.push('/aps/explanation')
}

function goCandidate(planVersionId?: number | null): void {
  // 候选版本确认页已支持 `candidatePlanVersionId` 入参 ⇒ 直接落到那一版的对比
  if (planVersionId) {
    router.push({
      path: '/aps/candidate',
      query: { candidatePlanVersionId: String(planVersionId) }
    })
    return
  }
  router.push('/aps/candidate')
}

/**
 * 「关联业务计划」→ P02 订单交付总览（/aps/order）。
 *
 * 稿 §5 末段「统一跳转上下文」：跳转必须带上真实 PlanVersionId；
 * 缺失时**提示、不静默换版本** ⇒ 没有版本号就不给这个按钮。
 */
function goBusinessPlan(planVersionId?: number | null): void {
  if (!planVersionId) return
  router.push({
    path: '/aps/order',
    query: { planVersionId: String(planVersionId) }
  })
}

/* ===== O-1：FAILED Run 人工恢复 =====
 * 稿 §4 P10 第3条：失败重新计算遵守既有新 ScheduleRun 和 Domain 依赖拓扑，
 * **不能「覆盖原 FAILED 记录」** ⇒ 端点是「新建一次运行」，原记录保持失败。
 */
const canRecoverRun = computed(() => apsAuth.has('aps.admin.run'))

async function handleRecoverFailedRun(row: {
  id: number
  expectedDomainKeys: DomainKey[] | null
  errorMessage?: string | null
}): Promise<void> {
  if (!canRecoverRun.value) {
    ElMessage.warning('当前账号无排程执行权限，不可恢复失败批次')
    return
  }
  if (!row.expectedDomainKeys?.length) {
    ElMessage.warning('这条排产记录没有登记排程域，无法发起恢复')
    return
  }
  // 3号位 2026-11-20 H3：recover 端点**零请求体**、受影响域由后端按原失败 Run 的
  //   ExpectedDomainKeysJson 继承 ⇒ 不再让用户填「恢复原因」（后端不消费、不当审计写入口）。
  try {
    await ElMessageBox.confirm(
      `将对失败的排产记录 #${row.id} 发起人工恢复。\n` +
        `受影响排程域（由后端按该批冻结的域集合继承）：${row.expectedDomainKeys
          .map(humanLabel)
          .join(' / ')}\n` +
        `原错误：${row.errorMessage ?? '-'}\n\n` +
        `恢复会新建一次排产运行，原记录状态保持失败。`,
      '人工恢复失败的排产记录',
      { confirmButtonText: '确认恢复', cancelButtonText: '取消', type: 'warning' }
    )
  } catch {
    return
  }
  try {
    const result = await runStore.recoverFailedRun({
      originalRunId: row.id,
      domainKeys: row.expectedDomainKeys
    })
    ElMessage.success(
      `已发起恢复 → 新记录 #${result.newRunId}（原记录 #${result.originalRunId} 仍为失败）。列表已刷新。`
    )
  } catch (err) {
    const msg = (err as Error)?.message ?? '未知错误'
    ElMessage.error(`恢复失败：${msg}`)
  }
}
</script>

<template>
  <div class="aps-run">
    <!-- ===== 错误条 ===== -->
    <ElAlert v-if="error" type="error" :closable="false" show-icon :title="`加载失败：${error}`" />

    <!-- 分块失败：每个数据面单独提示，不整页报错 -->
    <ElAlert
      v-for="e in errors"
      :key="e.section"
      type="warning"
      :closable="false"
      show-icon
      :title="`${e.section}加载失败：${e.message}`"
    />

    <!-- ===== ① 运行批次列表 ===== -->
    <ElCard class="panel">
      <template #header>
        <div class="panel-header">
          <span>运行批次列表</span>
          <div class="panel-header-actions">
            <ElTooltip :content="scopeLabelHint" placement="bottom">
              <span class="scope-label">{{ scopeLabelText }}</span>
            </ElTooltip>
            <ElButton :loading="loading" size="small" @click="refresh">
              <Icon icon="vi-ep:refresh" /> 刷新
            </ElButton>
          </div>
        </div>
      </template>

      <ElTable
        v-if="runsSorted.length"
        :data="runsSorted"
        size="small"
        border
        stripe
        :row-class-name="runRowClassName"
        @row-click="handleRunRowClick"
      >
        <ElTableColumn prop="id" label="批次号" width="86" fixed="left">
          <template #default="{ row }">
            <span class="code-tag">#{{ row.id }}</span>
          </template>
        </ElTableColumn>
        <ElTableColumn label="运行类型" width="100">
          <template #default="{ row }">{{ RUN_TYPE_LABEL[row.runType] ?? row.runType }}</template>
        </ElTableColumn>
        <ElTableColumn label="运行状态" width="100">
          <template #default="{ row }">
            <ElTag :type="runStatusTag(row.status)" size="small">
              {{ runStatusLabel(row.status) }}
            </ElTag>
          </template>
        </ElTableColumn>
        <ElTableColumn label="开始时间" width="130">
          <template #default="{ row }">{{ formatLocalMonthDayHM(row.startedAt) }}</template>
        </ElTableColumn>
        <ElTableColumn label="结束时间" width="130">
          <template #default="{ row }">
            <span v-if="row.completedAt">{{ formatLocalMonthDayHM(row.completedAt) }}</span>
            <span v-else class="muted">—</span>
          </template>
        </ElTableColumn>
        <ElTableColumn label="数据截止" width="130">
          <template #default="{ row }">
            <span class="muted">{{ formatLocalMonthDayHM(row.dataCutoffTime) }}</span>
          </template>
        </ElTableColumn>
        <ElTableColumn label="期望排程域" min-width="170">
          <template #default="{ row }">
            <template v-if="row.expectedDomainKeys?.length">
              <span v-for="dk in row.expectedDomainKeys" :key="dk">
                <ElTag size="small" effect="plain" class="domain-tag">
                  {{ humanLabel(dk) }}
                </ElTag>
              </span>
            </template>
            <span v-else class="muted">未登记</span>
          </template>
        </ElTableColumn>
        <ElTableColumn label="产生的计划版本" min-width="200">
          <template #default="{ row }">
            <template v-if="producedVersions(row.id).length">
              <ElTooltip
                :content="
                  producedVersions(row.id)
                    .map((v) => v.versionCode)
                    .join('、')
                "
                placement="top"
              >
                <span>
                  <ElTag
                    v-for="v in producedVersions(row.id).slice(0, PRODUCED_VERSION_PREVIEW)"
                    :key="v.id"
                    size="small"
                    effect="plain"
                    class="domain-tag"
                  >
                    {{ v.versionCode }}
                  </ElTag>
                  <span
                    v-if="producedVersions(row.id).length > PRODUCED_VERSION_PREVIEW"
                    class="muted small"
                  >
                    等 {{ producedVersions(row.id).length }} 个
                  </span>
                </span>
              </ElTooltip>
            </template>
            <span v-else-if="planVersionsLoaded && versionsCoverAll" class="muted">未生成</span>
            <span v-else class="muted">未取到</span>
          </template>
        </ElTableColumn>
        <ElTableColumn label="错误信息" min-width="200">
          <template #default="{ row }">
            <ElTooltip v-if="row.errorMessage" :content="row.errorMessage" placement="top">
              <span class="err-cell">{{ row.errorMessage }}</span>
            </ElTooltip>
            <span v-else class="muted">—</span>
          </template>
        </ElTableColumn>
        <ElTableColumn label="操作" width="118" fixed="right">
          <template #default="{ row }">
            <template v-if="row.status === 'FAILED'">
              <!-- 冻结语义：ExpectedDomainKeysJson 是恢复的唯一权威依据，缺了就不能恢复。
                   直接禁用并在悬停时说明原因，避免用户点了才收到警告。 -->
              <ElTooltip
                :disabled="!!row.expectedDomainKeys?.length"
                content="这条记录没有登记排程域，暂不能恢复"
                placement="left"
              >
                <span class="recover-wrap">
                  <ElButton
                    size="small"
                    type="danger"
                    :loading="recovering"
                    :disabled="!canRecoverRun || !row.expectedDomainKeys?.length"
                    @click="handleRecoverFailedRun(row)"
                  >
                    <Icon icon="vi-mdi:restart-alert" />
                    人工恢复
                  </ElButton>
                </span>
              </ElTooltip>
            </template>
            <span v-else class="muted">—</span>
          </template>
        </ElTableColumn>
      </ElTable>
      <div v-else-if="loading" class="panel-empty">
        <ElEmpty description="加载中" />
      </div>
      <ElEmpty v-else :description="emptyRunsText" />
      <!-- 服务端分页（3号位 R4）；分页端点未部署时（降级到数组端点）不显示翻页控件 -->
      <div v-if="runsPagedAvailable && runsTotal > 0" class="pager">
        <ElPagination
          :current-page="runsPage"
          :page-size="runsPageSize"
          :total="runsTotal"
          :page-sizes="[20, 50, 100]"
          layout="total, sizes, prev, pager, next"
          background
          @current-change="handlePageChange"
          @size-change="handlePageSizeChange"
        />
      </div>
    </ElCard>

    <!-- ===== ② 各排程域计算结果与计划版本 ===== -->
    <ElCard class="panel">
      <template #header>
        <div class="panel-header">
          <span>
            各排程域计算结果与计划版本
            <span v-if="domainStatusRunId !== null" class="muted">
              （<template v-if="isShowingLatestRun">最近一次排产</template
              ><template v-else>批次</template> #{{ domainStatusRunId }}）
            </span>
          </span>
          <div class="panel-header-actions">
            <span class="hint-text">点上方「运行批次列表」里的任意一行，可看那一批的各域进展</span>
            <ElButton
              v-if="domainStatusRunId !== null && !isShowingLatestRun"
              size="small"
              link
              @click="resetDomainRun"
            >
              回到最近一次
            </ElButton>
          </div>
        </div>
      </template>

      <div v-if="domainStatusCounts.length" class="status-strip">
        <span v-for="c in domainStatusCounts" :key="c.key" class="status-chip" :class="c.tag">
          <i class="chip-dot"></i>{{ c.label }} {{ c.count }}
        </span>
      </div>

      <div v-if="!hasDomainStatuses" class="col-empty">{{ domainStatusEmptyText }}</div>
      <ElTable v-else :data="domainRows" size="small" border stripe>
        <ElTableColumn label="排程域" width="160">
          <template #default="{ row }">
            <ElTag effect="light" :type="row.statusTag" size="small">
              {{ row.domainLabel }}
            </ElTag>
          </template>
        </ElTableColumn>
        <ElTableColumn label="本次状态" width="110">
          <template #default="{ row }">
            <span class="muted">{{ row.statusLabel }}</span>
          </template>
        </ElTableColumn>
        <ElTableColumn label="本次新计划版本" width="190">
          <template #default="{ row }">
            <template v-if="row.newVersionCode">
              <span class="code-tag">{{ row.newVersionCode }}</span>
            </template>
            <span v-else class="muted">未生成</span>
          </template>
        </ElTableColumn>
        <ElTableColumn label="当前生效版本" width="190">
          <template #default="{ row }">
            <template v-if="row.activeVersionCode">
              <span class="code-tag">{{ row.activeVersionCode }}</span>
            </template>
            <span v-else-if="row.activeLoaded" class="muted">无正式生效版本</span>
            <span v-else class="muted">未取到</span>
          </template>
        </ElTableColumn>
        <ElTableColumn label="事实口径" min-width="230">
          <template #default="{ row }">
            <div class="fact-line">
              <span
                >计划版本 <span class="code-tag">#{{ row.factPvId ?? '—' }}</span></span
              >
            </div>
            <div class="fact-line">
              <span
                >数据截止
                {{ row.factCutoff ? formatLocalDateTime(row.factCutoff) : '未取到' }}</span
              >
            </div>
            <div class="fact-line">
              <span>来源批次 {{ row.factRunId != null ? `#${row.factRunId}` : '未取到' }}</span>
            </div>
          </template>
        </ElTableColumn>
        <ElTableColumn label="失败或阻断事实" min-width="240">
          <template #default="{ row }">
            <template v-if="row.reasonKind">
              <ElTooltip :content="row.reasonKind.hint" placement="top">
                <ElTag size="small" effect="plain" :type="row.reasonKind.tag">
                  {{ row.reasonKind.label }}
                </ElTag>
              </ElTooltip>
            </template>
            <div v-if="row.reason" class="err-msg">{{ row.reason }}</div>
            <span v-if="!row.reason && !row.reasonKind" class="muted">—</span>
          </template>
        </ElTableColumn>
        <ElTableColumn label="操作" width="200" fixed="right">
          <template #default="{ row }">
            <ElButton
              v-if="row.newVersionId"
              size="small"
              link
              @click="goExplanation(row.newVersionId)"
            >
              看异常解释
            </ElButton>
            <ElButton
              v-if="row.status === 'CANDIDATE' && canConfirmCandidate && row.newVersionId"
              size="small"
              type="warning"
              link
              @click="goCandidate(row.newVersionId)"
            >
              去确认
            </ElButton>
            <ElButton
              v-if="row.newVersionId"
              size="small"
              link
              @click="goBusinessPlan(row.newVersionId)"
            >
              关联业务计划
            </ElButton>
            <span v-if="!row.newVersionId" class="muted">—</span>
          </template>
        </ElTableColumn>
      </ElTable>
    </ElCard>

    <!-- ===== ③ 历史与版本查询（只读） ===== -->
    <ElCard class="panel">
      <template #header>
        <div class="panel-header">
          <span>历史与版本查询</span>
          <span class="hint-text">只读查询；查历史不会改变当前生效的版本</span>
        </div>
      </template>

      <div class="version-filters">
        <ElSelect
          v-model="versionDomainFilter"
          placeholder="全部排程域"
          clearable
          size="small"
          class="filter-select"
        >
          <ElOption
            v-for="dk in versionDomainOptions"
            :key="dk"
            :label="`${humanLabel(dk)}（${dk}）`"
            :value="dk"
          />
        </ElSelect>
        <ElSelect
          v-model="versionStatusFilter"
          placeholder="全部版本状态"
          clearable
          size="small"
          class="filter-select"
        >
          <ElOption
            v-for="s in VERSION_STATUS_FILTERS"
            :key="s.value"
            :label="s.label"
            :value="s.value"
          />
        </ElSelect>
        <span class="muted small">共 {{ versionRows.length }} 条</span>
        <span v-if="!versionsCoverAll" class="muted small">
          （版本清单已达取数上限，此处可能不全）
        </span>
      </div>

      <ElTable v-if="versionRows.length" :data="versionRows" size="small" border stripe>
        <ElTableColumn label="版本号" width="210">
          <template #default="{ row }">
            <span class="code-tag">{{ row.versionCode }}</span>
          </template>
        </ElTableColumn>
        <ElTableColumn label="排程域" width="150">
          <template #default="{ row }">
            <ElTag size="small" effect="plain" class="domain-tag">
              {{ humanLabel(row.domainKey) }}
            </ElTag>
          </template>
        </ElTableColumn>
        <ElTableColumn label="版本状态" width="180">
          <template #default="{ row }">
            <ElTag size="small" :type="versionStateTag(row)">
              {{ versionStateText(row) }}
            </ElTag>
          </template>
        </ElTableColumn>
        <ElTableColumn label="所属批次" width="100">
          <template #default="{ row }">
            <span v-if="row.sourceScheduleRunId != null" class="code-tag">
              #{{ row.sourceScheduleRunId }}
            </span>
            <span v-else class="muted">—</span>
          </template>
        </ElTableColumn>
        <ElTableColumn label="数据截止" width="140">
          <template #default="{ row }">
            <span class="muted">{{ formatLocalMonthDayHM(row.dataCutoffTime) }}</span>
          </template>
        </ElTableColumn>
        <ElTableColumn label="基线版本" width="180">
          <template #default="{ row }">
            <span v-if="row.basePlanVersionId != null" class="code-tag">
              {{ baseVersionText(row) }}
            </span>
            <span v-else class="muted">—</span>
          </template>
        </ElTableColumn>
        <ElTableColumn label="激活时间" width="140">
          <template #default="{ row }">
            <span v-if="row.activatedAt" class="muted">
              {{ formatLocalMonthDayHM(row.activatedAt) }}
            </span>
            <span v-else class="muted">—</span>
          </template>
        </ElTableColumn>
        <ElTableColumn label="操作" width="200" fixed="right">
          <template #default="{ row }">
            <ElButton size="small" link @click="goExplanation(row.id)">看异常解释</ElButton>
            <ElButton size="small" link @click="goBusinessPlan(row.id)">关联业务计划</ElButton>
          </template>
        </ElTableColumn>
      </ElTable>
      <div v-else class="panel-empty">
        <ElEmpty description="没有符合条件的计划版本" />
      </div>
    </ElCard>
  </div>
</template>

<style lang="less" scoped>
.aps-run {
  display: flex;
  min-height: calc(100vh - 100px);
  padding: 16px;
  background: #f5f7fa;
  flex-direction: column;
  gap: 12px;
}

.panel {
  border-radius: 8px;
}

.panel-header {
  display: flex;
  justify-content: space-between;
  align-items: center;
  font-size: 14px;
  font-weight: 600;
  color: #1e293b;

  .hint-text {
    font-size: 12px;
    font-weight: 400;
    color: #94a3b8;
  }
}

/* 卡片头右侧：提示语 + 复位按钮 */
.panel-header-actions {
  display: flex;
  align-items: center;
  gap: 8px;
}

.scope-label {
  font-size: 12px;
  font-weight: 400;
  color: #94a3b8;
  white-space: nowrap;
  cursor: default;
}

/* 批次表：被选中（域详情正在看）的那一行 */
:deep(.el-table__body tr.run-row-selected > td.el-table__cell) {
  background-color: var(--el-color-primary-light-9);
}

.panel-empty {
  padding: 20px 0;
}

.muted {
  color: #94a3b8;
}

.small {
  font-size: 11px;
}

/* 包一层 span：禁用态的 ElButton 不触发鼠标事件，Tooltip 需要可悬停的外层 */
.recover-wrap {
  display: inline-block;
}

/* 批次记录表分页条（服务端分页） */
.pager {
  display: flex;
  justify-content: flex-end;
  padding-top: 10px;
}

/* ===== 域状态计数条 ===== */
.status-strip {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  align-items: center;
  padding-bottom: 10px;
}

.status-chip {
  display: inline-flex;
  padding: 2px 10px;
  font-size: 12px;
  background: #f1f5f9;
  border-radius: 10px;
  align-items: center;
  gap: 6px;

  .chip-dot {
    width: 7px;
    height: 7px;
    background: #94a3b8;
    border-radius: 50%;
  }

  &.success {
    color: #047857;
    background: #ecfdf5;

    .chip-dot {
      background: #059669;
    }
  }

  &.warning {
    color: #b45309;
    background: #fff7ed;

    .chip-dot {
      background: #f59e0b;
    }
  }

  &.primary {
    color: #1d4ed8;
    background: #eff6ff;

    .chip-dot {
      background: #3b82f6;
    }
  }

  &.danger {
    color: #b91c1c;
    background: #fef2f2;

    .chip-dot {
      background: #ef4444;
    }
  }
}

/* ===== 事实口径列 ===== */
.fact-line {
  font-size: 11px;
  line-height: 1.6;
  color: #64748b;
}

.col-empty {
  padding: 24px 0;
  font-size: 12px;
  color: #94a3b8;
  text-align: center;
}

.err-msg {
  margin-top: 4px;
  font-size: 12px;
  color: #7f1d1d;

  /* 失败原因里带一长串 Domain 编码（FAMILY_CYL,FAMILY_FRL,...）⇒ 不换行会横向溢出、
     被列边界裁掉，用户读不到「到底是哪几个域失败」⇒ 强制按字符断行 */
  word-break: break-word;
  overflow-wrap: anywhere;
}

/* ===== 版本清单筛选条 ===== */
.version-filters {
  display: flex;
  flex-wrap: wrap;
  gap: 10px;
  align-items: center;
  padding-bottom: 10px;
}

.filter-select {
  width: 220px;
}

.domain-tag {
  margin-right: 4px;

  &:last-child {
    margin-right: 0;
  }
}

.err-cell {
  display: block;
  max-width: 240px;
  overflow: hidden;
  font-size: 12px;
  color: #b91c1c;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.code-tag {
  padding: 1px 6px;
  font-family: 'Courier New', monospace;
  font-size: 11px;
  color: #1e293b;
  background: #f1f5f9;
  border-radius: 3px;
}
</style>
