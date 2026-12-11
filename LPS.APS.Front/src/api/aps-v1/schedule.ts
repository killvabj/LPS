/**
 * APS V1 4号位 — 排程查询 API
 *
 * 接口路径与 LPS.APS.Web/Controllers/ScheduleController.cs 一致：
 *  - GET /api/schedule/versions?take=30
 *  - GET /api/schedule/gantt/{planVersionId}
 *  - GET /api/schedule/gantt/{planVersionId}/buckets（资源×时间桶聚合；5号位 2026-10-30 r13972）
 *  - （`GET /api/schedule/summary/{planVersionId}` 本前端**仍不调用**。截至 2026-10-19 dev 实测
 *     端点健康（HTTP 200、`versionExists`/`scopeDenied` 随 5号位 §2.3 改名一并部署到位），两条不接的理由：
 *       ① 甘特页的 KPI 从甘特体现算，不缺数据源；
 *       ② 🔴 其 `delayedTasks` 的延期口径与甘特体不一致（裸 datetime 比较）：
 *          dev v2 实测 summary 191 / 甘特体 179，差的 12 条正是「交日当天 00:00 之后完工」。
 *          接进来会与页面上显示的延期数自相矛盾。详见 store/aps/schedule.ts 的 loadCurrent 注释
 *          与 types/schedule.ts 的 `ScheduleSummaryDto.delayedTasks`）
 *
 * mock 切换：VITE_USE_MOCK=true 时返回 fixture，否则走真实后端
 *
 * 2026-11-29：`getTasks` 补 `operationCodes`（逗号串）
 *   （依据 5号位-2026-11-23-复函4号位-九函逐项裁决_下批可落十件.md §一.6：
 *    「`/tasks` 补 `operationCodes`（逗号串，与 `stageCodes` 同形）；`total` 随过滤」）。
 *
 * 2026-11-29：`getGantt` 补 `departmentIds`（逗号串）＋`orderNo`（模糊）
 *   （依据 5号位-2026-11-23-复函4号位-九函批十件落码候提交_键名逐字清单.md §一.9 键 #4：
 *    「`gantt` 补 `departmentIds`（逗号）＋`orderNo`（模糊 EXISTS 不扇出）；
 *      `totalTasks` 随过滤（三消费点同一 `GanttUserFilterTail` 文本）」）。
 *   ⚠️ `departmentIds` 是**逗号串**（后端入参 `string` + `Split(',')`），与 `resourceIds` 的**重复键**
 *      写法不同，两者不可互换（`ScheduleController.GetGantt` 显式拦截 `resourceIds[]`；departmentIds 只认逗号串）。
 *   ⚠️ dev 2026-11-29 实测：`departmentIds=1083` ⇒ totalTasks 13729→163、返回行全部落在该部门 ⇒ 生效。
 *   ⚠️ dev 2026-11-29 实测：`orderNo` 传**任务行自带的订单号**（O20569995）⇒ totalTasks=0（同窗基线 13729）
 *      ⇒ 服务端谓词 `GanttUserFilterTail` 写成 `og.OrderNo LIKE '% ' + @GanttOrderNo + '%'`（多一个空格），
 *      真实订单号里不含「空格+订单号」⇒ 该筛选**恒空**。属 5号位 后端谓词缺陷；前端按契约照传，
 *      待 5号位 去掉 `'% '` 的空格后即生效。
 *   ✅ 2026-12-03：5号位 11-29 回执确认该缺陷**已修并入 r14515**（空格系笔误；另补
 *      `og.PlanVersionId=@Id` 限定 ⇒ 性能根治）⇒ 订单号定位**真命中**（前端未改接线）。
 *
 * 2026-11-29：`getGantt` 的超时**按是否带订单号定位**分档（依据同上 §一.9 键 #4）
 *   - 原先一律 30s（10-12 RC21「后端 gantt 卡死不再拖死前端」的保护）⇒ **带 `orderNo` 时会掐断请求**：
 *     dev 实测（999642，7 天窗）无过滤 2.1s / 部门 1.0s / 订单号 8.2s / **部门＋订单号 44.8s**（都 200）。
 *   - ⇒ 带 `orderNo` 时放宽到 120s（其余仍是 30s）⇒ 慢但正常的服务端响应能回到页面，
 *     而不是被前端掐成「超时」。
 *   ✅ 2026-12-03：**120s 兜底回收为 60s**（后端 r14515 已修 + dev 复测最慢 4.4s，见下方条目）。
 *
 * 2026-12-03：`getTasks` 的 `keyword` **四路** ＋ 超时**按是否带 keyword 分档**
 *   （依据 5号位-2026-12-02-复4号位-P05任务清单keyword补订单号第四路回执_裁只匹配所属订单_
 *   与P04甘特同式EXISTS非LEFTJOIN_实测total10与甘特一致_带keyword请求约9至10秒比旧多2.5秒_
 *   2件候提交.md）：
 *   - **R1 四路**：物料编码 / 物料名称 / 任务号 / **所属订单号**（后端 r14657～r14658 已落码，
 *     第四路走 `EXISTS`（`og.PlanVersionId=@Id AND og.Id=t.OrderId`）⇒ **只匹配所属订单**）。
 *   - **R2 裁定**＝**只匹配所属订单**（不 OR 根订单）⇒ **按顶层订单号检索仍只有
 *     甘特端点 `/gantt?orderNo=` 一条路**（要按根订单找需另立 `rootOrderNo` 参数）。
 *   - **R4 超时**：后端实测**带 keyword 6.8s → 9～10s**（+2.5s）⇒ 前端**带 keyword 放宽到
 *     60s**，其余仍 30s ⇒ 慢但正常的响应不被前端掐成「超时」。
 *   - **R6**：甘特**通用** keyword 本次后端不做（未改 `/gantt` 的 `keyword` 语义）。
 *
 * 2026-12-03：`getGantt` 的**订单号兜底超时 120s → 60s**（回收）
 *   （依据 5号位-2026-11-29-复函4号位-P04H2缺陷认账已修_空格系笔误_修三件套含PV限定_
 *     真单号1命中百分号全命中0.6秒_索引回告_1件候提交-给4号位抄3号位0号位.md §五/尾注）：
 *   - 后端修复入 **r14515**（字面量 `'% '`→`'%'` 笔误改正；性能三件套含**补 `og.PlanVersionId=@Id`**），
 *     「真单号 1 命中、`%` 全命中、三次查询总计 0.6 秒」⇒ 该函明写「贵方 120s 兜底**无需保留**」。
 *   - 前端复测（dev，PV 999692，宽窗 09-01～12-31，订单号取任务行自带号 O20701808）：
 *     **订单号 4.4s（真命中 totalTasks=10）**、订单号+真实部门 1.0s、无过滤 6.5s
 *     ⇒ 最慢组合 < 10s ⇒ 120s 属过度等待，回收为 **60s** 作保险。
 *   - 附带实测：**部署环境**（`http://10.116.2.75:8081`）当前构建**不识别 `orderNo`**
 *     （带不带该参数返回同为 402227 行 ⇒ 参数被忽略）⇒ 该构建下 60s 亦够（实测 4.6s），
 *     但「订单号服务端定位」在部署环境**尚未生效**，部署版本号待后端告知。
 *
 * 2026-12-04：**60s 兜底维持**（5号位-2026-12-04-复4号位-P04H2复验通过收讫_运行侧r号答复…md §二）
 *   - 5号位明确「**120s→60s 我方无异议**」（60s 对实测最坏 10s 仍留 6 倍余量）⇒ **不改档**。
 *   - 同函 §二「生产 8081」行：部署环境当前构建**不识别 `orderNo`**（构建号读不到，
 *     由「带不带该参数返回同为 402227 行」反证）⇒ **需部署侧重建到 ≥ r14690**。
 *     ⇒ 前端加**兜底提示**（说破「订单号定位没有生效」，见 `store/modules/aps/schedule.ts`
 *     的 `isServerOrderFilterIgnored` 与 `views/Aps/Gantt.vue`），**不改接线**：参数照发，
 *     重建后自动生效、不用再改前端。
 */

import { apsHttp, APS_USE_MOCK } from './http'
import { mockGantt, mockVersions } from './__mocks__/fixtures'
import type {
  GanttBucketUnit,
  GanttBucketsDto,
  GanttCursor,
  GanttDataDto,
  PlanVersionSummaryDto,
  ResourceLoadResultDto,
  TaskDetailResultDto,
  TaskListResultDto
} from './types'

/** 任务清单排序键白名单（后端非法值 ⇒ 真 400，禁静默回落） */
const TASK_SORT_KEYS: readonly string[] = [
  'plannedStart',
  'quantity',
  'materialCode',
  'taskNo',
  'id'
]

/** 任务清单页长上限（后端钳 200，前端同钳） */
const TASK_PAGE_SIZE_CAP = 200

export const scheduleApi = {
  /** 计划版本列表（默认 30 条） */
  async getVersions(take = 30): Promise<PlanVersionSummaryDto[]> {
    if (APS_USE_MOCK) return mockVersions.slice(0, take)
    return apsHttp.get<PlanVersionSummaryDto[]>({
      url: '/api/schedule/versions',
      params: { take }
    })
  },

  /** 指定版本的甘特图数据（@owner 5号位 中转 2号位 ScheduleResult）
   *
   * 5号位 2026-10-17 R1 新增可选入参：
   *  - `from` / `to`：按 `PlannedEndTime ≥ from` / `PlannedStartTime ≤ to` 过滤，无计划时间的任务保留；
   *  - `resourceIds`：按资源过滤，空数组 = 不过滤。
   *
   * 5号位 2026-10-29 复函 §二 新增：
   *  - `limit`：单次任务条上限（缺省 8000、上限 20000；**不传也不再返回全量**）；
   *  - 响应新增 `totalTasks`（过滤口径总数）/ `hasMore` / `limit` / `nextAfter` 游标。
   *
   * ⚠️ 甘特页自 10-29 起**一律窗口加载**（始终带 from/to + limit），不再整版本全量。
   *
   * ⚠️ `resourceIds` 必须用**重复键** `resourceIds=1&resourceIds=2`：
   *   dev 实测逗号分隔 422、`resourceIds[]=1` 被静默忽略（反而返回全量）。
   *
   * 2026-10-29 第 1 步：`after`（上一页 `nextAfter` 原样回填）→ 发三元组
   * `afterResourceId` / `afterStartAt` / `afterTaskId`，三参成套才翻页。
   *
   * 2026-11-29：补 P04 H2 两个服务端定位参数
   *  - `departmentIds`：**逗号串**（部门 Id 多值，与 `/tasks` 的 departmentIds 同谓词同口径）；
   *  - `orderNo`：订单号模糊（后端 EXISTS 谓词，不扇出）。
   * 两者都让 `totalTasks`（过滤口径总数）随之变化 ⇒ 页面的「共 N 条」是**过滤后**的数。
   */
  async getGantt(
    planVersionId: number,
    window?: {
      from?: string
      to?: string
      resourceIds?: number[]
      /** P04 H2：部门 Id 逗号串（服务端定位） */
      departmentIds?: number[]
      /** P04 H2：订单号（服务端定位，模糊） */
      orderNo?: string
      limit?: number
      /** 上一页 nextAfter 原样回填；缺省 = 第一页 */
      after?: GanttCursor
      /** 取消信号：切版本 / 切时间窗 / 离开页面时中止上一次请求 */
      signal?: AbortSignal
    }
  ): Promise<GanttDataDto> {
    if (APS_USE_MOCK) return mockGantt(planVersionId)
    // 10-12 RC21：30s 超时保护，dev 后端 gantt/143 第二次卡死不再拖死前端
    // - 兜底：store handleError 接 ApiError，ElMessage 提示；不静默吞
    let params: URLSearchParams | undefined
    if (window) {
      params = new URLSearchParams()
      if (window.from) params.append('from', window.from)
      if (window.to) params.append('to', window.to)
      if (window.limit) params.append('limit', String(window.limit))
      for (const id of window.resourceIds ?? []) params.append('resourceIds', String(id))
      if (window.departmentIds?.length) {
        params.append('departmentIds', window.departmentIds.join(','))
      }
      if (window.orderNo?.trim()) params.append('orderNo', window.orderNo.trim())
      if (window.after) {
        params.append('afterResourceId', String(window.after.resourceId))
        params.append('afterStartAt', window.after.plannedStartTime)
        params.append('afterTaskId', String(window.after.taskId))
      }
    }
    return apsHttp.get<GanttDataDto>({
      url: `/api/schedule/gantt/${planVersionId}`,
      params,
      // 10-12 RC21：30s 超时保护，dev 后端 gantt/143 第二次卡死不再拖死前端
      // ⚠️ 2026-11-29（P04 H2）：**带订单号定位时这个 30s 会掐断请求** ⇒ 单独放宽。
      //   当时 dev 实测（计划版本 999642，7 天窗）：无过滤 2.1s / 部门过滤 1.0s /
      //   订单号过滤 8.2s / **部门＋订单号 44.8s**（均 200）⇒ 45s > 30s ⇒ 请求被前端掐掉
      //   ⇒ 当年放宽到 **120s**。
      // ✅ 2026-12-03（5号位 2026-11-29 回执 §五＋尾注：修复入 **r14515**）**回收 120s 兜底**：
      //   后端修了两处 —— 字面量 `'% '` 空格笔误、补 `og.PlanVersionId=@Id` 限定（真解）⇒ 真单号真命中。
      //   dev 复测（PV 999692，宽窗 09-01～12-31，订单号取任务行自带号 O20701808）：
      //   **订单号 4.4s**（真命中 totalTasks=10）、订单号+真实部门 1.0s、无过滤 6.5s
      //   ⇒ 最慢组合 < 10s ⇒ 分钟级兜底**不再需要**。
      //   仍留 60s 作保险（生产库更慢时的余量），不再按分钟级干等。
      // ⚠️ 2026-12-03 附带实测：**部署环境**（`http://10.116.2.75:8081`）当前构建**不识别 `orderNo`**
      //   （带不带该参数返回同为 402227 行 ⇒ 参数被忽略，非恒空）⇒ 该构建下 60s 同样够用（实测 4.6s），
      //   但「订单号服务端定位」在部署环境**尚未生效**，部署版本号待后端告知。
      timeout: window?.orderNo?.trim() ? 60_000 : 30_000,
      signal: window?.signal
    })
  },

  /**
   * 甘特「资源×时间桶」聚合（负荷带图层数据源；5号位 2026-10-30 r13972，dev 已部署）
   *
   * 路径：`GET /api/schedule/gantt/{planVersionId}/buckets?from=…&to=…&bucket=day|week|month[&resourceIds=…]`
   *
   * ⚠️ `from` / `to` **必填**（后端缺任一 ⇒ 真 HTTP 400）⇒ 这里在**类型上就是必填**，
   *   调用方漏传编译期即报错，不会发出无参请求。
   * ⚠️ 比较为 **naive**（服务端不换算时区）；带不带 `Z` 结果一致（dev 实测）。
   * ⚠️ `bucket` 缺省 `day`；其它值后端返 400。
   * ⚠️ `resourceIds` 只认**重复键** `resourceIds=1&resourceIds=2`；
   *   `resourceIds[]=1` 被后端 400 拦截、逗号写法 422（模型绑定）⇒ 前端只发重复键。
   *
   * 响应关键键（详见 types/schedule.ts 的 `GanttBucketsDto`）：
   *  - `bucketWidth` = **实际生效桶宽**（降级后可能 ≠ `bucket`）——图层按它画；
   *  - `totalTasks` 在版本不存在/越权时**整键省略**、空窗时**键在值 0**（两种形态）；
   *  - `items[].bucketStart` **缺键 = 未排桶行**；**可能早于 `from`**（周桶锚=周一）。
   */
  async getGanttBuckets(
    planVersionId: number,
    opts: {
      /** 必填 */
      from: string
      /** 必填 */
      to: string
      /** 缺省 day（后端缺省亦为 day） */
      bucket?: GanttBucketUnit
      /** 只用重复键下发 */
      resourceIds?: number[]
      /** 取消信号：切版本 / 切时间窗 / 离开页面时中止上一次请求 */
      signal?: AbortSignal
    }
  ): Promise<GanttBucketsDto> {
    const unit: GanttBucketUnit = opts.bucket ?? 'day'
    // mock 模式不造第二套假数据：负荷带在 mock 下没有数据源，如实返回空集
    if (APS_USE_MOCK) {
      return {
        planVersionId,
        versionCode: mockVersions.find((v) => v.id === planVersionId)?.versionCode ?? '',
        versionExists: true,
        isEmpty: true,
        bucket: unit,
        bucketWidth: unit,
        bucketDowngraded: false,
        items: []
      }
    }
    const params = new URLSearchParams()
    params.append('from', opts.from)
    params.append('to', opts.to)
    params.append('bucket', unit)
    for (const id of opts.resourceIds ?? []) params.append('resourceIds', String(id))
    return apsHttp.get<GanttBucketsDto>({
      url: `/api/schedule/gantt/${planVersionId}/buckets`,
      params,
      timeout: 30_000,
      signal: opts.signal
    })
  },

  /**
   * P12 资源负荷三率（5号位 2026-11-17 r14239；矩阵 A6/A7）
   *
   * `GET /api/schedule/resource-load/{planVersionId}?from=&to=[&resourceIds=…]`
   * 一行 = **设备 × 业务日**；①②两率 + ③Setup（③现恒 null）。
   *
   * ⚠️ `from` / `to` **必填**（缺任一 ⇒ 真 HTTP 400）⇒ 类型上就是必填。
   * ⚠️ **窗口上限 31 天**（后端 `spanDays > 30` ⇒ 抛错 ⇒ 真 400）⇒ 调用方自己夹。
   * ⚠️ **任务过滤是闭区间重叠**（`PlannedEndTime >= from AND PlannedStartTime <= to`）
   *   ⇒ 想覆盖某一天的任务，要传 `D ~ D+1`（只传 `D ~ D` ⇒ 命中不到当天白班的活）。
   *   而**返回的日期网格是 `from..to` 两端都含**（后端 `for (off = 0; off <= spanDays; off++)`）
   *   ⇒ 传 `D ~ D+1` 会多出 `D+1` 那一行（该行通常 0 工时），前端按自己要的末日裁掉。
   * ⚠️ `resourceIds` 只认**重复键**（`resourceIds=1&resourceIds=2`）；`resourceIds[]` 后端真 400。
   *   不传 = 窗内排产设备（**设备维度分页**：见 `resourceOffset`/`resourceLimit`）。
   *
   * 2026-12-09（5号位 方案甲 r14862～r14864）：新增**设备维度分页**
   *  - `resourceOffset`：设备分页起点（**仅发现路径生效**；缺省 0）。
   *  - `resourceLimit`：步长（缺省/≤0 ＝ 200，**上限 200**）。
   *  - 响应补 `resourceTotal`（总数）；`resourcesTruncated` 语义**重定义为「还有剩余」**。
   *  - ⚠️ 传超 200 个 `resourceIds` **不再 400**（fail-soft：取前 200 ＋ truncated=true）。
   *  - ⚠️ 设备排序**恒为 `ResourceId` 升序**（与甘特资源行/任务游标同尺）⇒ 分页推进不跳不漏。
   */
  async getResourceLoad(
    planVersionId: number,
    opts: {
      /** 必填 */
      from: string
      /** 必填 */
      to: string
      /** 只用重复键下发；≤200 个（超 200 后端 fail-soft 截断，不再 400） */
      resourceIds?: number[]
      /** 设备分页起点（**仅发现路径生效**；缺省 0） */
      resourceOffset?: number
      /** 设备分页步长（缺省/≤0 ＝ 200，上限 200） */
      resourceLimit?: number
      /** 取消信号：切版本 / 切时间窗 / 离开页面时中止上一次请求 */
      signal?: AbortSignal
    }
  ): Promise<ResourceLoadResultDto> {
    const params = new URLSearchParams()
    params.append('from', opts.from)
    params.append('to', opts.to)
    for (const id of opts.resourceIds ?? []) params.append('resourceIds', String(id))
    if (opts.resourceOffset != null && opts.resourceOffset > 0) {
      params.append('resourceOffset', String(opts.resourceOffset))
    }
    if (opts.resourceLimit != null && opts.resourceLimit > 0) {
      params.append('resourceLimit', String(opts.resourceLimit))
    }
    return apsHttp.get<ResourceLoadResultDto>({
      url: `/api/schedule/resource-load/${planVersionId}`,
      params,
      timeout: 30_000,
      signal: opts.signal
    })
  },

  /**
   * P05 任务清单（5号位 2026-11-16 矩阵 A4 / r14237；dev 11-17 已部署）
   *
   * `GET /api/schedule/tasks/{planVersionId}`
   *
   * ⚠️ **窗口语义 = 甘特同一件**（`GanttWindowPredicate`）：
   *   `PlannedEndTime >= from` 且 `PlannedStartTime <= to`，
   *   **计划时刻为 NULL 的任务恒保留**（不被静默丢弃）。
   *   ⇒ 这里的 from/to 必须传**与甘特体完全相同**的那一对，否则两个页面的行数会打架。
   * ⚠️ `resourceIds` 只认**重复键**（`resourceIds=1&resourceIds=2`）；
   *   `resourceIds[]` 后端真 400、逗号写法 422 ⇒ 前端只发重复键。
   * ⚠️ `stageCodes` / `departmentIds` / `operationCodes` 是**逗号串**（后端自己 split），不是重复键。
   * ⚠️ `hasWorkOrder` 是**工单号列过滤**三态（缺省=不过滤 / true=有工单号 / false=无工单号），
   *   **不是「无需 MES」分类**（权威分类标志位未建立）⇒ 调用方文案禁等同。
   * ⚠️ `sortBy` / `sortDir` 非法 ⇒ 后端真 400（参数即纪律）⇒ 这里先按白名单过滤再发。
   * ⚠️ `pageSize` 缺省 50、钳 ≤200；`total` = 服务端全量命中，`items` = 本页已加载。
   */
  async getTasks(
    planVersionId: number,
    opts: {
      /** 时间窗起（naive）；不传 = 不限 */
      from?: string
      /** 时间窗止（naive）；不传 = 不限 */
      to?: string
      /** 只用重复键下发 */
      resourceIds?: number[]
      /** 逗号分隔的阶段码 */
      stageCodes?: string[]
      /** 逗号分隔的工序码（`Task.OperationCode`；5号位 2026-11-23 复函 §一.6 落码） */
      operationCodes?: string[]
      /** 逗号分隔的部门 Id */
      departmentIds?: number[]
      /**
       * 关键词模糊（**四路**：物料编码 / 物料名称 / 任务号 / **所属订单号**）。
       *
       * ✅ 2026-12-03（依据 5号位-2026-12-02《P05 任务清单 keyword 补订单号第四路回执…》R1，
       *   后端 r14657～r14658 已落码）：第四路走 `EXISTS`（`og.PlanVersionId=@Id AND og.Id=t.OrderId`
       *   ⇒ **只匹配所属订单**，**不 OR 根订单**；R2 裁定如此 ⇒ **按顶层订单号检索仍只有
       *   甘特端点 `/gantt?orderNo=` 一条路**（要按根订单找需另立 `rootOrderNo` 参数）。
       */
      keyword?: string
      /** APS 计划状态（原值等值） */
      status?: string
      /** 三态：undefined=不过滤 / true=有 MES 工单号 / false=无 MES 工单号 */
      hasWorkOrder?: boolean
      /** 白名单：plannedStart / quantity / materialCode / taskNo / id */
      sortBy?: string
      /** asc / desc */
      sortDir?: string
      pageIndex?: number
      pageSize?: number
      /** 取消信号：切版本 / 切时间窗 / 离开页面时中止上一次请求 */
      signal?: AbortSignal
    }
  ): Promise<TaskListResultDto> {
    const params = new URLSearchParams()
    if (opts.from) params.append('from', opts.from)
    if (opts.to) params.append('to', opts.to)
    for (const id of opts.resourceIds ?? []) params.append('resourceIds', String(id))
    if (opts.stageCodes?.length) params.append('stageCodes', opts.stageCodes.join(','))
    if (opts.operationCodes?.length) params.append('operationCodes', opts.operationCodes.join(','))
    if (opts.departmentIds?.length) params.append('departmentIds', opts.departmentIds.join(','))
    if (opts.keyword) params.append('keyword', opts.keyword)
    if (opts.status) params.append('status', opts.status)
    if (opts.hasWorkOrder !== undefined) {
      params.append('hasWorkOrder', opts.hasWorkOrder ? 'true' : 'false')
    }
    if (opts.sortBy && TASK_SORT_KEYS.includes(opts.sortBy)) {
      params.append('sortBy', opts.sortBy)
    }
    if (opts.sortDir && (opts.sortDir === 'asc' || opts.sortDir === 'desc')) {
      params.append('sortDir', opts.sortDir)
    }
    if (opts.pageIndex && opts.pageIndex > 0) params.append('pageIndex', String(opts.pageIndex))
    if (opts.pageSize && opts.pageSize > 0) {
      params.append('pageSize', String(Math.min(opts.pageSize, TASK_PAGE_SIZE_CAP)))
    }
    return apsHttp.get<TaskListResultDto>({
      url: `/api/schedule/tasks/${planVersionId}`,
      params,
      // ⚠️ 2026-12-03（依据 5号位-2026-12-02《P05 任务清单 keyword 补订单号第四路回执…》R4）：
      //   后端实测 **带 keyword 的请求 6.8s → 9～10s**（比旧口径多约 2.5s，第四路 EXISTS 模糊匹配所致）
      //   ⇒ 前端超时**按是否带 keyword 分档**：带 keyword 放宽到 60s，其余仍 30s。
      //   （否则慢但正常的服务端响应会被前端掐成「超时」，用户看到的是失败而不是筛选结果。）
      timeout: opts.keyword?.trim() ? 60_000 : 30_000,
      signal: opts.signal
    })
  },

  /**
   * P06 单任务详情（5号位 2026-11-16 矩阵 A5 / r14237）
   *
   * `GET /api/schedule/task/{taskId}`
   *
   * ⚠️ **三态分报**（禁把「不存在」说成「无权限」，反之亦然）：
   *  - `found=false` ⇒ 该 taskId **不存在**
   *  - `found=true && scopeDenied=true` ⇒ 任务**存在但越权**（域/部门范围不足）
   *  - `found=true && scopeDenied=false` ⇒ 可读
   * ⚠️ 响应里的 `shares[]` 是**逐行全量**（共享 Task 多根订单逐行给）；
   *   `sharesProvided=false` ⇒ 后端未下发份额；`sharesProvided=true` 且空数组 ⇒ **无份额记录**（≠ 0 需求）。
   * ⚠️ **前后依赖边与 MES 执行事实未提供**（后端不投影）⇒ 页面显「未提供」，不造。
   */
  async getTaskDetail(taskId: number, signal?: AbortSignal): Promise<TaskDetailResultDto> {
    return apsHttp.get<TaskDetailResultDto>({
      url: `/api/schedule/task/${taskId}`,
      timeout: 30_000,
      signal
    })
  }
}
