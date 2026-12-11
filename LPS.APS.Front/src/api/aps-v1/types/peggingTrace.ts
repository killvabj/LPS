/**
 * APS V1 4号位 — Supply/Pegging 追溯 DTO
 *
 * 契约源（逐字段回读，不是自拟）：
 *  - `lps/LPS.APS.Core/Dto/PeggingTraceDtos.cs`（`PeggingTraceDto` / `PeggingTraceSummaryDto`）
 *  - `lps/LPS.APS.Web/Controllers/PeggingTraceController.cs`
 *      GET /api/pegging-trace?planVersionId=&materialCode=&supplyType=&commitmentStatus=
 *                             &orderNo=&supplyDocumentNo=&skip=&take=
 *      GET /api/pegging-trace/order/{orderId}?planVersionId=
 *      GET /api/pegging-trace/summary?planVersionId=
 *    权限 `aps.plan.view`（`PermissionCodes.PlanView`）
 *
 * 冻结依据：
 *  - `06 v1.38 §7.2` 5号位向4号位提供「Supply/Pegging追溯」
 *  - `09 v2.0 §六` 用户输出验收「Supply/Pegging追溯」
 *  - `03 v2.0` 用户输出边界「Supply/Pegging追溯」
 *  - `13 v1.8 §七` 页面展示「Supply/Pegging追溯」
 *  - `01 v1.13:1913` 历史 PlanVersion 下对应 Pegging 关系
 *
 * ⚠️ 后端 `Program.cs` 注册了 `WhenWritingNull` ⇒ **null 字段整个键不出现**（不是 null）。
 *   实测 v2 首行只出现 13 个键，`rootOrderNo` / `commitmentStatus` / `supplyDocumentNo` 等
 *   全部缺键 ⇒ 判空一律用 `== null` / `field ?? '默认'`，**禁止 `=== null`**。
 *
 * 2026-12-03：`PeggingSupplyGroupDto` 的四个计数改**可空**（依据 5号位 2026-12-03 回执 §八 R5 方案 b）
 *   `materialCount` / `demandCount` / `salesOrderCount` / `piOrderCount`：
 *   列表端点去掉 4 个 `COUNT(DISTINCT)` 后**键位保留、值为 null** ⇒ 页面显「点开查看」；
 *   真值走来源下钻（`/supplies?supplySourceKey=…`）。
 *
 * 2026-11-29：`PeggingTraceQuery` 补三个服务端筛选参数
 *   （依据 5号位-2026-11-23-复函4号位-九函逐项裁决_下批可落十件 §二 键名逐字清单 P07）：
 *   `demandFactoryCode` / `supplyFactoryCode`（**两参独立**，后端各判各的）
 *   与 `supplyDocumentType`（实库存此列全 NULL ⇒ 筛出 0 行，页面需如实说明）。
 *
 * 2026-12-01：按稿 v0.2 §4 P07「Supply→Allocation→Demand→顶层 SO/PI」补三个字段 + 未闭合结果 DTO
 *   （依据 5号位 2026-11-30 4号位件 P07-R4 / P07-R6 / P07-R8 的落码）：
 *   - `rootInstructionNo`：根订单的 MTS 指令号（**数值**）＝ 与 `GET /api/pi-position`
 *     两侧互认的定位键（PI 位置页用数值指令号，本页 PI 侧订单号是 ERP 单号，两边对不上）。
 *   - `crossFactorySourceFactoryCode` / `crossFactoryTargetFactoryCode`：跨厂 SH 的源厂/目标厂
 *     （只读 JOIN `APS_BOM_CROSS_FACTORY_EDGE_RAW`）。
 *   - `UnresolvedSupplyResultDto` + `PeggingUnresolvedQuery`：`GET /api/pegging-trace/unresolved`
 *     与 `/unresolved/count`（**独立读面**，不与正式 Supply / Allocation 混表）。
 *
 * 2026-12-01（依据 5号位 2026-12-01《复函4号位：P07 五项回执》§一 P07-R9/R12/R13）：
 *   - `PeggingTraceDto` 补 **`demandDueDate`（客户交期）/ `promisedDate`（承诺交期，可空）**
 *     （P07-R12 已落码）⇒ ⚠️ 库里约 **4.5% 是历史旧交期** ⇒ 晚到定义**待 0 裁**，
 *     前端只显示这两列、**不自己判晚到**。
 *   - 新增 **`PeggingSupplyGroupDto`**（P07-R13）：`GET /api/pegging-trace/supplies`
 *     一行＝**一个供给来源**（服务端归组，来源身份 `supplySourceKey` 由后端给）。
 *   - `PeggingTraceQuery` 补 **`supplySourceKey`**（来源级下钻）与更新 `supplyWarehouseCode`
 *     的口径（谓词已上线，但 PSA 该列现值全空 ⇒ 选中恒 0 行）。
 *
 * 2026-12-01（依据 5号位 2026-12-01《复函4号位：P07 筛选区 v1.3 与供给清单 v1.4 回执》）：
 *   - **R21-④ 品名＋单位**：`PeggingTraceDto` 补 `materialName` / `uom`（`Material` LEFT JOIN，零 DDL）
 *     ⇒ 页面**不再逐行查主数据**（治理端点 5.35s/次、24 并发打满后端）。
 *   - **R22 仓码＋仓名**：`PeggingTraceDto` 补 `supplyWarehouseName`；
 *     `PeggingSupplyGroupDto` 补 `supplyWarehouseCode` / `supplyWarehouseName` / `materialName` / `uom`。
 *   - **R15 / R21-③ 包装对象**：`PeggingSupplyListDto`（`{planVersionId, total, items[]}`）与
 *     `PeggingDemandListDto`（`{total, items[]}`）—— `/supplies` 与 `/demands` 的响应形状。
 *   - **R21-③ 需求级读面**：`PeggingDemandRowDto`（一行＝一个「根订单 × 物料」需求）。
 *   - **R18 物料候选**：`PeggingMaterialCandidateDto`（`code` / `name` / `uom`）。
 *   - `PeggingTraceQuery` 补 **`rootOrderIds`**（逗号多值；后端批量需求级聚合用）。
 *
 * 2026-12-02：`PeggingDemandRowDto` 补 **`uom` / `rootInstructionNo` / `demandDueDate` / `promisedDate`**
 *   （依据 5号位-2026-12-02-复4号位-P07承接明细表五项回执 **R26**）：
 *   需求级读面十列后端侧齐 ⇒ 承接明细表的需求级列不再从 trace 行猜。
 *   - R27：`promisedDate` 字段随行下发但 `[Order].PromisedDate` 全 PV 空 ⇒ **键省略**，
 *     页面显示「未提供」是事实，**不拿客户交期顶替**。
 *   - R28：`NeedBy` 全库无源 ⇒ 维持「未提供」，不拿 `demandDueDate`/ETA 顶替。
 *   - R29：单位随行给（`uom`）。
 *   - R30：`INVENTORY` 来源天然无单据号/无可用时间 ⇒ 供给清单两格「未提供」是事实。
 *
 * 2026-12-04：`PeggingSupplyGroupDto` 补**三个数组键**（依据 5号位 2026-12-04 回执 §一 R1/R2-①，
 *   后端 r14716～r14718；dev 实测已下发）：
 *   - `demandFactoryCodes` / `supplyWarehouseCodes` / `supplyWarehouseNames`（**都是数组**）。
 *   - **单值旧键语义收紧**：`supplyWarehouseCode` / `supplyWarehouseName` **仅当唯一仓时给值**，
 *     多仓 ⇒ null ⇒ **数组才是权威源**（旧的 MIN 挑一个是假值）。
 *   - dev 实测（PV 999692，`/supplies` 前 200 行）：`demandFactoryCodes` 长度**均 1**
 *     （CN 183 / BJ 10 / TJ 7）；两个仓数组**恒 `[]`**（PSA 仓码列全空，12-01 后没有新批）。
 */

import type { IsoDateTime } from './common'

/** 一条 Pegging 分配（PeggingSupplyAllocation 的只读投影） */
export interface PeggingTraceDto {
  id: number
  planVersionId: number
  scheduleRunId: number
  /** 分配顺序（后端 `ORDER BY AllocationSequence` 升序） */
  allocationSequence: number

  // ===== 需求侧 =====
  rootOrderId?: number | null
  rootOrderNo?: string | null
  /**
   * 根订单的 **MTS 指令号（数值）**（5号位 2026-11-30 4号位件 P07-R8 落码）。
   *
   * ⇒ 与 `GET /api/pi-position`（`ProductionInstructionPositionSnapshot.ProductionInstructionNo`）
   *   **两侧互认的定位键**：本页 PI 侧订单号是 ERP 单号（如 `P16397033`），
   *   PI 位置页那边是纯数值（如 `16397033`）⇒ 对不上，只能靠这一列搭桥。
   */
  rootInstructionNo?: string | null
  /** 当前需求所属订单（下阶展开时可能不同于根订单） */
  currentOrderId?: number | null
  currentOrderNo?: string | null
  orderType?: string | null
  materialCode: string
  materialId: number
  /**
   * **物料品名**（5号位 2026-12-01 复函 **R21-④** 落码；`Material` LEFT JOIN，零 DDL）
   *
   * ⚠️ **前端不许再逐行查主数据**：治理端点 `/api/governance/lookups/materials`
   *   实测 **5.35s/次**，24 个编码并发就把后端连接打满 ⇒ 页面其它请求超时、全局跳 /500。
   *   ⇒ 品名/单位由后端**投影在行里**带出来。
   */
  materialName?: string | null
  /** **计量单位**（同上，`Material` LEFT JOIN） */
  uom?: string | null
  demandFactoryCode?: string | null
  demandStageCode?: string | null
  demandQty?: number | null

  // ===== 分配结果 =====
  allocatedQty: number

  // ===== 供给侧 =====
  /**
   * 供给类型。**值域以本次响应为准**，不要套用页面上别处的 9 类枚举：
   * dev v2 实测为 `INVENTORY / PIPELINE / WIP / INTER_FACTORY_ORDER`，
   * 与 `types/common.ts` 的 `SUPPLY_TYPES`（文档第 13 节来源分类）**不是同一集合**。
   */
  supplyType: string
  supplyFactoryCode?: string | null
  supplyWarehouseCode?: string | null
  /**
   * **供给仓库名**（5号位 2026-12-01 复函 **R22** 落码）
   *
   * ✅ 仓名与治理端 `/api/governance-query/warehouses` **同源**
   *   （按本批 distinct 仓码解析 `ext_MES_ProcessCode_View`，268 行）。
   * ⚠️ **列现值全空**（仓码那一列实库存全空）⇒ 页面仍显示「未提供」，
   *   但**键已在** ⇒ 2号位 落值当天仓名自动出，不用再排一次期。
   */
  supplyWarehouseName?: string | null
  /** ⚠️ System.Text.Json CamelCase 只压首段 ⇒ 该键名是 `eRPProperty`，不是 `erpProperty` */
  eRPProperty?: string | null
  supplyDocumentType?: string | null
  supplyDocumentNo?: string | null
  supplyMode?: string | null
  crossFactoryEdgeId?: number | null
  /**
   * 跨厂 SH 的**源厂**（5号位 2026-11-30 4号位件 P07-R6 落码；
   * 只读 JOIN `APS_BOM_CROSS_FACTORY_EDGE_RAW.FromFactoryCode`）。
   * ⚠️ 实测全库 `INTER_FACTORY_ORDER` 行的源/目标厂**两列从不互异**
   *   （BJ-BJ 20,054／CN-CN 424／TJ-TJ 100）⇒ 页面照实显示，不改写、不互推。
   */
  crossFactorySourceFactoryCode?: string | null
  /** 跨厂 SH 的**目标厂**（同上，`FromFactoryCode`/`ToFactoryCode` 的目标侧） */
  crossFactoryTargetFactoryCode?: string | null
  transportLeadTimeHours?: number | null

  // ===== 时间 =====
  eta?: IsoDateTime | null
  knownAvailableTime?: IsoDateTime | null
  /** `COMMITTED / CONFIRMED / ESTIMATED / NOT_COMMITTED` 等；dev v2 实测大量缺键（汇总计为 UNKNOWN） */
  commitmentStatus?: string | null

  /* ===== 需求侧交期（5号位 2026-12-01 复函 P07-R12 落码）===== */
  /**
   * **需求侧客户交期**（`[Order].CustomerDueDate`；dev 实测 PV 999692 首行 `2026-01-08`）
   *
   * ⚠️ **不能直接拿它判晚到**：5号位实测 PV 999692 的 `CustomerDueDate` 年份分布里
   *   **约 5,957 笔（4.5%）是 2016～2019 的历史旧值** ⇒ 直接按「可用时间 > 交期」判晚到，
   *   这 4.5% 会**整片标红**。晚到定义（旧值是否剔除、以客户交期还是承诺交期为准）
   *   **待 0号位 裁** ⇒ 前端只**如实显示**这两列，**不自己判晚到**。
   */
  demandDueDate?: string | null
  /** **需求侧承诺交期**（`[Order].PromisedDate`；可空 ⇒ 实测多为 null ⇒ 页面显「未提供」） */
  promisedDate?: string | null

  // ===== Stage 路径 =====
  attachStageCode?: string | null
  completedStageCode?: string | null
  nextRequiredStageCode?: string | null

  /* ===== 逐笔晚到（2026-12-09 5号位 Q1；后端 r14842～r14845）===== */
  /**
   * **需用日**（A34 `BindingRefs[].NeedBy` 按节点键取**最早值**＝甲口径）
   *
   * ⚠️ 与 `supplyLateUndeterminedCount` **同判据**；无源 ⇒ 键省略 ⇒ 页面显「未提供」。
   */
  needByTime?: IsoDateTime | null
  /**
   * **晚到状态**：`LATE` ／ `ON_TIME` ／ `UNDETERMINED`（两侧缺一即**待定**）
   *
   * ⚠️ 现批读数＝LATE 0 / ON_TIME 0 / UNDETERMINED 767,879（结构性空集，是**事实**不是缺码）。
   */
  lateState?: string | null
  /**
   * **晚到天数**＝**自然日、不足一天进一**（`CEILING(秒差/86400)`）
   *
   * ⚠️ **仅 LATE 有值**；其余态 null（**不显 0**）。
   */
  lateDays?: number | null

  createdAt: IsoDateTime
}

/**
 * **供给清单的一行＝一个供给来源**（5号位 2026-12-01 复函 P07-R13 落码）
 *
 * 端点：`GET /api/pegging-trace/supplies`（与列表**同一 WHERE 单源**，筛选参数全同）
 *      `GET /api/pegging-trace/supplies/count`（同一参数，返回 `{ total }`）
 *
 * ⚠️ **来源身份由后端给**（`supplySourceKey`）：
 *   有来源单据号 ⇒ `DOC:类型|厂|单号`；无 ⇒ `MAT:类型|厂|物料`
 *   （与列表行的 `supplySourceKey` **同一表达式**）⇒ 前端**不自拼**来源身份。
 * ⚠️ 实测（PV 999692）：来源 **53,429** 个 / 分配 **767,999** 笔；单来源最多覆盖 35 种物料。
 * ⚠️ `SupplyFactoryCode`：**PIPELINE 行全空**（16,710 笔，恰等于 PIPELINE 计数）
 *   ⇒ 同号不同厂会并成一行（已请 2号位 落该列）。
 */
export interface PeggingSupplyGroupDto {
  /** 来源身份键（`DOC:…` / `MAT:…`）——前端不拼，只透传 */
  supplySourceKey: string
  /** 供给类型（后端原值：INVENTORY / WIP / PIPELINE / INTER_FACTORY_ORDER） */
  supplyType?: string | null
  /** 供给工厂码（PIPELINE 全空 ⇒ null） */
  supplyFactoryCode?: string | null
  /** 来源单据号（无单据号的来源 ⇒ null） */
  supplyDocumentNo?: string | null
  /**
   * 这一来源覆盖的物料种数
   *
   * ⚠️ **可空**（R5=b；5号位 2026-12-03 回执 §八 方案 b）：列表端点去掉 4 个 COUNT DISTINCT
   *   后**键位保留、值为 null** ⇒ 页面显「点开查看」；真值走**来源下钻**
   *   （`/supplies?supplySourceKey=…` 认这个参数 ⇒ 服务端按单个来源算，不带全表 distinct）。
   */
  materialCount: number | null
  /** 这一来源覆盖的物料编码 */
  materialCodes?: string[] | null
  /**
   * **物料品名**（5号位 2026-12-01 复函 **R21-④** 落码）
   *
   * ⚠️ **只对「单物料来源」给值**；多物料来源**不拼假名**（那会编出物料没有的名字）
   *   ⇒ 多物料来源页面只给 `materialCount`（「本来源覆盖 N 种物料」）。
   */
  materialName?: string | null
  /** **计量单位**（同 `materialName`：单物料来源才有值） */
  uom?: string | null
  /**
   * **供给仓库码**（5号位 2026-12-01 复函 **R22** 落码）
   *
   * ⚠️ 列现值全空 ⇒ 页面显示「未提供」；键已在 ⇒ 2号位 落值当天自动出。
   *
   * ⚠️ **2026-12-04 语义收紧**（5号位 2026-12-04 回执 §一 R2-①）：
   *   本键**仅当组内唯一仓时给值**，多仓 ⇒ **null（键被省掉）**
   *   ⇒ **数组 `supplyWarehouseCodes` 才是权威源**，页面读多值一律读数组。
   */
  supplyWarehouseCode?: string | null
  /** **供给仓库名**（同上；与治理端仓库字典**同源**；唯一仓时才有值） */
  supplyWarehouseName?: string | null
  /**
   * **供给仓库码数组**（5号位 2026-12-04 回执 §一 R1/R2-① 落码，r14716～r14718）
   *
   * - 组内 `SupplyWarehouseCode` 去重、**升序**（**替代旧的 MIN 挑一个**——那是假值）。
   * - `[]` ＝ 该来源无仓（**现库内所有组都是 `[]`**：PSA 该列全空，12-01 之后没有新批）。
   * - ⚠️ **权威源**：单值键 `supplyWarehouseCode` 只在**唯一仓**时给值 ⇒ 多值一律读本键。
   */
  supplyWarehouseCodes?: string[] | null
  /**
   * **供给仓库名数组**（同上；按 `ext_MES_ProcessCode_View.processname` 解析，与治理端同源）
   *
   * ⚠️ 字典未命中的仓码**不入列** ⇒ 本数组长度**可能短于** `supplyWarehouseCodes`。
   */
  supplyWarehouseNames?: string[] | null
  /**
   * **需求工厂码数组**（5号位 2026-12-04 回执 §一 R1 落码）
   *
   * - 组内 `DemandFactoryCode` 去重、升序；SQL 已滤空串。
   * - `[]` ＝ 该组没有需求厂 ⇒ **绝不用供给厂顶替**。
   * - ⚠️ 归组行**没有单值需求厂键**（dev 实测 200 行全缺键）⇒ 多值只读本键。
   */
  demandFactoryCodes?: string[] | null
  /** 被承接的分配笔数 */
  allocationCount: number
  /** 被承接量（各笔分配量之和；**不是该来源的可用量**） */
  allocatedQtySum: number
  /**
   * 承接的需求条目数
   *
   * ⚠️ **可空**＝列表端点未带这个计数（R5=b，见 `materialCount`）⇒ 页面显「点开查看」。
   */
  demandCount: number | null
  /** 受影响的**客户订单**张数（稿的 SO）；可空＝列表端点未带（R5=b） */
  salesOrderCount: number | null
  /** 受影响的**生产指示**张数（稿的 PI）；可空＝列表端点未带（R5=b） */
  piOrderCount: number | null
  /** 最早已知可用时间（后端未给 ⇒ 缺键） */
  earliestAvailableTime?: IsoDateTime | null
  /** 这一来源出现过的承诺性取值 */
  commitmentStatuses?: string[] | null
  /** 这一来源是否跨厂（后端按跨厂边判定） */
  hasCrossFactoryEdge?: boolean | null
}

/**
 * **`GET /api/pegging-trace/supplies` 的响应形状**（5号位 2026-12-01 复函 **R15** 定稿）
 *
 * 定稿形状：`{ planVersionId, total（来源数）, items: [...] }`
 *
 * ⚠️ **dev 旧构建（r14568～r14571）返回的是裸数组** ⇒ 前端两种形状都要认
 *   （api 层统一解包成 `{ items, total }`，`total` 取不到时回落到 `/supplies/count`）。
 */
export interface PeggingSupplyListDto {
  planVersionId?: number
  /** 来源总数（**按来源计**，不是分配笔数） */
  total?: number
  items?: PeggingSupplyGroupDto[] | null
}

/**
 * **需求级读面**（5号位 2026-12-01 复函 **R21-③** 落码；端点 `GET /api/pegging-trace/demands`）
 *
 * 一行＝**一个「根订单 × 物料」需求**（PSA 里唯一的需求分组口径）。
 *
 * ⚠️ **算式纪律**（后端给定，前端不得改）：
 *   - `demandQty` = 同需求在多笔分配上的 **MAX**（**不可求和** —— 11-30 实测 2,080/2,080 组重复）；
 *   - `gapQty` = MAX(DemandQty) − SUM(AllocatedQty)（**组级**缺口，行级 gapQty 不可加）。
 * ⚠️ **零承接需求（分配量 0）读不出来**：PSA 只存「已分配」的行 ⇒ 没被接上的需求根本不在 PSA
 *   ⇒ 需求全域要 0号位 先裁 **Demand 实体**（回执 R21-③b）。
 */
export interface PeggingDemandRowDto {
  rootOrderId?: number | null
  rootOrderNo?: string | null
  orderType?: string | null
  materialCode: string
  materialName?: string | null
  demandFactoryCode?: string | null
  /** 需求量（同需求各笔取 MAX） */
  demandQty?: number | null
  /** 已承接合计（组内 SUM） */
  allocatedQtySum?: number | null
  /** 组级缺口 = MAX − SUM */
  gapQty?: number | null
  /** 承接的分配笔数 */
  allocationCount?: number | null
  /**
   * 口径是否完整（服务端按**全 PV 同条件**聚合，不是窗口截断）
   *
   * ✅ `true` ⇒ 页面可以放心显示缺口**真值**，不必再写「口径不完整」。
   */
  coverageComplete?: boolean | null
  /**
   * 单位（5号位 2026-12-02 R26 补；`Material` LEFT JOIN，零 DDL）
   *
   * ⚠️ 需求级读面的单位**随行给**，页面不再自行拼单位。
   */
  uom?: string | null
  /** 根订单的 MTS 指令号（＝ 与 PI 位置页互认的定位键；R26 补，**dev 实测下发为字符串**） */
  rootInstructionNo?: string | null
  /** 客户交期（R26 补；非空即有值） */
  demandDueDate?: string | null
  /**
   * 承诺交期（R26 补）
   *
   * ⚠️ 5号位 2026-12-02 R27 实测：字段**随行下发**，但 `[Order].PromisedDate` 全 PV 空
   *   （0 / 119,106 行）⇒ 值存在时**整个键被省略**（`WhenWritingNull`）⇒ 页面显示「未提供」是事实。
   *   写值责任归 2号位 / ERP 同步，**前端不得用客户交期顶替**。
   */
  promisedDate?: string | null
}

/** `GET /api/pegging-trace/demands` 的响应形状（`{ total（需求数）, items[] }`） */
export interface PeggingDemandListDto {
  total?: number
  items?: PeggingDemandRowDto[] | null
}

/**
 * **物料候选**（5号位 2026-12-01 复函 **R18** 落码；端点 `GET /api/pegging-trace/materials`）
 *
 * - 参数：`search`（模糊匹配）+ `limit`（后端上限 **200**）
 * - 权限：**类级** `aps.plan.view`（本页账号读得到；此前两处物料端点挂的是
 *   `aps.setup.view` / `aps.manual_eta.view` ⇒ 本页读不到 ⇒ 候选一直是空的）
 * - 性能：`Material` LIKE 全扫约 **1.0s**（治理端点 5.35s/次）⇒ **前端必须加防抖 + 最短 2 字符**，
 *   不许逐行调用。
 */
export interface PeggingMaterialCandidateDto {
  code: string
  name?: string | null
  uom?: string | null
}

/** `GET /api/pegging-trace/materials` 的查询参数 */
export interface PeggingMaterialQuery {
  search: string
  /** 上限 200（后端约束） */
  limit?: number
}

/** 按 SupplyType 的汇总行 */
export interface SupplyTypeCountDto {
  supplyType: string
  count: number
  totalAllocatedQty: number
}

/** 按 CommitmentStatus 的汇总行 */
export interface CommitmentStatusCountDto {
  commitmentStatus: string
  count: number
  totalAllocatedQty: number
}

/** `GET /api/pegging-trace/summary` */
export interface PeggingTraceSummaryDto {
  planVersionId: number
  /**
   * 该版本 Pegging 分配总条数。
   *
   * ⚠️ 口径（2026-11-14 5号位 R2.4 裁定）：**收进用户数据范围**（同列表的
   *   `TraceScopePredicate`）⇒ 受限账号读到的是**本账号可见**的笔数，不再是全厂数。
   *   但**仍不随列表筛选变化**（summary 不带六个筛选谓词）⇒ 它是「本版本、本账号可见」的总数。
   */
  totalAllocations: number
  supplyTypeCounts: SupplyTypeCountDto[]
  commitmentStatusCounts: CommitmentStatusCountDto[]
  /**
   * 后端 DTO 里有该字段，但当前实现恒为空数组（dev v2 实测）。
   * ⇒ 列表数据一律走 `GET /api/pegging-trace`，不要指望这里。
   */
  items: PeggingTraceDto[]
  /**
   * 供给事实批次**是否在**（2026-11-17 5号位 r14240/r14241 落码，dev 实测键存在）。
   *
   * 三态，**不是布尔**：
   *  - `true`  ⇒ 供给批次在（本版有可归集的供给事实来源）
   *  - `false` ⇒ **源批缺**：没有可用的供给事实批次 ⇒ 归集不到分配记录
   *  - `null` / 键缺 ⇒ **未判定**：后端没给这一位 ⇒ 页面不得替它下结论
   *
   * ⚠️ 与「版本级 `sourceScheduleRunId` 为空」是**两层判据**，不合并：
   *   前者说「供给事实批次在不在」，后者说「这个计划版本有没有记到来源排程批次」。
   */
  supplyBatchPresent?: boolean | null
  /** 供给事实批次号（`supplyBatchPresent=true` 时给出，如 `PIPELINE_20261117_122517`） */
  supplyBatchNo?: string | null
}

/**
 * `GET /api/pegging-trace/count`（5号位 2026-11-14 落码，形状 B）
 *
 * - 参数与列表端点**完全相同**（planVersionId + 六个筛选谓词，不带 skip/take）。
 * - WHERE 文本与列表**同源单源**（`TraceWhereCore` + `TraceScopePredicate`）
 *   ⇒ total 对受限账号也是真的（dev 实测 pmc 17,181 ＝ 其列表真实行数）。
 * - 沿用统一 `ApiResponse` 信封，`data` 只有 `total` 一个字段。
 */
export interface PeggingTraceCountDto {
  total: number
}

/**
 * **未闭合结果**（5号位 2026-11-30 4号位件 P07-R4 落码）
 *
 * 源＝`APS_UnresolvedCrossFactorySupplyResult`（只读投影；**独立表**，不并入主列表）。
 * ⚠️ 稿 v0.2 §4 P07 第 235 行：这类事实是「**非正式、非承诺**结果」，
 *   只能作**辅助说明 / 未闭合结果显示**，**不得伪装成正式 Supply / Allocation / PI / SH 单据**
 *   ⇒ 前端把它放在**独立页签**，不与供给清单混表。
 * ⚠️ 实测：7 个 PV 共 2,165 行，`unresolvedCategory` 唯一值 `SH_MISSING`，
 *   `commitmentStatus` 唯一值 `NOT_COMMITTED`；PV 999679 = **0 行**（是「明确零」不是「查不到」）。
 */
export interface UnresolvedSupplyResultDto {
  id: number
  planVersionId: number
  scheduleRunId?: number | null
  rootOrderId?: number | null
  /** 根订单号（`[Order]` LEFT JOIN ⇒ 不可关联时为 null） */
  rootOrderNo?: string | null
  /** 需求侧键（写侧原值，形如 `ORDER_13048513_WIP-Y440P-210-02_3`） */
  rootDemandKey?: string | null
  materialId?: number | null
  materialCode?: string | null
  domainKey?: string | null
  /** 源厂（`Factory.Id → Code`；实测源厂列全 NULL ⇒ 常为 null，不猜） */
  sourceFactoryCode?: string | null
  /** 目标厂（同上） */
  targetFactoryCode?: string | null
  /** 需求时点（写侧；实测全 NULL ⇒ 页面按「未提供」显示） */
  needByTime?: IsoDateTime | null
  requiredQty: number
  legallyAllocatedQty: number
  unresolvedQty: number
  /** 未闭合分类码（原值透出，不建词表） */
  unresolvedCategory?: string | null
  /** 实际 SH 单号（写侧；实测全 NULL） */
  actualSHOrderNo?: string | null
  /** 实际 PI 号（写侧；实测全 NULL） */
  actualProductionInstructionNo?: string | null
  evidenceBasisCode?: string | null
  issueRemark?: string | null
  /** 承诺性（实测 `NOT_COMMITTED` ＝ 稿里的「非承诺」事实位） */
  commitmentStatus?: string | null
  createdAt: IsoDateTime
}

/** `GET /api/pegging-trace/unresolved` 与 `/unresolved/count` 的查询参数（两端点同名同义） */
export interface PeggingUnresolvedQuery {
  planVersionId: number
  materialCode?: string
  /** 未闭合分类码（实测唯一值 `SH_MISSING`） */
  category?: string
  skip?: number
  take?: number
}

/** 列表查询（`skip` 从 0 起；`take` 后端 >500 或 <=0 时静默回落 100 ⇒ 前端自夹 ≤200） */
export interface PeggingTraceQuery {
  planVersionId: number
  materialCode?: string
  supplyType?: string
  commitmentStatus?: string
  /** 订单号模糊（后端 LIKE 命中 `RootOrderNo` / `CurrentOrderNo`） */
  orderNo?: string
  /** 根订单 Id 精确（后端 `RootOrderId = @RootOrderId`；实测 100% 非空） */
  rootOrderId?: number
  supplyDocumentNo?: string
  /**
   * 需求工厂码（5号位 2026-11-23 复函 §一.9 键名逐字清单 P07：两厂码是**两个独立参数**）
   *
   * ⚠️ 两参**各自一个谓词**，同时给时按 SQL 取交集（dev 实测：`demandFactoryCode=BJ`
   *   + `supplyFactoryCode=ZZZ` ⇒ 0 行；单独 `demandFactoryCode=BJ` ⇒ 99,564 行）。
   *   回执明令**不合成「任一命中」**（两侧语义不同，混判必误导）⇒ 前端**不做**本地并集。
   */
  demandFactoryCode?: string
  /** 供给工厂码（同上，独立参数） */
  supplyFactoryCode?: string
  /** 供应单据类型（逗号串；后端 `SupplyDocumentType` 列实库全 NULL ⇒ 现值域下筛出 0 行） */
  supplyDocumentType?: string
  /**
   * 供给仓库码（F3 仓库下拉；字典挂 `aps.plan.view`，取自 `/api/governance-query/warehouses`）
   *
   * ✅ **谓词已落码**（5号位 2026-12-01 复函 P07-R9，零 DDL）：列表与 `/count` 同一 `TraceWhereCore`
   *   里新增 `AND (@HasWarehouses = 0 OR p.SupplyWarehouseCode IN @SupplyWarehouseCodes)`，
   *   参数为**逗号多值**。
   * ⚠️ 但 PSA `SupplyWarehouseCode` 列**现值全空**（全库 0/3,290,383、PV 999692 0/767,999）
   *   ⇒ 现在传任何仓码都是 **0 行**（**明确零行，不是查询失败**）；
   *   等 2号位 落列当天即生效，不用再排一次期。
   */
  supplyWarehouseCode?: string
  /**
   * **来源级下钻**（5号位 2026-12-01 复函 P07-R13 落码）：列表、`/count`、`/supplies` 都认。
   *
   * 服务端把键**分解为 类型/厂/(单号或物料)** 三参再查（索引友好）
   * ⇒ 实测 **0.17～0.20s**（直接比表达式要 1.25s，差 6～8 倍）。
   * ⇒ 「点这个来源 ⇒ 明细只出这一来源」**对库存类也成立**（库存类没有单据号，
   *   但有 `MAT:` 键 ⇒ 照样下钻得到）。
   */
  supplySourceKey?: string
  /**
   * **批量根订单 Id**（逗号多值；5号位 2026-12-01《复4号位：P07 运行侧两问回执》§四 **Q6** 落码）
   *
   * ✅ 后端把键拆成 `IN @RootOrderIds` 一次聚合：实测 **12 个根订单一次 181ms**
   *   （对照逐单 `rootOrderId` 2.34s × 12 ≈ 28s）⇒ 展开一个来源时**一次**调 `/demands` 即可补齐
   *   跨来源的「已承接 / 缺口」，不再逐单补齐。
   * ⚠️ 非正整数整项**丢弃**；空清单＝**不筛**（不是全放行）。
   */
  rootOrderIds?: string
  /**
   * **晚到状态**筛选（逗号多值；`LATE` / `ON_TIME` / `UNDETERMINED`）
   *
   * 2026-12-09（5号位 12-09 回执 Q1；后端 r14842～r14845）：
   *   - 列表支持 LATE/ON_TIME；**`/count` 三态全支持**（含 UNDETERMINED，谓词与列表同一表达式单源）。
   *   - ⚠️ 纯 UNDETERMINED 请求列表＝**空列表**（该态占全库绝大多数，不是异常明细）
   *     ⇒ 看数用 `/count`，别拉列表。
   */
  lateState?: string
  skip?: number
  take?: number
}

/**
 * **供给清单端点的查询参数**（`GET /api/pegging-trace/supplies` 与 `/supplies/count`）
 *
 * ⚠️ 与列表端点**完全同形**（同一 WHERE 单源、筛选参数全同）⇒ 用同一个类型，避免两处口径打架。
 */
export type PeggingSupplyQuery = PeggingTraceQuery
