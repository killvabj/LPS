/**
 * APS V1 4号位 — Supply/Pegging 追溯 API（5号位 只读查询接入）
 *
 * 端点（`PeggingTraceController`）：
 *  - `GET /api/pegging-trace`               列表（bare 数组，**无 total**，skip/take）
 *  - `GET /api/pegging-trace/count`         **筛选后总条数**（5号位 2026-11-14 落码，形状 B）
 *  - `GET /api/pegging-trace/summary`       汇总（总数 + 两类分布；`items` 恒空）
 *  - `GET /api/pegging-trace/unresolved`    **未闭合结果**（2026-11-30 4号位件 P07-R4；独立表）
 *  - `GET /api/pegging-trace/unresolved/count` 未闭合结果总数（同上）
 *  - `GET /api/pegging-trace/supplies`      **供给清单（服务端归组）**（2026-12-01 R13/R15）
 *  - `GET /api/pegging-trace/supplies/count` 供给来源总数（同上）
 *  - `GET /api/pegging-trace/demands`       **需求级读面**（2026-12-01 R21-③；支持批量 rootOrderIds）
 *  - `GET /api/pegging-trace/materials`     **物料候选**（2026-12-01 R18；类级 aps.plan.view）
 *
 * 职责边界：5号位只读 `PeggingSupplyAllocation`，不重算 Allocation。本页同样只读、零写调用。
 * 本模块**没有 mock 分支** —— 页面上的每个数字都必须来自真实端点。
 *
 * ⚠️ 订单查询为什么走**列表端点**而不是 `GET /api/pegging-trace/order/{orderId}`：
 *   专用端点只认订单 Id、不带其它筛选条件 ⇒ 用户「按订单查 + 按物料筛」要发两次请求、
 *   再在前端合并，口径容易打架。列表端点的 `orderNo`（LIKE 命中 RootOrderNo/CurrentOrderNo）
 *   与 `rootOrderId`（精确）与其它筛选项**同一条 WHERE**，一次请求即可取全该订单的行
 *   （take 上限 500，取满时页面提示可能未取全）。
 *
 * 2026-12-01：接 **P07-R4 未闭合结果**读面（依据稿 v0.2 §4 P07 第 235 行 +
 *   5号位 2026-11-30 4号位件 P07-R4 落码）：新增 `unresolved` / `unresolvedCount`
 *   两个方法（`GET /api/pegging-trace/unresolved` 与 `/unresolved/count`）。
 *   ⇒ 这类事实是「非正式、非承诺」结果，页面单列一个页签，**不与正式 Supply 混表**。
 *
 * 2026-12-01：接 **供给清单服务端归组**读面（依据 5号位 2026-12-01
 *   《复函4号位：P07 五项回执》§一 **P07-R13** 落码）：新增 `supplies` / `suppliesCount`
 *   两个方法（`GET /api/pegging-trace/supplies` 与 `/supplies/count`）。
 *   ⇒ 供给清单主表改由后端归组（一行＝一个来源，覆盖全部来源），
 *     前端**不再**用「前 200 笔窗口」在前端重算来源。
 *   ⇒ 列表端点同时认 **`supplySourceKey`**（来源级下钻，库存类也能下钻）。
 *
 * 2026-12-01（本轮七）：按 5号位同日两份回执改三处读面
 *   （依据《P07 筛选区 v1.3 与供给清单 v1.4 回执》**R15/R18/R21-③/R21-④/R22** 与
 *    《P07 运行侧两问回执》**§三 Q3 / §四 Q6**）：
 *   ① **`/supplies` 响应改包装对象** `{planVersionId, total, items[]}`（R15 / Q3 定稿）
 *      ⇒ `supplies()` 统一解包成 `{ items, total }`；**dev 旧构建仍是裸数组** ⇒ 两种形状都认
 *      （旧构建下 `total` 取不到 ⇒ 由 `suppliesCount()` 补，两者同一 WHERE）。
 *   ② 新增 **`demands()`**（`GET /api/pegging-trace/demands`）：需求级读面，
 *      **支持逗号多值 `rootOrderIds` 批量**（Q6：12 单一次 181ms，对照逐单 2.34s×12≈28s）。
 *   ③ 新增 **`materials()`**（`GET /api/pegging-trace/materials`）：物料候选（R18，
 *      类级 `aps.plan.view`、约 1.0s ⇒ **前端必须加防抖 + 最短 2 字符**）。
 *
 * 2026-12-02：`/supplies` 慢（22.96s）的定因与修复**对前端零改动**
 *   （依据 5号位 2026-12-02《P07 供给清单聚合 22.96 秒定因与修复》回执）：
 *   - 根因＝SQL 侧对**聚合列**做 `ORDER BY` 再加 `OFFSET/FETCH`（全列拖成 23s）；
 *     去掉排序即 1.28s，加 `COUNT(*) OVER()` 即 **1.41s** ⇒ 修法＝**去 SQL 侧排序分页、
 *     改进程内排序＋分页**（排序键 `AllocatedQtySum DESC, SupplySourceKey ASC`，与旧版一致）。
 *   - ⇒ **契约形状不变**（`{planVersionId,total,items[]}`）、`skip`/`take` 语义不变（`take` ≤500）
 *     ⇒ 本模块**不改**：前端**不发任何排序参数**、**不做本地排序**、**不用本地分页**
 *     （页面顺序＝后端返回顺序＝与旧版同键同序）⇒ 前端零改动。
 */

import { apsHttp } from './http'
import type {
  PeggingDemandListDto,
  PeggingDemandRowDto,
  PeggingMaterialCandidateDto,
  PeggingMaterialQuery,
  PeggingTraceCountDto,
  PeggingTraceDto,
  PeggingTraceQuery,
  PeggingTraceSummaryDto,
  PeggingUnresolvedQuery,
  PeggingSupplyGroupDto,
  PeggingSupplyListDto,
  PeggingSupplyQuery,
  UnresolvedSupplyResultDto
} from './types'

export const peggingTraceApi = {
  /** 分配列表（服务端分页，后端 ORDER BY AllocationSequence） */
  async list(query: PeggingTraceQuery): Promise<PeggingTraceDto[]> {
    return apsHttp.get<PeggingTraceDto[]>({
      url: '/api/pegging-trace',
      params: { ...query },
      silent: true
    })
  },

  /**
   * 筛选后的总条数（5号位 2026-11-14 落码，形状 B）
   *
   * - 端点：`GET /api/pegging-trace/count?<与列表完全相同的筛选参数>` ⇒ `{ total }`
   * - WHERE 文本与列表**同源单源**（筛选谓词 + 数据范围谓词）⇒ 对受限账号也是真值
   *   （dev 2026-11-14 实测：pmc 计 17,181 ＝ 其列表真实行数；admin 73,375 ＝ summary）。
   * - 不带 skip/take（计数端点不翻页）。
   */
  async count(query: PeggingTraceQuery): Promise<number> {
    const filters: PeggingTraceQuery = { ...query }
    delete filters.skip
    delete filters.take
    const r = await apsHttp.get<PeggingTraceCountDto>({
      url: '/api/pegging-trace/count',
      params: { ...filters },
      silent: true
    })
    return r?.total ?? 0
  },

  /** 该版本的分配汇总（**本账号可见**口径，不随列表筛选变化） */
  async summary(planVersionId: number): Promise<PeggingTraceSummaryDto> {
    return apsHttp.get<PeggingTraceSummaryDto>({
      url: '/api/pegging-trace/summary',
      params: { planVersionId },
      silent: true
    })
  },

  /**
   * **未闭合结果**（5号位 2026-11-30 4号位件 P07-R4 落码）
   *
   * - 端点：`GET /api/pegging-trace/unresolved?planVersionId=&materialCode=&category=&skip=&take=`
   * - 源＝`APS_UnresolvedCrossFactorySupplyResult`（**独立表**）：规划占位 / 跨域 SH 缺 /
   *   未闭合净量等**非承诺**事实 ⇒ 页面**单列一个页签**呈现，不与正式 Supply / Allocation 混表。
   * - 数据范围＝**目标厂**（`TargetFactoryId → Factory.Code` IN 授权集，空集 fail-closed）。
   */
  async unresolved(query: PeggingUnresolvedQuery): Promise<UnresolvedSupplyResultDto[]> {
    return apsHttp.get<UnresolvedSupplyResultDto[]>({
      url: '/api/pegging-trace/unresolved',
      params: { ...query },
      silent: true
    })
  },

  /** 未闭合结果总数（与 `unresolved` 同名同义参数、同一 WHERE） */
  async unresolvedCount(query: PeggingUnresolvedQuery): Promise<number> {
    const filters: PeggingUnresolvedQuery = { ...query }
    delete filters.skip
    delete filters.take
    const r = await apsHttp.get<PeggingTraceCountDto>({
      url: '/api/pegging-trace/unresolved/count',
      params: { ...filters },
      silent: true
    })
    return r?.total ?? 0
  },

  /**
   * **供给清单（服务端归组）**：一行＝**一个供给来源**（5号位 2026-12-01 复函 P07-R13 落码）
   *
   * - 端点：`GET /api/pegging-trace/supplies`（与列表**同一 WHERE 单源**，筛选参数全同）
   * - 一行＝一个来源：有来源单据号 ⇒ `DOC:类型|厂|单号`；无 ⇒ `MAT:类型|厂|物料`
   *   ⇒ **来源身份由后端给**，前端不自拼。
   * - 实测（PV 999692）：来源 **53,429** 个 / 分配 **767,999** 笔（覆盖全部来源，
   *   不再是前端窗口那几百笔的子集）。
   *
   * ---- 2026-12-01（本轮七）：响应形状定稿为**包装对象**（R15 / Q3）----
   *   `{ planVersionId, total（来源数）, items: [...] }`
   *   ⚠️ **dev 旧构建（r14568～r14571）返回裸数组** ⇒ 这里**两种形状都认**，
   *     统一解包成 `{ items, total }`；旧构建下 `total` 为 null ⇒ 由 `suppliesCount()` 补
   *     （两个端点同一 WHERE ⇒ 口径一致）。
   *
   * ⚠️ **超时放宽到 90s**（2026-12-01 dev 实测）：该端点**一次请求就要 26.4s**
   *   （take=10 / 50 同为 26s ⇒ 耗时在**归组排序**上，不在返回行数上）。
   *   回执称「`ORDER BY SUM(...)` 放派生表外层 ⇒ 1.05s」，dev 上并未生效（26.4s 正好
   *   落在回执说的**同一 SELECT 内排序**那条 25.4s 慢计划上）⇒ 默认 30s 会**误判失败**
   *   （页面表现成空表，比报错更坏）。已去函 5号位，后端修好前先放宽超时。
   *   （5号位 2026-12-01 运行侧回执 §二：dev 重建到 ≥r14576 后同一条 SQL 生产库 1.25s。）
   */
  async supplies(
    query: PeggingSupplyQuery
  ): Promise<{ items: PeggingSupplyGroupDto[]; total: number | null }> {
    const raw = await apsHttp.get<PeggingSupplyGroupDto[] | PeggingSupplyListDto>({
      url: '/api/pegging-trace/supplies',
      params: { ...query },
      silent: true,
      // ⚠️ 取数失败**不跳 /500**（页面自己有错误位；跳了会丢掉用户已填的筛选）
      noErrorRedirect: true,
      timeout: 90000
    })
    // 旧构建＝裸数组；新构建＝包装对象 ⇒ 两种都认
    if (Array.isArray(raw)) return { items: raw, total: null }
    const items = raw?.items ?? []
    const total = typeof raw?.total === 'number' ? raw.total : null
    return { items, total }
  },

  /** 供给清单的来源总数（与 `supplies` 同参数、同一 WHERE）
   *  ⚠️ 同上：与列表并行发 ⇒ 同一个 90s 超时（否则列表还在跑、计数先被判失败）。
   *  ⚠️ 新构建的 `/supplies` 响应**自带 `total`** ⇒ 这个端点只在旧构建（无 total）时兜底。 */
  async suppliesCount(query: PeggingSupplyQuery): Promise<number> {
    const filters: PeggingSupplyQuery = { ...query }
    delete filters.skip
    delete filters.take
    const r = await apsHttp.get<PeggingTraceCountDto>({
      url: '/api/pegging-trace/supplies/count',
      params: { ...filters },
      silent: true,
      noErrorRedirect: true,
      timeout: 90000
    })
    return r?.total ?? 0
  },

  /**
   * **需求级读面**（5号位 2026-12-01 复函 **R21-③** 落码；端点 `GET /api/pegging-trace/demands`）
   *
   * - 一行＝**一个「根订单 × 物料」需求**；`demandQty`＝MAX、`allocatedQtySum`＝SUM、
   *   `gapQty`＝MAX−SUM（**组级**缺口）、`coverageComplete`＝服务端按全 PV 聚合 ⇒ 真值。
   * - **批量 `rootOrderIds`**（逗号多值；Q6）：12 单一次 **181ms**
   *   （对照逐单 `rootOrderId` 2.34s × 12 ≈ 28s）⇒ 展开一个来源时一次调完。
   * - ⚠️ **零承接需求读不出来**（R21-③b）：PSA 只有「已分配」的行 ⇒ 需求全域待 0号位 裁 Demand 实体。
   */
  async demands(
    query: PeggingTraceQuery
  ): Promise<{ items: PeggingDemandRowDto[]; total: number | null }> {
    const raw = await apsHttp.get<PeggingDemandListDto | PeggingDemandRowDto[]>({
      url: '/api/pegging-trace/demands',
      params: { ...query },
      silent: true,
      // ⚠️ 端点未部署时是 404/501 ⇒ 页面要能自己降级，不能整页跳 /500
      noErrorRedirect: true
    })
    if (Array.isArray(raw)) return { items: raw, total: null }
    const items = raw?.items ?? []
    const total = typeof raw?.total === 'number' ? raw.total : null
    return { items, total }
  },

  /**
   * **物料候选**（5号位 2026-12-01 复函 **R18** 落码；端点 `GET /api/pegging-trace/materials`）
   *
   * - `search`（模糊）＋ `limit`（后端上限 200）⇒ 返回 `code` / `name` / `uom`。
   * - 权限**类级** `aps.plan.view` ⇒ 本页账号读得到（此前两处物料端点挂的是
   *   `aps.setup.view` / `aps.manual_eta.view` ⇒ 候选一直是空的）。
   * - ⚠️ `Material` LIKE 全扫约 **1.0s** ⇒ **调用方必须加防抖 + 最短 2 字符**，不许逐行调用。
   */
  async materials(query: PeggingMaterialQuery): Promise<PeggingMaterialCandidateDto[]> {
    const raw = await apsHttp.get<PeggingMaterialCandidateDto[] | { items?: unknown }>({
      url: '/api/pegging-trace/materials',
      params: { ...query },
      silent: true,
      noErrorRedirect: true
    })
    if (Array.isArray(raw)) return raw
    const items = (raw as { items?: unknown })?.items
    return Array.isArray(items) ? (items as PeggingMaterialCandidateDto[]) : []
  }
}
