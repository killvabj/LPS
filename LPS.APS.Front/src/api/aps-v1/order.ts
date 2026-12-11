/**
 * APS V1 4号位 — 订单 / 需求计划查询 API
 *
 * @owner 5号位（Pegging / Task 等运行结果的真 Owner 是 2号位，5号位只做查询接入与 DTO 封装）
 * @see 冻结 `06 v1.38 §7.2`「5号位向4号位提供：订单/需求计划」
 *
 * 端点（`OrderQueryController.cs`）：
 *  - `GET /api/order-query`                  列表（**服务端分页**，返 `PageResult<OrderListItemDto>`）
 *  - `GET /api/order-query/summary`          订单状态聚合
 *  - `GET /api/order-query/{orderId:long}`   详情（order / pegging / tasks）
 *
 * 三个端点的 `planVersionId` 全部必填 —— 漏传一律 `code=400 "planVersionId is required"`（实测）。
 *
 * 本模块**不再有 mock 分支**：原订单 mock 桩建立在一份自拟 DTO 上（工厂 `F-SUZ-01`、产品族
 * `INJECTION`、客户 `CUST-001` 全是编的），与 dev 实库零重合；mock 模式下本页直接空态。
 *
 * 2026-11-18：新增 `getPool()`（P09 选单池）——依据 5号位 2026-11-18《知会C2-P09选单池pool已落码》
 *   （r14268～r14270）；新老判据=ACTIVE PV 参与关系，**禁按创建时间/单号前缀猜**。
 *
 * 2026-11-21（依据《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4 P02）：
 *   `OrderQuery` 补 `riskLevel` 后，订单页开始用**交付判定筛选**（按期/延期/未判定）
 *   ⇒ 列表与 `delivery-kpi` 共用同一套 `query`，两边口径天然一致。
 *
 * 2026-11-23（依据 5号位《2026-11-23 复函4号位-P02四缺》A5/A6）：
 *   `orderType` / `materialType` 两筛参已由后端补进**列表/COUNT/summary/facets/delivery-kpi 同一 WHERE**
 *   ⇒ `OrderQuery` 补两参后 `{ ...query }` 原样透传即可，分区卡（PI/SO、FG/WIP）可**精确回筛**；
 *   列表行另增 `materialType`（A6）。
 *
 * 2026-11-23：新增 `getFacets()`（`GET /api/order-query/facets`，dev 实测 200）
 *   ⇒ 订单页「产品族」筛选下拉按 `productFamilyCodes` 收窄（不再列主数据 53 项全量）。
 *
 * 2026-11-29（依据 5号位《知会4号位-需求与供给页物料大分类改仓库类型…》§一，落码 r14512）：
 *   `getDeliveryKpi` 增第二个参 `partitionBy`（`material` 默认 ／ `warehouse` 仓库类型分区）
 *   ⇒ 交付 KPI 的分区维度由「物料大分类」改为「仓库类型」；后端未落该批时该参被忽略、响应无回显。
 *
 * 2026-11-30：`getTree` 增 **`skipNodes` / `takeNodes`**（R6-② 节点分页）
 *   —— 依据 5号位-2026-11-30-复函4号位-订单树500回归认账已热修_逐字串字面n确系我方错_
 *      同批落R6-2节点分页按识字形状_R3R4接回告收讫_4件候提交.md §二（落码 r14542～r14544）：
 *   分页**只作用于 `nodes[]`**（深度序 depth, taskId；takeNodes ≤500，0/不传＝首页 500）；
 *   `edges[]`/`demands[]` 仍一次给全（caps 照旧）⇒ 边表的节点号解析必须由面板**跨页累积**。
 *
 * 2026-12-02：新增 **`getBomStructure`**（`GET /api/order-query/{orderId}/bom-structure`）
 *   —— 依据 0号位 2026-12-01《BOM三层方案核证裁定与分段实施回执 v1.0》§二（**批准层①受控只读**）
 *      ＋ 5号位 2026-12-01《层①受控只读实施回执》§二/§三（落码 r14588～r14592）：
 *   本 PV **正式绑定的** BOM 结构树（当前计划版本采用）——唯一绑定链 `OrderBomRequestLink(RESOLVED)`；
 *   **不是 Demand 逐层需求树**；`qtyBasis` 固定注记「BOM结构倍率（非本PV需求净量）」；
 *   状态 `OK`/`NO_LINK`/`NO_BOM`/`AMBIGUOUS`/`QUERY_ERROR` 严格分列；Scope 同 tree（域/厂 fail-closed）。
 *
 * 2026-12-02：订单页**慢端点超时 30s → 60s**（list / summary / delivery-kpi / facets）。
 *   成因实测（dev，同一 URL）：
 *     · 直连后端**单发**：list 2.4s / summary 3.5s / delivery-kpi 3.6s / facets 4.0s；
 *     · **并发四发**（页面一次筛选变更就四发）：总 13.5s，list 13.5s、delivery-kpi 13.2s
 *       ⇒ 慢在**后端并发争用**，不在 vite 代理、不在前端。
 *   ⇒ 30s 默认超时余量不足一半，机器一忙就可能真超时：axios 1.7.9 走 `xhr.timeout`，
 *     **超时由浏览器 abort** ⇒ DevTools 那一行显示「(已取消)」0.0 kB（不是 HTTP 错误码），
 *     页内同时出「加载失败：请求超时，请稍后重试」。
 *   ⇒ 前端只兜超时（放宽到 60s，慢就是慢，别变成「已取消」）；**根治要 5号位 优化查询**。
 *
 * 2026-12-03：**计划版本可见性门**（依据 5号位 2026-12-03《P02 只读池化入口已上线，请复验四发并发…》
 *   §五，PV 可见性门 r14678）：
 *   - 后端把 P02 四端点（列表 / `summary` / `delivery-kpi` / `facets`）的**纯读调用点**迁到池化入口
 *     （r14672）⇒ 成功响应的**键面/形状逐字不变**（前端零改动）。
 *   - 新增一条**错误路径**：**非 ACTIVE/ARCHIVED** 的计划版本 ⇒ **409 + 原因**
 *     （如「计划版本正在生成（BUILDING），暂不可查看」），**不再返回半截数据**。
 *     ⇒ 前端把它当**版本态**（照 message 原文说明、**不重试**），不当网络错误（见 store `versionBlocked`）。
 *   - ⚠️ 本批**只盖上面四个端点**：`/{id}` 详情、`/{id}/tree`、`/pool`、`bom-structure`、`stage-plan`
 *     **未加门**（后端 §五明说未覆盖）⇒ 那几个端点的错误语义不变。
 *
 * 2026-12-05：**BOM 结构树补定位键/关联键/需求厂/三注记**（依据 5号位 2026-12-05
 *   《致4号位-P02P03三层展示接口合同_定位关联键与数量语义与空态 v1.0》§二；后端已入库 **r14753/r14754**，
 *   dev 实测有值：订单 14701238／PV 999692 ⇒ 节点带 `nodeKey`/`mergedDemandKey`/`demandFactoryBasis`）：
 *   - 节点六键：`nodeKey`（结构行定位键）／`mergedDemandKey`（合并需求关联键）／`demandFactoryCode`
 *     ＋`demandFactoryId`／`demandFactoryBasis`／`demandFactoryEdgeRaw`。
 *   - 结果三注记：`nodeKeyBasis`／`mergedDemandKeyBasis`／`supplyLedgerBasis`（**原样展示，不得改称**）。
 *   - ⚠️ **键面变了、形状没变** ⇒ 本方法**零改动**（DTO 侧补字段即可）。
 */

import { apsHttp } from './http'
import type {
  DeliveryKpiResultDto,
  KpiPartitionBy,
  OrderBomStructureResultDto,
  OrderDetailDto,
  OrderFacetsDto,
  OrderListItemDto,
  OrderListPageResult,
  OrderPoolQuery,
  OrderPoolResultDto,
  OrderQuery,
  OrderStagePlanResultDto,
  OrderSummaryDto,
  OrderTreeResultDto
} from './types'

/**
 * 订单页**慢端点**的单请求超时（ms）
 *
 * ⚠️ 2026-12-02：实例默认超时是 30s，订单页这批查询**并发**打过去实测 13.5s
 *   （同一 URL **单发**只要 2.4s ⇒ 慢在并发争用，不在代理、不在前端）。
 *   ⇒ 30s 默认超时余量不足一半，机器一忙（别的标签页/并行探针/后端 GC）就可能真超时：
 *   axios 1.7.9 走 `xhr.timeout`，**超时由浏览器 abort** ⇒ DevTools 里那一行显示
 *   「(已取消)」0.0 kB（不是 HTTP 错误码），页内同时出「加载失败：请求超时，请稍后重试」。
 *   ⇒ 这几个端点单独放宽到 60s：后端慢只是慢，不会变成「已取消」+页面报错。
 *   ⚠️ 根因在后端（并发争用），前端只能兜住超时；根治要 5号位 优化查询。
 */
const ORDER_PAGE_TIMEOUT_MS = 60000

export const orderApi = {
  /** 订单列表（服务端分页）
   *
   * 分页参数用 `pageIndex`(1 起) / `pageSize`；后端 `pageSize>0` 时优先于 `skip/take`。
   * 2026-10-17 起：`>200` **夹到 200**、`<=0` → 50（原来是越界静默回落 50，5号位 已修）。
   * 前端仍自夹 ≤200 作双保险，见 store。
   */
  async list(query: OrderQuery): Promise<OrderListPageResult<OrderListItemDto>> {
    return apsHttp.get<OrderListPageResult<OrderListItemDto>>({
      url: '/api/order-query',
      params: { ...query },
      // 查不动时**留在页内**（页面已有「加载失败：…」错误条）——
      // 整页跳 /500 会把用户已填的筛选、勾选、页码全丢掉。
      // 5号位 2026-10-31 回执 §六-2 支持前端这么改。
      noErrorRedirect: true,
      // ⚠️ 与另外三个端点一致：**不弹全局 toast**（2026-12-03）——
      //   ① 可见性门的 409 是**版本态**（这一版当前读不了），弹红色错误 toast 会被读成系统故障，
      //      页内已有专门提示位照后端 message 说；
      //   ② 列表失败由页内错误条呈现，toast 与它重复。
      silent: true,
      timeout: ORDER_PAGE_TIMEOUT_MS
    })
  },

  /** 订单详情（含 Pegging 承接 + 生产任务）
   *
   * ⚠️ `planVersionId` 必填 —— 后端 `[FromQuery] int planVersionId` 无默认值，
   * 漏传得到 400，页面 Drawer 会整块空。
   */
  async getDetail(orderId: number, planVersionId: number): Promise<OrderDetailDto> {
    return apsHttp.get<OrderDetailDto>({
      url: `/api/order-query/${orderId}`,
      params: { planVersionId },
      silent: true,
      // 详情失败在抽屉里显示（`detailError`），不整页跳 /500
      noErrorRedirect: true
    })
  },

  /** 订单状态聚合（顶部 KPI）
   *
   * ⚠️ `planVersionId` 必填 —— `GetSummaryAsync` 首行即 `throw new ArgumentException("planVersionId is required")`。
   *
   * 返回**原始计数**，不做状态名映射：`delayedCount` 是 `FIRST_DELAY + REPEATED_DELAY` 合计，
   * 不是一个叫「延期」的状态；`riskCount` / `unscheduledCount` 前端不消费（见 `OrderSummaryDto` 注释）。
   */
  async getSummary(planVersionId: number): Promise<OrderSummaryDto> {
    return apsHttp.get<OrderSummaryDto>({
      url: '/api/order-query/summary',
      params: { planVersionId },
      silent: true,
      // 聚合失败只让 KPI 整块空态（store 侧处理），不整页跳 /500
      noErrorRedirect: true,
      timeout: ORDER_PAGE_TIMEOUT_MS
    })
  },

  /**
   * 交付 KPI 分区聚合（5号位 2026-11-17 B2，r14250～r14255 已落码；dev 实测 11-17）
   *
   * `GET /api/order-query/delivery-kpi?planVersionId=…&<与列表同名同义的筛选参数>[&partitionBy=…]`
   *
   * ⚠️ **筛选参数与列表端点同名同义**（含 `riskLevel`）⇒
   *   「统计随筛选走」是端点自带的语义，前端把同一套 `query` 原样传下去即可。
   *   2026-11-21：订单页开始用 `riskLevel`（交付判定：按期/延期/未判定）⇒
   *   列表与 KPI 用同一套 `query`，两边口径天然一致。
   * ✅ 2026-11-23（5号位 复函 A5）：`orderType` / `materialType` 两筛参已落码（与本端点同一 WHERE）
   *   ⇒ SO/PI 分区卡与 FG/WIP 分区卡的数字可**精确回筛**列表（点卡与 KPI 同集合）。
   * ⚠️ 越权校验同规：`factoryCode` / `domainKey` 越界 ⇒ 403（与列表一致）。
   *
   * ✅ 2026-11-29（5号位 知会 §一，落码 r14512）：增参 **`partitionBy`**
   *   （`material` 默认＝原 FG/WIP 口径 ／ `warehouse`＝仓库类型分区；非法值后端 400），
   *   响应回显 `partitionBy`；`partitionBy=warehouse` 时行分区键落 `warehouseCategory`。
   *   ⚠️ 后端**未落该批**时（运行侧未重建）该参被忽略、响应无回显 ⇒ 页面据此判「维度不可用」。
   */
  async getDeliveryKpi(
    query: OrderQuery,
    partitionBy?: KpiPartitionBy
  ): Promise<DeliveryKpiResultDto> {
    return apsHttp.get<DeliveryKpiResultDto>({
      url: '/api/order-query/delivery-kpi',
      params: { ...query, partitionBy },
      silent: true,
      // 聚合失败只让 KPI 整块空态（store 侧处理），不整页跳 /500
      noErrorRedirect: true,
      timeout: ORDER_PAGE_TIMEOUT_MS
    })
  },

  /**
   * 筛选候选（`GET /api/order-query/facets`）
   *
   * 用途 = **筛选框候选**（产品族下拉按它收窄），不是统计面板。
   *
   * ⚠️ **随筛选走**（dev 实测 2026-11-23）：带 `productFamilyCode=CYL` ⇒ 六维全空；
   *   带 `orderType=SALES_ORDER` ⇒ 计数 10247 → 2646。
   *   ⇒ 调用方取「产品族候选」时须**剔除自身那一维的筛选**，否则选中即塌缩成只剩自己。
   *
   * ⚠️ `productFamilyCodes` 的值 = `ProductFamily.Code` 真族码（`FRL` 等），
   *   与 RBAC 业务范围字典那套占位大族（`INJECTION`/`ASSEMBLY`/`TEST`）**不是同一套值**。
   *
   * 2026-11-29：facets 增两维（5号位回执 §三 R3，落码 r14533～r14535）——
   *   `orderTypes`（PRODUCTION_INSTRUCTION／SALES_ORDER）与 `warehouseCategories`（**显示串**）。
   *   ⚠️ 调用方取这两维候选时须**剔除自身那一维的筛选**（自锁），已在 store `loadFacets` 里做。
   */
  async getFacets(query: OrderQuery): Promise<OrderFacetsDto> {
    return apsHttp.get<OrderFacetsDto>({
      url: '/api/order-query/facets',
      params: { ...query },
      silent: true,
      // 候选取不到只让下拉退回主数据全量，不整页跳 /500
      noErrorRedirect: true,
      timeout: ORDER_PAGE_TIMEOUT_MS
    })
  },

  /**
   * 订单完整树（**5号位 2026-11-17 B3/B4**，r14260～r14262 已落码并上 dev）
   *
   * `GET /api/order-query/{orderId}/tree?planVersionId=…`
   *
   * ⚠️ **P02 行展开与 P03 深链共用本端点**（不建第二套）：同一树、同一数据、同一正式 PV。
   * ⚠️ `planVersionId` 必填（漏传 ⇒ 真 400「planVersionId 必填」）。
   * ⚠️ 200 体内有**两个分态**，别当错误处理：
   *   `found=false`（订单不在该 PV）／`scopeDenied=true`（域外/工厂外，越权 fail-closed）。
   *
   * 2026-11-29：补 `keyword`（**服务端深层检索**，5号位 2026-11-23 复函 §一.3）：
   *   服务端**全闭包**匹配任务号 / 物料码名 / 部门 / 单据号，**不受 500/1500/500 三段截断**影响
   *   ⇒ 命中数 `keywordHitCount` 与命中行 `keywordHits[]` 是**全范围**口径，
   *   与页面上「已加载 N（上限…）」那一段**不是同一个数**，两者都要摆出来。
   *
   * 2026-11-30：补 **R6-② 节点分页** `skipNodes`/`takeNodes`（5号位-2026-11-30-复函4号位
   *   《订单树500回归认账已热修_同批落R6-2节点分页按识字形状…》§二，落码 r14542～r14544）：
   *   - 只对 **`nodes[]`** 按**深度序（depth, taskId）**切页；`takeNodes ≤ 500`，0/不传＝首页 500；
   *   - `nodesTotal` 恒为**全闭包计数**（不随页码变）；`nodesTruncated` 语义变为「**本页之外仍有节点**」；
   *   - `edges[]` / `demands[]` 及各自 Total/旗位**不随节点页码变化**（caps 照旧一次给全）
   *     ⇒ 边表跨页解析节点号要靠前端**跨页累积索引**（面板里做），不能只看当前页。
   */
  async getTree(
    orderId: number,
    planVersionId: number,
    keyword?: string,
    skipNodes?: number,
    takeNodes?: number
  ): Promise<OrderTreeResultDto> {
    return apsHttp.get<OrderTreeResultDto>({
      url: `/api/order-query/${orderId}/tree`,
      params: {
        planVersionId,
        keyword: keyword || undefined,
        skipNodes: skipNodes || undefined,
        takeNodes: takeNodes || undefined
      },
      silent: true,
      // 取不到在面板里就地说明（分态/截断/空树各有各的说法），不整页跳 /500
      noErrorRedirect: true
    })
  },

  /**
   * **Stage 级计划**（P02/P03 的 Stage 表；2026-11-30 新增）
   *
   * `GET /api/order-query/{orderId}/stage-plan?planVersionId=`
   * 依据 5号位-2026-11-30-复函4号位《结构收口五问回执》§一（落码 r14545～r14549）。
   *
   * ⚠️ 粒度＝**阶段 × 生产部门**；计划起止由**后端聚合**（min/max）——
   *   前端**不把 Task 聚合成 Stage**（稿 v0.2 §P02 第 170 行绝对边界）。
   * ⚠️ 与 tree **同 Scope 校验**（域/工厂 fail-closed）：`scopeDenied` / `found=false` 是业务分态，不是错误。
   */
  async getStagePlan(orderId: number, planVersionId: number): Promise<OrderStagePlanResultDto> {
    return apsHttp.get<OrderStagePlanResultDto>({
      url: `/api/order-query/${orderId}/stage-plan`,
      params: { planVersionId },
      silent: true,
      noErrorRedirect: true
    })
  },

  /**
   * **BOM 结构树（当前计划版本采用）**（2026-12-02 新增）
   *
   * `GET /api/order-query/{orderId}/bom-structure?planVersionId=&skipNodes=&takeNodes=`
   * 依据 0号位 2026-12-01《BOM三层方案核证裁定与分段实施回执 v1.0》§二（**批准层①受控只读**）
   *   ＋ 5号位 2026-12-01《层①受控只读实施回执》§二/§三（落码 r14588～r14592）。
   *
   * ⚠️ **这不是 Demand 逐层需求树**：结构行定位键是 `path`（`BatchNo+RequestDetailId+Path`），
   *   **不是** LogicalDemandKey；`quantity` 是 **BOM 结构倍率**（`qtyBasis` 固定注记），**不是**需求量。
   * ⚠️ `planVersionId` 必填；`skipNodes`/`takeNodes` 只切 `nodes[]`（`nodesTotal` 是全子树计数，不随页变）。
   * ⚠️ 200 体内有**多个分态**（`OK`/`NO_LINK`/`NO_BOM`/`AMBIGUOUS`/`QUERY_ERROR` ＋ `scopeDenied`），
   *   都是**业务分态不是错误** ⇒ 前端分开说，禁合并成一句「无 BOM」。
   *
   * 2026-12-05：节点另带**定位键/关联键/需求厂六键**、结果另带**三注记**
   *   （依据 5号位 2026-12-05 三层展示接口合同 §二，后端 r14753/r14754）⇒ **端点与形状零改动**。
   */
  async getBomStructure(
    orderId: number,
    planVersionId: number,
    skipNodes?: number,
    takeNodes?: number
  ): Promise<OrderBomStructureResultDto> {
    return apsHttp.get<OrderBomStructureResultDto>({
      url: `/api/order-query/${orderId}/bom-structure`,
      params: {
        planVersionId,
        skipNodes: skipNodes || undefined,
        takeNodes: takeNodes || undefined
      },
      silent: true,
      // 取不到在面板里就地说明（各状态各有各的说法），不整页跳 /500
      noErrorRedirect: true
    })
  },

  /**
   * P09 选单池（**5号位 2026-11-18 知会C2**，r14268～r14270 已落码）
   *
   * `GET /api/order-query/pool?planVersionId=&participation=&keyword=&orderType=&pageIndex=&pageSize=`
   *
   * 判据 = v0.2 §P09 原文「当前真实 FULL/ACTIVE ＋ 合法根订单参与关系」：
   *   `scheduled`（在 ACTIVE PV 装载集＝老订单，场景 5/6）／`fresh`（不在＝新订单，场景 1/2）／`all`。
   *   **禁 CreatedAt / 单号前缀猜新老** ⇒ 前端不做本地判新老，只翻后端给的参与位。
   *
   * ⚠️ `planVersionId` 必填（≤0 ⇒ 真 400「planVersionId 必填」）。
   * ⚠️ `participation` 非法值 ⇒ 真 400（后端 `ArgumentException`）⇒ 前端只发三个合法值。
   * ⚠️ 200 体内有**三个分态**，别当错误处理：
   *   `versionExists=false`（版本不存在）／`scopeDenied=true`（域越权）／
   *   `noActiveNote`（PV 非 ACTIVE 或域字典缺族归属 ⇒ **显示注记，不是空列表**）。
   */
  async getPool(query: OrderPoolQuery): Promise<OrderPoolResultDto> {
    return apsHttp.get<OrderPoolResultDto>({
      url: '/api/order-query/pool',
      params: { ...query },
      silent: true,
      // 取不到在面板里就地说明（分态各有各的说法），不整页跳 /500
      noErrorRedirect: true
    })
  }
}
