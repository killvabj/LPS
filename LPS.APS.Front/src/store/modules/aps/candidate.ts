/**
 * APS V1 4号位 — Candidate 列表与确认 Pinia store（页面：候选版本确认）
 *
 * 2026-10-16 按后端已部署 DTO 重排：
 *  - 列表改走 5号位 `/api/overview/candidate-summary`（此前绕道 governance/runs，字段全不匹配）
 *  - 对比走 3号位 `compare-with` 双参端点；basePlanVersionId 由列表项提供
 *  - header（domainKey / createdAt / runType / canActivate）只有列表端点给，对比端点不给，
 *    故 currentComparison 是「列表项 + 对比结果」合并出的视图模型，不是后端原样透传
 *  - confirm / activate 后端只回 message + 服务端时间，没有 actor/时间戳等回执字段，
 *    页面展示的就是这两项，不补任何前端自造字段
 *
 * 权限码门控（v1.2 §23.1）：aps.candidate.confirm / aps.candidate.activate，
 * 可激活性一律以后端 CandidateBriefDto.canActivate 为准，前端不自行推断。
 *
 * 2026-11-27：新增「最近一次失败的候选运行」（BL2 显式空态的可读原因）
 *  （依据《3号位致4号位·局部插单候选BOM批次身份按需求侧来源解析_BL1裁甲_BL2裁乙_BL3收执_回执_v1.0_20261126.md》BL2 裁乙：
 *    「批次身份不可用等真实失败场景仍落 FAILED 候选 PlanVersion，前端按『本次候选未生成，原因：…』显式空态展示」）。
 *  - 候选列表端点只列 `Status='CANDIDATE'`（5号位 `OverviewQueryRepository.cs:274`），
 *    失败的候选版本（Status=FAILED）**不进列表** ⇒ 列表拿不到失败原因；
 *  - 故原因取自 3号位 Run 列表端点（`errorMessage` 随 Run 可读），并**只取本人发起的候选类运行**
 *    （后端把 `ScheduleRun.TriggeredBy` 写当前登录人工号 ⇒ 不会显示他人的失败）。
 *
 * 2026-12-03：BL5 前端接入（3号位 11-29 回执；**前端接入归属 4号位**）
 *  （依据《APS_V1_3号位致4号位_BL4销案收执_BL5裁甲重申已裁未落_BL6升级认可立项维持_回执_v1.0_20261129.md》
 *    §二 BL5 落码规格，及 3号位 致5号位 同日《BL5核证收执》§二 前端归属更正）
 *  - 后端 BL5 已落码：列表谓词 `IN ('CANDIDATE','FAILED')`、`CandidateBriefDto.ErrorMessage`
 *    ＝`ScheduleRun.errorMessage`、`PendingCount` 仅计 CANDIDATE、`CanActivate` 加 `Status='CANDIDATE'` 前置。
 *  - 本次改动五处：
 *    ① `CandidateListItem.errorMessage` 随行映射（缺键＝没给原因 ⇒ null）；
 *    ② **FAILED 行不发 compare-with**（无基准版本、无可比任务）⇒ 走 `currentFailure` 只给原因；
 *    ③ 列表**分流**：候选类行（`candidateRows`）进主区，夜批全量/仿真的失败行进 `otherRunRows` 另块
 *       （沿用 11-27 BL2 口径「夜批全量与仿真不是本次候选」，但**不隐藏**，页面照实可见）；
 *    ④ 状态文案一律走 `planVersionStatusLabel`（裸码 `FAILED` 不给用户看）；
 *    ⑤ `canConfirm` / `canActivate` 仍以后端 `canActivate` + 状态为准（前端不自行推断）。
 *  - ⚠️ 11-27 的 `loadLatestFailure`（Run 列表取因）**保留**：失败若**根本没落 PlanVersion 行**
 *    （候选未生成），列表里没有对应行 ⇒ 仍靠它给「本次候选未生成，原因：…」。
 */

import { defineStore } from 'pinia'
import { computed, ref } from 'vue'
import {
  candidateApi,
  runApi,
  ApiError,
  planVersionStatusLabel,
  type CandidateActionAck,
  type CandidateActivateInput,
  type CandidateBriefDto,
  type CandidateComparisonView,
  type CandidateConfirmInput,
  type DomainKey,
  type RunScopeDto,
  type ScheduleRunGovDto
} from '@/api/aps-v1'
import { useApsAuthStore } from './auth'
import { useDomainStore } from './domain'
import { assertScope, ScopeViolationError, filterByScope } from './scope'

/** 列表卡片用（已由 store 从 CandidateBriefDto 归一，模板不必处理 null 字段名） */
export interface CandidateListItem {
  candidatePlanVersionId: number
  candidateVersionCode: string
  domainKey: string | null
  status: string
  createdAt: string
  createdByUserName: string | null
  runType: string | null
  /** 单 Run 范围明细端点的入参（`/api/governance-query/run/{id}/scope`） */
  sourceScheduleRunId: number | null
  /** compare-with 端点的第二个路径参数；后端未给时列表仍展示但不可点开对比 */
  basePlanVersionId: number | null
  /** 基准版本编码（优先展示；缺失时显示「未关联」/「—」，不露内部 ID） */
  baseVersionCode: string | null
  /** 后端 §12.3 激活红线前置校验结果 */
  canActivate: boolean
  /**
   * 失败原因原文（`ScheduleRun.errorMessage`；2026-12-03 登记，3号位 BL5 落码）
   * ⚠️ **缺键 = 后端没给原因** ⇒ 页面显「未返回失败原因」，**不造原因**。
   */
  errorMessage: string | null
  /* ── ScopeJson 投影（13 §五）：null = 无载荷，计数不得按 0 兜底 ── */
  businessTriggerType: string | null
  priorityMode: string | null
  orderTargetCount: number | null
  taskTargetCount: number | null
  changedResourceCount: number | null
}

/** 待确认候选数（Overview 底部条与本页共用同一端点） */
function toListItem(b: CandidateBriefDto): CandidateListItem {
  return {
    candidatePlanVersionId: b.planVersionId,
    candidateVersionCode: b.versionCode ?? `#${b.planVersionId}`,
    domainKey: b.domainKey,
    status: b.status ?? '',
    createdAt: b.createdAt,
    createdByUserName: b.createdByUserName,
    runType: b.runType,
    sourceScheduleRunId: b.sourceScheduleRunId ?? null,
    basePlanVersionId: b.basePlanVersionId ?? null,
    baseVersionCode: b.baseVersionCode ?? null,
    canActivate: b.canActivate,
    // ⚠️ 缺键（WhenWritingNull 省略）＝「后端没给原因」⇒ 归一为 null，页面显「未返回失败原因」
    errorMessage: b.errorMessage ?? null,
    // ⚠️ `?? null` 只归一 undefined→null；**不得**改成 `?? 0`
    //    「没有 ScopeJson 载荷」与「载荷里目标为 0 个」是两种事实
    businessTriggerType: b.businessTriggerType ?? null,
    priorityMode: b.priorityMode ?? null,
    orderTargetCount: b.orderTargetCount ?? null,
    taskTargetCount: b.taskTargetCount ?? null,
    changedResourceCount: b.changedResourceCount ?? null
  }
}

/**
 * 最近一次失败的候选运行（只取**本人发起**的候选类运行）
 *  - 三个字段全部来自后端 Run 行；前端不加工文案、不补任何后端没给的字段
 */
export interface CandidateFailureBrief {
  runType: string
  /** 后端 `ScheduleRun.ErrorMessage`（FAILED 时可读；缺失时为空串） */
  errorMessage: string
  startedAt: string
}

/**
 * 非候选类运行 —— 夜批全量与仿真不是「本次候选」，
 * 不进候选页的失败提示（否则用户会看到与自己无关的夜批失败）。
 */
const NON_CANDIDATE_RUN_TYPES = new Set(['FULL_SCHEDULE', 'SIMULATION'])

/**
 * 一行是否属「候选类」（2026-12-03；BL5 接入）
 *
 *  - 状态 `CANDIDATE` ⇒ 候选类（算完待确认）
 *  - 失败行（Status=FAILED）按**运行类型**分：局部重排 / 手工重排 / 插单试算 ＝ 候选类；
 *    夜批全量（FULL_SCHEDULE）/ 仿真（SIMULATION）＝ **不是候选版本**
 *    ⇒ 沿用 11-27 BL2 的口径（「夜批全量与仿真不是本次候选」），但**不隐藏**：
 *    这类失败行另块展示（见 `otherRunRows`），页面照实可见。
 */
function isCandidateTypeRow(c: { status: string; runType: string | null }): boolean {
  return c.status === 'CANDIDATE' || !NON_CANDIDATE_RUN_TYPES.has(c.runType ?? '')
}

/**
 * 失败候选行（选中 FAILED 候选版本时展示；**不参与对比**）
 *
 * ✅ 2026-12-03（3号位 BL5）：后端列表已含 FAILED 候选版本，原因随行可读。
 */
export interface CandidateFailureRow {
  candidatePlanVersionId: number
  candidateVersionCode: string
  /** 失败原因原文；空串 ＝ 后端没给原因（页面显「未返回失败原因」） */
  errorMessage: string
  createdAt: string
  runType: string | null
  domainKey: string | null
}

export const useCandidateStore = defineStore('aps.candidate', () => {
  // ===== state =====
  const list = ref<CandidateListItem[]>([])
  const pendingCount = ref<number | null>(null)
  const currentComparison = ref<CandidateComparisonView | null>(null)
  const loading = ref(false)
  const listLoading = ref(false)
  const confirming = ref(false)
  const activating = ref(false)
  /** 最近一次写端点回执（只有后端给的 message + 服务端时间） */
  const lastAck = ref<{ action: 'confirm' | 'activate'; ack: CandidateActionAck } | null>(null)
  const error = ref<string | null>(null)
  /** 当前候选来源 Run 的范围明细（13 §五；独立卡片展示，失败不污染页面级 error） */
  const scope = ref<RunScopeDto | null>(null)
  const scopeLoading = ref(false)
  const scopeError = ref<string | null>(null)
  /** 本人最近一次失败的候选运行（BL2 显式空态的可读原因；取不到时为 null） */
  const latestFailure = ref<CandidateFailureBrief | null>(null)
  const failureLoading = ref(false)
  /**
   * 当前选中的**失败候选行**（2026-12-03；BL5）
   *
   * ⚠️ FAILED 行**没有基准版本、也没有可比任务** ⇒ 不发 compare-with 请求，
   *   页面只展示失败原因（不弹「无法对比」错条）。
   */
  const currentFailure = ref<CandidateFailureRow | null>(null)

  // ===== getters =====
  const currentCandidateId = computed(
    () =>
      currentComparison.value?.header.candidatePlanVersionId ??
      currentFailure.value?.candidatePlanVersionId ??
      null
  )
  /** 当前选中的 Header（用于确认按钮处展示） */
  const currentHeader = computed(() => currentComparison.value?.header ?? null)

  /**
   * 候选类行（候选版本主区）：待确认候选 + 候选类运行失败（2026-12-03；BL5）
   */
  const candidateRows = computed(() => list.value.filter(isCandidateTypeRow))
  /**
   * 非候选类运行（夜批全量 / 仿真）的失败行 ⇒ **另块展示**，不混进候选版本主区
   *
   * ⚠️ 只分流**位置**，不隐藏数据：后端给了的失败行，页面照实可见（带原因）。
   */
  const otherRunRows = computed(() => list.value.filter((c) => !isCandidateTypeRow(c)))

  const apsAuth = useApsAuthStore()
  const roleAllowedToConfirm = computed(() => apsAuth.has('aps.candidate.confirm'))
  const roleAllowedToActivate = computed(() => apsAuth.has('aps.candidate.activate'))

  /** 是否可"确认采用"：后端 canActivate + 状态为 CANDIDATE + 角色持确认码 */
  const canConfirm = computed(() => {
    const h = currentHeader.value
    if (!h) return false
    if (!roleAllowedToConfirm.value) return false
    return h.canActivate && h.status === 'CANDIDATE'
  })

  /** 是否可"激活"（CANDIDATE → ACTIVE）；与确认分开判权限码，便于将来拆边界 */
  const canActivate = computed(() => {
    const h = currentHeader.value
    if (!h) return false
    if (!roleAllowedToActivate.value) return false
    return h.canActivate && h.status === 'CANDIDATE'
  })

  /** 试算只读：后端判不可激活、且来源是插单试算运行 */
  const isWhatif = computed(() => {
    const h = currentHeader.value
    return !!h && !h.canActivate && h.runType === 'INSERT_ORDER_WHATIF'
  })

  function cannotReason(kind: 'confirm' | 'activate'): string | null {
    const h = currentHeader.value
    if (!h) return null
    const hasRole = kind === 'confirm' ? roleAllowedToConfirm.value : roleAllowedToActivate.value
    if (!hasRole) return '当前账号没有该操作权限'
    if (h.status !== 'CANDIDATE') {
      // ⚠️ 状态一律翻中文（裸码 FAILED 不能给用户看）
      return `当前状态为「${planVersionStatusLabel(h.status)}」，只有待确认的候选版本可以操作`
    }
    if (!h.canActivate) {
      return isWhatif.value
        ? '插单试算产生的候选版本只能查看，不能采用'
        : '后端判定该候选版本当前不可激活'
    }
    return null
  }

  const cannotConfirmReason = computed(() => cannotReason('confirm'))
  const cannotActivateReason = computed(() => cannotReason('activate'))

  const domainStore = useDomainStore()
  /** domainKey → 中文名；后端未给或字典里没有时回退原值 */
  const humanLabel = (domainKey: string | undefined | null): string =>
    domainStore.label(domainKey as DomainKey | undefined | null)

  // ===== actions =====
  /**
   * 加载 Candidate 列表（5号位 candidate-summary）
   *  - 按 dataScope.domainKeys 预过滤（前端防御；后端亦有二次校验）
   *  - 端点不返回 diff 统计，故列表不展示影响订单/新增延期
   */
  async function loadList(): Promise<void> {
    listLoading.value = true
    error.value = null
    try {
      const summary = await candidateApi.list()
      pendingCount.value = summary.pendingCount
      const items = (summary.candidates ?? []).map(toListItem)
      list.value = filterByScope(items, apsAuth.dataScope, (c) => ({
        domainKey: c.domainKey ?? undefined
      }))
    } catch (err) {
      handleError(err)
    } finally {
      listLoading.value = false
    }
  }

  /**
   * 取「本人最近一次失败的候选运行」——BL2 显式空态的**可读原因**来源（2026-11-27）
   *
   *  - ⚠️ 2026-12-03（BL5 后端落码后）：候选列表端点**已含 FAILED 行**且随行带原因 ⇒
   *    本函数**不再是唯一的取因途径**，保留是为了覆盖「失败**没落候选版本行**」的场景
   *    （候选未生成 ⇒ 列表里没有该行，仍靠这里给「本次候选未生成，原因：…」）。
   *  - 数据源：3号位 Run 列表（分页端点优先，取不到降级数组端点）
   *  - 三重过滤：① 候选类运行（排除夜批全量/仿真）② `status === 'FAILED'`
   *    ③ `TriggeredBy` = 当前登录人工号（后端写入的是**登录人工号**，不是请求体 ⇒ 可作身份依据）
   *  - **失败不写页面级 error**：取不到原因时页面退回普通空态，不让整页变红
   */
  async function loadLatestFailure(): Promise<void> {
    failureLoading.value = true
    try {
      const paged = await runApi
        .listRunsPaged({ page: 1, pageSize: 50, status: 'FAILED' })
        .catch(() => null)
      const rows: ScheduleRunGovDto[] = paged
        ? paged.items
        : await runApi.listRuns(50, { silent: true })
      const me = new Set(
        [
          apsAuth.userInfo?.userCode,
          apsAuth.userInfo?.userId != null ? String(apsAuth.userInfo.userId) : ''
        ].filter((x): x is string => !!x)
      )
      const mine = rows
        .filter(
          (r) =>
            r.status === 'FAILED' &&
            !NON_CANDIDATE_RUN_TYPES.has(r.runType) &&
            !!r.triggeredBy &&
            me.has(r.triggeredBy)
        )
        .sort((a, b) =>
          a.startedAt === b.startedAt ? b.id - a.id : a.startedAt < b.startedAt ? 1 : -1
        )
      const top = mine[0]
      latestFailure.value = top
        ? {
            runType: top.runType,
            errorMessage: top.errorMessage ?? '',
            startedAt: top.startedAt
          }
        : null
    } catch {
      latestFailure.value = null
    } finally {
      failureLoading.value = false
    }
  }

  /**
   * 加载候选 vs 基准 对比（双参：candidateId + baseId）
   *  - basePlanVersionId 来自列表项；缺失时不发请求，给出可读原因
   *  - 返回值是「列表项 + 对比结果」合并的视图模型（header 的域/时间/运行类型只有列表端点给）
   */
  async function loadComparison(
    candidatePlanVersionId: number,
    basePlanVersionId?: number | null
  ): Promise<void> {
    loading.value = true
    error.value = null
    scope.value = null
    scopeError.value = null
    try {
      const brief = list.value.find((c) => c.candidatePlanVersionId === candidatePlanVersionId)
      const baseId = basePlanVersionId ?? brief?.basePlanVersionId
      if (!brief) {
        throw new Error('该候选版本已不在待确认列表中，请刷新后重试')
      }
      // ✅ 2026-12-03（3号位 BL5）：FAILED 候选版本**进列表**了，且随行带 `errorMessage`。
      //   FAILED 行**没有基准版本、也没有可比任务** ⇒ 不发 compare-with
      //   （否则后端 404/空对比 ⇒ 页面弹「无法对比」红条），直接给失败原因。
      if (brief.status === 'FAILED') {
        currentComparison.value = null
        currentFailure.value = {
          candidatePlanVersionId: brief.candidatePlanVersionId,
          candidateVersionCode: brief.candidateVersionCode,
          errorMessage: brief.errorMessage ?? '',
          createdAt: brief.createdAt,
          runType: brief.runType,
          domainKey: brief.domainKey
        }
        return
      }
      if (!baseId) {
        throw new Error('该候选版本没有关联的基准计划版本，暂时无法对比')
      }
      const cmp = await candidateApi.getComparison(candidatePlanVersionId, baseId)
      currentComparison.value = {
        header: {
          candidatePlanVersionId: cmp.candidateSummary.planVersionId,
          candidateVersionCode: cmp.candidateSummary.versionCode || brief.candidateVersionCode,
          basePlanVersionId: cmp.baseSummary.planVersionId,
          baseVersionCode: cmp.baseSummary.versionCode,
          domainKey: brief.domainKey,
          status: cmp.candidateSummary.status || brief.status,
          createdAt: brief.createdAt,
          createdByUserName: brief.createdByUserName,
          sourceScheduleRunId: null,
          runType: brief.runType,
          canActivate: brief.canActivate,
          computedAt: cmp.candidateSummary.computedAt
        },
        taskChangeSummary: cmp.taskChangeSummary,
        impactSummary: cmp.impactSummary
      }
      // 范围明细独立加载；失败只影响该卡片，不清空对比
      if (brief.sourceScheduleRunId != null) {
        await loadScope(brief.sourceScheduleRunId)
      }
    } catch (err) {
      handleError(err)
      currentComparison.value = null
    } finally {
      loading.value = false
    }
  }

  /**
   * 加载候选来源 Run 的范围明细（5号位 G4 端点）
   *  - RunId 不存在 → 404；Run 在但无 ScopeJson → 200 + scopeAvailable=false
   *  - 失败**不写页面级 error**（否则接口未部署/单条坏数据会让整页红条），只在「本次候选范围」卡片内说明
   */
  async function loadScope(scheduleRunId: number): Promise<void> {
    scopeLoading.value = true
    scopeError.value = null
    try {
      scope.value = await candidateApi.getRunScope(scheduleRunId)
    } catch (err) {
      scope.value = null
      scopeError.value =
        err instanceof ApiError
          ? `[${err.code}] ${err.message}`
          : ((err as Error)?.message ?? '范围明细加载失败')
    } finally {
      scopeLoading.value = false
    }
  }

  /** 人工确认：仅 canActivate=true 且状态 CANDIDATE 的候选可确认 */
  async function confirm(input: CandidateConfirmInput): Promise<void> {
    if (!canConfirm.value) {
      error.value = cannotConfirmReason.value ?? '当前候选版本不允许确认'
      return
    }
    const header = currentHeader.value
    if (header?.domainKey) {
      try {
        assertScope(apsAuth.dataScope, { domainKey: header.domainKey })
      } catch (err) {
        if (err instanceof ScopeViolationError) {
          error.value = err.message
          return
        }
        throw err
      }
    }
    confirming.value = true
    error.value = null
    try {
      lastAck.value = { action: 'confirm', ack: await candidateApi.confirm(input) }
    } catch (err) {
      handleError(err)
    } finally {
      confirming.value = false
    }
  }

  /**
   * 激活候选版本（CANDIDATE → ACTIVE）
   *  - 不强制先确认：确认是留痕，激活是落地，两者独立
   *  - 成功后刷新列表并按当前候选的基准版本重拉对比
   */
  async function activate(input: CandidateActivateInput): Promise<void> {
    if (!canActivate.value) {
      error.value = cannotActivateReason.value ?? '当前候选版本不允许激活'
      return
    }
    const header = currentHeader.value
    if (header?.domainKey) {
      try {
        assertScope(apsAuth.dataScope, { domainKey: header.domainKey })
      } catch (err) {
        if (err instanceof ScopeViolationError) {
          error.value = err.message
          return
        }
        throw err
      }
    }
    activating.value = true
    error.value = null
    try {
      lastAck.value = { action: 'activate', ack: await candidateApi.activate(input) }
      const baseId = currentComparison.value?.header.basePlanVersionId
      await Promise.all([
        loadList(),
        baseId ? loadComparison(input.candidatePlanVersionId, baseId) : Promise.resolve()
      ])
    } catch (err) {
      handleError(err)
    } finally {
      activating.value = false
    }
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
    currentComparison.value = null
    currentFailure.value = null
    lastAck.value = null
    error.value = null
    scope.value = null
    scopeError.value = null
  }

  return {
    list,
    pendingCount,
    currentComparison,
    loading,
    listLoading,
    confirming,
    activating,
    lastAck,
    error,
    scope,
    scopeLoading,
    scopeError,
    latestFailure,
    failureLoading,
    currentFailure,
    candidateRows,
    otherRunRows,
    currentCandidateId,
    currentHeader,
    canConfirm,
    canActivate,
    isWhatif,
    cannotConfirmReason,
    cannotActivateReason,
    roleAllowedToConfirm,
    roleAllowedToActivate,
    humanLabel,
    loadList,
    loadLatestFailure,
    loadComparison,
    loadScope,
    confirm,
    activate,
    reset,
    handleError
  }
})
