<script setup lang="ts">
/**
 * APS V1 4号位 — 候选版本确认页
 *
 * 2026-10-16 代码级审计后按后端**已部署** DTO 重做：
 *  - 列表：5号位 `/api/overview/candidate-summary`（CandidateBriefDto）
 *  - 对比：3号位 `compare-with` 双参端点（CandidateComparisonDto）
 *  - 确认/激活：3号位，返回 message 回执
 *
 * 已下线的区块（后端无端点供给，页面不得造数）：
 *  - 顶部「使用说明」整块
 *  - 新订单完成情况表 / 既有订单影响表（对比端点只给汇总计数，无订单级明细）
 *  - 根因列表（reasons 数组不存在；跨域阻挡原因待后端补端点）
 *  - 共享资源占用表 / 数量-时间切片表（后端无对应字段）
 *  - 确认/激活结果里的操作者与时间（后端只回 message + 服务端时间戳）
 *
 * 2026-11-27：候选列表空态补「可读原因」
 *  （依据《3号位致4号位·局部插单候选BOM批次身份按需求侧来源解析_BL1裁甲_BL2裁乙_BL3收执_回执_v1.0_20261126.md》BL2 裁乙：
 *    「前端按『本次候选未生成，原因：…』显式空态展示」）。
 *  - 候选列表端点只列 `Status='CANDIDATE'` ⇒ 失败的候选版本不进列表 ⇒ 原因取自本人最近一次失败的候选运行
 *    （store `loadLatestFailure`，只取本人发起者）
 *
 * 2026-11-27：同页时间戳口径修正（治理域本地直显）
 *  - 候选版本 `PlanVersion.CreatedAt` 与 `ScheduleRun.StartedAt` 都是后端 `DateTime.Now / GETDATE()`
 *    落库的**本地墙钟**（dev 实测无偏移：`CANDIDATE_BJ_FAMILY_FRL_20261127095219` ↔ createdAt `09:52:19.91`）
 *    ⇒ 走 `formatLocal*`（裸解析直显）；此前本页两处走 `formatUtc*` 会**整体 +8h**。
 *  - 本次改：卡片「创建」+ Header「创建时间」+ 新增失败提示的「发起时间」三处统一 `formatLocal*`。
 *  - `computedAt`（对比端点**内存计算**时间，序列化带 +08:00 偏移）**保持** `formatUtcDateTimeSec` 不动
 *    （依 datetime.ts 头部口径注释：带偏移的时间走 UTC 解析恰好正确）。
 *
 * 2026-12-03：BL5 前端接入（**前端接入归属 4号位**，3号位 11-29 已更正此前「5号位（接入）」标注）
 *  （依据《APS_V1_3号位致4号位_BL4销案收执_BL5裁甲重申已裁未落_BL6升级认可立项维持_回执_v1.0_20261129.md》
 *    §二 BL5 裁甲＋落码规格，及 3号位 致5号位 同日《BL5核证收执》§二）
 *  - 后端 BL5 已落码：列表谓词 `IN ('CANDIDATE','FAILED')`、`CandidateBriefDto.ErrorMessage`
 *    ＝`ScheduleRun.errorMessage`、`CanActivate` 加 `Status='CANDIDATE'` 前置（FAILED 恒 false）。
 *  - 本页改动四处：
 *    ① 候选列表**分流**：候选类行（待确认 + 候选类运行失败）进主区卡片网格；
 *      夜批全量/仿真的失败行进「其它运行失败（非候选版本）」表（沿用 11-27 BL2 口径，
 *      **只分流位置、不隐藏数据**）；
 *    ② FAILED 卡片**带失败原因**（截断 + 悬停看全文；缺原因显「未返回失败原因」，不造原因）；
 *    ③ 选中 FAILED 行 → **失败详情卡**（原因全文 + 创建时间/运行类型/排程域），
 *      **不发对比请求、不给确认/采用入口**（FAILED 行没有基准版本、也没有可比任务）；
 *    ④ 状态标签走 `planVersionStatusTag`（中文 + 颜色），裸码 `FAILED` 不进用户视图。
 *  - dev 实测（2026-12-03，候选摘要端点只读）：39 行中 33 行 FAILED、6 行候选类失败；
 *    `errorMessage` 逐行可读（旧行 999338/999339/999340/999329/999590/999582 该键缺失）。
 */

import { computed, onMounted, ref, watch } from 'vue'
import { useRoute } from 'vue-router'
import {
  formatLocalDateTimeSec,
  formatLocalMonthDayHM,
  formatUtcDateTimeSec
} from '@/utils/datetime'
import { storeToRefs } from 'pinia'
import { useCandidateStore, type CandidateListItem } from '@/store/modules/aps/candidate'
import { RUN_TYPE_LABEL } from '@/store/modules/aps/run'
import { PLAN_VERSION_STATUS_LABELS, planVersionStatusTag } from '@/api/aps-v1/types'
import { TRIGGER_RUN_MATRIX, type BusinessTriggerType } from '@/api/aps-v1'

import {
  ElAlert,
  ElButton,
  ElCard,
  ElDescriptions,
  ElDescriptionsItem,
  ElDialog,
  ElEmpty,
  ElForm,
  ElFormItem,
  ElInput,
  ElMessageBox,
  ElTable,
  ElTableColumn,
  ElTag,
  ElTooltip
} from 'element-plus'

const candidateStore = useCandidateStore()
const route = useRoute()
const {
  list,
  pendingCount,
  currentComparison,
  lastAck,
  loading,
  listLoading,
  confirming,
  activating,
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
  cannotActivateReason
} = storeToRefs(candidateStore)

/**
 * 跳转来源（route.query.source）
 *  - 'gantt'          → Gantt 任务 Drawer 的「发起人工重排」
 *  - 'resource-down'  → Gantt 任务 Drawer 的「基于设备故障建议重排」
 *  - 其他 / 无        → 直接访问本页
 */
type TriggerSource = 'gantt' | 'resource-down' | 'unknown'
const triggerSource = computed<TriggerSource>(() => {
  const s = route.query.source
  if (s === 'gantt') return 'gantt'
  if (s === 'resource-down') return 'resource-down'
  return 'unknown'
})

/** query 中的候选 ID（从甘特图抽屉跳转过来时携带） */
const targetCandidateId = computed<number | null>(() => {
  const raw = route.query.candidatePlanVersionId
  if (raw === undefined || raw === null || raw === '') return null
  const n = Number(raw)
  return Number.isFinite(n) ? n : null
})

/** query 中的对比基线 ID（Order 页「已有订单提前」跳转时携带；
 *  正式端点 CandidateBriefDto 已自带 basePlanVersionId，这里只作为兜底 */
const queryBasePlanVersionId = computed<number | null>(() => {
  const raw = route.query.basePlanVersionId
  if (raw === undefined || raw === null || raw === '') return null
  const n = Number(raw)
  return Number.isFinite(n) && n > 0 ? n : null
})

/** Non-null 在 v-if 块内用 */
const compNN = computed(() => currentComparison.value!)
/** Header 同上（currentHeader 是 header|null；template v-if 不传播窄化） */
const headerNN = computed(() => compNN.value.header)

/* ===== ScopeJson 投影的展示标签（13 §五） =====
 *  - 触发类型八码复用 runScope 的单一真相字典（与五业务入口同源，不另造标签表）；
 *  - 优先级只有 NORMAL/EXPEDITE 两值；null 是「该触发类型本就不走优先级轴」，
 *    显示「—」并给出说明，**不得**兜成「常规/默认」（后端 ScopeJsonV2.cs:24 明文）。 */
const PRIORITY_MODE_LABEL: Record<string, string> = {
  NORMAL: '常规',
  EXPEDITE: '加急'
}

function triggerLabel(code: string | null | undefined): string {
  if (!code) return '—'
  return TRIGGER_RUN_MATRIX[code as BusinessTriggerType]?.entryTitle ?? code
}

function priorityLabel(code: string | null | undefined): string {
  if (!code) return '—'
  return PRIORITY_MODE_LABEL[code] ?? code
}

/** 计数 null 显示「—」；**不得**用 `n || 0`（否则「无载荷」会被显示成「0 个」） */
function countText(n: number | null | undefined): string {
  return n == null ? '—' : String(n)
}

/* ===== 失败原因（BL2 显式空态） =====
 *  - 原因原文取自后端 `ScheduleRun.ErrorMessage`（3号位确认随 Run 可读），前端**不加工、不改写**
 *  - 后端没给原因时明说「未返回失败原因」，**不得**编一句原因 */
const failureReasonText = computed(() => {
  const msg = latestFailure.value?.errorMessage?.trim()
  return msg ? msg : '本次运行未返回失败原因'
})
/** 运行类型中文名；字典里没有的码回落原值 */
const failureRunTypeLabel = computed(() => {
  const t = latestFailure.value?.runType
  return t ? (RUN_TYPE_LABEL[t] ?? t) : '—'
})
/** 列表为空 ⇒「本次候选未生成」；列表仍有候选 ⇒ 这条失败是**另一次**运行 */
const failureTitle = computed(() =>
  list.value.length
    ? `最近一次候选运行失败，原因：${failureReasonText.value}`
    : `本次候选未生成，原因：${failureReasonText.value}`
)

/* ===== Confirm Modal ===== */
const dialogVisible = ref(false)
const confirmForm = ref({ remark: '' })

/* ===== 操作 ===== */
async function selectCandidate(item: CandidateListItem): Promise<void> {
  candidateStore.reset()
  await candidateStore.loadComparison(item.candidatePlanVersionId, item.basePlanVersionId)
}

function openConfirmDialog(): void {
  confirmForm.value = { remark: '' }
  dialogVisible.value = true
}
async function onConfirm(): Promise<void> {
  const h = currentHeader.value
  if (!h) return
  await candidateStore.confirm({
    candidatePlanVersionId: h.candidatePlanVersionId,
    remark: confirmForm.value.remark || undefined
  })
  if (!error.value) {
    dialogVisible.value = false
  }
}

async function onActivate(): Promise<void> {
  const h = currentHeader.value
  if (!h) return
  if (!canActivate.value) {
    ElMessageBox.alert(cannotActivateReason.value ?? '当前候选版本不允许激活', '无法激活', {
      type: 'warning'
    })
    return
  }
  try {
    await ElMessageBox.confirm(
      `确认将「${h.candidateVersionCode}」正式采用为该排程域的生效版本？原生效版本会自动归档。`,
      '采用候选版本',
      {
        type: 'warning',
        confirmButtonText: '确认采用',
        cancelButtonText: '取消',
        confirmButtonClass: 'el-button--warning'
      }
    )
  } catch {
    return
  }
  await candidateStore.activate({ candidatePlanVersionId: h.candidatePlanVersionId })
}

/** 刷新：候选列表 + 本人最近一次失败的候选运行（空态原因） */
async function refreshAll(): Promise<void> {
  await Promise.all([candidateStore.loadList(), candidateStore.loadLatestFailure()])
}

onMounted(async () => {
  await refreshAll()
  if (targetCandidateId.value !== null) {
    const found = list.value.find(
      (c: CandidateListItem) => c.candidatePlanVersionId === targetCandidateId.value
    )
    await candidateStore.loadComparison(
      targetCandidateId.value,
      queryBasePlanVersionId.value ?? found?.basePlanVersionId
    )
  }
})

/** 监听 route.query 变化：在甘特图抽屉连续触发不同 Task 时，刷新对比 */
watch(
  () => route.query.candidatePlanVersionId,
  async (newId) => {
    if (newId === undefined || newId === null || newId === '') return
    const n = Number(newId)
    if (!Number.isFinite(n)) return
    if (candidateStore.currentCandidateId === n) return
    await candidateStore.loadList()
    const found = list.value.find((c: CandidateListItem) => c.candidatePlanVersionId === n)
    await candidateStore.loadComparison(n, queryBasePlanVersionId.value ?? found?.basePlanVersionId)
  }
)
</script>

<template>
  <div class="aps-candidate">
    <!-- ===== 顶部 ===== -->
    <div class="page-header">
      <div>
        <h2 class="page-title">候选版本对比与确认</h2>
        <p class="page-sub">选择候选版本 → 对比基准版本差异 → 人工确认采用</p>
      </div>
      <ElButton :loading="listLoading" @click="refreshAll">
        <Icon icon="vi-ep:refresh" /> 刷新列表
      </ElButton>
    </div>

    <!-- ===== 来源提示（Gantt 抽屉跳转过来时，按 source 分文案） ===== -->
    <ElAlert
      v-if="triggerSource === 'gantt'"
      type="success"
      :closable="false"
      show-icon
      class="from-gantt-bar"
      title="本次候选版本由甘特图任务详情的「发起人工重排」产生，已自动加载对比"
    />
    <ElAlert
      v-else-if="triggerSource === 'resource-down'"
      type="warning"
      :closable="false"
      show-icon
      class="from-resource-bar"
      title="本次候选版本由甘特图任务详情中的「基于设备故障建议重排」产生，已自动加载对比"
    />

    <!-- ===== 错误条 ===== -->
    <ElAlert v-if="error" type="error" :closable="false" show-icon :title="error" />

    <!-- ===== Candidate 列表 ===== -->
    <ElCard class="panel">
      <template #header>
        <div class="panel-header">
          <span>候选版本列表</span>
          <ElTag v-if="pendingCount" type="warning" size="small">
            待确认 {{ pendingCount }} 个
          </ElTag>
        </div>
      </template>
      <!-- 失败原因（BL2）：列表端点不列 FAILED 候选版本 ⇒ 原因取自本人最近一次失败的候选运行 -->
      <div v-if="latestFailure" class="failure-notice">
        <ElAlert type="error" :closable="false" show-icon :title="failureTitle">
          <div class="failure-meta">
            发起时间：{{ formatLocalDateTimeSec(latestFailure.startedAt) }} · 运行类型：{{
              failureRunTypeLabel
            }}
          </div>
        </ElAlert>
      </div>
      <div v-if="!candidateRows.length && !listLoading" class="panel-empty">
        <ElEmpty v-if="!latestFailure && !failureLoading" description="当前无候选版本" />
      </div>
      <div v-else class="candidate-grid">
        <div
          v-for="item in candidateRows"
          :key="item.candidatePlanVersionId"
          class="candidate-card"
          :class="{ active: currentCandidateId === item.candidatePlanVersionId }"
          @click="selectCandidate(item)"
        >
          <div class="card-head">
            <span class="card-code">{{ item.candidateVersionCode }}</span>
            <div class="card-head-tags">
              <ElTag size="small" :type="planVersionStatusTag(item.status)" effect="plain">{{
                PLAN_VERSION_STATUS_LABELS[item.status] ?? item.status
              }}</ElTag>
              <ElTag v-if="item.status === 'FAILED'" size="small" type="danger" effect="plain">
                不可采用
              </ElTag>
              <ElTag
                v-else-if="item.runType === 'INSERT_ORDER_WHATIF'"
                size="small"
                type="info"
                effect="plain"
              >
                试算
              </ElTag>
              <ElTag v-else-if="!item.canActivate" size="small" type="danger" effect="plain">
                不可采用
              </ElTag>
              <ElTag v-else size="small" type="success" effect="plain"> 可采用 </ElTag>
            </div>
          </div>
          <div class="card-meta">
            <div class="meta-row">
              <span class="meta-label">排程域</span>
              <ElTag size="small" effect="plain">{{
                candidateStore.humanLabel(item.domainKey)
              }}</ElTag>
            </div>
            <div class="meta-row">
              <span class="meta-label">基准版本</span>
              <!-- 优先版本编码；无编码但有 Id（历史行）显示「—」——不露内部 ID -->
              <span>{{
                item.baseVersionCode ?? (item.basePlanVersionId == null ? '未关联' : '—')
              }}</span>
            </div>
            <div v-if="item.businessTriggerType" class="meta-row">
              <span class="meta-label">触发类型</span>
              <span>{{ triggerLabel(item.businessTriggerType) }}</span>
            </div>
            <div v-if="item.businessTriggerType" class="meta-row">
              <span class="meta-label">优先级</span>
              <ElTooltip
                v-if="item.priorityMode == null"
                content="该触发类型本就不走优先级模式"
                placement="top"
              >
                <span>—</span>
              </ElTooltip>
              <span v-else>{{ priorityLabel(item.priorityMode) }}</span>
            </div>
            <div v-if="item.businessTriggerType" class="meta-row">
              <span class="meta-label">本次范围</span>
              <span>
                订单 {{ countText(item.orderTargetCount) }} · 任务
                {{ countText(item.taskTargetCount) }} · 资源
                {{ countText(item.changedResourceCount) }}
              </span>
            </div>
            <div class="meta-row">
              <span class="meta-label">创建</span>
              <span>{{ formatLocalMonthDayHM(item.createdAt) }}</span>
            </div>
            <div class="meta-row">
              <span class="meta-label">创建人</span>
              <span>{{ item.createdByUserName || '—' }}</span>
            </div>
            <div class="meta-row">
              <span class="meta-label">运行类型</span>
              <span class="run-type">{{
                item.runType ? (RUN_TYPE_LABEL[item.runType] ?? item.runType) : '—'
              }}</span>
            </div>
          </div>
          <!-- 失败原因（2026-12-03；BL5：FAILED 候选版本进列表，原因随行可读）
               ⚠️ 缺原因 ＝ 后端没给 ⇒ 显「未返回失败原因」，**不造原因**；
               卡片内截断，悬停看全文。 -->
          <div v-if="item.status === 'FAILED'" class="card-reason">
            <span class="reason-label">失败原因</span>
            <ElTooltip
              :content="item.errorMessage || '未返回失败原因'"
              placement="top"
              :show-after="200"
            >
              <span class="reason-text">{{ item.errorMessage || '未返回失败原因' }}</span>
            </ElTooltip>
          </div>
        </div>
      </div>
    </ElCard>

    <!-- ===== 其它运行失败（非候选版本：夜批全量 / 仿真）=====
         2026-12-03（BL5）：后端列表谓词含 FAILED ⇒ 夜批/仿真的失败版本也随行出现。
         沿用 11-27 口径「夜批全量与仿真不是本次候选」⇒ **另块展示**（不混进候选版本主区），
         但**不隐藏** —— 后端给了的失败行，页面照实可见（带原因）。 -->
    <ElCard v-if="otherRunRows.length" class="panel other-run-card">
      <template #header>
        <div class="panel-header">
          <span>其它运行失败（非候选版本）</span>
          <ElTag size="small" type="info" effect="plain">{{ otherRunRows.length }} 条</ElTag>
        </div>
      </template>
      <ElTable :data="otherRunRows" size="small" max-height="260">
        <ElTableColumn label="版本编码" min-width="220" show-overflow-tooltip>
          <template #default="{ row }">{{ row.candidateVersionCode }}</template>
        </ElTableColumn>
        <ElTableColumn label="运行类型" min-width="110">
          <template #default="{ row }">{{
            row.runType ? (RUN_TYPE_LABEL[row.runType] ?? row.runType) : '—'
          }}</template>
        </ElTableColumn>
        <ElTableColumn label="创建时间" min-width="150">
          <template #default="{ row }">{{ formatLocalDateTimeSec(row.createdAt) }}</template>
        </ElTableColumn>
        <ElTableColumn label="失败原因" min-width="320" show-overflow-tooltip>
          <template #default="{ row }">
            <span v-if="row.errorMessage">{{ row.errorMessage }}</span>
            <span v-else class="muted">未返回失败原因</span>
          </template>
        </ElTableColumn>
      </ElTable>
    </ElCard>

    <!-- ===== 加载态 ===== -->
    <div v-if="loading" class="loading-tip">加载候选版本对比中…</div>

    <!-- ===== 对比详情 ===== -->
    <template v-if="currentComparison">
      <!-- Header 条 -->
      <ElCard class="panel header-card">
        <template #header>
          <div class="panel-header">
            <span>
              <ElTag type="warning" effect="dark">候选版本</ElTag>
              {{ headerNN.candidateVersionCode }}
              <span class="muted-tag">对比</span>
              <ElTag type="success" effect="dark">基准 {{ headerNN.baseVersionCode }}</ElTag>
              <!-- 插单试算产生的候选：头部显式标识只读 -->
              <ElTag v-if="isWhatif" type="info" effect="dark" style="margin-left: 8px">
                试算只读
              </ElTag>
            </span>
            <div class="header-actions">
              <ElButton v-if="canConfirm" type="primary" @click="openConfirmDialog">
                <Icon icon="vi-ep:check" /> 确认
              </ElButton>
              <ElTooltip
                v-else-if="cannotConfirmReason"
                :content="cannotConfirmReason"
                placement="top"
              >
                <ElTag v-if="isWhatif" type="info" size="small" effect="plain">
                  <Icon icon="vi-ep:lock" /> 试算只读
                </ElTag>
                <ElTag v-else type="danger" size="small" effect="plain">
                  <Icon icon="vi-ep:lock" /> 不可采用
                </ElTag>
              </ElTooltip>
              <ElButton v-if="canActivate" type="warning" :loading="activating" @click="onActivate">
                <Icon icon="vi-ep:promotion" /> 采用
              </ElButton>
            </div>
          </div>
        </template>
        <ElDescriptions :column="4" size="small" border>
          <ElDescriptionsItem label="候选版本">
            {{ headerNN.candidateVersionCode }}
          </ElDescriptionsItem>
          <ElDescriptionsItem label="基准版本">{{ headerNN.baseVersionCode }}</ElDescriptionsItem>
          <ElDescriptionsItem label="排程域">
            {{ candidateStore.humanLabel(headerNN.domainKey) }}
          </ElDescriptionsItem>
          <ElDescriptionsItem label="状态">
            <ElTag type="warning" size="small">{{
              PLAN_VERSION_STATUS_LABELS[headerNN.status] ?? headerNN.status
            }}</ElTag>
          </ElDescriptionsItem>
          <ElDescriptionsItem label="创建时间">
            {{ formatLocalDateTimeSec(headerNN.createdAt) }}
          </ElDescriptionsItem>
          <ElDescriptionsItem label="创建人">
            {{ headerNN.createdByUserName || '—' }}
          </ElDescriptionsItem>
          <ElDescriptionsItem label="运行类型">
            {{ headerNN.runType ? (RUN_TYPE_LABEL[headerNN.runType] ?? headerNN.runType) : '—' }}
          </ElDescriptionsItem>
          <ElDescriptionsItem label="可采用性">
            <ElTag v-if="canConfirm" type="success" size="small">可采用</ElTag>
            <ElTag v-else-if="isWhatif" type="info" size="small">试算只读</ElTag>
            <ElTag v-else type="danger" size="small">不可采用</ElTag>
            <span class="muted-ref"> 由后端判定 </span>
          </ElDescriptionsItem>
          <ElDescriptionsItem label="计算时间">
            {{ headerNN.computedAt ? formatUtcDateTimeSec(headerNN.computedAt) : '—' }}
          </ElDescriptionsItem>
        </ElDescriptions>

        <!-- 任务变化汇总：后端 compare-with 的 TaskChangeSummary 五项 -->
        <div class="kpi-strip">
          <div class="kpi-pill">
            <span class="pill-label">新增任务</span>
            <span class="pill-val ok">+{{ compNN.taskChangeSummary.added }}</span>
          </div>
          <div class="kpi-pill">
            <span class="pill-label">删除任务</span>
            <span class="pill-val bad">-{{ compNN.taskChangeSummary.removed }}</span>
          </div>
          <div class="kpi-pill">
            <span class="pill-label">时间移动</span>
            <span class="pill-val">{{ compNN.taskChangeSummary.timeShifted }}</span>
          </div>
          <div class="kpi-pill">
            <span class="pill-label">资源变更</span>
            <span class="pill-val">{{ compNN.taskChangeSummary.resourceChanged }}</span>
          </div>
          <div class="kpi-pill" :class="{ warn: compNN.taskChangeSummary.crossDomainBlocked > 0 }">
            <span class="pill-label">跨域阻挡任务</span>
            <span
              class="pill-val"
              :class="{ danger: compNN.taskChangeSummary.crossDomainBlocked > 0 }"
            >
              {{ compNN.taskChangeSummary.crossDomainBlocked }}
            </span>
          </div>
        </div>
      </ElCard>

      <!-- ===== 本次候选范围（13 v1.8 §五；ScheduleRun.ScopeJson 投影）======
           数据源：GET /api/governance-query/run/{sourceScheduleRunId}/scope（5号位 G4）
           - scopeAvailable=false：历史运行未记录范围 → 明确说明，**不显示成 0 个目标**
           - 明细一律显示业务编码（订单号/TaskNo/资源编码），内部 Id 只留在数据里 -->
      <ElCard class="panel scope-card">
        <template #header>
          <div class="panel-header">
            <span>本次候选范围</span>
            <ElTag v-if="scope?.counts" type="info" size="small" effect="plain">
              订单 {{ scope.counts.orderTargets }} · 任务 {{ scope.counts.taskTargets }} · 资源
              {{ scope.counts.changedResources }}
            </ElTag>
          </div>
        </template>

        <div v-if="scopeLoading" class="loading-tip">加载范围明细中…</div>
        <ElAlert
          v-else-if="scopeError"
          type="info"
          :closable="false"
          show-icon
          :title="`范围明细暂不可用（${scopeError}）`"
        />
        <div v-else-if="!scope" class="panel-empty">
          <ElEmpty description="暂无范围明细" :image-size="60" />
        </div>
        <ElAlert
          v-else-if="!scope.scopeAvailable"
          type="info"
          :closable="false"
          show-icon
          title="该候选没有范围明细：历史运行未记录本次范围（不是「0 个目标」）"
        />
        <template v-else>
          <ElDescriptions :column="4" size="small" border>
            <ElDescriptionsItem label="业务触发">
              {{ triggerLabel(scope.businessTriggerType) }}
            </ElDescriptionsItem>
            <ElDescriptionsItem label="优先级">
              <ElTooltip
                v-if="scope.priorityMode == null"
                content="该触发类型本就不走优先级模式"
                placement="top"
              >
                <span>—</span>
              </ElTooltip>
              <span v-else>{{ priorityLabel(scope.priorityMode) }}</span>
            </ElDescriptionsItem>
            <ElDescriptionsItem label="基准版本">
              {{ scope.baseVersionCode ?? '—' }}
            </ElDescriptionsItem>
            <ElDescriptionsItem label="范围载荷版本">
              {{ scope.schemaVersion == null ? '—' : `v${scope.schemaVersion}` }}
            </ElDescriptionsItem>
          </ElDescriptions>

          <div class="scope-section">
            <div class="scope-sub-title">订单目标</div>
            <ElTable
              :data="scope.orderTargets ?? []"
              size="small"
              max-height="240"
              empty-text="无订单目标"
            >
              <ElTableColumn label="订单号" min-width="140">
                <template #default="{ row }">{{ row.orderNo ?? '—' }}</template>
              </ElTableColumn>
              <ElTableColumn label="生产指示号" min-width="140">
                <template #default="{ row }">{{ row.mtS_InstructionNo ?? '—' }}</template>
              </ElTableColumn>
              <ElTableColumn label="手工目标交期" min-width="160">
                <template #default="{ row }">
                  {{
                    row.manualTargetDueDate ? formatUtcDateTimeSec(row.manualTargetDueDate) : '—'
                  }}
                </template>
              </ElTableColumn>
            </ElTable>
          </div>

          <div class="scope-section">
            <div class="scope-sub-title">任务目标</div>
            <ElTable
              :data="scope.taskTargets ?? []"
              size="small"
              max-height="240"
              empty-text="无任务目标"
            >
              <ElTableColumn label="任务号" min-width="140">
                <template #default="{ row }">{{ row.taskNo ?? '—' }}</template>
              </ElTableColumn>
              <ElTableColumn label="工序" min-width="120">
                <template #default="{ row }">{{ row.operationCode ?? '—' }}</template>
              </ElTableColumn>
              <ElTableColumn label="目标时间" min-width="160">
                <template #default="{ row }">
                  {{ row.targetTime ? formatUtcDateTimeSec(row.targetTime) : '—' }}
                </template>
              </ElTableColumn>
            </ElTable>
          </div>

          <div class="scope-section">
            <div class="scope-sub-title">变更资源</div>
            <ElTable
              :data="scope.changedResources ?? []"
              size="small"
              max-height="240"
              empty-text="无变更资源"
            >
              <ElTableColumn label="资源编码" min-width="160">
                <template #default="{ row }">{{ row.resourceCode ?? '—' }}</template>
              </ElTableColumn>
              <ElTableColumn label="资源名称" min-width="200">
                <template #default="{ row }">{{ row.resourceName ?? '—' }}</template>
              </ElTableColumn>
            </ElTable>
          </div>
        </template>
      </ElCard>

      <!-- 影响摘要：后端 ImpactSummary 四项；estimatedOnlyCount 后端返 null 时显示 '-'，不按 0 处理 -->
      <div class="summary-row">
        <div class="sum-pill" :class="{ hot: compNN.impactSummary.impactedOrderCount > 0 }">
          <span class="sum-label">受影响订单数</span>
          <span class="sum-val">{{ compNN.impactSummary.impactedOrderCount }}</span>
        </div>
        <div class="sum-pill" :class="{ hot: compNN.impactSummary.newDelayCount > 0 }">
          <span class="sum-label" title="候选版本里新增延期的任务条数（按任务数统计，不是订单数）"
            >新增延期任务</span
          >
          <span class="sum-val">{{ compNN.impactSummary.newDelayCount }}</span>
        </div>
        <div class="sum-pill" :class="{ hot: (compNN.impactSummary.estimatedOnlyCount ?? 0) > 0 }">
          <span class="sum-label">仅估算订单</span>
          <span class="sum-val">{{ compNN.impactSummary.estimatedOnlyCount ?? '-' }}</span>
        </div>
        <div class="sum-pill" :class="{ hot: compNN.impactSummary.crossDomainImpacted > 0 }">
          <span class="sum-label">跨排程域影响</span>
          <span class="sum-val">{{ compNN.impactSummary.crossDomainImpacted }}</span>
        </div>
      </div>

      <!-- 操作回执：后端写端点只返回提示语与服务端时间，没有操作者等字段，这里如实展示 -->
      <ElCard v-if="lastAck" class="panel activate-card">
        <template #header>
          <span>
            <Icon icon="vi-mdi:check-decagram" />
            {{ lastAck.action === 'activate' ? '本次采用结果' : '本次确认结果' }}
          </span>
        </template>
        <ElAlert type="success" :closable="false" show-icon :title="lastAck.ack.message" />
        <div class="ack-time">服务端时间：{{ formatUtcDateTimeSec(lastAck.ack.serverTime) }}</div>
      </ElCard>
    </template>

    <!-- ===== 失败候选详情（2026-12-03；BL5）=====
         FAILED 候选版本**没有基准版本、也没有可比任务** ⇒ 前端不发 compare-with，
         只展示后端随行给的原因（缺原因显「未返回失败原因」）；不给确认/采用入口。 -->
    <template v-else-if="currentFailure">
      <ElCard class="panel header-card">
        <template #header>
          <div class="panel-header">
            <span>
              <ElTag type="danger" effect="dark">本次候选运行失败</ElTag>
              {{ currentFailure.candidateVersionCode }}
            </span>
            <div class="header-actions">
              <ElTooltip content="失败候选版本没有可确认或可采用的对象" placement="top">
                <ElTag type="danger" size="small" effect="plain">
                  <Icon icon="vi-ep:lock" /> 不可采用
                </ElTag>
              </ElTooltip>
            </div>
          </div>
        </template>
        <ElAlert
          type="error"
          :closable="false"
          show-icon
          title="该候选版本运行失败，没有可确认或可采用的对象"
        >
          <div class="failure-reason">{{ currentFailure.errorMessage || '未返回失败原因' }}</div>
        </ElAlert>
        <ElDescriptions :column="3" size="small" border class="failure-desc">
          <ElDescriptionsItem label="创建时间">
            {{ formatLocalDateTimeSec(currentFailure.createdAt) }}
          </ElDescriptionsItem>
          <ElDescriptionsItem label="运行类型">
            {{
              currentFailure.runType
                ? (RUN_TYPE_LABEL[currentFailure.runType] ?? currentFailure.runType)
                : '—'
            }}
          </ElDescriptionsItem>
          <ElDescriptionsItem label="排程域">
            {{ candidateStore.humanLabel(currentFailure.domainKey) }}
          </ElDescriptionsItem>
        </ElDescriptions>
      </ElCard>
    </template>

    <!-- ===== 确认 Dialog ===== -->
    <ElDialog
      v-model="dialogVisible"
      title="确认采用候选版本"
      width="480px"
      :close-on-click-modal="false"
    >
      <ElForm label-width="100px" size="default">
        <ElFormItem label="候选版本">
          <span class="d-val">{{ currentHeader?.candidateVersionCode }}</span>
        </ElFormItem>
        <ElFormItem label="基准版本">
          <span class="d-val">{{ currentHeader?.baseVersionCode }}</span>
        </ElFormItem>
        <ElFormItem label="备注">
          <ElInput v-model="confirmForm.remark" type="textarea" :rows="3" placeholder="选填" />
        </ElFormItem>
        <ElAlert type="info" :closable="false" show-icon class="d-alert">
          <template #title>确认和采用的区别</template>
          确认只做留痕，版本不变；采用之后该排程域才以这个版本为准，原生效版本自动归档。
        </ElAlert>
      </ElForm>
      <template #footer>
        <ElButton @click="dialogVisible = false">取消</ElButton>
        <ElButton v-if="canConfirm" type="primary" :loading="confirming" @click="onConfirm">
          确认
        </ElButton>
      </template>
    </ElDialog>
  </div>
</template>

<style lang="less" scoped>
.aps-candidate {
  display: flex;
  min-height: calc(100vh - 100px);
  padding: 16px;
  background: #f5f7fa;
  flex-direction: column;
  gap: 16px;
}

.page-header {
  display: flex;
  justify-content: space-between;
  align-items: flex-end;

  .page-title {
    margin: 0;
    font-size: 20px;
    font-weight: 600;
    color: #1e293b;
  }

  .page-sub {
    margin: 4px 0 0;
    font-size: 12px;
    color: #94a3b8;
  }
}

.hint-bar {
  :deep(.el-alert__title) {
    font-weight: 600;
  }

  .hint-text {
    margin-left: 8px;
    font-size: 13px;
    line-height: 1.8;
    color: #475569;
  }

  .hint-text-v12 {
    display: block;
    padding-top: 4px;
    margin-top: 4px;
    margin-left: 8px;
    font-size: 12px;
    line-height: 1.7;
    color: #64748b;
    border-top: 1px dashed #cbd5e1;
  }
}

/* Gantt 抽屉跳转过来时的来源条（绿色，区别于普通约束提示） */
.from-gantt-bar {
  :deep(.el-alert__title) {
    font-weight: 600;
  }
}

/* P1：设备故障来源条 - 黄色（与设备故障视觉一致） */
.from-resource-bar {
  :deep(.el-alert__title) {
    font-weight: 600;
  }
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
}

.panel-empty {
  padding: 20px 0;
}

/* 失败原因提示（BL2 显式空态） */
.failure-notice {
  margin-bottom: 12px;

  .failure-meta {
    margin-top: 4px;
    font-size: 12px;
    color: #94a3b8;
  }
}

.muted {
  color: #94a3b8;
}

.muted-tag {
  margin: 0 6px;
  font-size: 12px;
  font-weight: 400;
  color: #94a3b8;
}

.muted-ref {
  margin-left: 6px;
  font-size: 11px;
  font-weight: 400;
  color: #94a3b8;
}

.loading-tip {
  padding: 30px;
  font-size: 14px;
  color: #94a3b8;
  text-align: center;
}

/* 候选版本卡 */
.candidate-grid {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(280px, 1fr));
  gap: 12px;
}

.candidate-card {
  padding: 14px 16px;
  cursor: pointer;
  background: #f8fafc;
  border: 1px solid #e2e8f0;
  border-radius: 6px;
  transition: all 0.2s;

  &:hover {
    border-color: #3b82f6;
  }

  &.active {
    background: #eff6ff;
    border-color: #3b82f6;
    box-shadow: 0 0 0 2px rgb(59 130 246 / 12%);
  }

  .card-head {
    display: flex;
    justify-content: space-between;
    align-items: center;
    margin-bottom: 10px;

    .card-code {
      font-family: 'Courier New', monospace;
      font-weight: 600;
      color: #1e293b;
    }
  }

  .card-meta {
    display: grid;
    grid-template-columns: 1fr 1fr;
    gap: 6px 12px;
    font-size: 12px;

    .meta-row {
      display: flex;
      gap: 6px;

      .meta-label {
        color: #94a3b8;
      }

      .warn {
        font-weight: 600;
        color: #f59e0b;
      }

      .danger {
        font-weight: 600;
        color: #ef4444;
      }
    }
  }
}

/* Header 卡 */
.header-card .header-actions {
  display: flex;
  gap: 8px;
}

/* KPI 条 */
.kpi-strip {
  display: flex;
  gap: 10px;
  margin-top: 12px;
  flex-wrap: wrap;
}

.kpi-pill {
  display: inline-flex;
  padding: 6px 12px;
  font-size: 12px;
  background: #f8fafc;
  border-radius: 16px;
  align-items: center;
  gap: 6px;

  &.warn {
    background: #fef3c7;
  }

  .pill-label {
    color: #64748b;
  }

  .pill-val {
    font-weight: 600;
    color: #1e293b;

    &.ok {
      color: #059669;
    }

    &.bad {
      color: #ef4444;
    }

    &.danger {
      color: #ef4444;
    }

    &.purple {
      color: #7c3aed;
    }

    &.green {
      color: #059669;
    }
  }
}

/* 本次候选范围 */
.scope-card {
  .scope-section {
    margin-top: 14px;
  }

  .scope-sub-title {
    margin-bottom: 6px;
    font-size: 13px;
    font-weight: 600;
    color: #475569;
  }
}

/* 失败原因（BL5：FAILED 候选版本进列表，原因随行可读） */
.card-reason {
  margin-top: 10px;
  font-size: 12px;

  .reason-label {
    margin-right: 6px;
    color: #94a3b8;
  }

  .reason-text {
    display: block;
    max-width: 100%;
    overflow: hidden;
    color: #ef4444;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
}

/* 失败候选详情卡 */
.failure-reason {
  margin-top: 6px;
  font-size: 13px;
  line-height: 1.7;
  color: #475569;
  word-break: break-all;
}

.failure-desc {
  margin-top: 12px;
}

/* 影响摘要 */
.summary-row {
  display: grid;
  grid-template-columns: repeat(4, 1fr);
  gap: 12px;
}

.sum-pill {
  display: flex;
  justify-content: space-between;
  align-items: center;
  padding: 10px 16px;
  background: #f8fafc;
  border-radius: 6px;

  &.hot {
    background: #fef3c7;

    .sum-val {
      color: #b45309;
    }
  }

  .sum-label {
    font-size: 12px;
    color: #64748b;
  }

  .sum-val {
    font-size: 18px;
    font-weight: 600;
    color: #1e293b;
  }
}

.content-row {
  display: grid;
  grid-template-columns: 1fr 1fr;
  gap: 16px;
}

/* Diff 颜色 */
.ok {
  font-weight: 600;
  color: #059669;
}

.danger {
  font-weight: 600;
  color: #ef4444;
}

.ack-time {
  margin-top: 8px;
  font-size: 12px;
  color: #64748b;
}

/* Dialog */
.d-val {
  font-family: 'Courier New', monospace;
  color: #1e293b;
}

.d-alert {
  margin-bottom: -10px;
}
</style>
