/**
 * APS V1 4号位 — 异常与原因解释 Pinia store（页面 6）
 *
 * 2026-10-09 改造（按 5号位 函件 R1 回执）：
 *  - 字典对齐 v5.1.10 §八.1 15 码（ReasonCode）+ 3 码（Severity INFO/WARN/ERROR）+ 5 码（ObjectType）
 *  - 撤 scheduleFailureInfo 相关 getter（5号位 关键纠正 3「后端无此实体」）
 *  - errorCount / warnCount / infoCount 来自 Summary 端点权威数（取代旧 derived severityCounts）
 *
 * 2026-10-10 改造（业务事实问题分页 + 缓存 + severity 排序兜底）：
 *  - 加 4 ref：businessFactIssues / Total / Page / PageSize
 *  - 加 businessFactIssuesLoading / businessFactIssuesCached（缓存标记）
 *  - load(id?) 改造：版本切换不重发 biz-issues（仅首次 / 显式 refresh 才拉）
 *  - 新增 actions：fetchBizPage() / refreshBizIssues() / changeBizPageSize()
 *  - 缓存失效策略：仅「刷新」按钮；版本切换保留缓存
 *  - 排序兜底：sortedBusinessFactIssues getter（severity desc + occurredAt desc）
 *
 * 2026-10-10 续改：分页 UI 标准 ElPagination（翻页替换）
 *  - fetchBizPage 按 page 替换（不累积）
 *  - 视图用 ElPagination（@see views/Aps/Explanation.vue）
 *
 * 状态：
 *  - data：ExplanationViewDto（来自 Summary 端点；含 biz-issues 第一页）
 *  - loading / error：UI 态
 *  - planVersionId：当前选中的版本（默认 1001，dev seed）
 *
 * 2026-11-30 增**订单级收窄**（P08 深链接收 `?orderId=`；依据 稿 v0.2 §P08「导航」）：
 *  - orderScopeId / orderScopedTotal + setOrderScope()
 *  - 清单按 `orderId` **服务端收窄**（后端 `/api/explanation` 与 `/count` 都已支持该参）
 *  - ⚠️ 顶部 KPI 仍取 `/api/explanation/summary`（**无 orderId 参数**）⇒ 仍是**整版口径**，
 *    页面须把「整版 KPI」与「按单收窄的清单」分开标注（§0.2 ②）
 */

import { defineStore } from 'pinia'
import { computed, ref } from 'vue'
import {
  ApiError,
  EXPLANATION_FACT_LOAD_MAX,
  EXPLANATION_OBJECT_TYPES,
  EXPLANATION_FACT_PAGE_SIZE,
  explanationApi,
  type BusinessFactIssue,
  type ExplanationObjectType,
  type ExplanationViewDto,
  type ScheduleExplanationFact
} from '@/api/aps-v1'

export const useExplanationStore = defineStore('aps.explanation', () => {
  // ===== state =====
  const planVersionId = ref<number>(1001)
  const data = ref<ExplanationViewDto | null>(null)
  const loading = ref(false)
  const error = ref<string | null>(null)

  // ===== 业务事实问题分页状态（10-10 增；10-10 后端落地后字段名 page） =====
  /** 当前页数据（每次分页跳转后整体替换；不再累积） */
  const businessFactIssues = ref<BusinessFactIssue[]>([])
  /** 后端 PageResult.total；首查后权威 */
  const businessFactIssuesTotal = ref<number>(0)
  /** 当前页码（首屏 1；翻页跳指定页）
   *  字段名 page：5号位 10-10 落地回执明确告知（@see 5号位-2026-10-10-business-fact-issues分页severity排序total已落地-回执-给4号位.md）
   *  与 LPS.APS.Core.Dto.PageResult<T>.page 一致（RBAC/TaskSplitRuleConfig/ManualETA 同源）
   */
  const businessFactIssuesPage = ref<number>(1)
  /** 每页条数（默认 20，对齐 Audit.vue；10/20/50 可选） */
  const businessFactIssuesPageSize = ref<number>(20)
  /** 业务事实问题加载态（与 loading 分离，独立 spinner） */
  const businessFactIssuesLoading = ref<boolean>(false)
  /** 排程解释事实「继续加载」进行中（2026-11-05） */
  const factsLoading = ref<boolean>(false)
  /** 缓存标记：false = 首次或已 invalidate → load() 触发首查；true = 命中缓存 → 不重查 */
  const businessFactIssuesCached = ref<boolean>(false)

  // ===== 业务事实问题筛选（2026-11-10 增三个；2026-11-12 再增三个）=====
  /**
   * 筛选都走**后端已支持**的参数（工厂用户不想一页页翻）：
   *  - severity：ERROR / WARN / INFO（空 = 全部）
   *  - source：BOM_WORKSET / MATERIAL_STAGE_CONTEXT（空 = 全部）
   *  - materialCode：精确编码（空 = 全部）
   *  - issueType：等值（5号位 11-11 落码，值域封闭 10 码）
   *  - keyword：模糊（BOM 源打 Detail/BOMNO/Parent·ChildMaterialCode；MSC 源只打 Detail/MaterialCode）
   *  - factoryCode：等值（⚠️ 跨厂行无单厂归属 ⇒ 选了工厂就看不到它们）
   *
   * @see lps/LPS.APS.Web/Controllers/BusinessFactIssueController.cs:62-69
   * @see frontNew/docs/5号位-2026-11-11-复函-issueType与keyword两参已落码factoryCode缺参一并修复…md
   */
  const bizSeverity = ref<string>('')
  const bizSource = ref<string>('')
  const bizMaterialCode = ref<string>('')
  const bizIssueType = ref<string>('')
  const bizKeyword = ref<string>('')
  const bizFactoryCode = ref<string>('')

  /**
   * 发生时间区间（2026-11-21 5号位 复函 H1/H2 已落码）：口径 = **落库 `CreatedAt`**，两端都含。
   *  - 作用于「排程解释事实」列表 + 「业务事实问题」列表两张表（服务端筛选）。
   *  - ⚠️ **不作用于** summary 的 KPI/总数（`/api/explanation/summary` 无时间参）⇒ KPI 与
   *    「按对象分组」权威计数仍是**整版**口径，页面须与「列表已按时间收窄」分开标注。
   */
  const occurredFrom = ref<string>('')
  const occurredTo = ref<string>('')

  // ===== 订单级收窄（2026-11-30 增；P02/P03 深链带 `?orderId=` 进来时）=====
  /**
   * 只显示**这一单**的排程解释事实（服务端 `orderId` 过滤，不是前端切片）。
   *
   * 依据 稿 v0.2 §P08「导航」：从 P03 跳 P08 时要**传入对象身份**。
   * 后端 `/api/explanation` 与 `/api/explanation/count` **都已支持 `orderId`**
   * （@see lps/LPS.APS.Web/Controllers/ExplanationController.cs:52 与 :120）。
   *
   * ⚠️ **顶部 KPI 仍是整版口径**（`/api/explanation/summary` 无 `orderId` 参数）
   *   ⇒ 页面必须把「整版 KPI」与「按单收窄的清单」分开标注，不混成一句话。
   */
  const orderScopeId = ref<number | null>(null)
  /**
   * 订单级收窄后的**权威总数**（来自 `/api/explanation/count?orderId=`，与列表同一 WHERE）。
   * null = 未取到（不是 0，§0.2 ②）。
   */
  const orderScopedTotal = ref<number | null>(null)

  // ===== 各版本事实条数（版本下拉里的「事实 N 条」；2026-11-17）=====
  /**
   * 版本 Id → 事实条数（后端 Summary 端点 `totalCount`）。
   *
   * ⚠️ **不能预取全量**：dev 实测 61 个版本逐个查 Summary，即使并发拉完也要 60~90s
   *   （**零条版本也要 ~2s/个** —— 是固定成本，不是数据量成本）⇒ 页面改成
   *   「打开版本下拉时才按需查、并发 3、查到即显示」，不拖慢首屏。
   * ⚠️ 后端**没有批量端点**（@see ExplanationController：只有 /api/explanation、
   *   /api/explanation/summary、/api/explanation/demand-reconciliation）⇒
   *   真正的解法是后端加一个「多版本条数」端点；前端先用懒取顶住。
   */
  const versionFactCounts = ref<Record<number, number>>({})
  /** 还没查完的版本数（版本条旁显示进度，避免用户以为页面卡住） */
  const factCountPending = ref(0)
  /** 查失败的版本 → 错误文案（不静默吞，也不当 0） */
  const factCountErrors = ref<Record<number, string>>({})

  // ===== getters =====

  /**
   * 顶部 KPI（来自 Summary 端点权威数，@see ExplanationSummaryDto.errorCount / warnCount / infoCount）
   *  - 5号位 关键纠正 3 后：3 计数取代旧 derived 4 计数（CRITICAL 已撤）
   */
  const severityCounts = computed(() => {
    const d = data.value
    // ⚠️ null = 未取到（不是 0）：§0.2 ②「NULL=未知，不得转 0」
    return {
      ERROR: d?.errorCount ?? null,
      WARN: d?.warnCount ?? null,
      INFO: d?.infoCount ?? null
    }
  })

  /**
   * 排程解释事实**权威总数**（后端 Summary 端点 `totalCount`）。
   *
   * 2026-11-05 修：此前这里取 `scheduleExplanationFacts.length`（**已加载条数**），
   *   而页面 KPI 百分比用它当分母、分子却是 Summary 的全量计数 ⇒ dev 上出现
   *   「错误 538% / 警告 516%」（分母 50 条已加载，分子 269/258）。
   * 现在分母改用后端总数（`totalCount`），已加载条数另由 `loadedFactsCount` 提供。
   *
   * ⚠️ **null = 未取到**（Summary 取数失败），**不是 0**：
   *   §0.2 ②「NULL=未知，不得转 0」——取不到就显「未提供」，不许显「共 0 条」。
   */
  const totalFacts = computed<number | null>(() => data.value?.totalCount ?? null)

  /** 已加载到本地的排程解释事实条数（可能小于 `totalFacts`，大版本会被上限截住） */
  const loadedFactsCount = computed(() => data.value?.scheduleExplanationFacts?.length ?? 0)

  /** 还有没有更多可加载（未取满总数，且未达累计加载上限） */
  const factsHasMore = computed(() => {
    // 订单级收窄时，「总数」用该单的权威条数（不是整版 totalCount）⇒ 两个口径不混
    const total = orderScopeId.value != null ? orderScopedTotal.value : totalFacts.value
    if (total === null) return false
    return loadedFactsCount.value < total && loadedFactsCount.value < EXPLANATION_FACT_LOAD_MAX
  })

  /**
   * 按根因 objectType 分组的解释事实（5 码：v5.1.10 :4858）
   *  - 取代表旧 6 码（TASK/ORDER/PI/PO/RESOURCE/STAGE）→ 新 5 码（ORDER/TASK/RESOURCE/STAGE/DOMAIN）
   *  - 注意：10-12 函 §二 要求「未入字典的值不丢弃」，未识别部分在下方 unrecognizedObjectTypeFacts 单列展示
   */
  const factsByObjectType = computed(() => {
    const facts = data.value?.scheduleExplanationFacts ?? []
    const groups: Record<ExplanationObjectType, ScheduleExplanationFact[]> = {
      ORDER: [],
      TASK: [],
      RESOURCE: [],
      STAGE: [],
      DOMAIN: []
    }
    facts.forEach((f) => {
      if (groups[f.objectType]) groups[f.objectType].push(f)
    })
    // 按 severity 倒序排（ERROR > WARN > INFO）
    const sevOrder = { ERROR: 0, WARN: 1, INFO: 2 } as const
    Object.keys(groups).forEach((k) => {
      const key = k as ExplanationObjectType
      groups[key].sort((a, b) => sevOrder[a.severity] - sevOrder[b.severity])
    })
    return groups
  })

  /**
   * 未识别 ObjectType 的解释事实（10-12 函 §二「未入字典的值不丢弃」）
   *  - 触发场景：dev 实际产出超出 v5.1.10 §八.1 5 码（如 DEMAND、PURCHASE、SHIPMENT 等）
   *  - 处理：factsByObjectType 不会把它们纳入任何已知分组（避免静默丢失 / 冒充正式编码）；
   *          本 getter 把它们独立收集，view 用「待核对」中性样式展示（灰标签 + 提示语）
   *  - 关联答复：5号位 10-12 函 §二：DEMAND 暂以待核对形式展示，等 Q1 批准生效后该部分自动归 OBJECT_TYPE_LABELS.DEMAND
   *  - 待核对不冒充正式码：UI 不显示"已发布"/"已冻结"等措辞，仅作"中性观察"
   */
  const unrecognizedObjectTypeFacts = computed<ScheduleExplanationFact[]>(() => {
    const facts = data.value?.scheduleExplanationFacts ?? []
    const sevOrder = { ERROR: 0, WARN: 1, INFO: 2 } as const
    return facts
      .filter((f) => !(EXPLANATION_OBJECT_TYPES as readonly string[]).includes(f.objectType))
      .sort((a, b) => {
        const sa = sevOrder[a.severity] ?? 99
        const sb = sevOrder[b.severity] ?? 99
        if (sa !== sb) return sa - sb
        return (b.occurredAt ?? '').localeCompare(a.occurredAt ?? '')
      })
  })
  /** 未识别 ObjectType 去重后的 raw 值集合（用于 UI 标签展示，如 "DEMAND"、"SHIPMENT"） */
  const unrecognizedRawObjectTypes = computed<string[]>(() => {
    const items = unrecognizedObjectTypeFacts.value
    return [...new Set(items.map((f) => f.objectType))]
  })

  /**
   * 视图用排序：severity desc（ERROR > WARN > INFO）+ occurredAt desc（10-10 增）
   *  - 双保险：即使 5号位 未落地 ORDER BY severity 排序，关键 ERROR 也在前
   *  - 后端 4 码 severity 含 CRITICAL，未命中字典时排到最后
   */
  const sortedBusinessFactIssues = computed(() => {
    const sevOrder: Record<string, number> = { ERROR: 0, WARN: 1, INFO: 2, CRITICAL: 0 }
    return [...businessFactIssues.value].sort((a, b) => {
      const sa = sevOrder[a.severity] ?? 99
      const sb = sevOrder[b.severity] ?? 99
      if (sa !== sb) return sa - sb
      return (b.occurredAt ?? '').localeCompare(a.occurredAt ?? '')
    })
  })

  // ===== actions =====

  /* ===== 版本事实条数：懒取队列（并发 3）=====
   * 为什么排队而不是 Promise.all：dev 实测 61 个版本一次性并发全拉会互相拖慢
   * （最慢的几个被拖到 30s+），页面长时间转圈；限并发 3 更稳，且查到即显示。
   */
  const FACT_COUNT_CONCURRENCY = 3
  const factCountQueue: number[] = []
  /** 已排队 + 在飞的版本 id（防重复排队） */
  const factCountPendingIds = new Set<number>()
  let factCountRunning = 0

  async function fetchFactCount(planVersionId: number): Promise<void> {
    try {
      const d = await explanationApi.getByPlanVersion(planVersionId)
      versionFactCounts.value = { ...versionFactCounts.value, [planVersionId]: d.totalCount }
    } catch (err) {
      factCountErrors.value = {
        ...factCountErrors.value,
        [planVersionId]:
          err instanceof ApiError
            ? `[${err.code}] ${err.message}`
            : ((err as Error)?.message ?? '查询失败')
      }
    }
  }

  function pumpFactCounts(): void {
    while (factCountRunning < FACT_COUNT_CONCURRENCY && factCountQueue.length) {
      const id = factCountQueue.shift() as number
      factCountRunning++
      void fetchFactCount(id).finally(() => {
        factCountRunning--
        factCountPendingIds.delete(id)
        factCountPending.value = factCountPendingIds.size
        pumpFactCounts()
      })
    }
  }

  /** 按需查各版本事实条数（已查过 / 查失败的都不重复查；页面打开版本下拉时调用） */
  function loadFactCounts(ids: number[]): void {
    for (const id of ids) {
      if (id in versionFactCounts.value) continue
      if (id in factCountErrors.value) continue
      if (factCountPendingIds.has(id)) continue
      factCountPendingIds.add(id)
      factCountQueue.push(id)
    }
    factCountPending.value = factCountPendingIds.size
    pumpFactCounts()
  }

  /**
   * 主 load：summary 每次必重 fetch；business-fact-issues 仅当未缓存时执行首查
   *  - 版本切换 / 路由重 mount：summary 重拉；biz-issues 复用缓存
   *  - 显式 refreshBizIssues() 调用：invalidate 后重拉
   */
  async function load(id?: number): Promise<void> {
    if (id !== undefined) planVersionId.value = id
    loading.value = true
    error.value = null
    try {
      // 订单级收窄：先取**该单**的权威条数（与列表同一 WHERE 单源），再据此拉清单
      const scopeOrderId = orderScopeId.value
      let scopedTotal: number | null = null
      if (scopeOrderId != null) {
        try {
          scopedTotal = await explanationApi.getExplanationCount({
            planVersionId: planVersionId.value,
            orderId: scopeOrderId
          })
        } catch {
          // 取不到就留 null（页面显「未提供」），**不写 0**（§0.2 ②）
          // ⚠️ 不写 error.value：条数查不到不等于整页加载失败，别把页面打成红色错误条
          scopedTotal = null
        }
      }
      orderScopedTotal.value = scopedTotal
      data.value = await explanationApi.getByPlanVersion(
        planVersionId.value,
        {
          occurredFrom: occurredFrom.value || undefined,
          occurredTo: occurredTo.value || undefined
        },
        { orderId: scopeOrderId, scopedTotal }
      )
      // 这次已经把该版本的权威条数拿到了 ⇒ 记进条数缓存，版本下拉里不用再查一遍
      versionFactCounts.value = {
        ...versionFactCounts.value,
        [planVersionId.value]: data.value.totalCount
      }
      // ⚠️ 后端 Summary 端点**不返** businessFactIssues*（dev 2026-11-10 实测：响应只有
      //   planVersionId / totalCount / errorCount / warnCount / infoCount / reasonCodeCounts / items
      //   共 7 个字段）⇒ **别拿它覆盖已拉到的分页数据**，否则版本一切换就把业务事实问题清空。
      //   真实数据一律来自 `GET /api/business-fact-issues`（fetchBizPage）。
      if (data.value.businessFactIssues?.length) {
        businessFactIssues.value = data.value.businessFactIssues
        businessFactIssuesTotal.value = data.value.businessFactIssuesTotal ?? 0
        businessFactIssuesPage.value = data.value.businessFactIssuesPage ?? 1
        businessFactIssuesPageSize.value = data.value.businessFactIssuesPageSize ?? 20
      }
      businessFactIssuesCached.value = true
    } catch (err) {
      handleError(err)
    } finally {
      loading.value = false
    }
  }

  /**
   * 拉取指定页（替换式，不累积；10-10 续改：标准 ElPagination 用）
   *  - 替换 businessFactIssues 当页数据；Total / Page / PageSize 同步
   *  - 任意页调用都成功：cached = true
   *  - ElPagination 控件 v-model 双向绑定 page / pageSize 后 @current-change / @size-change 调到此处
   *  - 数据按设计跨版本（@see BusinessFactIssueController.cs 无 planVersionId 参数）
   */
  async function fetchBizPage(page: number, size: number): Promise<void> {
    if (businessFactIssuesLoading.value) return
    if (page < 1) page = 1
    businessFactIssuesLoading.value = true
    try {
      const res = await explanationApi.listBusinessFactIssues({
        pageIndex: page,
        pageSize: size,
        severity: bizSeverity.value || undefined,
        source: bizSource.value || undefined,
        materialCode: bizMaterialCode.value || undefined,
        issueType: bizIssueType.value || undefined,
        keyword: bizKeyword.value || undefined,
        factoryCode: bizFactoryCode.value || undefined,
        occurredFrom: occurredFrom.value || undefined,
        occurredTo: occurredTo.value || undefined
      })
      businessFactIssues.value = res.items
      businessFactIssuesTotal.value = res.total
      businessFactIssuesPage.value = res.page
      businessFactIssuesPageSize.value = res.pageSize
      businessFactIssuesCached.value = true
    } catch (err) {
      handleError(err)
      // 不抛出：避免阻塞 Explanation 页（用户仍可看 summary / 排程解释事实）
    } finally {
      businessFactIssuesLoading.value = false
    }
  }

  /**
   * 改筛选（2026-11-10 增）：任一筛选变化 ⇒ 回到第 1 页重查。
   *  - 只改 state 不立即请求（物料编码 / 关键词输入框有防抖，见 view 层）
   *  - materialCode / keyword 传空串 = 清除该筛选
   */
  function setBizFilters(next: {
    severity?: string
    source?: string
    materialCode?: string
    issueType?: string
    keyword?: string
    factoryCode?: string
  }): void {
    if (next.severity !== undefined) bizSeverity.value = next.severity
    if (next.source !== undefined) bizSource.value = next.source
    if (next.materialCode !== undefined) bizMaterialCode.value = next.materialCode.trim()
    if (next.issueType !== undefined) bizIssueType.value = next.issueType
    if (next.keyword !== undefined) bizKeyword.value = next.keyword.trim()
    if (next.factoryCode !== undefined) bizFactoryCode.value = next.factoryCode
  }

  /**
   * 设置发生时间区间（2026-11-21 5号位 复函 H1/H2；口径 = 落库 CreatedAt，两端都含）。
   *  - 空串 = 清除该端。只改 state；调用方负责重取（facts：`load()`；biz：`fetchBizPage(1,size)`）。
   *  - ⚠️ summary 的 KPI/总数与「按对象分组」权威计数**不受此区间影响**（整版口径）。
   */
  function setOccurredRange(from: string, to: string): void {
    occurredFrom.value = (from ?? '').trim()
    occurredTo.value = (to ?? '').trim()
  }

  /**
   * 设置**订单级收窄**（2026-11-30 增；P08 深链接收 `?orderId=`）
   *
   * - 传数字 ⇒ 只显示这一单的排程解释事实（服务端过滤）
   * - 传 null ⇒ 取消收窄，回到整版
   * - 只改 state；调用方负责重取（`load()`）
   * - 非法值（≤0 / 非数字）⇒ 当 null 处理（不当 0 传下去）
   */
  function setOrderScope(orderId: number | null): void {
    const next =
      orderId != null && Number.isFinite(orderId) && orderId > 0 ? Math.trunc(orderId) : null
    orderScopeId.value = next
    orderScopedTotal.value = null
  }

  /**
   * 继续加载排程解释事实（2026-11-05）
   *  - 后端列表端点单页上限 500 ⇒ 每次追加一页（skip = 已加载条数）
   *  - 累计上限 `EXPLANATION_FACT_LOAD_MAX`：dev 最大版本有 37 万条，不能无限加
   *  - 追加的是**同一批数据的下一页**（后端 ORDER BY severity/impactHours/Id 稳定 ⇒ 分页不重不漏）
   */
  async function loadMoreFacts(): Promise<void> {
    if (factsLoading.value) return
    if (!factsHasMore.value) return
    factsLoading.value = true
    try {
      const batch = await explanationApi.listFactsPage(
        planVersionId.value,
        loadedFactsCount.value,
        EXPLANATION_FACT_PAGE_SIZE,
        {
          occurredFrom: occurredFrom.value || undefined,
          occurredTo: occurredTo.value || undefined
        },
        orderScopeId.value
      )
      if (batch.length && data.value) {
        data.value.scheduleExplanationFacts = [...data.value.scheduleExplanationFacts, ...batch]
      }
    } catch (err) {
      handleError(err)
    } finally {
      factsLoading.value = false
    }
  }

  /**
   * 显式刷新（用户点顶部"刷新"按钮）
   *  - 重置到第一页；保持当前 pageSize 不变
   *  - 失败时缓存标记回退到 false（下一次 load 会重拉）
   *  - 与 fetchBizPage 区别：失败时显式清缓存（用户主动语义）
   *    实现独立保留（fetchBizPage 不抛错；refresh 需要失败感知）
   */
  async function refreshBizIssues(): Promise<void> {
    businessFactIssuesLoading.value = true
    try {
      const res = await explanationApi.listBusinessFactIssues({
        pageIndex: 1,
        pageSize: businessFactIssuesPageSize.value,
        severity: bizSeverity.value || undefined,
        source: bizSource.value || undefined,
        materialCode: bizMaterialCode.value || undefined,
        issueType: bizIssueType.value || undefined,
        keyword: bizKeyword.value || undefined,
        factoryCode: bizFactoryCode.value || undefined,
        occurredFrom: occurredFrom.value || undefined,
        occurredTo: occurredTo.value || undefined
      })
      businessFactIssues.value = res.items
      businessFactIssuesTotal.value = res.total
      businessFactIssuesPage.value = res.page
      businessFactIssuesPageSize.value = res.pageSize
      businessFactIssuesCached.value = true
    } catch (err) {
      businessFactIssuesCached.value = false
      handleError(err)
    } finally {
      businessFactIssuesLoading.value = false
    }
  }

  /**
   * 修改 pageSize（ElPagination @size-change）
   *  - pageSize 变更后回退到第 1 页（ElPagination 内置语义）
   *  - 委派给 fetchBizPage(1, size)
   */
  async function changeBizPageSize(size: number): Promise<void> {
    if (size === businessFactIssuesPageSize.value) return
    businessFactIssuesPageSize.value = size
    await fetchBizPage(1, size)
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
    data.value = null
    error.value = null
    businessFactIssues.value = []
    businessFactIssuesTotal.value = 0
    businessFactIssuesPage.value = 1
    businessFactIssuesCached.value = false
    bizSeverity.value = ''
    bizSource.value = ''
    bizMaterialCode.value = ''
    bizIssueType.value = ''
    bizKeyword.value = ''
    bizFactoryCode.value = ''
    occurredFrom.value = ''
    occurredTo.value = ''
    orderScopeId.value = null
    orderScopedTotal.value = null
  }

  return {
    planVersionId,
    data,
    loading,
    error,
    severityCounts,
    totalFacts,
    loadedFactsCount,
    factsHasMore,
    factsLoading,
    factsByObjectType,
    unrecognizedObjectTypeFacts,
    unrecognizedRawObjectTypes,
    businessFactIssues,
    businessFactIssuesTotal,
    businessFactIssuesPage,
    businessFactIssuesPageSize,
    businessFactIssuesLoading,
    businessFactIssuesCached,
    bizSeverity,
    bizSource,
    bizMaterialCode,
    bizIssueType,
    bizKeyword,
    bizFactoryCode,
    occurredFrom,
    occurredTo,
    orderScopeId,
    orderScopedTotal,
    setOrderScope,
    setOccurredRange,
    sortedBusinessFactIssues,
    versionFactCounts,
    factCountPending,
    factCountErrors,
    load,
    loadFactCounts,
    loadMoreFacts,
    fetchBizPage,
    refreshBizIssues,
    changeBizPageSize,
    setBizFilters,
    reset
  }
})
