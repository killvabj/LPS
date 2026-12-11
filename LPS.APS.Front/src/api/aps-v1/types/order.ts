/**
 * 订单 / 需求计划 DTO —— 与后端逐字段对齐（5号位 2026-10-17 回执后重做）
 *
 * 端点（`OrderQueryController.cs:28-170`，`[Route("api/order-query")]`）：
 *  - `GET /api/order-query?planVersionId=&...&pageIndex=&pageSize=`
 *      → `ApiResponse<PageResult<OrderListItemDto>>`（**服务端分页**，body.data = `{items,total,page,pageSize}`）
 *  - `GET /api/order-query/summary?planVersionId=` → `ApiResponse<OrderSummaryDto>`
 *  - `GET /api/order-query/{orderId:long}?planVersionId=` → `ApiResponse<OrderDetailDto>`
 *
 * **三个端点的 `planVersionId` 全部必填**（实测漏传一律 `code=400 "planVersionId is required"`）。
 *
 * DTO 源文件：`lps/LPS.APS.Core/Dto/OrderQueryDtos.cs:6-84` + `OrderSummaryDto.cs:6-25`。
 *
 * 实测（dev，2026-10-17，planVersionId=24 实有 21,518 行；planVersionId=157 实有 1 行）：
 *  - 字段名 **`MTS_InstructionNo` → JSON `mtS_InstructionNo`**（System.Text.Json CamelCase 只压首字母大写段）
 *  - `status` 实库值随版本而异（dev 2026-10-19 实测）：**新夜跑版 `PLANNED`**（v190 22,017 行、v195 1 行，
 *    0号位 10-17 裁定后 SP 显式写 `N'PLANNED'`）／**老版本 `Open`**（v2/v5 22,163 行，历史遗留）
 *    ⇒ 按冻结 `07:3611` 六值词表渲染，`Open` 作为历史遗留单列（见 `common.ts` ORDER_STATUSES 注释）
 *  - `delayStatus` 实测 `ON_TIME` 13,577 + `FIRST_DELAY/REPEATED_DELAY` 7,941 = 全量 21,518（**无 NULL 行**）
 *  - `customerName` / `customerSegment` **v24 全量 12,880/21,518 = 59.9%** 有值（其余因 `WhenWritingNull`
 *    整键省略 ⇒ `undefined`）。缺失源于 **ERP 源头**（`ERP_Order_Staging` 仅 45.8% 带客户名），非本链丢弃。
 *    ⚠️ 别按「列表前 N 行」抽样估覆盖率：列表 `ORDER BY Priority DESC, CustomerDueDate`，
 *    前 1000 行只有 40.7%（高优先级子集），均匀抽样 12 页 × 200 行得 60.9% —— 以全量 60% 为准。
 *  - `demandMaturityStatus`：**接口当前未投影**（实测 dev 2026-11-09 `/api/order-query` 单行最多 24 个键
 *    —— DTO 27 属性中 `promisedDate` / `demandMaturityStatus` 恒为 null ⇒ 整键省略—— **没有**它）。
 *    冻结禁令现行文本在 **`07 v5.1.16:266`**（旧版行位 07:244 已失效）：
 *    「`DemandMaturityStatus` V1严格NULL：**禁止从任何字段临时推断**」——禁的是「拿别的字段猜」，
 *    **不是「永不会有值」**；值由 `ERPOrderSyncService` 从 ERP 源头承接写入
 *    （`Order_Canonical` 实测有值 1,185 行 = FORECAST 1,184 + PRE_CONFIRMED 1，最后更新 2026-11-07 13:56:46）。
 *    ⇒ 口径：**待 5号位 投影后即可展示**，但**在此之前前端不建列**（键不存在 ⇒ 建列即恒空列）。
 *    依据：5号位 2026-11-09 回执（frontNew/docs/5号位-2026-11-09-P01至P13业务事实与API映射回执…md）
 *  - `promisedDate`：冻结 `07:3608` 有定义（承诺交期，APS 计算产物），当前**无写入方** ⇒ 恒空
 *    ⇒ 前端不渲染这一项
 *  - 详情 `{order, pegging, tasks}` —— **没有 `reasons` 键**；v24 实测 pegging / tasks 均 0 行
 *  - 工厂/产品族/排程域在 v24 单一取值：`CN` / `CYL` / `FAMILY_X`
 *
 * 注意：`Program.cs` 的 `JsonIgnoreCondition.WhenWritingNull` 会把 null 字段**整个键省略**，
 * 所以前端拿到的是 `undefined` 而不是 `null`，判空一律用 `== null`。
 *
 * 2026-12-07：**「晚到」两键回补进 DTO**（依据 5号位 2026-12-07《复4号位-R1晚到已补键走甲口径
 *   supplyLateCount 与 Undetermined 双键…》§一 R1，落码 r14807/r14808；dev 已实测有值）：
 *   - `supplyLateCount`（晚到行数）＋ **`supplyLateUndeterminedCount`（待定行数）**：
 *     口径＝**甲**（承接行 `ETA` vs A34 `BindingRefs[].NeedBy` 节点最早需用日）。
 *   - ⚠️ **本条推翻了 11-29「supplyLateCount 恒不出键 ⇒ 从 DTO 撤除」的处置**：
 *     那个前提（「ETA 全空 + 需用日全库无源」）**只对老批成立**，在新批已失效 ⇒ 键现在真出值。
 *   - ⚠️ **两键必须并读**：`late=0` 且 `undet>0` 时只显「晚到 0」＝**把不可判定说成准时**。
 *   - ⚠️ **缺键＝该订单无承接行**（≠ 0）⇒ 页面显「晚到 未提供」。
 *
 * 2026-11-18 交付 KPI 三个口径位**只改页面呈现，字段与契约不变**（用户：工厂用户读不懂内部术语）：
 *  - `caliber`：页面不再逐字回显（原文含「0号位裁 / MAX(PlannedEndTime) 读模型计算」等内部口径）
 *    ⇒ 口径含义改由页面标题「交付预测」+ 悬停说明承载；字段保留，后端若改成大白话可恢复展示。
 *  - `plannedCompletionSource`：页面显示短中文标签，切换仍由后端驱动（前端不改代码）。
 *  - `undeterminedOrders`：页面文案「日期/计划不可判定」→「未判定」（含义见该字段注释）。
 *
 * 2026-12-02：`OrderPeggingDto` 补 **`supplyWarehouseName`**（依据 5号位 2026-12-01《短知会——
 *   订单详情补 supplyWarehouseName_来源仓库为何未提供的定因与生效条件》§二/§四，r14589/r14590/r14592）。
 *   · 纯**新增可选键**，不改既有键语义；码空或字典未命中 ⇒ 该键不出现 ⇒ 页面按 `?? 未提供` 显示。
 *   · **生效条件**：运行侧部署 ≥ r14592 且跑出**下一轮新 PV** ⇒ 本 PV（999692）及更早仍恒「未提供」。
 *   · ⚠️ 本 PV 上 `pegging[]` 行**当前没有任何页面在渲染** ⇒ 本轮只补契约键，页面不新建列。
 *
 * 2026-12-02：`OrderTaskDto` 补 **十键只读投影**（依据 5号位 2026-12-02《致4号位——订单详情 tasks 补十二键回执
 *   —— 大工艺物料工序名执行批人工槽_资源列空之根因是人工槽无身份_关键路径与锁定是 false 而非空值》§二，
 *   后端 r14648 `OrderQueryDtos.cs` / r14649 `OrderQueryRepository.cs`）：
 *   - `operationName` / `stageCode` / `stageName` / `materialCode` / `materialName` /
 *     `manualSlotId` / `manualSlotName` / `resourceKind` / `stageExecutionBatchKey` / `stageExecutionBatchQty`。
 *   - ✅ **dev 已重建到位**（实测 2026-12-02 订单 14772064 / PV 999692，56 行）：14 键全部出现；
 *     `resourceKind` 分布 **DEVICE 36 / MANUAL_SLOT 20**（人工槽行**不带** `resourceCode`/`resourceName`
 *     ⇒ 这 20 行此前的「资源」格必然空白；§三.1 定因）。
 *   - ⚠️ **`isCriticalPath` / `isLocked` 是 `false` 不是空值**（`WhenWritingNull` 只吞 null）：
 *     `isCriticalPath`＝「已判定、不在关键链」；`isLocked`＝**写侧恒 false**（人工保护/锁定能力在 V1.1）
 *     ⇒ 页面**禁**按空值渲染（§三.2 / §三.3）。
 *   - ⚠️ **`resourceKind` 语义**：`DEVICE`（有设备）／`MANUAL_SLOT`（人工槽行，设备为空）
 *     ／`NONE`（两者皆无）——用它消解「资源列该显设备名还是槽码」。
 *
 * 2026-11-18（5号位《复函V环境-更新重启归Owner执行…》）：
 *  - `plannedCompletionSource`：**值变 ⇒ 标签必变，禁静默升级**（该函 §四 收讫条件；
 *    后端已把这条进护栏语义表第 10 行，我方两头夹）。
 *  - `commitmentStatus` 补注**缺键语义**（后端护栏语义表要求「每键一行：缺键=什么、禁解释成什么」）。
 *
 * 2026-11-20：交付 KPI 行增 `materialType`（依据 5号位-2026-11-20-复函-P01-P13收口v0.2清单十七项逐条裁决_三条可投影已落码B1F1J1_其余不可原因与后移给足-给4号位抄3号位.md
 *   §一 A2「FG/WIP 分区维度已落码」r14318）：
 *   · 判据 = **标准 `Material.MaterialType` 原值**（FINISHED_GOOD / SEMI_FINISHED / ASSY / RAW_MATERIAL），
 *     **禁**由品番前缀或工序属性推断。
 *   · ⚠️ `materialType` 的 null 有**两种含义**（前端须按行区分，勿一律显「未提供」）：
 *     ① 该行**不是**类型维度行（行类型维度 = null ⇒ 整键省略）⇒ 前端按 `orderType` 判定行别；
 *     ② 是类型维度行但标准类型缺失 ⇒ 显「未提供」。
 *   · `fgWipDimensionAvailable` 现为 **true**（r14318 起 FG/WIP 维度拆分已具备权威映射）。
 *
 * 2026-11-29：**物料大分类维度撤除，改按仓库类型分类**（依据 5号位-2026-11-29-知会4号位-需求与供给页物料大分类改仓库类型…md
 *   §一「Owner 11-29 指令：本页物料大分类按仓库类型分类」＋落码 r14512；用户 11-29 拍板
 *   「去掉物料大分类，改成仓库和订单类型方式」）：
 *   · 列表行增**仓库四键**：`warehouseCode` / `erpProperty` / `warehouseRole` / `warehouseCategory`（显示串）。
 *   · `delivery-kpi` 增参 `partitionBy`（`material` 默认 / `warehouse`），响应**回显**该键；
 *     `partitionBy=warehouse` 时行分区键落 `warehouseCategory`、`materialType` 整键省略。
 *   · `OrderQuery` 的 `materialType` 筛参**撤出前端**、改 `warehouseCategory`（后端两者都支持）。
 *   · ⚠️ `materialType` / `fgWipDimensionAvailable` **键一律保留**（后端原键不动；材料大分类仍可作并行维度）。
 *
 * 2026-11-21（依据《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4 P02 逐页核对）：
 *   · `OrderQuery` 补 **`riskLevel`** 筛选参数（后端 `QueryOrders` 早已支持，此前前端没暴露）
 *     ⇒ 支撑稿「统计卡点击即筛选并定位对象」中可精确复现的那部分（按期/延期/未判定三桶）。
 *   · 交付 KPI 的「未判定」桶与**列表行的交付状态缺键**是同一个桶（后端同一条 `RiskCaseExpr`）
 *     ⇒ 注释口径统一（原注释称二者「另一套语义」与后端实现不符）。
 *
 * 2026-11-23：新增 `OrderFacetsDto`（`GET /api/order-query/facets`，dev 实测 200）
 *   · 用途 = **筛选框候选**（产品族下拉按它收窄），不是统计面板。
 *   · ⚠️ 六维取值统一 `{value, count}`；`productFamilyCodes` 的值 = **真族码**（`FRL` 等），
 *     **不是** RBAC 范围字典里 3号位 2026-09 种子契约的占位大族（`INJECTION`/`ASSEMBLY`/`TEST`）。
 *   · ⚠️ **随筛选走**：带 `productFamilyCode` ⇒ 六维塌缩 ⇒ 取候选时须剔除自身那一维。
 *
 * 2026-11-29：**facets 增两维**（依据 5号位-2026-11-29-复函4号位-逐列空值排查回执_R1生产指示源侧本就无客户_
 *   R2Stage维持未提供不出0_带37单实证_R3facets两维已落码_C1C2口径确认-给4号位抄3号位0号位.md §三 R3，
 *   落码 r14533／r14534／r14535，护栏 159/159）：
 *   · `orderTypes`：`PRODUCTION_INSTRUCTION` 7,601／`SALES_ORDER` 2,646（与列表 `orderType` 同一码表）。
 *   · `warehouseCategories`：**显示串**（现场库 7,275／出口制品库 2,646／追加工现场库 326）
 *     ⇒ 与 `warehouseCategory` 筛参**同一命名空间**（只能传显示串，禁原始仓码）。
 *   · ⚠️ 两键都标**可选**（`?`）：运行侧未重建到 ≥r14535 时整键不存在 ⇒ 前端回落既有候选，不清空下拉。
 *
 * 2026-11-27：**OR3 丙**两个契约项补进前端类型
 *   （依据《APS_V1_3号位致4号位5号位_P02订单页业务范围_裁丙行上执行部门列加服务端筛选不裁乙可见性收窄_
 *   OR1OR2OR3与边界备位_回执_v1.0_20261124.md》§二 OR1/OR3；落码：5号位 r14409～r14414）：
 *   · `OrderListItemDto.execDepartmentCodes`：**行上**执行部门 `DeptCode` 去重集合（可空数组）；
 *     **可见性不按本维收窄**（丙）⇒ 只「告知」这单的活儿落在哪几个课，不是权限过滤。
 *   · `OrderQuery.departmentCode`：**服务端**筛选入参，后端 `ParseCsv` ⇒ **逗号多值**；
 *     入参为空 = 全量口径不变（dev 实测 2026-11-27：全量 total 10,247，
 *     带 `BJ_ASSY_制造5-1课722HL` ⇒ total 1,497）。
 *   · 列表 / COUNT / summary / facets / delivery-kpi 同一 WHERE ⇒ total 与 KPI 随筛动。
 *
 * 2026-11-29：P02 默认列「品番/品名」「供给问题概要」「Stage/未排概要」三个键位补进前端类型
 *   （依据《P01-P13 收口核对稿 v0.2》§4 P02「建议默认列」；当时后端**尚未投影**，键不出现⇒显「未提供」）：
 *   · `materialName`（品名）—— 列表 SQL **已有** `LEFT JOIN Material m` ⇒ 后端补一列投影即可；
 *   · `supplyGapCount` / `supplyLateCount`（供给问题概要）—— 键名待 5号位 确认；
 *   · `stageCount` / `unscheduledStageCount`（Stage/未排概要）—— 键名待 5号位 确认。
 *   ⚠️ 四个摘要键**禁前端自算**（稿 P02：「4号位不得从当前分页自行统计」）。
 *   ⚠️ 缺键 ≠ 0：键缺显「未提供」，`0` 才显「0 条」。
 *   ⚠️ **本条已被下一条（11-29 六键定名）取代**：`supplyLateCount` 已撤除，另补 `supplyGapQty` /
 *     `scheduledStageCount` ⇒ 现为**六键**（品名 1 + 供给 2 + Stage 3）。
 *
 * 2026-11-29：行级供给/Stage 摘要**六键定名**（依据 5号位-2026-11-29-复函4号位-P02行级供给与Stage摘要及品名已落码_
 *   六键定名_口径逐条明示_supplyLate不出键因ETA全空与需用日无源_候提交-给4号位抄0号位3号位.md，落码 r14522/r14523）：
 *   · `materialName`（品名）——**已落码**（`selectCols` 在既有 `LEFT JOIN Material m` 上多投影 `m.MaterialName`，零额外 JOIN）；
 *     缺键 = 主数据无品名 ⇒ 显「品名未提供」，**禁由品番反推**。
 *   · `supplyGapCount`（缺口行数）＋ **`supplyGapQty`**（缺口量 Σ(需求量−已分配量)，**本批新增键**）
 *     —— PSA 按 `RootOrderId` 聚合，行内 `DemandQty > AllocatedQty` 计为缺口；行数＝条数、量＝差额之和。
 *     **本 PV 无 PSA 批 ⇒ 两键省略（＝未提供）**；有批但该单无缺口 ⇒ `0`（事实）。
 *   · `supplyLateCount` —— **后端确认恒不出键**（硬证据：PSA.ETA 有值 0/99,564；需求需用日全库无源；
 *     `CommitmentStatus` 全 NULL）⇒ 不可算 ⇒ **前端不读此键**，页面固定显「未提供（需用日无源）」
 *     ⇒ 该键**从 DTO 撤除**（留着会诱导后人去读一个永远不来的键）。
 *   · `stageCount`（该订单**物料**在生效 `RoutingStage` 的 `StageCode` 去重数；**无路由行 ⇒ null**）、
 *     `scheduledStageCount`（该订单 `Task.StageCode` 去重数；**无 Task ⇒ `0`＝事实**）、
 *     `unscheduledStageCount`（路由集与已排集的**差集**大小；`stageCount` 为 null ⇒ null）。
 *   ⚠️ 六键全部 `int?/decimal?`；**缺键 ≠ 0**：缺键显「未提供」，`0` 显「0」（5号位 11-29 复函 §三 两态纪律）。
 *
 * 2026-11-29：仓库四键的**分类源改道** + KPI 分区键已投影（依据 5号位-2026-11-29-复函4号位-
 *   AB两阻断修复_A改走订单级staging仓码链实测秒内_B分区列别名修复_分区构成变化须知_详情端点不受影响…md
 *   §一/§二/§三/§四，落码 **r14531**）：
 *   · **分类源**从「物料主数据里的仓库属性」改为「**订单自己的仓**」（本地订单暂存表仓码 → 268 行小字典）
 *     ⇒ 仓库四键的**值集合随之变化**（本 PV 999473：现场库／追加工现场库／出口制品库；
 *     旧的 中间库／M库 口径**作废**——是源定义差异，不是缺陷）。
 *   · `DeliveryKpiRowDto.warehouseCategory` 现**确实出键**（分区列加别名 `AS PartitionValue` 修复）
 *     ⇒ `partitionBy=warehouse` 的分区行带本键、页面正常出三张卡。
 *   · `OrderQuery.warehouseCategory` 筛参与分区**同集合**（实测 7,275／326／2,646），
 *     **只能传显示串**（传原始码 0 行且慢 13～15 s）。
 *   · 详情端点（`GetOrderDetailAsync`）自带 FROM ⇒ **不受本批改道影响**，前端零改动。
 */

import type { IsoDateTime, OrderRiskLevel } from './common'

/**
 * 订单列表一行（= 后端 `OrderListItemDto`，`OrderQueryDtos.cs:6-35`）
 *
 * 一行 = 一张订单在某个 PlanVersion 下的快照，不是订单汇总。
 */
export interface OrderListItemDto {
  id: number
  planVersionId: number
  /** 订单规范化 Id（跨 PlanVersion / Domain 稳定；§10A.1「已有订单提前」用它做 payload） */
  orderCanonicalId?: number
  orderNo: string
  /** 实测取值 `PRODUCTION_INSTRUCTION`；值域未收敛，按开放字符串处理 */
  orderType: string
  /**
   * 物料大分类（FG/WIP 维度）—— 5号位 2026-11-23 复函 **A6** 已落码（列表行 `LEFT JOIN Material`）。
   *
   * - 源 = 标准 `Material.MaterialType` 原值（`FINISHED_GOOD / SEMI_FINISHED / ASSY / RAW_MATERIAL / MFG`）。
   * - **缺键 = 主数据缺行 = 未提供** ⇒ 前端**禁**由品番前缀 / ERP 工序属性 / Routing 翻译推断。
   *
   * ⚠️ 2026-11-29：**本页不再渲染此维度**（Owner 指令「本页物料大分类按仓库类型分类」，
   *   5号位 11-29 知会；用户 11-29 拍板「去掉物料大分类，改成仓库和订单类型方式」）
   *   ⇒ 键**保留**（后端原键不动、仍可作并行维度），页面只读 `warehouseCategory`。
   */
  materialType?: string | null
  /**
   * 仓库分类四键 —— 5号位 2026-11-29 知会 §一（Owner 指令：物料大分类改按仓库类型分类）。
   *
   * ⚠️ **分类源已于同日 r14531 改道**（5号位 11-29 复函《AB 两阻断修复》§一）：
   *   四键不再取自 264 万行的物料 Master 链（跨服务器，47 s），改取**订单自己的仓**
   *   （本地订单暂存表的仓码 → 268 行小字典）⇒ **值集合随之变化**
   *   （本 PV 999473：现场库／追加工现场库／出口制品库；旧的 中间库／M库 口径**作废**）。
   *
   * - `warehouseCode` = 仓码；`erpProperty` = ERP 属性原值（`XC/ZP/…`）；
   *   `warehouseRole` = 仓角色原值。
   * - `warehouseCategory` = **显示串**（后端给的**中文显示值**，如 现场库／追加工现场库／出口制品库），
   *   前端**不翻译、不推断**（禁由品番前缀 / ERP 工序属性 / Routing 猜）。
   * - ⚠️ **缺键 = 该单在仓码链上取不到仓 = 未提供** ⇒ 页面显「未提供」（诚实降级，不出错数）。
   *   （staging 是同步暂存表，存在清换批可能 ⇒ 某 PV 可能整体缺键。）
   */
  warehouseCode?: string | null
  erpProperty?: string | null
  warehouseRole?: string | null
  /** 仓库类型**显示串**（页面唯一渲染的仓库维度值；点卡回筛即用这个值） */
  warehouseCategory?: string | null
  /**
   * 执行部门（生产课）编码集合 —— **OR3 丙**（3号位 2026-11-24 回执裁丙；5号位 r14409～r14414 已落码）。
   *
   * - 源 = 该订单在本版本窗内各工序的执行部门 `DeptCode` 去重集合（`Task.ProductionDepartmentId→DeptCode`）。
   * - **可见性不按本维收窄**（丙）：本字段只「告知」这单的活儿落在哪几个课，不是权限过滤。
   * - 缺键 / 空数组 = 该单在本版本**无排产任务**（无工序）⇒ 页面显示「—」，不拿空串冒充。
   */
  execDepartmentCodes?: string[]
  materialCode: string
  /**
   * 品名（`Material.MaterialName`）
   *
   * ✅ **已落码**（5号位 2026-11-29 复函 §四，r14522）：列表 `selectCols` 在**既有** `LEFT JOIN Material m`
   *   上多投影 `m.MaterialName` ⇒ 零额外 JOIN 成本。
   *   ⇒ 前端按「键缺 ⇒ 品名未提供」渲染，**禁由品番反推品名**（主数据未维护品名是常态）。
   */
  materialName?: string
  materialId: number
  /** v24 全量 59.9% 有值（缺失源于 ERP 源头未带；未填的行整个键被省略） */
  customerName?: string
  /** 实测与 customerName 同批有/无（同一份来源） */
  customerSegment?: string
  factoryCode?: string
  factoryId: number
  productFamilyCode?: string
  domainKey?: string
  quantity: number
  uom: string
  customerDueDate: IsoDateTime
  /**
   * 承诺交期（`07:3608`，APS 计算产物）—— **当前无写入方，恒空** ⇒ 前端不渲染。
   * 勿与 `customerDueDate`（客户要求交期，实库 100% 有值）混用。
   */
  promisedDate?: IsoDateTime
  priority: number
  /**
   * 订单状态。
   *
   * 冻结 `07:3474` 值域 = `OPEN / CLOSED / CANCELLED`（默认 OPEN，准入条件 `WHERE Status = 'OPEN'`）；
   * 实库却是 `Open`（65,824 行）与 `CONFIRMED`（1 行）—— 大小写漂移 + 多出一个词。
   * 写入侧在 2号位（`ERPOrderSyncService.cs:279` 的 `order.Status ?? "Open"`），已归 2号位。
   *
   * 故此处用 `string` 而非窄联合：前端按冻结词表渲染、遇未知值原样降级，绝不做枚举校验（否则整表渲染空标签）。
   */
  status: string
  /**
   * 延迟状态（`Order.DelayStatus`）—— **ERP/ODS 独立维度**，冻结 `07:2688` / `07:2666`，
   * 值域 `ON_TIME / FIRST_DELAY / REPEATED_DELAY`（V1 简化超期均记 FIRST_DELAY）。
   *
   * ⚠️ **不得当「本版本是否延期」的标签用**：冻结 `01 §64` 红线明文禁止用 `Order.DelayStatus`
   *   替代当前 PlanVersion 的交付结果。页面上的交付判定一律读 `riskLevel`。
   *   本字段保留在 DTO 里（后端仍返、筛选仍可按它筛），但前端不再据此渲染状态标签。
   */
  delayStatus?: string
  /**
   * 交付风险等级 —— **计划派生**判定（5号位 2026-11-02 答复函 §一 Q1 选甲新增）。
   *
   * 判定 = 冻结 `01 §64` 唯一判定：`本版本有 Task 且 MAX(PlannedEndTime) > CustomerDueDate`
   * ⇒ `DELAYED`；有 Task 且未超交期 ⇒ `ON_TRACK`（按期与提前同归此值）。
   *
   * **缺键语义（关键）**：本版本**无 Task（未排产）或无交期** ⇒ 后端整键省略
   *   （`WhenWritingNull`）⇒ 前端渲染「未判定」，**绝不能落进「按期」**。
   *
   * dev 实测（2026-11-02，r14009 已部署）：v999333 共 310 单 —— `DELAYED` 1 单
   *   （O20630651，同时 `delayStatus=ON_TIME`，正是原「未延迟 + 超期 15.4 天」打架那一单）、
   *   其余 309 单缺键（未排产）；v999334 共 53 单 —— `ON_TRACK` 1 单、其余 52 单缺键。
   *
   * ⚠️ **只有列表端点带这个字段**：详情端点 `GET /api/order-query/{id}` 的 `order` 是另一条
   *   SQL，**不返 `riskLevel` / `delayHours` / `plannedCompletionTime`**（dev 实测）⇒
   *   抽屉要显示计划派生结论，只能取**打开抽屉的那一行列表数据**，不能对详情响应判空。
   */
  riskLevel?: OrderRiskLevel
  /**
   * 需求成熟度 —— **接口当前未投影 ⇒ 该键不出现**（dev 2026-11-09 实测 `/api/order-query`
   * 单行最多 24 个键，其中**没有**它）。
   *
   * 冻结禁令现行文本在 **`07 v5.1.16:266`**（旧版行位 `07:244` 已失效）：
   * 「`DemandMaturityStatus` V1严格NULL：**禁止从任何字段临时推断**」——禁的是「拿别的字段猜」，
   * **不是「永不会有值」**；值由 `ERPOrderSyncService` 从 ERP 源头承接写入
   * （`Order_Canonical` 实测 1,185 行有值 = FORECAST 1,184 + PRE_CONFIRMED 1）。
   *
   * ⇒ 前端口径：**不渲染，也不做任何推断**（键不存在 ⇒ 建列即恒空列）；待 5号位 投影后再接。
   * 中文译名（预测/预确认）待 0号位 定。依据 5号位 2026-11-09 回执。
   */
  demandMaturityStatus?: string
  /** 生产指示号（PI 物理身份，冻结 07:2678）；后端属性名 `MTS_InstructionNo`，JSON 键为 `mtS_InstructionNo`（CamelCase 只压首段） */
  mtS_InstructionNo?: string
  bomno?: string
  /**
   * APS 预计完成时间 = 该订单在当前版本全部 Task 的 MAX(PlannedEndTime)（后端算，冻结 01:1908 第 2 项；13 §十一 禁前端自算）。
   * 未排程（无 Task 行）= null ⇒ WhenWritingNull 下**整个键被省略** ⇒ 判空用 `!= null`，禁 `=== undefined`。
   * dev 2026-10-19 实测 v190/v195/v2 各 200 行 **0 命中**（这三个版本订单都没有 Task 行）。
   */
  plannedCompletionTime?: IsoDateTime
  /**
   * 延期时长（自然小时）：仅当 预计完成日期 > 客户交期时有值；未延期 / 未排 = 键省略（两态不混，别用 0 顶替）。
   * 同上，dev 2026-10-19 实测 0 命中。
   */
  delayHours?: number
  /**
   * 主因代码（冻结 07:4966 列定义；取该订单 Explanation 事实中 ImpactHours 最大的非空 ReasonCode）。
   *
   * ⚠️ **值域不干净**：冻结 07:4937 只承认 15 码，07:4935「解释阶段门禁」明文「未新增 `UNKNOWN`、
   * `BATCH_POLICY_MISSING` 或中文Phase」——但 dev 实测（v2 前 200 行）79 行有值里 **多数不在 15 码内**
   * （`BATCH_POLICY_MISSING` 66、`MISSING_PRODUCTION_DEPARTMENT_CONTEXT` 5、中文散文 7，只有
   * `RESOURCE_CAPACITY_WAIT` 3 合规）。⇒ 渲染必须走 `REASON_CODE_LABELS` + 「待核对·」降级，**禁原样当权威码展示**。
   */
  primaryReasonCode?: string

  // ===== 2026-11-29：P02 默认列「供给问题概要 / Stage 未排概要」的行级摘要（**已落码** r14522）=====
  //
  // 冻结依据：《P01-P13 收口核对稿 v0.2》§4 P02 默认列末段
  //   「…｜供给问题概要｜Stage/未排概要｜展开与P03」。
  // 键名与口径依据：5号位-2026-11-29-复函4号位-P02行级供给与Stage摘要及品名已落码…md §一 / §二 / §三。
  //
  // ⚠️ **禁前端自算**（稿 P02 交付 KPI 段明文：「4号位不得从当前分页自行统计」；列表 1 万行也不能前端逐行拉明细）。
  //   后端为**页级批量**聚合（按本页订单 Id 的 `IN` 一批查，无 N+1）⇒ 前端只读行上键。
  //
  // **缺键语义（两态不混，5号位 11-29 复函 §三）**：
  //   - 键缺 / `null` ⇒ **后端没给这一位**（本类数据不存在 / 不可判定）⇒ 页面显「未提供」；
  //   - `0` ⇒ 后端给了，**确实是 0**（该单确实没有缺口 / 没有 Task 阶段）⇒ 页面显「0」。

  /**
   * 供给缺口**行数**（该根订单下供给分配行中「未足额」的行数）
   *
   * 口径（5号位 11-29 复函 §二.1）：PSA（`PeggingSupplyAllocation`）按 `RootOrderId` 聚合，
   * 行内 `DemandQty > AllocatedQty` 计为缺口；行数＝条数。
   * **本计划版本无 PSA 批 ⇒ 两键省略（＝未提供）**；有批但该单无缺口 ⇒ `0`（事实）。
   *
   * ⚠️ **不表示整单已延期**：供给未足额 ≠ 一定导致整单延期（稿 P02 绝对边界）。
   */
  supplyGapCount?: number | null
  /**
   * 供给缺口**量**（Σ(需求量 − 已分配量)）
   *
   * 口径同上（5号位 11-29 复函 §一）：与 `supplyGapCount` 同批聚合、同生共死。
   * ⚠️ 单位后端未随键给出 ⇒ 前端**不补单位**（行上「数量＋单位」列另有订单单位，不套用）。
   */
  supplyGapQty?: number | null
  /**
   * **晚到行数**（5号位 2026-12-07 复函 R1 落码 r14807/r14808；口径＝**甲**）
   *
   * 口径（5号位 12-07 复函 §一）：
   *  - 判定＝承接行 `ETA` **晚于**该节点的需用日（`ETA > NeedBy`）；
   *    需用日权威源＝**A34 `EvidenceJson.BindingRefs[].NeedBy`**（同一节点多条边取最早值）。
   *  - ⚠️ **不用** `KnownAvailableTime` 比（那是"可用"不是"到位"）、**不用**客户交期顶替需用日。
   *  - ⚠️ **缺键＝该订单无承接行**（≠ 0）⇒ 页面显「晚到 未提供」。
   *  - ⚠️ **必须与 `supplyLateUndeterminedCount` 并读**：`supplyLateCount=0` 且待定>0 时
   *    **只显「晚到 0」＝把不可判定说成准时**（后端明令的错误渲染）。
   */
  supplyLateCount?: number | null
  /**
   * **待定行数**（判不出晚到的行数；5号位 12-07 复函 R1）
   *
   * ＝ **（有 ETA 无需用日）∪（有需用日无 ETA）** 的行数。
   * ⚠️ 两侧皆缺的行（如库存行无到货语义）**不入分母、不算待定**。
   * ⚠️ 与 `supplyLateCount` **同生共死**（无承接行 ⇒ 两键都不出）。
   */
  supplyLateUndeterminedCount?: number | null
  /**
   * 该订单**物料**在生效 `RoutingStage`（`IsActive=1`）的阶段全集大小（`StageCode` 去重）
   *
   * 口径（5号位 11-29 复函 §二.3，选稿的 ② 路线）：「订单**应做多少**阶段」的语义，不是「排了多少」。
   * **该订单物料无路由行 ⇒ `null`（省略键＝不知道）**——与 `0` 必须分开。
   */
  stageCount?: number | null
  /**
   * 该订单**已排出 Task** 的阶段数（`Task.StageCode` 去重）
   *
   * 口径（5号位 11-29 复函 §二.3）：**无 Task ⇒ `0`（事实，不是未提供）**。
   */
  scheduledStageCount?: number | null
  /**
   * 该订单**未排出 Task** 的阶段数（路由阶段集与已排阶段的**差集**大小）
   *
   * 口径（5号位 11-29 复函 §二.3）：`stageCount` 为 null（无路由行）⇒ 本键亦为 null。
   * ⚠️ 与列表「交付状态＝未排产」**不是同一个数**（后者是整单级），禁混读。
   */
  unscheduledStageCount?: number | null
}

/** Pegging 承接一行（`OrderQueryDtos.cs:57-70`） */
export interface OrderPeggingDto {
  allocationSequence: number
  materialCode: string
  allocatedQty: number
  supplyType: string
  supplyFactoryCode?: string
  supplyWarehouseCode?: string
  /**
   * 来源仓库**名称**（5号位 2026-12-01 短知会 §二 新增键，r14589/r14590/r14592）
   *
   * 源：`supplyWarehouseCode → ext_MES_ProcessCode_View.processname`（268 条字典，与供给追溯页同源同解析）。
   * ⚠️ **码空或字典未命中 ⇒ 该键不出现**（后端 `WhenWritingNull` 语义）⇒ 前端拿到 `undefined`，
   *   页面按 `supplyWarehouseName ?? 未提供` 显示，**禁**拿订单仓/物料仓顶替。
   * ⚠️ **生效条件**：运行侧部署 ≥ r14592 **且**跑出下一轮新 PV ⇒ 本 PV（999692）及更早仍然未提供。
   */
  supplyWarehouseName?: string
  erpProperty?: string
  supplyDocumentNo?: string
  supplyDocumentType?: string
  eta?: IsoDateTime
  knownAvailableTime?: IsoDateTime
  /**
   * 履约承诺状态（值域见 `codeLabels.ts` 的 `COMMITMENT_STATUS_LABELS`：
   * `COMMITTED` 已承诺／`CONFIRMED` 已确认／`ESTIMATED` 估算／`NOT_COMMITTED` 未承诺／`UNKNOWN` 未提供）。
   *
   * ⚠️ **缺键语义**（后端护栏语义表要求「每键一行：缺键=什么、禁解释成什么」）：
   *   键缺 / 空值 ⇒ **后端没给这一位** ⇒ 页面显「未提供」，
   *   **禁**解释成「未承诺」（那是 `NOT_COMMITTED` 的确定值）、**禁**解释成「已承诺」。
   *   `UNKNOWN` 是后端**给了的**「未提供」值，与键缺同义显示，但**不得**互相推断。
   */
  commitmentStatus?: string
  supplyMode?: string
}

/**
 * 生产任务一行（`OrderQueryDtos.cs:73-90`）
 *
 * 2026-12-02：补 **十键只读投影**（5号位 2026-12-02 回执 §二，后端 r14648/r14649）。
 * 每键的「缺键 / 空值语义」按回执 §二 表逐条落地（页面按此渲染，**禁**跨语义互推）：
 *  - `operationName`：**空 = O34 三元唯一未命中**（不是「没算」）⇒ 页面显「工序名未提供」，不拿工序码顶替。
 *  - `stageCode`：本 PV 0/476,287 空；`stageName`：`ext_MES_StageDict` 字典未命中 = null（未命中即无中文名）。
 *  - `materialCode` / `materialName`：`Task.MaterialId → Material` 未命中即 null（**本单 0 未命中**）。
 *  - `manualSlotId`：**设备工序 = null**（不是 0）；`manualSlotName`＝`ManualCapacitySlot.SlotCode`（槽码）。
 *  - `resourceKind`：**恒有值**三态 —— `DEVICE`（设备行）／`MANUAL_SLOT`（人工槽行）／`NONE`（两者皆无）。
 *  - `stageExecutionBatchKey`：`Task.StageExecutionBatchDraftKey`（**内部归组键**，仅追溯用，页面不外露）。
 *  - `stageExecutionBatchQty`：**整批数量**（可空列原值）⇒ 与本行 `quantity`（这一道工序的数量）**两个数**。
 *    ⚠️ **2026-12-08 口径订正**（5号位《执行批数量列三问答毕…》Q1/Q2，后端零改动）：
 *      · 该值＝**整批的需求净产出量**（≠本行加工量；良率<100% 时本行更大）；
 *      · **归组粒度＝批键 × Stage** ⇒ 不跨订单、不跨 Stage；
 *      · **两个键都没下发**＝该行不在执行批归组里（连续份额按设计不拆不合）⇒ **不是漏数**。
 */
export interface OrderTaskDto {
  taskId: number
  taskNo: string
  operationCode?: string
  /** 工序名称（`Task.OperationName` 原值）；缺键 = O34 三元唯一未命中，**不是没算** */
  operationName?: string
  operationSeq: number
  /** 阶段码（`Task.StageCode`）；⚠️ 与工序 `operationCode` 是**两个层级**，不可混用 */
  stageCode?: string
  /** 阶段名（`ext_MES_StageDict.StageName` 左连）；字典未命中 ⇒ 键缺 ⇒ 回落冻结字典 `stageLabelOf` */
  stageName?: string
  /** 任务侧物料编码（`Task.MaterialId → Material`）；未命中 ⇒ 键缺 */
  materialCode?: string
  /** 任务侧物料名称；未命中 ⇒ 键缺（**禁**用订单侧物料顶替） */
  materialName?: string
  resourceCode?: string
  resourceName?: string
  /** 人工槽 Id（`Task.ManualSlotId`）；**设备工序 = null**（不是 0） */
  manualSlotId?: number
  /** 人工槽码（`ManualCapacitySlot.SlotCode`，如 `外观检查_SLOT_03`）；未命中 ⇒ 键缺 */
  manualSlotName?: string
  /**
   * 资源种类（后端 SQL `CASE` 计算）：`DEVICE` 有设备／`MANUAL_SLOT` 人工槽（**设备为空**）／`NONE` 两者皆无。
   * ⚠️ 类型上按**可选**声明：r14649 之前的 dev 重建不含此键 ⇒ 前端须容忍缺键（回落旧渲染）。
   */
  resourceKind?: 'DEVICE' | 'MANUAL_SLOT' | 'NONE'
  /** 执行批归组键（`Task.StageExecutionBatchDraftKey`）；**内部键**，仅追溯/分组用，页面不外露 */
  stageExecutionBatchKey?: string
  /** 执行批**整批**数量（`Task.StageExecutionBatchQty`）；一批 136 拆 68/68 时本行 `quantity` = 68、此处 = 136 */
  stageExecutionBatchQty?: number
  quantity: number
  /** 计划加工数量（含良率损耗）；U05：与 `quantity`（净产出）不混淆 */
  plannedProcessQty?: number
  plannedStartTime?: IsoDateTime
  plannedEndTime?: IsoDateTime
  duration?: number
  status: string
  /**
   * 是否在关键链上。
   * ⚠️ **是 `false` 不是空值**（`[Task].IsCriticalPath` 是 `bit NOT NULL`，序列化只吞 null）
   *   ⇒ `false` 的语义是「**已判定、不在关键链**」，页面**禁**按空值渲染（显「否」）。
   */
  isCriticalPath: boolean
  /**
   * 是否被锁定。
   * ⚠️ **写侧恒 `false`**（`PeggingOrchestrator.cs` 硬编码，人工保护/锁定整体后移 V1.1）
   *   ⇒ `false` 的语义是「**该能力未启用**」，页面显「未启用」（不是「未锁定」，免被读成「已判定未锁」）。
   */
  isLocked: boolean
  mtS_InstructionNo?: string
}

/**
 * 订单详情（`OrderQueryDtos.cs:42-54`）
 *
 * 只有三块 —— **后端没有 `reasons` 键**（原前端 DTO 的 `reasons` 是自拟的，见文件头实测口径）。
 */
export interface OrderDetailDto {
  order: OrderListItemDto
  pegging: OrderPeggingDto[]
  tasks: OrderTaskDto[]
}

/**
 * 订单状态聚合（`OrderSummaryDto.cs:6-25`）
 *
 * ⚠️ **2026-11-02 口径全换（5号位 r14009 答复函 §二）**：三桶（`onTimeCount` /
 * `delayedCount` / `unscheduledCount`）**全部改为计划派生** —— 判据与列表 `riskLevel` 同源
 * （冻结 `01 §64`：`本版本有 Task 且 MAX(PlannedEndTime) > CustomerDueDate` 即为延期）。
 * 原口径（按 `o.DelayStatus` 聚合 = ERP 维度）已废除：那是「两个世界」，
 * 会让 KPI 与格子各说各话（v999333 曾出现「格子未延迟 / KPI 延迟 0」）。
 *
 * **恒等式**：`onTimeCount + delayedCount + unscheduledCount === totalCount`（三桶互斥且穷尽）
 * ⇒ 可直接作探针断言。dev 实测：v999333 `310 = 0 + 1 + 309`、v999334 `53 = 1 + 0 + 52`。
 *
 * `riskCount` 仍是另一张表（`OrderScheduleSummary`，dev 0 行、当前无写入方）⇒ 前端**不渲染**。
 */
export interface OrderSummaryDto {
  planVersionId: number
  /** 该版本订单总数（`COUNT(*)`，与列表 `total` 同 WHERE 口径） */
  totalCount: number
  /**
   * 按期单数（**计划派生**）：本版本**有 Task** 且未超交期。
   *
   * ⚠️ 不含「无交期」与「未排产」—— 那两类归 `unscheduledCount`（缺键 ⇒ 未排产/不可判定）。
   */
  onTimeCount: number
  /** 延期单数（**计划派生**）：本版本有 Task 且超交期（`MAX(PlannedEndTime) > CustomerDueDate`） */
  delayedCount: number
  /**
   * `OrderScheduleSummary.RiskLevel IN ('AT_RISK','DELAYED')`（冻结 `07:4965` RiskLevel 值域）。
   *
   * ⚠️ 前端**不渲染**：查的是另一张表 `OrderScheduleSummary`，dev 实测 v24 = 0，
   * **无法区分「无风险」与「该表无数据」** —— 两者返回的都是 0。渲染它等于告诉用户「零风险」，
   * 而事实是「不知道」。要展示需后端补一个「该表行数」或风险卡下线。
   */
  riskCount: number
  /**
   * 未排产 / 不可判定单数（**计划派生**，2026-11-02 起为**实值**，不再是 `CAST(0 AS INT)` 字面量）：
   * 本版本**无 Task 行**（未排产）**或无交期**的订单数。
   *
   * 与 `onTimeCount + delayedCount` 互斥且穷尽 ⇒ 三桶之和恒等于 `totalCount`。
   * dev 实测：v999333 = 309、v999334 = 52（这两个真实小版本「绝大多数未排产」是正常形态，勿当异常）。
   */
  unscheduledCount: number
}

/**
 * P02 交付 KPI 分区聚合（5号位 2026-11-17 B2，r14250～r14255 已落码；dev 实测 11-17）
 *
 * `GET /api/order-query/delivery-kpi?planVersionId=…[&与列表同名同义的全部筛选参数]`
 *
 * ⚠️ **与 `OrderSummaryDto` 是两套读法，别并排显示**（5号位 11-17 复函 §五）：
 *   本端点 = 交付 KPI 唯一口径（计划派生、日期级、当天完成=按期、随筛选走）；
 *   summary 三桶留给列表 `riskLevel` 筛选的同源用途，**不再当 KPI 展示**。
 *
 * ⚠️ 判定式 = 后端类级常量 `RiskCaseExpr`（与列表 `riskLevel` 列、summary **逐字同文**）
 *   ⇒ 卡片与点开的行集逐位一致，不会出现「格子说按期、KPI 说延期」。
 *
 * dev 实测（PV 999473，11-17）：
 *   总计 10,247 = 按期 941 + 延期 4,720 + 不可判定 4,586（恒等式逐位合）；
 *   `targetPercent` **整键省略**（`decimal?` null + `WhenWritingNull`）⇒ 不出目标达成率；
 *   `fgWipDimensionAvailable=false` ⇒ **不出 FG/WIP 卡片**（不是出空卡）。
 */
/**
 * 交付 KPI 的**分区维度** —— 5号位 2026-11-29 知会 §一（落码 r14512）：
 * `material`（默认，原 FG/WIP 口径）／`warehouse`（仓库类型分区）；非法值后端 400。
 */
export type KpiPartitionBy = 'material' | 'warehouse'

export interface DeliveryKpiResultDto {
  planVersionId: number
  domainKey?: string
  /** `false` = 计划版本不存在（此时 `rows` 为空数组） */
  versionExists?: boolean
  /** `true` = 越权（域/工厂范围不足，fail-closed） */
  scopeDenied?: boolean
  /**
   * 判定口径原文（后端写死一段话）。
   *
   * ⚠️ 2026-11-18 用户口径（工厂用户读不懂内部术语）：**页面不再逐字回显这一段**。
   *   dev 实测原文＝「计划预计按期率（非实际交付准交率）；日期级判定、当天完成=按期（0号位裁）；
   *   计划完成=同PV Task MAX(PlannedEndTime) 读模型计算；分母=去重根订单含未判定」
   *   ⇒ 括号里的「0号位裁」「MAX(PlannedEndTime) 读模型计算」属内部口径，工厂用户读不懂。
   *   口径**含义不丢**：改由页面标题「交付预测（按当前筛选）」+ 悬停说明承载
   *   （让人知道这是预测的按期情况，不是实际交付准交率）。
   *   字段保留（不删、不改契约）—— 若后端把该段改写成一句大白话，我方可恢复逐字展示。
   */
  caliber?: string
  /**
   * 计划完成时刻来源：`readmodel_task_max`（读模型计算，同 PV Task MAX(PlannedEndTime)）
   * → 将来 2号位正式归集列落库后切 `formal`。
   * 页面按本位显示短中文标签（2026-11-18：「计划完成时间取自排产任务（测算值）」／
   * 「计划完成时间取自正式归集（正式结果）」，原文「口径来源：…（读模型）」含内部术语，不上页面），
   * 切换**不需要前端改代码**；未知值原样透出。
   *
   * ⚠️ **值变 ⇒ 标签必变，禁静默升级**（5号位 2026-11-18 复函V §四 收讫条件）：
   *   语义切换（测算值 → 正式结果）**用户须可感知** ⇒ 两个已知值的中文标签必须明显不同；
   *   未知值**不得**回落成任一已知标签（否则等于假装口径没变）。
   *   自证：`scripts/selfverify-order-kpi-source-label.mjs`。
   */
  plannedCompletionSource?: string
  /**
   * `true` = FG/WIP 维度拆分**已具备权威映射**（0号位 2026-11-20 裁）。
   *
   * ✅ 判据＝**标准 `Material.MaterialType` 原值**（FINISHED_GOOD / SEMI_FINISHED / ASSY /
   *   RAW_MATERIAL / MFG），**禁**由品番前缀 / ERP 工序属性 / Routing 推断。
   * ⚠️ 早期 dev 曾为 `false`（11-17 复函 B2），**现已翻转为 true**（r14318）。
   *
   * ⚠️ 2026-11-29：**页面已不再使用本键**（物料大分类维度撤除，改按仓库类型分区）
   *   ⇒ 键**保留**以镜像后端契约（后端原键不动）。
   */
  fgWipDimensionAvailable?: boolean
  /**
   * **分区维度回显** —— 5号位 2026-11-29 知会 §一（落码 r14512）：
   * `material`（默认，原 FG/WIP 口径）／`warehouse`（仓库类型分区）；非法值后端 400。
   *
   * ⚠️ **键缺 = 后端未落该批** ⇒ 页面据此判「仓库维度不可用」，
   *   整块不渲染（与既有 `fgWipDimensionAvailable=false ⇒ 不出该卡` 同款范式，禁出空卡）。
   *
   * ⚠️ 2026-11-29 dev 实测（pv999679／999473）：**键已回显**（`partitionBy:"warehouse"`）
   *   ⇒ 后端 r14512 已落码并运行；当时分区行**不带** `warehouseCategory` 键（页面据此整块不渲染），
   *   **同日 5号位 r14531 已加别名修复**（见下键注释）⇒ 分区行现带该键、页面正常出卡。
   */
  partitionBy?: KpiPartitionBy
  /**
   * 可配置目标准交率 —— 现**整键省略**（待 3号位 合同核对结论）。
   * 键缺 ⇒ 页面**不渲染目标达成率**（不显 0、不显「未提供」）。
   */
  targetPercent?: number
  /**
   * 交期三均值（5号位 2026-11-23 复函 **A7** 已落码，**候选口径，待 0号位 确认前页面不显数字**）。
   *
   * - `avgCustomerExpectDays` = CustomerDueDate − IssueDate（平均客户期望交期天数）
   * - `avgApsLeadDays` = 同 PV Task MAX(PlannedEndTime) − IssueDate（无 Task 不计入；平均 APS 排产交期天数）
   * - `avgDelayDays` = 仅延期单 Due→MaxEnd（平均延期天数）
   * - `null` = 不可算 / 口径未确认 ⇒ 页面**不显数字**。
   * ⚠️ 预跑 999473 因含 2016 年存量单把均值拉到 93.75 天；是否剔除离群待 0号位 裁。
   * ⚠️ 2026-12-02：**订单页那三均值的「口径待确认」提示块已整块撤除**（用户指令「去掉交期三均值这块儿」，
   *   「现在也没有值，放在这儿没啥用」）⇒ 三个键**契约保留、页面当前不消费**；
   *   若 0号位 定了口径要重上，另开一块，**不恢复那条提示**。
   */
  avgCustomerExpectDays?: number | null
  avgApsLeadDays?: number | null
  avgDelayDays?: number | null
  /** 分区行 = 总计行（`orderType` 缺键）＋ PRODUCTION_INSTRUCTION ＋ SALES_ORDER */
  rows?: DeliveryKpiRowDto[]
}

/** 交付 KPI 一行 = 一个统计分区 */
export interface DeliveryKpiRowDto {
  /**
   * 订单类型分区码。
   * ⚠️ **总计行的该键整键省略**（后端 `OrderType=null` + `WhenWritingNull`）⇒
   *   前端用 `orderType == null` 认「总计」，**不要**用 `=== ''`。
   * 值域实测只有 `PRODUCTION_INSTRUCTION` / `SALES_ORDER` 两个分区。
   */
  orderType?: string
  /**
   * FG/WIP 分区维度（5号位 2026-11-20 复函 A2 / r14318 已落码；源 = `Material.MaterialType` 原值）。
   *
   * - 值域实测：`FINISHED_GOOD`（成品）/ `SEMI_FINISHED`（半成品）/ `ASSY`（组件）/
   *   `RAW_MATERIAL`（原材料）/ `MFG`。
   * - **null = 该行不是类型维度行**（总计行 / 仅 SO-PI 行）⇒ 前端据此判分区，**不是「未提供」**。
   * - ⚠️ **全部标准类型逐行列出、不合并且不隐藏**（FG/WIP 之外的类型以标准名自成一行=如实）。
   * - ⚠️ 判据只认标准分类，**禁**由品番前缀 / ERP 工序属性 / Routing 推断。
   */
  materialType?: string | null
  /**
   * 仓库类型分区键（**显示串**）—— 5号位 2026-11-29 知会 §一（落码 r14512；**B 项已由 r14531 修复**）。
   *
   * - `partitionBy=warehouse` 时**出本键**、且 `materialType` **整键省略** ⇒ 本键即那时的分区键。
   * - 值 = 显示串（**分类源＝订单自己的仓**：如 现场库 / 追加工现场库 / 出口制品库），
   *   **前端不再翻译**（后端给显示串）。
   * - null = 该行**不是仓库维度行**（总计行 / 仅订单类型行）⇒ 前端据此判分区，不是「未提供」。
   *
   * ✅ 2026-11-29 dev 实测（后端重建至 r14531 后，`delivery-kpi?planVersionId=999473&partitionBy=warehouse`）：
   *   分区行**带本键**（行键集含 `warehouseCategory`）⇒ 页面**正常出卡**；
   *   三张卡＝现场库 7,275／追加工现场库 326／出口制品库 2,646（总计 10,247，恒等式合）。
   *   ⚠️ 计数与**上午的旧源口径不同**（旧 Master 链：中间库 1,125／M库 4,409／出口制品库 4,713）
   *     —— 是**分类源不同**（物料主数据仓 → 订单自己的仓），不是缺陷；旧值作废。
   */
  warehouseCategory?: string | null
  /** 分母 = 本分区订单总数（**含未判定，不剔除**） */
  totalOrders: number
  /** 计划按期（日期级 ≤ 交期，当天完成算按期） */
  onTimeOrders: number
  /** 计划延期（日期级晚于交期） */
  lateOrders: number
  /**
   * 日期/计划不可判定（无 Task 行／完成时刻缺／交期缺）—— **单列显示，不并进按期或延期**。
   *
   * ⚠️ 页面文案 2026-11-18 由「日期/计划不可判定」改「**未判定**」+ 悬停说明
   *   （工厂用户读不懂原词）。**不写「未排产」**：本桶还含「有 Task 但缺完成时刻」
   *   与「缺交期」，说成未排产不实。
   *
   * 2026-11-21：本桶与**列表行的交付状态缺键**是**同一个桶**
   *   （后端同一条 `RiskCaseExpr`：KPI 侧 `= 'UNSCHEDULED'`，
   *   列表侧省略 `riskLevel` 键）⇒ 页面两处统一叫「未判定」
   *   （`common.ts` `ORDER_RISK_MISSING_LABEL` 已同步）。
   */
  undeterminedOrders: number
  /** 计划按期率%（按期 ÷ 分母）；分母为 0 ⇒ null（**不显 0%**） */
  onTimeRatePct?: number | null
  /** 计划延期率%（延期 ÷ 分母）；分母为 0 ⇒ null */
  lateRatePct?: number | null
}

/** 列表查询条件 —— 全部对应 `OrderQueryController.QueryOrders` 的真实签名（`OrderQueryController.cs:55-72`） */
export interface OrderQuery {
  /** 必填（漏传 code=400） */
  planVersionId: number
  orderNo?: string
  materialCode?: string
  /**
   * 客户名称（`o.CustomerName` 模糊匹配）。
   *
   * 注意**没有 `customerCode`** —— 后端 `[Order]` 表无该列（`OrderListItemDto` 也无该属性）。
   * 实库 `CustomerName` 全量约 60% 有值（ERP 源头约 46%），故只能做「有值才筛得到」的名称筛，
   * 不能做编码筛（`[Order]` 无 `CustomerCode` 列）。
   */
  customerName?: string
  factoryCode?: string
  productFamilyCode?: string
  domainKey?: string
  delayStatus?: string
  status?: string
  /** 映射 `o.MTS_InstructionNo` 模糊匹配；实库形如 `17092207`（**无 `PI` 前缀**） */
  productionInstructionNo?: string
  /**
   * 交付判定（**计划派生**）筛选 —— 后端 `OrderQueryController.QueryOrders` 已支持
   * （`OrderQueryRepository.cs:154`：`AND (RiskCaseExpr) = @RiskLevel`）。
   *
   * 值域 = 后端 `RiskCaseExpr` 的三值（`OrderQueryRepository.cs:53`）：
   *  - `ON_TRACK` = 计划完成日 ≤ 交期（按期）
   *  - `DELAYED`  = 计划完成日 > 交期（延期）
   *  - `UNSCHEDULED` = 无 Task 行 **或** 缺交期 **或** 缺计划完成时刻
   *    ⇒ **这一桶就是交付 KPI 的「未判定」桶**（同一条表达式，见 `DeliveryKpiRowDto.undeterminedOrders`），
   *    页面文案统一叫「未判定」（`common.ts` `ORDER_RISK_MISSING_LABEL`）。
   *
   * ⚠️ 与列表响应里的 `riskLevel` **键缺** 是同一件事：响应省略 `UNSCHEDULED`（`WhenWritingNull`），
   *   筛选时却要用它的**字面值** `UNSCHEDULED` 传 ⇒ 两者不可互换。
   */
  riskLevel?: string
  /**
   * 订单类型分区筛选（5号位 2026-11-23 复函 **A5** 已落码）：
   * `PRODUCTION_INSTRUCTION`(PI) / `SALES_ORDER`(SO)；缺省=不过滤。列表/COUNT/summary/facets/delivery-kpi 同一 WHERE。
   */
  orderType?: string
  /**
   * 仓库类型筛选 —— 5号位 2026-11-29 知会 §一（落码 r14512）：
   * 值 = `warehouseCategory` **显示串**（分类源＝订单自己的仓：现场库 / 追加工现场库 / 出口制品库 …）；
   * 缺省 = 不过滤。列表 / COUNT / summary / facets / delivery-kpi **同一 WHERE**。
   *
   * ⚠️ 2026-11-29：本页**不再按物料大分类筛选**（Owner 指令：物料大分类改按仓库类型分类）
   *   ⇒ 旧筛参 `materialType` 一并撤出前端（后端仍支持，本页不下发）。
   *
   * ✅ 2026-11-29 dev 实测（后端重建至 r14531 后，PV 999473）：
   *   `warehouseCategory=现场库` ⇒ 7,275 行／`追加工现场库` ⇒ 326／`出口制品库` ⇒ 2,646
   *   ⇒ **筛选与 KPI 分区行逐位相同**（R4「点卡回筛同集合」成立）。
   *   ⚠️ **只能传显示串**：传原始码（`XC`/`ZP`/`020799`）⇒ 0 行，且**该路径要 13～15 s**
   *     （后端慢路径，前端页面只会下发 KPI 分区行给的显示串，碰不到）。
   */
  warehouseCategory?: string
  /**
   * 执行部门（生产课）筛选 —— **OR3 丙**（3号位 2026-11-24 回执裁丙；5号位 r14409～r14414 已落码）。
   *
   * - 后端 `OrderQueryController.ParseCsv` ⇒ **逗号多值**（多选时前端自己拼 `codeA,codeB`）。
   * - 入参为空 = 不按部门筛（保持 Factory+Domain 全量口径，dev 实测 total 10,247 不变）。
   * - 服务端 `EXISTS(Task.ProductionDepartmentId→DeptCode=@dept)` ⇒ **只筛命中集，不收窄可见性**。
   * - 列表 / COUNT / summary / facets / delivery-kpi **同一 WHERE** ⇒ total 与 KPI 随筛动
   *   （dev 实测 2026-11-27：带 `departmentCode=BJ_ASSY_制造5-1课722HL` ⇒ total 1,497）。
   */
  departmentCode?: string
  dueDateFrom?: string
  dueDateTo?: string
  /**
   * 排序字段（2026-12-08 P08 新增）—— 后端 `OrderQueryRepository.cs:202-210` 白名单：
   * `dueDate` / `priority` / `orderNo` / `riskLevel` / `quantity`。
   *
   * ⚠️ **传白名单外的值 ⇒ 后端 400**（`OrderQueryController` 校验后拒），不是静默忽略。
   * ⚠️ 仅 `GET /api/order-query` 支持；其余读面（count/summary/facets）无排序参数。
   */
  sortBy?: 'dueDate' | 'priority' | 'orderNo' | 'riskLevel' | 'quantity' | string
  /** 排序方向 `asc` / `desc`（默认 asc） */
  sortDir?: 'asc' | 'desc' | string
  /** 1 起（后端 `pageIndex>0` 时按 `(pageIndex-1)*take` 换算 skip） */
  pageIndex?: number
  /**
   * 单页条数；后端 `OrderQueryService` 上限 **200**。
   *
   * 2026-10-17 已修（5号位 回执 §三.3）：原来 `>200` 静默回落 **50**，
   * 现为 `>200` → **夹到 200**、`<=0` → 50（默认值）。实测 pageSize=201/500 均回显 200。
   * 前端仍自夹 ≤200（双保险）。
   */
  pageSize?: number
}

/** 订单列表分页响应（`PageResult<T>`：字段名是 `page` 不是 `pageIndex`，与 TaskSplitRuleConfig 等同款） */
export interface OrderListPageResult<T> {
  items: T[]
  total: number
  page: number
  pageSize: number
}

/** facets 单维候选（后端统一 `{value, count}` 形状，六维同款） */
export interface OrderFacetValueDto {
  value: string
  count: number
}

/**
 * 订单筛选候选（`GET /api/order-query/facets?planVersionId=…`）
 *
 * 用途：**筛选框候选**（下拉里只摆「当前范围下真实存在」的值），不是统计面板。
 *
 * ⚠️ **随筛选走**（实测 2026-11-23）：带 `productFamilyCode=CYL` ⇒ 六维全空；
 *   带 `orderType=SALES_ORDER` ⇒ 计数从 10247 变 2646。
 *   ⇒ 前端取候选时要**剔除自身那一维的筛选**，否则「选中即塌缩成只剩自己」。
 *
 * ⚠️ `productFamilyCodes` 的取值 = `ProductFamily.Code`（真族码，如 `FRL`），
 *   **不是** RBAC 业务范围字典里那套抽象大族（`INJECTION`/`ASSEMBLY`/`TEST`，三号位 2026-09 种子契约的占位值）。
 */
export interface OrderFacetsDto {
  planVersionId: number
  customerNames: OrderFacetValueDto[]
  factoryCodes: OrderFacetValueDto[]
  productFamilyCodes: OrderFacetValueDto[]
  statuses: OrderFacetValueDto[]
  delayStatuses: OrderFacetValueDto[]
  riskLevels: OrderFacetValueDto[]
  /**
   * **订单类型候选**（5号位 2026-11-29 复函 §三 R3，落码 r14533～r14535）。
   *
   * 值 = 后端 `Order.OrderType` 原值（`PRODUCTION_INSTRUCTION` / `SALES_ORDER`）
   *   ⇒ 中文名由前端 `codeLabels.ts` 的 `ORDER_TYPE_LABELS` 翻（销售订单已统一改称「客户订单」）。
   * ⚠️ 键**可选**：运行侧未重建到 ≥r14535 时不存在 ⇒ 前端回落静态两值（不清空下拉）。
   */
  orderTypes?: OrderFacetValueDto[]
  /**
   * **仓库类型候选**（5号位 2026-11-29 复函 §三 R3，落码 r14533～r14535）。
   *
   * 值 = **显示串**（现场库／追加工现场库／出口制品库 …）⇒ 与 `warehouseCategory` 筛参同一命名空间。
   * ⚠️ 键**可选**：运行侧未重建到 ≥r14535 时不存在 ⇒ 前端回落「真实数据累计」方案。
   */
  warehouseCategories?: OrderFacetValueDto[]
}
