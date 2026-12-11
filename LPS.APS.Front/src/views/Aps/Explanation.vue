<script setup lang="ts">
/**
 * APS V1 4号位 — 异常与原因解释（页面 P08）
 *
 * 2026-12-09：**按 P02「订单 / 需求计划」页的样式风格改版**（用户 12-09 四条要求）
 *   ① 页面样式风格与 P02 一致：顶部工具条 + `ElCard` 过滤栏 + `ElCard` 清单卡；
 *   ② **生产域 / 计划版本**从查询条件栏**挪到页面顶部那块**（与 P02 同款位置），
 *      显示信息也与 P02 一致（版本号 + 状态标签 + 「域名 · 时间窗」，
 *      顶部摘要行给「域名 ｜ 版本 #id ｜ 时间窗 …」）；
 *   ③ **筛选区的工厂下拉没有数据**：根因＝候选取的是 `order-query/facets` 的 `factoryCodes`，
 *      该端点在大版本上 SQL 命令超时（HTTP 500）⇒ 被 catch 吞掉 ⇒ 下拉恒空
 *      ⇒ 改走**主数据工厂字典**（与 P02 同款），授权范围收窄在本页做；
 *   ④ 「本版本排出来的完成时间晚于客户交期的订单 / 本类可筛选：… / 本类不支持：」
 *      这类**能力说明文案整块撤除**（收窄不适用、关键词冲突两条警示保留，跟着收窄条走）。
 *
 * 2026-12-09（同日第二轮）：**按 5号位《复4号位抄3号位2号位·P08 三议题》落码**
 *   （后端 r14842～r14845；依据该函 §一 Q1 ＋ §三 Q3 逐格裁决表）：
 *   - **Q3｜逐格说明**：本轮（第三轮）**整块撤除**，改成按能力**隐藏条件**（见下条）。
 *   - **Q1｜第 3 类（逐笔晚到）**：类别下拉的「（后端暂无结果）」标注改读**探针读数**
 *     ⇒ 数据到岗那一类自动出现、标注自动消失；现批 LATE=0 ⇒ 仍不出现（**事实不是缺码**）。
 *
 * 2026-12-09（同日第三轮，**用户要求**）：**筛选区按类别能力隐藏**
 *   - 各类别**不支持**的筛选条件（工厂 / 关键词 / 日期范围 / 排序）**整块隐藏**：
 *     不留灰控件、不留逐格说明文字 ⇒ 支持什么就显示什么，排版也随之收窄。
 *   - 只支持**一条**关键词路的类别（② 制造净量、⑥ 跨厂未闭合）**不渲染选路下拉**，
 *     只留输入框；条件区的标题跟着本类走（不再一律写「订单 / PI / 物料」）。
 *   - ⚠️ 与 5号位 12-09 §三 Q3「没做的格如实写一句」的措辞不同：本轮按用户要求改为
 *     **隐藏**（隐藏同样不谎报能力：页面上看不到、用不了该条件）。
 *
 * ⚠️ 2026-12-09 同日：**版本下拉仍按生产域分组**（收口稿 §2.2.2「多 Domain 逐域绑定」，
 *   E16 / RUN23 两条判据锁着）⇒ 与 P02 的差别只在「分组显示」，选项内容与顶部摘要与 P02 同款。
 *
 * 2026-12-08：**整页重写**（依据《APS_V1_P01-P13_全页面业务设计统一收口核对稿_v0.2_20261114_四项审核修订版.md》
 *   §4 P08 241～252 行 ＋《APS_V1_P08异常与原因解释页_开发落地依据_逐块字段清单_依据收口核对稿v0.2_20261208.md》）。
 *
 *   - 页面结构收敛为**一页四块**：① 事实口径条 → ② 查询条件栏 → ③ 一张异常清单 → ④ 行内展开详情；
 *   - **撤除**原页面的分类卡 / 严重度 KPI / 排程域体检表 / 业务事实问题表 / 排产决策原因表
 *     （收口稿 §4 P08 未要求；且「业务事实问题」是**跨版本**账，与 P08 的**计划版本口径**不同源）；
 *   - 七类异常**逐类独立分页 ＋ 服务端筛选**，每类一个权威端点（见 store 的 P08_CATEGORIES）；
 *   - 两类**后端查不到正式结果**者（供给晚到逐笔明细、真实规划采购占位）**不展示**、
 *     在类别里标「后端暂无结果」（已出函 5号位，见
 *     docs/4号位致5号位_函_P08异常与原因解释页重写_供给晚到逐笔明细与规划采购占位落盘两处无查询结果_附其余五类端点服务端筛选计数缺口_请回执_v1.0_20261208.md）。
 *
 *   纪律（稿 246/247/252 行）：
 *   - 只有数据确有可查询结果才展示；**不推算缺口、不推算延误原因、不造数据**；
 *   - 没有正式原因 ⇒ 显示「原因未提供」；`NOT_COMMITTED` 这类未闭合结果是**结果不是根因**；
 *   - 类别可交叠但**不相加**；不同生产域的数量**禁止混算**；
 *   - 筛选/排序**一律服务端**；端点不提供总数时显示「未提供」，不拿已加载条数冒充全部。
 *
 *   写接口：本页只读，0 个写调用。
 */
import { computed, onMounted, ref, watch } from 'vue'
import { storeToRefs } from 'pinia'
import { useRoute, useRouter } from 'vue-router'
import {
  ElAlert,
  ElButton,
  ElCard,
  ElDatePicker,
  ElDescriptions,
  ElDescriptionsItem,
  ElEmpty,
  ElInput,
  ElOption,
  ElOptionGroup,
  ElPagination,
  ElSelect,
  ElTable,
  ElTableColumn,
  ElTag
} from 'element-plus'
import {
  P08_CATEGORY_MAP,
  P08_KEYWORD_LABELS,
  useExplanationStore,
  type P08CategoryKey,
  type P08KeywordKind,
  type P08Nav,
  type P08Row
} from '@/store/modules/aps/explanation'
import { useScheduleStore } from '@/store/modules/aps/schedule'
import { useDomainStore } from '@/store/modules/aps/domain'
import { useApsAuthStore } from '@/store/modules/aps/auth'
import { formatLocalDateTime, formatUtcMonthDay } from '@/utils/datetime'
import { PLAN_VERSION_STATUS_LABELS, planVersionStatusTag } from '@/api/aps-v1/types'
import type { PlanVersionSummaryDto } from '@/api/aps-v1/types/schedule'

const router = useRouter()
const route = useRoute()

const explanationStore = useExplanationStore()
const scheduleStore = useScheduleStore()
const domainStore = useDomainStore()
const apsAuth = useApsAuthStore()

const {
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
  rows,
  total,
  loading,
  error,
  factories,
  factoriesLoading,
  factoriesError,
  currentMeta,
  categoryMetas,
  effectiveKeywordKind
} = storeToRefs(explanationStore)

const { allVersions, allVersionsLoading } = storeToRefs(scheduleStore)

/** 域键 → 中文域名（后端主数据；取不到就回退原键，不猜） */
const domainLabelOf = (key?: string | null): string => domainStore.label(key as never)

/**
 * 能否跳「运行与下发」(P10)。
 *
 * 稿 §4 P08「导航」：*Run 失败到 P10（仅有管理员权限时）* ⇒ 非管理员不给这个入口。
 * 判定码与 P10 路由 meta 对齐 ⇒ 按权限码 `aps.admin.run`（0号位 2026-11-21 G-01 裁决）。
 */
const canGoRun = computed(() => apsAuth.has('aps.admin.run'))

/* ============================================================
 * ① 顶部：生产域 / 计划版本（与 P02 订单页同款）
 * ============================================================ */

/** 当前选中的计划版本（口径条与顶部摘要的唯一真相源） */
const selectedVersion = computed<PlanVersionSummaryDto | null>(
  () => allVersions.value.find((v) => v.id === planVersionId.value) ?? null
)

/**
 * 顶部版本摘要（**与 P02 订单页同款**：域名 ｜ 版本 #id ｜ 时间窗 …）
 *
 * ⚠️ 2026-12-09：生产域 / 计划版本从查询条件栏挪到顶部这块 ⇒ 显示信息也按订单页那一套来，
 *   别让用户对着一串裸 id 猜当前是哪一版。
 */
const currentVersionLabel = computed(() => {
  const v = selectedVersion.value
  if (!v) return ''
  const s =
    v.planHorizonStart && v.planHorizonEnd
      ? ` ｜ 时间窗 ${formatUtcMonthDay(v.planHorizonStart)} ~ ${formatUtcMonthDay(v.planHorizonEnd)}`
      : ''
  return `${domainLabelOf(v.domainKey)} ｜ 版本 #${v.id}${s}`
})

/**
 * 工厂候选按**业务范围**收窄（与 P02 订单页同款）。
 *
 * 后端 `OrderQueryController` 对入参做范围校验：`factoryCode` 不在授权范围内
 * ⇒ 直接 403「Factory 范围越界」⇒ 下拉若把范围外的工厂摆出来，用户点一下就撞 403。
 */
const visibleFactories = computed(() => {
  const allowed = apsAuth.isGlobalScope ? [] : (apsAuth.dataScope.factoryCodes ?? [])
  const all = factories.value
  if (allowed.length === 0) return all
  return all.filter((f) => allowed.includes(f.value))
})

/* ============================================================
 * ② 事实口径条（顶部，非筛选项）
 * ============================================================ */

/** 口径范围文案：订单级收窄 / 整版口径 */
const scopeText = computed(() => {
  if (orderScopeId.value == null) return '整版口径（该计划版本全部）'
  const no = orderScopeOrderNo.value
  return no ? `订单级收窄（${no}）` : `订单级收窄（订单 Id ${orderScopeId.value}）`
})

/**
 * 口径条四项：缺什么就写「未提供」，不显 0、不显空
 *
 * ⚠️ 2026-12-09：**生产域 / 计划版本**已挪到页面顶部那块（与 P02 订单页一致）⇒ 这里不再重复列。
 */
const factBar = computed(() => {
  const v = selectedVersion.value
  return [
    {
      label: '排产批次',
      value: v?.sourceScheduleRunId != null ? `批次 #${v.sourceScheduleRunId}` : '未提供'
    },
    {
      label: '数据截止时刻',
      value: v?.dataCutoffTime ? formatLocalDateTime(v.dataCutoffTime) : '未提供'
    },
    {
      label: '授权范围',
      value: factoriesLoading.value
        ? '读取中'
        : visibleFactories.value.length
          ? `可见工厂 ${visibleFactories.value.length} 个`
          : '未提供'
    },
    {
      // ⚠️ 口径范围：**订单级收窄**（P02/P03 带 `?orderId=` 进来）vs **整版口径**（该版全部）。
      //   收窄是服务端筛选（稿 245 行）；不写清楚就会被读成「这就是这一版的全部异常」。
      label: '口径范围',
      value: scopeText.value
    }
  ]
})

/**
 * 本类能不能按订单收窄。
 *
 * - 端点支持 ⇒ 服务端收窄（订单类按订单号、制造净量与正式排程解释按 `orderId`）；
 * - 端点没有任何订单参数（PI 位置、跨厂未闭合）⇒ **不收窄**，页面必须写明（不静默给整版结果）。
 */
const scopeNotApplicable = computed(
  () => orderScopeId.value != null && !currentMeta.value.supportsOrderScope
)

/**
 * 收窄与「订单号」关键词撞车（服务端只有一个 `orderNo` 参数）⇒ 收窄优先，
 * 关键词那条**不生效**——页面要写出来，不静默忽略用户输入。
 */
const scopeKeywordConflict = computed(
  () =>
    orderScopeId.value != null &&
    currentMeta.value.supportsOrderScope &&
    effectiveKeywordKind.value === 'orderNo' &&
    !!keyword.value.trim()
)

/* ============================================================
 * ② 查询条件栏（5 组条件；筛选/排序一律服务端）
 * ============================================================ */

/**
 * 关键词条件区的标题（按本类支持的关键词路数给短名）
 *
 * ⚠️ 2026-12-09（用户要求）：不支持的条件整块隐藏 ⇒ 标签也跟着本类走，
 *   不再一律写「订单 / PI / 物料」（② 制造净量那一类并不支持 PI）。
 */
const keywordFilterLabel = computed<string>(() => {
  const kinds = currentMeta.value.keywordKinds
  if (kinds.length === 1) return P08_KEYWORD_LABELS[kinds[0] as P08KeywordKind]
  return currentMeta.value.keywordLabel ?? '关键词'
})

/** 版本下拉按**生产域**分组（稿 §2.2.2：多域要分区显示，不拼一个全局版本） */
const versionGroups = computed(() => {
  const map = new Map<string, { label: string; items: PlanVersionSummaryDto[] }>()
  for (const v of allVersions.value) {
    const key = v.domainKey ?? ''
    let g = map.get(key)
    if (!g) {
      g = { label: domainLabelOf(v.domainKey), items: [] }
      map.set(key, g)
    }
    g.items.push(v)
  }
  return [...map.values()]
})

/** 关键词输入框（本地态；点「查询」或回车才落库） */
const keywordInput = ref<string>('')
/** 日期区间（本地态；`YYYY-MM-DD`）—— 与项目其它页一致用 `undefined` 表示「不限」 */
const dateRange = ref<[string, string] | undefined>(undefined)
/** 排序（本地态；`${sortBy}|${sortDir}`） */
const sortKey = ref<string>('')

function sortByOf(key: string): string {
  return key ? (key.split('|')[0] ?? '') : ''
}
function sortDirOf(key: string): 'asc' | 'desc' {
  return (key.split('|')[1] as 'asc' | 'desc' | undefined) ?? 'asc'
}

/**
 * 已选条件（**每条生效条件一个可单独删除的标签**，与 P02 订单页同款）
 *
 * ⚠️ 2026-12-09：原先这里挂的是「本类可筛选 / 本类不支持」能力说明 ⇒ 用户要求撤除
 *   （那是端点能力的自我解释，不该占用户的视觉位）。
 *   现在这行只摆**用户自己选了什么** —— 筛错了能一眼看得出、能一键撤。
 */
const activeChips = computed(() => {
  const chips: Array<{ key: string; label: string; clear: () => void }> = []
  if (factoryCode.value) {
    chips.push({
      key: 'factory',
      label: `工厂 ${factoryCode.value}`,
      clear: () => {
        factoryCode.value = ''
        onSearch()
      }
    })
  }
  if (keyword.value.trim()) {
    chips.push({
      key: 'keyword',
      label: `${P08_KEYWORD_LABELS[effectiveKeywordKind.value]} ${keyword.value.trim()}`,
      clear: () => {
        keywordInput.value = ''
        keyword.value = ''
        onSearch()
      }
    })
  }
  if (dateFrom.value || dateTo.value) {
    chips.push({
      key: 'date',
      label: `${currentMeta.value.dateScopeLabel ?? '日期范围'} ${dateFrom.value || '不限'} ~ ${
        dateTo.value || '不限'
      }`,
      clear: () => {
        dateRange.value = undefined
        dateFrom.value = ''
        dateTo.value = ''
        onSearch()
      }
    })
  }
  if (sortBy.value) {
    chips.push({
      key: 'sort',
      label: `排序 ${sortBy.value} ${sortDir.value === 'desc' ? '降序' : '升序'}`,
      clear: () => {
        sortKey.value = ''
        sortBy.value = ''
        sortDir.value = 'asc'
        onSearch()
      }
    })
  }
  return chips
})

/** 选版本 */
function onVersionChange(id: number): void {
  scheduleStore.setCurrentVersion(id)
  explanationStore.setPlanVersion(id)
}

/** 切异常类别：条件清空（各端点能力不同，带着旧条件过去只会查空） */
function onCategoryChange(key: P08CategoryKey): void {
  keywordInput.value = ''
  dateRange.value = undefined
  sortKey.value = ''
  keyword.value = ''
  dateFrom.value = ''
  dateTo.value = ''
  sortBy.value = ''
  sortDir.value = 'asc'
  factoryCode.value = ''
  // 关键词路由跟着新类别走（各端点支持的关键词路数不同）
  keywordKind.value = P08_CATEGORY_MAP[key].keywordKinds[0] ?? 'orderNo'
  explanationStore.setCategory(key)
}

/** 点「查询」：条件一次性落到服务端 */
function onSearch(): void {
  explanationStore.applyFilters({
    factoryCode: factoryCode.value,
    keyword: keywordInput.value,
    keywordKind: effectiveKeywordKind.value,
    dateFrom: dateRange.value?.[0] ?? '',
    dateTo: dateRange.value?.[1] ?? '',
    sortBy: sortByOf(sortKey.value),
    sortDir: sortDirOf(sortKey.value)
  })
}

/** 点「重置」：清空条件（不动版本与类别） */
function onReset(): void {
  keywordInput.value = ''
  dateRange.value = undefined
  sortKey.value = ''
  explanationStore.resetFilters()
}

/* ============================================================
 * ③ 异常清单 ＋ ④ 行内展开详情
 * ============================================================ */

/** 展开行：制造净量那本账的行只有订单 Id ⇒ 展开时按需补一次订单号 */
function onExpandChange(row: P08Row, _expandedRows: P08Row[], expanded: boolean): void {
  if (!expanded) return
  if (row.orderId == null) return
  void explanationStore.ensureRootOrder(row.orderId)
}

/** 行内跳转（订单回 P02/P03、供给回 P07/采购协同、任务到 P04/P06） */
function goNav(nav: P08Nav): void {
  if (typeof nav.to === 'string') {
    void router.push(nav.to)
    return
  }
  void router.push({ path: nav.to.path, query: nav.to.query })
}

/** 分页：总数端点提供时用权威总数；不提供时按已加载行数推页（明确标注） */
const totalForPager = computed(() => {
  if (total.value != null) return total.value
  const loaded = rows.value.length
  const hasMore = loaded >= pageSize.value ? 1 : 0
  return (pageIndex.value - 1) * pageSize.value + loaded + hasMore
})

/** 计数行文案（不拿已加载条数冒充全部） */
const countText = computed(() => {
  if (total.value != null) return `共 ${total.value} 条`
  return '总数未提供（该类端点不返回与列表同参的总数）'
})

/* ============================================================
 * 加载入口
 * ============================================================ */

/** URL 入参 ?planVersionId=（运行页「看异常解释」带过来的那一版） */
const incomingVersionId = computed<number | null>(() => {
  const raw = route.query.planVersionId
  const s = Array.isArray(raw) ? raw[0] : raw
  if (!s) return null
  const n = Number(s)
  return Number.isFinite(n) && n > 0 ? n : null
})

/**
 * URL 入参 ?orderId=（P02/P03 带过来的**对象身份**）。
 *
 * 依据：稿 §4 P08 248 行「传入对象身份、版本及异常筛选」＋ §4 P03「从 P03 跳 P08 要带对象身份」
 * ⇒ 带了订单身份就**按这一单收窄**（服务端），不带就是整版口径。
 */
const incomingOrderId = computed<number | null>(() => {
  const raw = route.query.orderId
  const s = Array.isArray(raw) ? raw[0] : raw
  if (!s) return null
  const n = Number(s)
  return Number.isFinite(n) && n > 0 ? n : null
})

/** 取消收窄，回到整版口径（服务端条件也要跟着撤） */
function onShowWholeVersion(): void {
  void explanationStore.setOrderScope(null)
}

onMounted(async () => {
  // 域键 → 中文名（不阻塞主数据；取不到就回退原键）
  void domainStore.load()
  // 版本下拉要**全量**版本（用户 11-17 定调：已有版本都列出来，自己选）
  await scheduleStore.loadAllVersions()
  // 选中态优先级：① URL 入参 ② store 里已有的当前版本 ③ 第一个生效版本
  const incoming = incomingVersionId.value
  let picked: number | null = null
  if (incoming != null && allVersions.value.some((v) => v.id === incoming)) {
    picked = incoming
  } else if (
    planVersionId.value != null &&
    allVersions.value.some((v) => v.id === planVersionId.value)
  ) {
    picked = planVersionId.value
  } else {
    const active = allVersions.value.find((v) => v.status === 'ACTIVE')
    picked = active?.id ?? allVersions.value[0]?.id ?? null
  }
  scheduleStore.setCurrentVersion(picked)
  // ⚠️ 顺序：先定版本（收窄要按版本解析订单号），再落收窄
  await explanationStore.setPlanVersion(picked)
  if (incomingOrderId.value != null) {
    await explanationStore.setOrderScope(incomingOrderId.value)
  }
})

/**
 * 运行页在**本页**再点一次「看异常解释」（带另一个 ?planVersionId=）时组件不会重新 mount
 * ⇒ 这里盯着 query 变化重新选版本。
 */
watch(
  () => route.query.planVersionId,
  (raw) => {
    const s = Array.isArray(raw) ? raw[0] : raw
    const id = Number(s)
    if (!s || !Number.isFinite(id) || id <= 0) return
    if (id === planVersionId.value) return
    if (!allVersions.value.some((v) => v.id === id)) return
    scheduleStore.setCurrentVersion(id)
    void explanationStore.setPlanVersion(id)
  }
)

/** URL 上的订单身份变化（P02/P03 再跳一次）⇒ 跟着收窄 */
watch(
  () => route.query.orderId,
  (raw) => {
    const s = Array.isArray(raw) ? raw[0] : raw
    const id = s && Number.isFinite(Number(s)) && Number(s) > 0 ? Number(s) : null
    if (id === orderScopeId.value) return
    void explanationStore.setOrderScope(id)
  }
)
</script>

<template>
  <div class="p08">
    <!-- ===== 顶部：生产域 / 计划版本（与 P02 订单页同款：版本下拉 + 摘要行）===== -->
    <div class="toolbar">
      <ElSelect
        :model-value="planVersionId ?? undefined"
        :loading="allVersionsLoading"
        class="version-select"
        filterable
        placeholder="选择计划版本"
        @change="onVersionChange"
      >
        <ElOptionGroup v-for="g in versionGroups" :key="g.label" :label="g.label">
          <ElOption
            v-for="v in g.items"
            :key="v.id"
            :label="`${v.versionCode}（PV ${v.id}）`"
            :value="v.id"
          >
            <div class="version-option">
              <span class="version-code">{{ v.versionCode }}</span>
              <ElTag size="small" :type="planVersionStatusTag(v.status)">
                {{ PLAN_VERSION_STATUS_LABELS[v.status] ?? v.status }}
              </ElTag>
              <span class="muted version-meta">
                {{ domainLabelOf(v.domainKey) }} · {{ formatUtcMonthDay(v.planHorizonStart) }} ~
                {{ formatUtcMonthDay(v.planHorizonEnd) }}
              </span>
            </div>
          </ElOption>
        </ElOptionGroup>
      </ElSelect>
      <div class="toolbar-meta">
        <span v-if="currentVersionLabel" class="muted">{{ currentVersionLabel }}</span>
      </div>
    </div>

    <!-- ① 事实口径条（生产域 / 计划版本已挪到顶部那块） -->
    <div class="p08-facts">
      <div v-for="f in factBar" :key="f.label" class="p08-facts__item">
        <span class="p08-facts__label">{{ f.label }}</span>
        <span class="p08-facts__value">{{ f.value }}</span>
      </div>
      <div v-if="canGoRun" class="p08-facts__item p08-facts__item--action">
        <ElButton link type="primary" @click="router.push('/aps/run')">排产运行记录</ElButton>
      </div>
    </div>

    <!-- ② 查询条件栏（与 P02 订单页同款：卡片 + 一行控件 + 已选条件标签） -->
    <ElCard class="filter-bar">
      <div class="p08-filters">
        <div class="p08-filter">
          <span class="p08-filter__label">异常类别</span>
          <ElSelect :model-value="category" class="filter-select-md" @change="onCategoryChange">
            <ElOption v-for="c in categoryMetas" :key="c.key" :label="c.label" :value="c.key">
              <span>{{ c.label }}</span>
              <span v-if="!c.usable" class="p08-option-note">（后端暂无结果）</span>
            </ElOption>
          </ElSelect>
        </div>

        <!-- ⚠️ 2026-12-09（用户要求）：本类**不支持**的筛选条件**整块隐藏**
             （不留灰控件、不留说明文字）⇒ 支持什么就显示什么。 -->
        <div v-if="currentMeta.supportsFactory" class="p08-filter">
          <span class="p08-filter__label">工厂</span>
          <ElSelect
            v-model="factoryCode"
            class="filter-select-md"
            clearable
            filterable
            placeholder="全部工厂"
            @change="onSearch"
          >
            <ElOption
              v-for="f in visibleFactories"
              :key="f.value"
              :label="`${f.label}（${f.value}）`"
              :value="f.value"
            />
          </ElSelect>
        </div>

        <div v-if="currentMeta.keywordKinds.length" class="p08-filter">
          <span class="p08-filter__label">{{ keywordFilterLabel }}</span>
          <div class="p08-filter__pair">
            <!-- 只支持一条关键词路时，选路下拉没有意义 ⇒ 不渲染 -->
            <ElSelect
              v-if="currentMeta.keywordKinds.length > 1"
              v-model="keywordKind"
              class="filter-select-sm"
              @change="onSearch"
            >
              <ElOption
                v-for="kind in currentMeta.keywordKinds"
                :key="kind"
                :label="P08_KEYWORD_LABELS[kind]"
                :value="kind"
              />
            </ElSelect>
            <ElInput
              v-model="keywordInput"
              class="filter-sm"
              clearable
              placeholder="输入后回车查询"
              @keyup.enter="onSearch"
              @clear="onSearch"
            />
          </div>
        </div>

        <div v-if="currentMeta.supportsDate" class="p08-filter">
          <span class="p08-filter__label">{{ currentMeta.dateScopeLabel || '日期范围' }}</span>
          <ElDatePicker
            v-model="dateRange"
            class="filter-date"
            type="daterange"
            value-format="YYYY-MM-DD"
            range-separator="至"
            start-placeholder="开始日期"
            end-placeholder="结束日期"
            @change="onSearch"
          />
        </div>

        <div v-if="currentMeta.supportsSort" class="p08-filter">
          <span class="p08-filter__label">排序</span>
          <ElSelect
            v-model="sortKey"
            class="filter-select-md"
            clearable
            placeholder="后端默认"
            @change="onSearch"
          >
            <ElOption
              v-for="s in currentMeta.sortOptions"
              :key="`${s.by}|${s.dir}`"
              :label="s.label"
              :value="`${s.by}|${s.dir}`"
            />
          </ElSelect>
        </div>

        <div class="p08-filter p08-filter--actions">
          <ElButton type="primary" @click="onSearch">查询</ElButton>
          <ElButton @click="onReset">重置</ElButton>
        </div>
      </div>

      <!-- 已选条件：每条生效条件一个可单独删除的标签（错筛时一眼看得出） -->
      <div v-if="activeChips.length" class="filter-chips">
        <span class="chips-label">已选条件</span>
        <ElTag
          v-for="chip in activeChips"
          :key="chip.key"
          closable
          size="small"
          type="info"
          effect="plain"
          @close="chip.clear()"
        >
          {{ chip.label }}
        </ElTag>
      </div>

      <div v-if="factoriesError" class="filter-error">
        工厂字典加载失败，暂时只能按编码手输：{{ factoriesError }}
      </div>
    </ElCard>

    <!-- 订单级收窄（来自 P02/P03 的对象身份） -->
    <div v-if="orderScopeId != null" class="p08-scope">
      <span class="p08-scope__text">已按订单收窄：{{ scopeText }}</span>
      <!-- ⚠️ 2026-12-09：「本类可筛选 / 本类不支持」能力说明整块撤除后，
           这两条**必须留**（否则用户会以为收窄生效了）：端点没有订单条件 / 关键词被收窄顶掉。 -->
      <span v-if="scopeNotApplicable" class="p08-scope__warn">
        本类端点没有订单条件，无法按订单收窄，当前显示的是整版结果
      </span>
      <span v-if="scopeKeywordConflict" class="p08-scope__warn">
        已按订单收窄，本类的订单号关键词条件不生效
      </span>
      <ElButton link type="primary" @click="onShowWholeVersion">查看整版</ElButton>
    </div>

    <!-- ③ 异常清单 -->
    <ElAlert
      v-if="error"
      type="error"
      :title="`查询失败：${error}`"
      show-icon
      :closable="false"
      class="p08-alert"
    />

    <ElAlert
      v-if="!currentMeta.usable"
      type="info"
      :title="currentMeta.unavailableNote ?? '这一类暂时没有可查询的结果'"
      show-icon
      :closable="false"
      class="p08-alert"
    />

    <ElCard class="table-card">
      <template #header>
        <div class="panel-header">
          <span>异常清单</span>
          <div class="panel-header-right">
            <span class="header-total">{{ currentMeta.docClass }}</span>
          </div>
        </div>
      </template>

      <ElTable
        v-if="currentMeta.usable"
        v-loading="loading"
        :data="rows"
        row-key="key"
        border
        stripe
        class="p08-table"
        @expand-change="onExpandChange"
      >
        <ElTableColumn type="expand" width="42">
          <template #default="{ row }">
            <div class="p08-detail">
              <div class="p08-detail__block">
                <div class="p08-detail__title">异常对象身份</div>
                <ElDescriptions :column="3" border size="small">
                  <ElDescriptionsItem
                    v-for="f in row.detail.identity"
                    :key="f.label"
                    :label="f.label"
                  >
                    <span :class="{ 'p08-missing': f.missing }">{{ f.value }}</span>
                  </ElDescriptionsItem>
                </ElDescriptions>
              </div>

              <div class="p08-detail__block">
                <div class="p08-detail__title">数量 · 日期 · 可证证据</div>
                <ElDescriptions :column="3" border size="small">
                  <ElDescriptionsItem v-for="f in row.detail.facts" :key="f.label" :label="f.label">
                    <span :class="{ 'p08-missing': f.missing }">{{ f.value }}</span>
                  </ElDescriptionsItem>
                </ElDescriptions>
              </div>

              <div class="p08-detail__block">
                <div class="p08-detail__title">正式原因</div>
                <div class="p08-detail__reason">
                  <span :class="{ 'p08-missing': !row.detail.reason.provided }">{{
                    row.detail.reason.text
                  }}</span>
                </div>
              </div>

              <div class="p08-detail__block">
                <div class="p08-detail__title">相关影响对象</div>
                <ElDescriptions :column="3" border size="small">
                  <ElDescriptionsItem
                    v-for="f in row.detail.related"
                    :key="f.label"
                    :label="f.label"
                  >
                    <span :class="{ 'p08-missing': f.missing }">{{ f.value }}</span>
                  </ElDescriptionsItem>
                </ElDescriptions>
              </div>

              <div v-if="row.navs.length" class="p08-detail__block">
                <div class="p08-detail__title">去哪处理</div>
                <div class="p08-detail__navs">
                  <ElButton
                    v-for="n in row.navs"
                    :key="n.text"
                    link
                    type="primary"
                    @click="goNav(n)"
                  >
                    {{ n.text }}
                  </ElButton>
                </div>
              </div>
            </div>
          </template>
        </ElTableColumn>

        <ElTableColumn
          v-for="c in currentMeta.columns"
          :key="c.prop"
          :prop="c.prop"
          :label="c.label"
          :width="c.width"
          :min-width="c.minWidth"
          :align="c.align ?? 'left'"
          show-overflow-tooltip
        >
          <template #default="{ row }">{{ row.cells[c.prop] }}</template>
        </ElTableColumn>

        <template #empty>
          <ElEmpty description="本类当前没有可显示的记录" :image-size="80" />
        </template>
      </ElTable>

      <ElEmpty v-else-if="!loading" description="这一类暂时没有可查询的结果" :image-size="80" />

      <!-- 分页 -->
      <div v-if="currentMeta.usable" class="p08-pager">
        <span class="p08-pager__count">{{ countText }}</span>
        <ElPagination
          :current-page="pageIndex"
          :page-size="pageSize"
          :total="totalForPager"
          :page-sizes="[20, 50, 100]"
          layout="sizes, prev, pager, next, jumper"
          background
          @current-change="(p: number) => explanationStore.goPage(p)"
          @size-change="(n: number) => explanationStore.changePageSize(n)"
        />
      </div>
    </ElCard>
  </div>
</template>

<style scoped>
.p08 {
  display: flex;
  flex-direction: column;
  gap: 10px;
  padding: 12px;
}

/* ===== 顶部：生产域 / 计划版本（与 P02 订单页同款）===== */
.toolbar {
  display: flex;
  gap: 12px;
  align-items: center;
}

.toolbar .version-select {
  width: 380px;
}

.toolbar .toolbar-meta {
  flex: 1;
  font-size: 12px;
}

.version-option {
  display: flex;
  gap: 8px;
  align-items: center;
}

.version-option .version-code {
  font-weight: 500;
  color: #1e293b;
}

.version-option .version-meta {
  font-size: 12px;
}

.muted {
  color: #94a3b8;
}

/* ===== ① 事实口径条 ===== */
.p08-facts {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px 24px;
  padding: 8px 12px;
  background: var(--el-fill-color-lighter);
  border: 1px solid var(--el-border-color-lighter);
  border-radius: 4px;
}

.p08-facts__item {
  display: flex;
  align-items: center;
  gap: 6px;
}

.p08-facts__item--action {
  margin-left: auto;
}

.p08-facts__label {
  font-size: 13px;
  color: var(--el-text-color-secondary);
}

.p08-facts__value {
  font-size: 13px;
  font-weight: 600;
  color: var(--el-text-color-primary);
}

/* ===== ② 查询条件栏（卡片 + 一行控件，与 P02 同款）===== */
.filter-bar {
  border-radius: 8px;
}

.p08-filters {
  display: flex;
  flex-wrap: wrap;
  align-items: flex-end;
  gap: 12px 16px;
}

.p08-filter {
  display: flex;
  flex-direction: column;
  gap: 4px;
}

.p08-filter--actions {
  flex-direction: row;
  align-items: center;
  gap: 8px;
}

.p08-filter__label {
  font-size: 13px;
  color: var(--el-text-color-secondary);
}

.p08-filter__pair {
  display: flex;
  gap: 6px;
}

/* 控件宽度（与 P02 订单页同名类同宽） */
.filter-sm {
  width: 175px;
}

.filter-select-sm {
  width: 145px;
}

.filter-select-md {
  width: 190px;
}

.filter-date {
  width: 240px;
}

/* 已选条件：每条生效条件一个可单独删除的标签 */
.filter-chips {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
  align-items: center;
  padding-top: 10px;
  margin-top: 12px;
  border-top: 1px dashed #e2e8f0;
}

.chips-label {
  font-size: 12px;
  color: var(--el-text-color-secondary);
}

.filter-error {
  margin-top: 10px;
  font-size: 12px;
  color: #d97706;
}

.p08-option-note {
  font-size: 12px;
  color: var(--el-text-color-secondary);
}

/* ===== 订单级收窄条 ===== */
.p08-scope {
  display: flex;
  padding: 4px 12px;
  background: var(--el-color-warning-light-9);
  border: 1px solid var(--el-color-warning-light-7);
  border-radius: 4px;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
}

.p08-scope__text {
  font-size: 13px;
  color: var(--el-text-color-primary);
}

.p08-scope__warn {
  font-size: 13px;
  color: var(--el-color-warning);
}

/* ===== ③ 清单（与 P02 同款卡片）===== */
.p08-alert {
  margin: 0;
}

.table-card {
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

.panel-header-right {
  display: flex;
  align-items: center;
  gap: 10px;
}

.header-total {
  font-size: 12px;
  font-weight: 400;
  color: #94a3b8;
}

.p08-table {
  width: 100%;
}

.p08-missing {
  color: var(--el-text-color-placeholder);
}

/* ===== ④ 行内展开详情 ===== */
.p08-detail {
  display: flex;
  flex-direction: column;
  gap: 10px;
  padding: 8px 12px 12px 54px;
  background: var(--el-fill-color-lighter);
}

.p08-detail__title {
  margin-bottom: 4px;
  font-size: 13px;
  font-weight: 600;
  color: var(--el-text-color-primary);
}

.p08-detail__reason {
  font-size: 13px;
}

.p08-detail__navs {
  display: flex;
  gap: 12px;
}

/* ===== 分页 ===== */
.p08-pager {
  display: flex;
  align-items: center;
  gap: 16px;
  justify-content: flex-end;
  margin-top: 12px;
}

.p08-pager__count {
  font-size: 13px;
  color: var(--el-text-color-secondary);
}
</style>
