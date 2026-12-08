<!--
  APS V1 4号位 — 明确产品转换（EXACT）规则维护
  依据：frontNew/docs/APS_V1_Setup换型规则与有限产能优化_冻结文档修改指导_v1.2_20260916.md
   - §五 第一优先：部门+阶段+当前工序+设备+前产品+后产品 → 该 SetupMinutes
   - §19.2 4号位「明确产品转换维护」：共同合法设备来自 OperationResourceEligibility

  职责：EXACT 规则 CRUD（7 元组：部门/阶段/工序/设备/前产品/后产品 + RuleSetVersionId）
  命中语义（§五）：明确产品转换 > 默认换型 > 0 分钟兜底 —— EXACT 是"指定前后产品"的精确换型
  核心流程：新增时选定工序 + 前/后产品 → 调共同合法设备推荐端点 → 设备下拉只展示交集
  入口联动：从「缺失规则查询」跳转带入 query 预填 6 字段，自动打开新增 Dialog

  页面内已落实的校验：
   - 仅 DRAFT 状态的规则集版本可编辑（其余状态 → 新增/编辑/删除按钮 disabled + Tooltip 说明原因）
   - 前产品 != 后产品（Dialog 内拦截）
   - 换型分钟 > 0（Dialog 内拦截）
   - 共同合法设备之外不允许保存（Dialog 内拦截）
   - 同 7 元组重复 → 后端 422 原文透传

  权限：aps.setup.view（查看）+ aps.setup.edit（CRUD）

  2026-12-03：全站「大工艺」术语统一改「阶段」（依据 用户 2026-12-03 指令）⇒ 本页 UI 文案同步
  （阶段筛选下拉、表头列名、Dialog 内表单项标签与校验提示）；
  ⚠️ **只改中文显示词**：字段（`stageCode` / `stageName`）、接口契约、字典键一律不动。
-->

<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import { useRoute } from 'vue-router'
import { storeToRefs } from 'pinia'
import {
  ElAlert,
  ElButton,
  ElCard,
  ElCol,
  ElEmpty,
  ElMessage,
  ElMessageBox,
  ElOption,
  ElRow,
  ElSelect,
  ElSwitch,
  ElTable,
  ElTableColumn,
  ElTag,
  ElTooltip
} from 'element-plus'
import { useSetupExactStore } from '@/store/modules/aps/setupExact'
import {
  SETUP_RULE_STATUS_META,
  SETUP_VERSION_STATUS_META,
  type SetupDialogPrefill,
  type SetupRuleDto
} from '@/api/aps-v1'
import { formatLocalDateTimeSec } from '@/utils/datetime'
import SetupExactDialog from './components/SetupExactDialog.vue'
import { useSetupMasterData } from './composables/useSetupMasterData'
import { formatRuleSetVersionLabel } from './composables/ruleSetVersionLabels'

defineOptions({ name: 'ApsSetupExact' })

const route = useRoute()
const exactStore = useSetupExactStore()
const masterData = useSetupMasterData()

const {
  rules,
  selectedRuleSetVersionId,
  ruleSetVersions,
  listLoading,
  versionsLoading,
  actionRunning,
  error,
  currentRuleSetVersion,
  canEdit,
  canWrite,
  ruleCount
} = storeToRefs(exactStore)

// ===== 过滤 =====
// 10-15 4号位：部门/阶段选项不再取「全量主数据」，改取「当前版本规则里真实出现过」的
// 部门/阶段。原来下拉列的是 lookups 的全部部门，用户选一个当前版本根本没有规则的部门 →
// 列表必然 0 条且无从预判（与策略包版本页 698 条里 695 条是空选项同款问题）。
// 过滤本身仍在客户端做（数据是后端真返回的整表，规则量级 < 1000），不是假数据。
const filterDepartment = ref<string>('')
const filterStage = ref<string>('')

const departmentOptions = computed(() => {
  const used = new Set(rules.value.map((r) => r.departmentCode).filter(Boolean))
  return masterData.departments.value.filter((d) => used.has(d.value))
})

/** 阶段选项随部门级联收窄：选了部门就只列该部门下真实出现过阶段 */
const stageOptions = computed(() => {
  const dept = filterDepartment.value
  const used = new Set(
    rules.value
      .filter((r) => !dept || r.departmentCode === dept)
      .map((r) => r.stageCode)
      .filter(Boolean)
  )
  return masterData.stages.value.filter((s) => used.has(s.value))
})

const filteredRules = computed<SetupRuleDto[]>(() => {
  return rules.value.filter((r) => {
    if (filterDepartment.value && r.departmentCode !== filterDepartment.value) return false
    if (filterStage.value && r.stageCode !== filterStage.value) return false
    return true
  })
})

/** 换部门后，若原阶段已不在收窄后的选项里则清空，避免留下一个必然 0 条的组合 */
watch(filterDepartment, () => {
  if (filterStage.value && !stageOptions.value.some((s) => s.value === filterStage.value)) {
    filterStage.value = ''
  }
})

/** 换规则集版本后原筛选值可能在新版本里不存在 → 两者都清空 */
watch(selectedRuleSetVersionId, () => {
  filterDepartment.value = ''
  filterStage.value = ''
})

// ===== Dialog 状态 =====
const dialogVisible = ref(false)
const dialogMode = ref<'create' | 'edit'>('create')
const editingRule = ref<SetupRuleDto | null>(null)
const dialogPrefill = ref<SetupDialogPrefill | null>(null)

// ===== 加载 =====
/**
 * 从规则集页 / 缺失规则查询跳转时带来的目标版本。
 * 返回值：number = 指定版本；'invalid' = 带了参数但不是合法 Id；null = 未指定。
 */
function readVersionIdQuery(): number | 'invalid' | null {
  const raw = route.query.ruleSetVersionId
  const text = Array.isArray(raw) ? raw[0] : raw
  if (text == null || text === '') return null
  const id = Number(text)
  return Number.isInteger(id) && id > 0 ? id : 'invalid'
}

async function loadAll() {
  await exactStore.loadRuleSetVersions()
  const wanted = readVersionIdQuery()
  if (wanted === 'invalid') {
    exactStore.selectRuleSetVersion(null)
    ElMessage.warning('地址里的规则集版本参数无效，请重新选择版本')
    return
  }
  if (wanted !== null) {
    // 0号位 2026-10-26 任务书 SET-UI-01：指定了版本就必须是那一版，
    // 找不到时报错空选，绝不回落到「第一个 DRAFT」。
    const hit = ruleSetVersions.value.find((v) => v.id === wanted)
    if (!hit) {
      exactStore.selectRuleSetVersion(null)
      ElMessage.warning('指定的规则集版本不存在或已删除，请重新选择版本')
      return
    }
    exactStore.selectRuleSetVersion(hit.id)
    await exactStore.loadRules(hit.id)
    return
  }
  // 未指定：默认选中第一个 DRAFT 版本（无 DRAFT 时选第一个）
  const draft =
    ruleSetVersions.value.find((v) => v.status === 'DRAFT') ?? ruleSetVersions.value[0] ?? null
  if (draft) {
    exactStore.selectRuleSetVersion(draft.id)
    await exactStore.loadRules(draft.id)
  }
}

onMounted(async () => {
  void masterData.loadAll()
  await loadAll()
  // 「缺失规则查询」跳转预填（6 字段）
  const q = route.query
  if (q.fromMaterialCode && q.toMaterialCode && canWrite.value && canEdit.value) {
    dialogPrefill.value = {
      departmentCode: String(q.departmentCode ?? ''),
      stageCode: String(q.stageCode ?? ''),
      operationCode: String(q.operationCode ?? ''),
      resourceCode: String(q.resourceCode ?? ''),
      fromMaterialCode: String(q.fromMaterialCode),
      toMaterialCode: String(q.toMaterialCode)
    }
    openCreateDialog()
  }
})

async function handleVersionChange(versionId: number | null) {
  exactStore.selectRuleSetVersion(versionId)
  if (versionId !== null) {
    await exactStore.loadRules(versionId)
  }
}

// ===== CRUD 操作（仅 DRAFT 可编辑，按钮 disabled + store 双保险） =====
function openCreateDialog() {
  if (!canWrite.value) {
    ElMessage.warning('当前操作者无编辑权限，请联系系统管理员授予')
    return
  }
  if (!canEdit.value) {
    ElMessage.warning('只能编辑草稿（DRAFT）状态的版本')
    return
  }
  dialogMode.value = 'create'
  editingRule.value = null
  dialogVisible.value = true
}

function openEditDialog(rule: SetupRuleDto) {
  if (!canWrite.value || !canEdit.value) return
  dialogMode.value = 'edit'
  editingRule.value = rule
  dialogPrefill.value = null
  dialogVisible.value = true
}

async function handleDelete(rule: SetupRuleDto) {
  if (!canWrite.value || !canEdit.value) return
  let confirmed = false
  try {
    await ElMessageBox.confirm(
      `即将删除明确产品转换规则：${rule.departmentCode} / ${rule.stageCode} / ${rule.operationCode} / ${rule.resourceCode} / ${rule.fromMaterialCode} → ${rule.toMaterialCode}（${rule.setupMinutes} 分钟）。删除后需在「规则集维护」页重新发布整版才生效。是否继续？`,
      '删除确认',
      {
        type: 'warning',
        confirmButtonText: '确认删除',
        cancelButtonText: '取消',
        confirmButtonClass: 'el-button--danger'
      }
    )
    confirmed = true
  } catch {
    confirmed = false
  }
  if (!confirmed) return

  const ok = await exactStore.deleteRule(rule.id)
  if (ok) {
    ElMessage.success('明确产品转换规则删除成功')
  } else if (exactStore.error) {
    ElMessage.error(exactStore.error)
  }
}

function handleSaved() {
  dialogPrefill.value = null
}

// ===== 格式化 =====
function getStatusTag(status: string) {
  // 版本选择器传治理六态、规则行传派生三态；两表 DRAFT 同义，其余键不重叠，合并回退安全
  const meta =
    SETUP_RULE_STATUS_META[status as keyof typeof SETUP_RULE_STATUS_META] ??
    SETUP_VERSION_STATUS_META[status as keyof typeof SETUP_VERSION_STATUS_META]
  return meta ?? { label: status, tag: 'info' as const }
}

/** 编辑按钮不可用原因（Tooltip 文案） */
const editDisabledReason = computed<string>(() => {
  if (!canWrite.value) return '当前操作者无编辑权限，请联系系统管理员授予'
  if (!canEdit.value) return '只能编辑草稿（DRAFT）状态的版本'
  return ''
})

/** 切换规则启停（工作簿 #67）：store 用该行完整回传，成功后自动重载列表 */
async function onToggleActive(rule: SetupRuleDto, active: boolean): Promise<void> {
  if (!canWrite.value || !canEdit.value) return
  const ok = await exactStore.setRuleActive(rule, active)
  if (ok) ElMessage.success(active ? '规则已启用' : '规则已停用')
  else if (exactStore.error) ElMessage.error(exactStore.error)
}
</script>

<template>
  <div class="setup-exact-page">
    <!-- 页面头部 -->
    <div class="page-header">
      <div class="header-left">
        <h2>
          明确产品转换
          <ElTooltip placement="top" :width="340">
            <template #content>
              <div class="setup-hint">
                <div>① 填了「前产品 → 后产品」的规则最准，排产时优先用它；</div>
                <div>② 这一对没填，就用「默认换型规则」里同一个工序 + 设备的时间；</div>
                <div>③ 两样都没填就按 0 分钟算——等于告诉系统「不用换」，交期风险由车间自己担。</div>
              </div>
            </template>
            <Icon icon="vi-ep:question-filled" class="hint-icon" />
          </ElTooltip>
        </h2>
        <p class="subtitle">填「什么产品换成什么产品、要多久」，排产时按这张表算设备换型时间</p>
      </div>
    </div>

    <!-- 错误提示 -->
    <ElAlert
      v-if="error"
      type="error"
      :title="error"
      :closable="false"
      show-icon
      class="error-alert"
    />

    <!-- 版本选择 + 过滤 -->
    <ElCard class="selector-card" shadow="never">
      <ElRow :gutter="16" align="middle">
        <ElCol :span="8">
          <div class="selector-label">规则集版本（仅草稿可编辑）</div>
          <ElSelect
            :model-value="selectedRuleSetVersionId ?? undefined"
            placeholder="选择规则集版本"
            :loading="versionsLoading"
            style="width: 100%"
            @change="handleVersionChange"
          >
            <ElOption
              v-for="v in ruleSetVersions"
              :key="v.id"
              :label="`${formatRuleSetVersionLabel(v)}（${getStatusTag(v.status).label}）`"
              :value="v.id"
            >
              <span>{{ formatRuleSetVersionLabel(v) }}</span>
              <ElTag :type="getStatusTag(v.status).tag" size="small" style="margin-left: 8px">
                {{ getStatusTag(v.status).label }}
              </ElTag>
            </ElOption>
          </ElSelect>
        </ElCol>
        <ElCol :span="5">
          <div class="selector-label">部门筛选</div>
          <ElSelect
            v-model="filterDepartment"
            placeholder="全部"
            no-data-text="当前版本没有配规则的部门"
            clearable
            filterable
            :loading="masterData.loading.value"
            style="width: 100%"
          >
            <ElOption
              v-for="opt in departmentOptions"
              :key="opt.value"
              :label="opt.label"
              :value="opt.value"
            />
          </ElSelect>
        </ElCol>
        <ElCol :span="5">
          <div class="selector-label">阶段筛选</div>
          <ElSelect
            v-model="filterStage"
            placeholder="全部"
            no-data-text="该部门下没有配规则的阶段"
            clearable
            style="width: 100%"
          >
            <ElOption
              v-for="opt in stageOptions"
              :key="opt.value"
              :label="opt.label"
              :value="opt.value"
            />
          </ElSelect>
        </ElCol>
        <ElCol :span="6">
          <div class="selector-label">&nbsp;</div>
          <ElTooltip :content="editDisabledReason" :disabled="!editDisabledReason" placement="top">
            <span>
              <ElButton type="primary" :disabled="!!editDisabledReason" @click="openCreateDialog">
                <Icon icon="vi-ep:plus" class="mr-4" />
                新增明确产品转换规则
              </ElButton>
            </span>
          </ElTooltip>
        </ElCol>
      </ElRow>
      <div v-if="currentRuleSetVersion && !canEdit" class="version-hint">
        当前版本 {{ currentRuleSetVersion.versionCode }} 状态为
        {{ getStatusTag(currentRuleSetVersion.status).label }}，不可编辑（仅草稿可编辑）
      </div>
    </ElCard>

    <!-- 规则表格 -->
    <ElCard class="table-card" shadow="never">
      <template #header>
        <div class="card-header">
          <span>
            明确产品转换规则列表
            <ElTag size="small" style="margin-left: 8px">{{ ruleCount }} 条</ElTag>
            <ElTag
              v-if="filteredRules.length !== ruleCount"
              size="small"
              type="info"
              style="margin-left: 4px"
            >
              过滤后 {{ filteredRules.length }} 条
            </ElTag>
          </span>
        </div>
      </template>

      <ElTable
        v-loading="listLoading || actionRunning"
        :data="filteredRules"
        border
        stripe
        empty-text="该版本下暂无明确产品转换规则（可在「缺失规则查询」中筛选后补录）"
      >
        <ElTableColumn type="index" label="#" width="50" />
        <ElTableColumn prop="departmentCode" label="部门" width="100" />
        <ElTableColumn prop="stageCode" label="阶段" width="100" />
        <ElTableColumn prop="operationCode" label="当前工序" width="100" />
        <ElTableColumn prop="resourceCode" label="设备" width="100" />
        <ElTableColumn prop="fromMaterialCode" label="前产品" width="120" />
        <ElTableColumn prop="toMaterialCode" label="后产品" width="120" />
        <ElTableColumn prop="setupMinutes" label="换型分钟" width="100" align="right">
          <template #default="{ row }">
            <ElTag
              :type="
                row.setupMinutes > 60 ? 'danger' : row.setupMinutes > 30 ? 'warning' : 'success'
              "
              size="small"
            >
              {{ row.setupMinutes }} 分钟
            </ElTag>
          </template>
        </ElTableColumn>
        <ElTableColumn prop="status" label="状态" width="90">
          <template #default="{ row }">
            <ElTag :type="getStatusTag(row.status).tag" size="small">
              {{ getStatusTag(row.status).label }}
            </ElTag>
          </template>
        </ElTableColumn>
        <ElTableColumn label="启用" width="80" align="center">
          <template #default="{ row }">
            <ElSwitch
              :model-value="row.isActive !== false"
              size="small"
              :disabled="!!editDisabledReason"
              @change="(v) => onToggleActive(row, v === true)"
            />
          </template>
        </ElTableColumn>
        <!-- 09-20 交付回执偏差 #1：remark 字段撤除（备注列移除） -->
        <ElTableColumn prop="updatedAt" label="更新时间" width="170">
          <template #default="{ row }">
            {{ formatLocalDateTimeSec(row.updatedAt ?? row.createdAt) }}
          </template>
        </ElTableColumn>
        <ElTableColumn label="操作" width="140" fixed="right">
          <template #default="{ row }">
            <ElTooltip
              :content="editDisabledReason"
              :disabled="!editDisabledReason"
              placement="top"
            >
              <span>
                <ElButton
                  type="primary"
                  size="small"
                  link
                  :disabled="!!editDisabledReason"
                  @click="openEditDialog(row)"
                >
                  编辑
                </ElButton>
                <ElButton
                  type="danger"
                  size="small"
                  link
                  :disabled="!!editDisabledReason"
                  @click="handleDelete(row)"
                >
                  删除
                </ElButton>
              </span>
            </ElTooltip>
          </template>
        </ElTableColumn>
      </ElTable>

      <ElEmpty
        v-if="!listLoading && selectedRuleSetVersionId === null"
        description="请先选择规则集版本"
      />
    </ElCard>

    <!-- 创建/编辑 Dialog -->
    <SetupExactDialog
      v-model="dialogVisible"
      :mode="dialogMode"
      :rule="editingRule"
      :prefill="dialogPrefill"
      @saved="handleSaved"
    />
  </div>
</template>

<style scoped>
.setup-exact-page {
  padding: 16px;
}

.page-header {
  display: flex;
  justify-content: space-between;
  align-items: flex-start;
  margin-bottom: 16px;
}

.header-left h2 {
  margin: 0 0 4px 0;
  font-size: 20px;
  font-weight: 600;
  color: var(--el-text-color-primary);
}

.hint-icon {
  margin-left: 4px;
  font-size: 15px;
  vertical-align: 2px;
  cursor: help;
  color: var(--el-text-color-secondary);
}

.setup-hint {
  line-height: 1.7;
}

.header-left .subtitle {
  margin: 0;
  font-size: 13px;
  color: var(--el-text-color-secondary);
}

.error-alert {
  margin-bottom: 16px;
}

.selector-card {
  margin-bottom: 16px;
}

.selector-label {
  font-size: 13px;
  color: var(--el-text-color-secondary);
  margin-bottom: 8px;
}

.version-hint {
  margin-top: 12px;
  font-size: 12px;
  color: var(--el-color-warning);
}

.table-card {
  margin-bottom: 16px;
}

.card-header {
  display: flex;
  justify-content: space-between;
  align-items: center;
}

.mr-4 {
  margin-right: 4px;
}
</style>
