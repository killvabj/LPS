/**
 * APS V1 4号位 — 订单 / 需求计划 Pinia store（页面 2）
 *
 * 必填 `planVersionId`（5号位 2026-10-17 回执 §五）：
 *  - 三个端点全必填，漏传一律 `code=400 "planVersionId is required"`（实测）
 *  - 用户**显式选版本**，默认取 `GET /api/schedule/versions` 的**第一条**（最新），不自动猜 ACTIVE
 *    —— dev 当前无 ACTIVE 版本，猜 ACTIVE 会让页面恒空
 *
 * 服务端分页：列表 / 合计都取 `/api/order-query` 的 `PageResult{items,total,page,pageSize}`，
 * `listTotal` 用服务端 `total`，不用 `items.length`；取不到（失败 / 端点没给 total）时
 * 保持 **null**（未提供），不当 0（§0.2 ②「NULL=未知，不得转 0」）。
 *
 * summary 三桶（按期 / 延迟 / 未排产）为**计划派生**（5号位 2026-11-02 r14009 落码），
 * 与列表 `riskLevel` 同源（冻结 `01 §64`）⇒ 恒等式 `onTime+delayed+unscheduled = total`。
 *
 * 2026-11-17（5号位 B2，r14250～r14255）：**交付 KPI 改走 `GET /api/order-query/delivery-kpi`**——
 * 判定式与列表 `riskLevel` 逐字同文（后端类级常量 `RiskCaseExpr`），
 * 且**随筛选走**（分母 = 当前筛选命中的订单数，含未判定不剔除）。
 * summary 三桶不再当 KPI 展示（两者并排读会自相矛盾），summary 只留
 * 「整版订单总数」与「整版都还没排产」两个非 KPI 用途。
 *
 * 2026-11-23：新增 `facets`（`GET /api/order-query/facets`，dev 实测 200）
 *   → 订单页「产品族」筛选下拉按 `productFamilyCodes` 收窄（此前列主数据 53 项全量，
 *     而一个计划版本只含 1 个族 ⇒ 52 项必然查出 0 条）。
 *   ⚠️ facets 随筛选走 ⇒ 取候选时剔除 `productFamilyCode` 自身（否则选中即塌缩自锁）。
 *
 * 2026-11-29：**列配置（个人偏好）持久化**（依据《P01-P13 收口核对稿 v0.2》§4 P02
 *   「字段全集允许选列、顺序、隐藏、固定列与合法个人配置」）：
 *   - `columnPrefs`：**按 userCode 分桶**（同机换号不串味）⇒ `getColumnPref` / `setColumnPref` / `resetColumnPref`；
 *   - `persist` **只 pick `columnPrefs`**：列表/筛选/版本都是「当前会话事实」，落盘会让下次开页
 *     先看到上次的旧列表与旧版本 ⇒ 一律不落盘。
 *
 * 2026-11-29：交付 KPI 的**分区维度改按仓库类型**（依据 5号位《知会4号位-需求与供给页物料大分类改仓库类型…》§一，
 *   落码 r14512；Owner 指令「本页物料大分类按仓库类型分类」）：
 *   - `loadDeliveryKpi` 固定发 `partitionBy=warehouse` ⇒ 行分区键落 `warehouseCategory`（显示串）。
 *   - ⚠️ 响应里**拿不到 `warehouseCategory` 键**时（后端未投影该键）⇒ 页面整块不渲染仓库分区
 *     （**不回落物料大分类、也不出空卡**）。
 *     （dev 实测 2026-11-29：后端 r14512 **已落码并运行**（回显 `partitionBy:"warehouse"`），
 *      但分区行未投影 `warehouseCategory` ⇒ 仓库分区卡暂不出；属后端待补。）
 *
 * 2026-11-29：**facets 剔除三维自身**（依据 5号位-2026-11-29-复函4号位-逐列空值排查回执…md §三 R3，
 *   落码 r14533～r14535：facets 增 `orderTypes` / `warehouseCategories` 两维）：
 *   - 剔除 `productFamilyCode`（原有）、**`orderType`**、**`warehouseCategory`**。
 *   - 理由与产品族同款：**facets 随筛选走** ⇒ 带着自己那一维去取候选，选中即塌缩成只剩自己
 *     （用户选完就再也切不出去＝自锁）。这三维都有独立下拉、都会被选中，故一并剔除。
 *   - ⚠️ 只影响**候选**这一条读面；列表/COUNT/KPI 的 WHERE 不变。
 *
 * 2026-12-03：**计划版本可见性门**（依据 5号位 2026-12-03《P02 只读池化入口已上线，请复验四发并发…》
 *   §五「PV 可见性门 r14678」）：
 *   - P02 四端点（列表 / `summary` / `delivery-kpi` / `facets`）对**非 ACTIVE/ARCHIVED** 的计划版本
 *     返 **409 + 原因**（如「计划版本正在生成（BUILDING），暂不可查看」），**不再返回半截数据**。
 *   - ⇒ 409 在本页**只有一个含义：这一版当前读不了**（不是查询失败、不是网络错误）。
 *     单独落在 `versionBlocked`（存后端 message **原文**）⇒ 页面照原话说明，
 *     **不弹「加载失败」、不重试**（重试只是把同一版再拒一次＝重试风暴）。
 *   - ⚠️ 成功响应的键面/形状**逐字不变** ⇒ 除错误路径外前端零改动。
 *   - ⚠️ 本批**只盖 P02 四端点**：`/{id}` 详情、`/{id}/tree`、`/pool`、`bom-structure`、`stage-plan`
 *     未加门（后端 2026-12-03 回执 §五明说未覆盖）⇒ 那些端点的 409 仍按普通错误处理。
 */

import { defineStore } from 'pinia'
import { computed, ref } from 'vue'
import {
  defaultOrderColumnPref,
  normalizeOrderColumnPref,
  type OrderColumnPref
} from '@/constants/apsOrderColumns'
import {
  orderApi,
  ApiError,
  scheduleApi,
  type DeliveryKpiResultDto,
  type OrderDetailDto,
  type OrderFacetsDto,
  type OrderListItemDto,
  type OrderQuery,
  type OrderSummaryDto,
  type PlanVersionSummaryDto
} from '@/api/aps-v1'

/** 后端 `OrderQueryService` 上限 200（2026-10-17 起越界夹到 200，原来静默回落 50）⇒ 前端仍自夹作双保险 */
const PAGE_SIZE_CAP = 200
const DEFAULT_PAGE_SIZE = 20

/**
 * 默认计划版本挑选规则（2026-11-12 工厂视角改版；2026-11-17 按矩阵 §0.1 改走 ACTIVE 锚表）
 *
 * 旧规则 = `versions[0]`（`GET /api/schedule/versions` 按「最新优先」返回）
 * ⇒ dev 上最新一条是 `FAILED` 的测试版本 `SYN-PLAN-...`，用户一进页面看到的是
 *    「延迟 0 / 未排产 100%」的空版本，像是系统坏了。
 *
 * **现行规则（5号位 2026-11-16 矩阵 §0.1 给 4号位的硬条款）**：
 *   「任何页面禁按 MAX(PV)/MAX(Run) 选版，一律走 ACTIVE 六域锚表」
 *  1. `isDefault === true` 的行 = **域内当前生效版本**（后端 `PlanVersionSummaryDto.IsDefault`
 *     注释：= `Status='ACTIVE'`，DB 约束 `UQ_PlanVersion_OneActivePerDomain` 保证每域至多一条）
 *     ⇒ 跨域账号会拿到**多条** isDefault 行，按 **`activatedAt` 最新者** 取（后端 DTO 明确要求）
 *  2. 兜底：`ACTIVE` → `CANDIDATE` → 其它非 `FAILED` → 列表第一条
 *
 * ⚠️ 取不到 isDefault 行 ⇒ 该域「当前无正式计划版本」（**不是 0、不是失败**），
 *   页面照实显示，不拿 0 或失败冒充。
 */
export function pickDefaultVersion<
  T extends { status?: string | null; isDefault?: boolean; activatedAt?: string | null }
>(versions: T[]): T | null {
  if (!versions.length) return null
  const defaults = versions.filter((v) => v.isDefault === true)
  if (defaults.length) {
    return (
      [...defaults].sort((a, b) =>
        String(b.activatedAt ?? '').localeCompare(String(a.activatedAt ?? ''))
      )[0] ?? defaults[0]
    )
  }
  const byStatus = (status: string): T | undefined => versions.find((v) => v.status === status)
  return (
    byStatus('ACTIVE') ??
    byStatus('CANDIDATE') ??
    versions.find((v) => v.status !== 'FAILED') ??
    versions[0] ??
    null
  )
}

export const useOrderStore = defineStore(
  'aps.order',
  () => {
    // ===== state =====
    const list = ref<OrderListItemDto[]>([])
    /**
     * 服务端返回的命中总数
     *
     * ⚠️ **null = 未取到**（请求失败 / 端点没给 total），**不是 0**：
     *   §0.2 ②「NULL=未知，不得转 0」——失败时写 0 等于说「这一版明确没有订单」。
     */
    const listTotal = ref<number | null>(null)
    const pageIndex = ref(1)
    const pageSize = ref(DEFAULT_PAGE_SIZE)
    const listLoading = ref(false)
    const listError = ref<string | null>(null)

    const summary = ref<OrderSummaryDto | null>(null)
    const summaryLoading = ref(false)

    /**
     * 交付 KPI（5号位 2026-11-17 B2：新增 `GET /api/order-query/delivery-kpi`）
     *
     * ⚠️ 与 `summary` 是**两套读法**：本端点 = 交付 KPI 唯一口径（计划派生、日期级、
     *   当天完成=按期、**随筛选走**）；summary 三桶不再当 KPI 展示
     *   （5号位 11-17 复函 §五：别把两者并排读）。
     *   `summary` 只留两个非 KPI 用途：整版订单总数、整版「都还没排产」提示。
     */
    const deliveryKpi = ref<DeliveryKpiResultDto | null>(null)
    const deliveryKpiLoading = ref(false)
    const deliveryKpiError = ref<string | null>(null)

    /**
     * 筛选候选（`GET /api/order-query/facets`，dev 实测 2026-11-23）
     *
     * 用途 = **筛选框候选**（产品族下拉按 `productFamilyCodes` 收窄），不是统计面板。
     *
     * ⚠️ facets **随筛选走** ⇒ 取「产品族候选」时必须剔除 `productFamilyCode` 自身，
     *   否则用户一选中该族，候选就塌缩成只剩它自己（再也切不出去）。
     *   其余筛选（交付判定 / 订单类型 / 日期 …）照传 ⇒ 候选与当前口径一致。
     */
    const facets = ref<OrderFacetsDto | null>(null)
    const facetsLoading = ref(false)

    /**
     * **计划版本可见性门**：后端 message 原文（null ＝ 当前版本可读）
     *
     * 2026-12-03（5号位 PV 可见性门 r14678）：P02 四端点对非 ACTIVE/ARCHIVED 的版本返
     * **409 + 原因** ⇒ 这不是「查询失败」，是**这一版当前读不了**。
     *
     * - 存**原文**：页面照后端口径说，避免我方二次翻译与后端打架；
     * - **不重试**：重试只是把同一版再拒一次；
     * - 四个端点（列表/summary/delivery-kpi/facets）**共用**这一个状态位
     *   ⇒ 页面上只出一条提示，不会四发四弹。
     */
    const versionBlocked = ref<string | null>(null)

    const currentDetail = ref<OrderDetailDto | null>(null)
    const detailLoading = ref(false)
    const detailError = ref<string | null>(null)

    /** 候选版本（`/api/schedule/versions`），供版本下拉 */
    const versions = ref<PlanVersionSummaryDto[]>([])
    const versionsLoading = ref(false)
    const planVersionId = ref<number | null>(null)

    /** 当前过滤条件（全部对应后端真实 Query 参数） */
    const query = ref<Partial<Omit<OrderQuery, 'planVersionId' | 'pageIndex' | 'pageSize'>>>({})

    // ===== getters =====
    const filteredTotalLabel = computed(() =>
      listTotal.value === null ? '总条数未提供' : `共 ${listTotal.value} 条`
    )

    const currentVersion = computed<PlanVersionSummaryDto | null>(
      () => versions.value.find((v) => v.id === planVersionId.value) ?? null
    )

    const planVersionIdReady = computed<boolean>(
      () => planVersionId.value !== null && planVersionId.value > 0
    )

    // ===== actions =====

    /**
     * 「计划版本可见性门」的 409（2026-12-03，5号位 r14678）
     *
     * ⚠️ 只认 **P02 四端点**上的 409：那一处 409 **只**是「这一版当前读不了」。
     *   其它端点（详情/tree/pool/BOM…）本批未加门（后端 §五明说未覆盖）⇒ 不走这里。
     */
    function isVersionBlocked(err: unknown): err is ApiError {
      return err instanceof ApiError && err.code === 409
    }

    /**
     * 落「版本不可读」状态：存后端 message 原文
     *
     * ⚠️ 后端 409 的**响应体形状**未在 dev 实测到（dev 尚未重建到 ≥r14678）⇒
     *   万一响应体里没有 message，axios 会兜一句英文「Request failed with status code 409」
     *   ⇒ 那种英文**不上页面**（工厂用户看不懂），改用兜底大白话。
     */
    function markVersionBlocked(err: ApiError): void {
      const msg = (err.message ?? '').trim()
      const isAxiosFallback = !msg || /^Request failed with status code/i.test(msg)
      versionBlocked.value = isAxiosFallback ? '该计划版本当前不可查看' : msg
    }

    /**
     * 处理「可见性门 409」：命中即返回 true（调用方**不要**再走普通错误路径）
     *
     * ⚠️ **只在还是同一版时**才落状态：切版本时上一版的请求可能后到（409 也会后到）⇒
     *   无条件落状态就会在新版页面上弹出**上一版**的「不可查看」⇒ 假提示。
     */
    function applyVersionBlocked(err: unknown, pv: number | null): boolean {
      if (!isVersionBlocked(err)) return false
      if (pv === planVersionId.value) markVersionBlocked(err)
      return true
    }

    async function loadVersions(): Promise<void> {
      versionsLoading.value = true
      try {
        versions.value = await scheduleApi.getVersions(100)
        if (planVersionId.value === null) {
          planVersionId.value = pickDefaultVersion(versions.value)?.id ?? null
        }
      } catch {
        versions.value = []
      } finally {
        versionsLoading.value = false
      }
    }

    async function loadList(resetPage = false): Promise<void> {
      if (resetPage) pageIndex.value = 1
      if (!planVersionIdReady.value) {
        listError.value =
          '请先选择计划版本（订单按 PlanVersion 分区，后端三个端点均必填 planVersionId）'
        list.value = []
        listTotal.value = null
        return
      }
      listLoading.value = true
      listError.value = null
      versionBlocked.value = null
      const pv = planVersionId.value
      try {
        const res = await orderApi.list({
          ...query.value,
          planVersionId: pv as number,
          pageIndex: pageIndex.value,
          pageSize: Math.min(pageSize.value, PAGE_SIZE_CAP)
        })
        list.value = res.items ?? []
        listTotal.value = res.total ?? null
      } catch (err) {
        list.value = []
        listTotal.value = null
        // 409 = 这一版当前读不了（可见性门）⇒ 走版本态提示位，不进「加载失败」
        if (applyVersionBlocked(err, pv)) return
        handleError(listError, err)
      } finally {
        listLoading.value = false
      }
    }

    async function loadSummary(): Promise<void> {
      if (!planVersionIdReady.value) {
        summary.value = null
        return
      }
      summaryLoading.value = true
      versionBlocked.value = null
      const pv = planVersionId.value
      try {
        summary.value = await orderApi.getSummary(pv as number)
      } catch (err) {
        // 聚合失败不阻断列表：KPI 整块给空态即可
        summary.value = null
        // 409 = 这一版当前读不了（可见性门）⇒ 与列表同一条提示，不另弹
        if (applyVersionBlocked(err, pv)) return
        console.warn('[order.store] loadSummary failed', err)
      } finally {
        summaryLoading.value = false
      }
    }

    /**
     * 取交付 KPI（分区分母随筛选走 ⇒ 传与列表**同一套** `query`）。
     *
     * ⚠️ 后端 `delivery-kpi` 与列表端点**同名同义**筛选参数 ⇒ 直接原样转发，
     *   不做二次加工（前端自算＝两套口径，禁）。
     *
     * ✅ 2026-11-29（5号位 知会 §一，落码 r14512）：**分区维度固定发 `partitionBy=warehouse`**
     *   （物料大分类维度已按 Owner 指令撤除，改按仓库类型分区）。
     *   ⚠️ 响应行拿不到 `warehouseCategory` 键时 ⇒ 页面整块不渲染仓库分区
     *   （不回落物料大分类、也不出空卡）。
     */
    async function loadDeliveryKpi(): Promise<void> {
      if (!planVersionIdReady.value) {
        deliveryKpi.value = null
        return
      }
      deliveryKpiLoading.value = true
      deliveryKpiError.value = null
      versionBlocked.value = null
      // 旧值先清掉：筛选一变，列表已经是新集合，卡片还挂着旧分母会与列表自相矛盾
      deliveryKpi.value = null
      const pv = planVersionId.value
      try {
        deliveryKpi.value = await orderApi.getDeliveryKpi(
          {
            ...query.value,
            planVersionId: pv as number
          },
          'warehouse'
        )
      } catch (err) {
        deliveryKpi.value = null
        // 409 = 这一版当前读不了（可见性门）⇒ 与列表同一条提示，不另弹
        if (applyVersionBlocked(err, pv)) return
        handleError(deliveryKpiError, err)
      } finally {
        deliveryKpiLoading.value = false
      }
    }

    /**
     * 取筛选候选（facets）。
     *
     * ⚠️ **剔除三维自身**（`productFamilyCode` / `orderType` / `warehouseCategory`）：
     *   facets 随筛选走，若把当前选中的那一维也传进去，候选会塌缩成只剩这一个
     *   ⇒ 用户选完就再也切不出去（自锁）。这三维都有独立下拉、都会被选中，故一并剔除。
     *   其余筛选照传，候选与列表口径保持一致。
     */
    async function loadFacets(): Promise<void> {
      if (!planVersionIdReady.value) {
        facets.value = null
        return
      }
      facetsLoading.value = true
      versionBlocked.value = null
      const pv = planVersionId.value
      const {
        productFamilyCode: _omitFamily,
        orderType: _omitOrderType,
        warehouseCategory: _omitWarehouse,
        ...rest
      } = query.value
      try {
        facets.value = await orderApi.getFacets({
          ...rest,
          planVersionId: pv as number
        })
      } catch (err) {
        // 候选取不到只让下拉退回主数据全量，不阻断列表
        facets.value = null
        // 409 = 这一版当前读不了（可见性门）⇒ 与列表同一条提示，不另弹
        if (applyVersionBlocked(err, pv)) return
        console.warn('[order.store] loadFacets failed', err)
      } finally {
        facetsLoading.value = false
      }
    }

    async function loadDetail(orderId: number): Promise<void> {
      if (!planVersionIdReady.value) return
      detailLoading.value = true
      detailError.value = null
      currentDetail.value = null
      try {
        currentDetail.value = await orderApi.getDetail(orderId, planVersionId.value as number)
      } catch (err) {
        // 后端 `OrderQueryController.GetOrderDetail` 在 `result == null` 时返 404「Order not found」。
        // 5号位 2026-10-19 全局收口后这会变成真 HTTP 404（原为 `200 + code 404`）。两种形态都
        // 归一到大白话空态，不把后端英文原文 `[404] Order not found` 直接摆给用户。
        if (err instanceof ApiError && err.code === 404) {
          detailError.value = '该订单在当前版本下不存在或已被清理'
        } else {
          handleError(detailError, err)
        }
      } finally {
        detailLoading.value = false
      }
    }

    /** 重取列表 + 聚合（切版本 / 改筛选后调用） */
    async function refresh(resetPage = true): Promise<void> {
      await Promise.all([loadList(resetPage), loadSummary(), loadDeliveryKpi(), loadFacets()])
    }

    /**
     * 改筛选条件并刷新（列表 + 交付 KPI 一起）。
     *
     * ⚠️ 交付 KPI 的分母**随筛选走**（5号位 B2 契约）⇒ 筛选一变，卡片必须跟着变，
     *   否则用户会拿「全版 KPI」去对「筛后列表」。
     */
    async function applyFilter(next: Partial<typeof query.value>): Promise<void> {
      query.value = { ...query.value, ...next }
      pageIndex.value = 1
      await Promise.all([loadList(), loadDeliveryKpi(), loadFacets()])
    }

    /** 切换计划版本：清空筛选与详情，回到第 1 页 */
    async function setPlanVersion(id: number): Promise<void> {
      if (!Number.isFinite(id) || id <= 0) return
      planVersionId.value = id
      query.value = {}
      currentDetail.value = null
      pageIndex.value = 1
      await refresh(true)
    }

    function setFilter(next: Partial<typeof query.value>): void {
      query.value = { ...query.value, ...next }
    }

    function clearFilter(): void {
      query.value = {}
    }

    function setPage(p: { pageIndex?: number; pageSize?: number }): void {
      if (p.pageIndex !== undefined) pageIndex.value = p.pageIndex
      // 上限夹住：后端 2026-10-17 起也会夹到 200，但前端夹住能保证 UI 显示与实际请求一致
      if (p.pageSize !== undefined) pageSize.value = Math.min(p.pageSize, PAGE_SIZE_CAP)
    }

    function reset(): void {
      list.value = []
      listTotal.value = null
      currentDetail.value = null
      summary.value = null
      deliveryKpi.value = null
      facets.value = null
      query.value = {}
      pageIndex.value = 1
      pageSize.value = DEFAULT_PAGE_SIZE
      listError.value = null
      detailError.value = null
      deliveryKpiError.value = null
      versionBlocked.value = null
    }

    function handleError(target: typeof listError, err: unknown): void {
      if (err instanceof ApiError) {
        // code 0 = 网络层错误（断网 / 超时），不是 HTTP 状态 ⇒ 不显示 "[0]" 这种没人看得懂的编号
        const prefix = err.code > 0 ? `[${err.code}] ` : ''
        target.value = prefix + err.message + (err.traceId ? ` (traceId=${err.traceId})` : '')
      } else {
        target.value = (err as Error)?.message ?? '未知错误'
      }
    }

    // ===== 列配置（个人偏好，按登录用户分桶）=====
    //
    // 依据：《P01-P13 收口核对稿 v0.2》§4 P02「字段全集允许选列、顺序、隐藏、固定列与合法个人配置」。
    //
    // ⚠️ **按 userCode 分桶**：同一台机器换了账号登录，不能把 A 的列偏好套到 B 头上
    //   （列的可见范围与权限无关，但**个人偏好**是每个人的）。
    const columnPrefs = ref<Record<string, OrderColumnPref>>({})

    /** 取某用户的列偏好；没存过 ⇒ 返回默认（稿内列全显、降级列全隐） */
    function getColumnPref(userCode: string): OrderColumnPref {
      const key = (userCode ?? '').trim()
      const saved = key ? columnPrefs.value[key] : undefined
      if (!saved) return defaultOrderColumnPref()
      return normalizeOrderColumnPref(saved)
    }

    /** 存某用户的列偏好（存前先归一化：未知 key 丢弃、缺列补齐） */
    function setColumnPref(userCode: string, pref: OrderColumnPref): void {
      const key = (userCode ?? '').trim()
      if (!key) return
      columnPrefs.value = { ...columnPrefs.value, [key]: normalizeOrderColumnPref(pref) }
    }

    /** 恢复默认（该用户） */
    function resetColumnPref(userCode: string): void {
      const key = (userCode ?? '').trim()
      if (!key) return
      const next = { ...columnPrefs.value }
      delete next[key]
      columnPrefs.value = next
    }

    return {
      list,
      listTotal,
      pageIndex,
      pageSize,
      listLoading,
      listError,
      summary,
      summaryLoading,
      deliveryKpi,
      deliveryKpiLoading,
      deliveryKpiError,
      facets,
      facetsLoading,
      versionBlocked,
      currentDetail,
      detailLoading,
      detailError,
      query,
      versions,
      versionsLoading,
      planVersionId,
      currentVersion,
      planVersionIdReady,
      filteredTotalLabel,
      columnPrefs,
      getColumnPref,
      setColumnPref,
      resetColumnPref,
      loadVersions,
      loadList,
      loadSummary,
      loadDeliveryKpi,
      loadFacets,
      loadDetail,
      refresh,
      applyFilter,
      setPlanVersion,
      setFilter,
      clearFilter,
      setPage,
      reset
    }
  },
  {
    // ⚠️ **只持久化列偏好**：本页其余 state（列表、筛选、版本）都是「当前会话事实」，
    //   落盘会让下次开页先看到上次的旧列表/旧版本 ⇒ 只 pick 一个键。
    persist: {
      pick: ['columnPrefs'],
      storage: localStorage
    }
  }
)
