<script setup lang="ts">
/**
 * APS V1 4号位 — 甘特图/资源计划（页面 5 / U01 / U06 / U14）
 *
 * 4号位文档第 6 节硬约束：
 *  - 仅展示 FinalTask，不展示 LogicalProductionDemand
 *  - Task 状态仅允许 5 种枚举值：PLANNED / RELEASED / IN_PROGRESS / COMPLETED / CANCELLED
 *  - 本页面只读，所有"改动"通过阶段 B / C / D 的接口进行
 *
 * 本文件作为端到端冒烟测试页：
 *  - 验证 DhxGantt 包装组件 + schedule store + mock fixtures 链路
 *  - 验证 5 状态枚举在 dhtmlx-gantt 上正确染色
 *  - 验证只读模式不触发 drag 事件
 *
 * 2026-11-26：业务入口提交失败提示改大白话（依据 dev 实测 2026-11-26）：
 *   - 候选运行**同步**执行（dev 单次 ~51s），axios 实例默认 30s ⇒ 前端掐断请求、页面弹英文 timeout。
 *   - api 层已放宽超时并禁跳 /500；本页改用 `businessEntryErrorText`（超时提示写明
 *     「后台可能仍在创建，请到『候选版本』页查看，不要重复发起」）。
 *     ⚠️ 该口径已于 2026-11-27 作废（见下条）。
 *
 * 2026-11-27：「发起重排」超时口径**反转**（依据《3号位致4号位·候选局部插单后端闭环_
 *   请承接V2候选Run复核与V5端到端_复核请求_v1.0_20261127.md》§四 V5 端到端复核实测 + §六 差异回执）：
 *   - dev Run 999564（客户端断开）errorMessage 全文「…：The operation was canceled.」
 *     ⇒ 客户端断连**会取消后端这一轮**；Run 999565 实测单轮 9 分 33 秒
 *     ⇒ api 层超时 180s → 900s，超时文案改为「本次多半已被中止 → 到『运行』页核对 → 失败可重发」。
 *   ⇒ 本页代码零改动（文案与超时都在 api 层），此处只留口径留痕。
 *
 * 2026-10-31：lockMarker 三态（EXECUTION / FIRM / FROZEN）**整块撤除**（5号位 D1-c 裁决）。
 *   理由：①`Task.IsLocked` 全库 100% false 且写方写死 false；②`DemandSupplyHardLock` 0 行；
 *   ③冻结 07:4937 明写 FROZEN_ZONE_LOCK 只进 ScheduleExplanationFact、不进 Task 状态字段
 *   ⇒ 三态无任何落盘源，后端「永不发键」（DTO 预留位保留）。我方不拿 BIT 硬塞三态（那是错标）。
 *
 * 2026-11-19：下发状态**显示口径统一**（依据 5号位 2026-11-18《复函V…》§二 R3″ 双键名过渡期）。
 *   · 同一权威位（`TaskDispatch.DispatchStatus`）在**三个键名**下出现：
 *     甘特位 `dispatchStatus`（本文件：详情抽屉 + 悬停提示）／P05 位 `mesDispatchStatus`（P05 清单列）／
 *     **P11 位 `dispatchStatus`**（批次工序行 DTO，`MesStatusOperationRowDto`）。
 *     5号位 R3″ 只具名了前两个 ⇒ 第三个键名已函告 5号位（等其映射表一并收口）。
 *   · 三处显示**统一走词典** `mesDispatchStatusLabel`（后端受控词表；未知码原样透出）
 *     ⇒ 此前详情/悬停显示**裸英文码**、P05 列显示中文，同一权威位两套说法 → 本轮拉齐。
 *   · 过渡期**两键并存**，前端不得自行合并或改名（统一归 V1.1 破坏窗）。
 *
 * 2026-11-19：按 5号位《复函R3三键全收录…》（2026-11-19）§二 **V1.1 映射表三键版**同步：
 *   · ①甘特位 `dispatchStatus` / ②P05 位 `mesDispatchStatus`（终名）/ ③P11 工序行 `dispatchStatus`
 *     —— 三键同权威同值域，统一目标 = `mesDispatchStatus`；**收口批次 = V1.1 破坏窗**
 *     （0号位核准后 5号位一批做①③改名，我方改词典＋三处取字段）⇒ **核准前前端不改名**。
 *   · **键①②缺键语义 = 「该 Task 不在下发队列」**（护栏语义表 r14286 第 18 行）
 *     ⇒ 详情抽屉键缺时改显「**不在下发队列**」，与 P05 清单列、清单 CSV **同一句话**
 *       （此前抽屉显「未提供」、清单显「不在下发队列」＝同一条件两套说法，本轮拉齐）。
 *   · **键③语义差一拍**：P11 工序行是**行驱动**（行在则值必在；「缺键」= 该行不在本批列表）
 *     ⇒ 该列**按行渲染**，**不套用**①②的「不在下发队列」分类文案。
 *
 * 2026-11-20：按《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4 **P05 / P06 / P12** 收口：
 *   · **P05 任务清单**：
 *     ① 计数改为**三个数分列**（服务端总命中 / 已加载 / 当前局部已筛）—— 稿 P05「查询必须区分
 *        服务端总命中数、已加载数、当前局部已筛数，不能用『加载了200条』冒充『全部200条』」；
 *        「当前局部已筛」= 已加载行里仍符合当前筛选条件的条数，表格与 CSV 都只出这批行。
 *     ② 补**生产部门**筛选（服务端 `departmentIds`，后端本就支持，此前前端没暴露）与
 *        **APS 计划状态**筛选（服务端 `status`）—— 稿 P05 第一屏要求。
 *     ③ 「阶段」列显示**中文名**（走冻结文档 StageDict 字典 `stageLabelOf`，
 *        未收录阶段码原样透出，不自造译名）；CSV 同步。
 *   · **P06 任务详情**：补 **Task.Id**（主对象身份）与**前后依赖**项；前后依赖后端未投影 ⇒
 *        显「未提供（后端未投影依赖关系）」，**不造**依赖关系（已出函 5号位 C1）。
 *   · **P12 负荷率**：点「设备 × 日期」任一行 ⇒ **回到同一版本 P04 甘特**（窗口收到该日、
 *        资源多选收窄到该设备）—— 稿 P12「点选设备×日期回到相同 PV 的 P04 实际 Task/换型来源」。
 *
 * 2026-11-20：按《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4 **P11** 收口：
 *   · MES 页签顶部补齐稿 §4.11.3 的四项：**授权生产部门/Domain**、**当前正式 ACTIVE 版本**、
 *     **MES 事实最新同步时间**（已有）、**页面刷新时间**（本页最后一次取数时刻）。
 *   · 时间口径**分别注明**：「夜间计算数据截至」≠「MES 工单/工序源更新时间」≠「页面刷新时间」
 *     —— 稿 §4.11.4「必须显示数据截至时间/源系统更新时间，数据未更新不伪报实时」。
 *   · 「MES 需求分类」列**仍显「未提供」**：后端未投影分类标志位，**禁由工单号为空反推**
 *     （稿 §4.11.2 明列「MESWorkOrderNo 空不等于下发失败」）。
 *   · **不加人工下发入口**：稿 §4.11.4 受控下发只归系统管理员，且后端语义待 3号位回执（致 3号位函 H7）。
 *
 * 2026-11-20：按《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4 **P04/P05/P06/P11/P12**
 *   收口「备案 14 条」（依据《4号位致3号位与5号位_函_甘特页P04P05P06P11P12对齐v0.2收口稿…v1.0_20261120》
 *   第二节；后端读面均已实测存在 ⇒ **零后端改动**）：
 *   · **P05 清单**：①加高级列 Task.Id / 计划版本 / 锁定状态（`isLocked`）；
 *     ②加**本面板独立**的时间窗（跟随甘特 / 今天 / 本周 / 未来 30 天 / 自选）与资源（设备·人工槽）筛选
 *     —— 稿 P05 第一屏要求清单自带这两组条件，与甘特图的筛选**互不顶替**；
 *     ③ MES 衔接分类仍显「未提供」（后端恒 null，禁由工单号空反推）。
 *   · **P06 详情**：份额区补「需求键」列（`demandKey`），与已有「需求类型」并列
 *     ⇒ 共享 Task 的「关联多个 Demand」逐行看得见。
 *   · **P11 衔接**：①批级加「部门」列（`deptCode`）；②阶段列改走 `stageLabelOf`（与 P05 同口径）；
 *     ③加「刷新最新 MES 事实」只读按钮（只重取 MES 读面，不动其它三面）。
 *   · **P12 负荷**：①加「计划Setup小时」列（`setupHours` 缺键 ⇒ 「未具备数据条件」）；
 *     ②P12→P04 回钻的 `to` 端点按 5号位 F2 闭区间口径改成 `23:59:59`（原 `endOf('day')` 带 .999）。
 *   · **组织方式**：③「部门 → 资源 → Task」改**两级泳道**（部门父行 + 资源子行）；
 *     ①新增「订单 → 阶段 → 部门 → Task」**三级泳道**（按根订单看工艺接续）。
 *     ⚠️ 两处泳道 id 与 `getTaskGroupKey` **必须同源**（不同源 ⇒ 任务条找不到父行、静默丢数据）。
 *
 * 2026-11-20：同批补 **A3 / A6 / A15** 三项（依据同函第二节备案 + 现场清单 A 编号）：
 *   · **A3 悬停卡**：甘特条悬停提示补三行 —— **阶段**（中文名走 `stageLabelOf` 全站唯一字典）、
 *     **部门**（任务自带部门名 → 资源行部门名）、**计划版本**（甘特体按版本整块取 ⇒ 版本即本表所属版本，
 *     版本号取不到显「未提供」，**不显内部自增 Id**）。
 *   · **A6 列开关**：P05 面板头加「列开关」浮层，可勾选 8 个高级/MES 列（任务号 / 生产指示号 / Task.Id /
 *     计划版本 / 锁定状态 / MES 工单号 / MES 下发 / MES 衔接分类）。**默认全开**（= 维持现状），
 *     关掉只是不显示，**不改变取数**、不影响甘特图。
 *   · **A15 批级部门**：P11 批级行加「部门」列（`deptCode`，dev 实测有值）。
 *     ⚠️ **计量单位**批级无源：`MesStatusBatchRowDto` **无 Uom 属性**（`Uom` 只在批内工序行上，
 *     且工序行「数量」已内联显示）⇒ 批级要显单位须 5号位 补字段，前端不臆造。
 *
 * 2026-11-20：接 5号位 2026-11-20 复函已落码的 **B1** 与 **F1** 两条
 *   （依据 5号位-2026-11-20-复函-P01-P13收口v0.2清单十七项逐条裁决_三条可投影已落码B1F1J1_其余不可原因与后移给足-给4号位抄3号位.md §一）：
 *   · **B1**（r14321）：P05 清单「阶段」列与 P06 详情「阶段」**优先取后端 `stageName`**
 *     （源 = APS 内 `ext_MES_StageDict`）⇒ 回落前端冻结字典 `stageLabelOf` ⇒ 皆无显「未提供」；
 *     P06 详情另加「阶段类目」项 = `stageCategoryName`（缺键显「未提供」）。
 *     ⚠️ **后端字典缺码 ⇒ 整键省略**（不是空串）⇒ 前端判「未提供」一律按**缺键**判。
 *   · **F1**（r14322）：P12 负荷表加**部门三列**（`departmentName` / `departmentCode` /
 *     `productionDepartmentId`，源 = Resource→ProductionDepartment 直连；**缺键 = 该设备无归属部门**
 *     ⇒ 显「未提供」），并加**部门筛选**与**部门级汇总**。
 *     ⚠️ 部门级负荷率**分子分母各自求和后相除**（禁把各行百分比再平均）：
 *     分子 = 该部门全部行已排工时（含超出日历的部分，故可 >100%），
 *     分母 = **分母已判定**行的可用日历小时之和；分母未判定的行单列计数、**不进分母**。
 *
 * 2026-11-21：§10A 白天人工调整四入口**按业务场景分门控**
 *   （依据《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4.9.1 场景表 + §3 角色表 + §7 UI-20）：
 *   · 场景7/8/9（甘特图调整 / 设备故障后重排 / 资源日历调整后重排）= **车间计划员**
 *     ⇒ 新增 `canWorkshopScenario` = `aps.plan.run`（端点 POST /api/governance/run/candidate）
 *       **且** `aps.reschedule.manual`（甘特拖拽的技术动作码）。
 *   · 场景10（整排程域人工重排）= **仅系统管理员**
 *     ⇒ 新增 `canDomainManualScenario` = `aps.plan.run` **且** 角色 `aps.admin.system`。
 *   · 下拉按钮原按 `canPlanRun` 一刀切启用；现按「还有没有可见入口」启用（`canAnyDaytimeEntry`）。
 *   ⚠️ 稿 §7 UI-20「Domain PMC 对场景7 无权」**未在权限码层收口**：PMC 仍持
 *     `aps.reschedule.manual`（场景5/6 的 LOCAL+MANUAL_ADJUSTMENT 技术组合要用它）⇒
 *     PMC 在本页仍会看到场景7～9 入口，待服务端按稿 §8 Q11 落码后再收口。
 *
 * 2026-11-21：按《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4 **P04｜有限产能排程甘特** 收口：
 *   · **三种组织方式按稿原句命名并置顶**（稿：「同一甘特支持三种组织方式，不做三套甘特系统」）：
 *     ①「按根订单→阶段→部门→任务」／②「按资源→时间顺序」／③「按生产部门→资源→任务」；
 *     仍是**同一张甘特、同一份数据、同一端点**，只换泳道层级（未拆成三套页面）。
 *     ⚠️ 原有「按阶段/按工厂/按订单/按物料」四项**保留**（同一张甘特里的补充视角，稿未点名；
 *       用户 2026-11-21 拍板「保留多余维度，只把三种改名对齐稿」）。
 *       ⚠️ 2026-12-03：「**按订单**」已被撤除（与①第一层同键 ⇒ 纯重复），见本文件头 12-03 条。
 *   · **补「按部门定位」筛选**（稿：「按Domain、部门、资源、日期及订单定位」中的「部门」，
 *     此前甘特侧只有资源/日期/订单号搜索，**没有部门**）。
 *     ⚠️ 口径与「只看工序」完全一致：过滤发生在**已加载任务**上 —— 甘特端点
 *       `GET /api/schedule/gantt/{pv}` 只接受 `from/to/resourceIds/limit/游标`，**无部门参数**
 *       （服务端定位已出函 5号位）⇒ 被游标截断、尚未加载的部分**筛不到**。
 *     部门取值与泳道**同源**（`deptRefOf`：任务自带部门名 → 资源行部门名 → 未配置）。
 *   · **前端侧筛选一律常驻计数**：「命中 N 条 / 已加载 M 条」（原仅有关键词时才显计数）。
 *     理由：M > N 说明还有没加载进来的 ⇒ **不把「没筛到」说成「没有」**（§0.2 三态）。
 *   · **订单定位**明确化：搜索框加 title「可按订单号定位该订单的工序（本次已加载的任务范围内）」。
 *   · 「锁定状态」**不在甘特读面显示**：`GanttTaskDto` 无 `isLocked`（仅任务清单 `/tasks` 有）；
 *     `lockMarker` 是 DTO 占位、**全仓无赋值处**，且 5号位 D1-c 已裁「三态无落盘源」
 *     ⇒ 稿 §4 P04「真实计划/锁定状态」的「锁定状态」在甘特侧**无真值**，已出函 5号位问真值来源。
 *   · **共享 Task 的跨订单份额上屏**（稿：「共享Task的跨订单份额须正确解释，不重复占资源」）：
 *     甘特体 `taskShare`（dev 2026-11-21 实测：PV 999597 全量 5544 条中 1070 条带该键，
 *     其中 1069 条单份额、1 条两份额）⇒ **悬停卡逐行给**「订单号 + 份额数量 + 占比」，
 *     组织方式①的订单行名再标「共担 N 条」。
 *     ⚠️ `taskShare` **缺键 = 后端未下发**（≠「只有一个订单」）⇒ 缺键就不写这一行，不替后端断言。
 *     ⚠️ 一条工序**只画一条**（不按共担订单各画一遍）⇒ 资源占用不被重复计入。
 *   · **补 import `ElDatePicker`**（真缺陷，2026-11-21 实查）：任务清单页签的「自选时间窗」
 *     用了 `<ElDatePicker>` 但**没 import** ⇒ 本项目无 Element Plus 自动导入 ⇒ 控件静默不渲染
 *     （选「自选」时根本没有日期选择器）。
 *
 * 2026-11-23：按《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4 **P05｜今天及未来生产任务** 收口：
 *   · **第一屏补「真实 Domain/PV/Cutoff」**：任务清单面板头加一行 排程域 / 计划版本 / 数据截至
 *     （Cutoff 与 P11 同口径：后端原值直显、不做时区换算）。
 *   · **计数严格三数分列**：去掉「甘特图已加载」（稿 P05 只要求 服务端总命中 / 已加载 / 当前局部已筛，
 *     把甘特体的加载数并进来等于把两个读面的数混在同一行显示）。
 *   · **状态 NULL 不转「计划中」**：稿 P05「时间、数量、状态 NULL 是未知，不能转换为 0 / 待开工 / 正常」。
 *     原列走 `sanitizeStatus`（null/未知码一律归 `PLANNED`）⇒ 清单里空状态会显示成「计划中」。
 *     改为 P05 专用 `taskStatusText`：缺键/空串→未提供、已知码→中文、未知码→原样透出。CSV 同步。
 *   · **去掉「锁定状态」列**：稿 P05 默认列与高级列**都没有**它（「真实计划/锁定状态」是 §4 P04 的条款，
 *     此前误挂到 P05）；且 `TaskListItemDto.isLocked` 注释明写「实库恒 false（写方写死），前端不渲染该列」
 *     ⇒ 显「未锁定」= 替系统断言「这条不是不可移动」。锁定与连续性见 P06 详情（当前同样无真值）。
 *   · **去掉「计划工时」列**（表 + CSV）：稿 P05 默认业务顺序是「计划开始/结束」，未列工时；
 *     `duration` 仍在 **P06 详情**显示。
 *   ⚠️ **工序筛选**（稿 P05 第一屏「Stage/工序/品番」）前端做不了：`GET /api/schedule/tasks/{pv}`
 *     无工序参数 ⇒ 已出函 5号位（附 P05 的 MES 衔接分类位、真实出荷指示号两处读面缺口）。
 *
 * 2026-11-23：按《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4 **P06｜Operation Task 详情** 收口：
 *   · **补「锁定与连续性」项**（稿 P06 明列）⇒ 现显「未提供（锁定状态实库恒 false、无真值；连续性后端未投影）」：
 *     锁定位按 D1-c 不显「未锁定」（= 替系统断言），连续性 A5 无字段 ⇒ 不造，与「前后依赖」同一诚实写法。
 *   · **补「MES 实际执行」项**（稿 P06「MES工单与真实执行事实…无实际MES状态就明示未提供」）⇒ 现显
 *     「未提供（读面未提供 MES 工单状态 / 工序报工）」：A5 只给工单号与下发状态，不拿下发状态冒充执行状态（UI-22）。
 *   · **APS 计划状态 NULL 不转「计划中」**：与 P05 同一口径，改走 `taskStatusText`（缺键→未提供、未知码原样）。
 *   ⚠️ **锁定真值、连续性、真实出荷执行身份、MES 工单状态/报工、Run 身份** A5 均未投影 ⇒ 已出函 5号位（P06 函）。
 *
 * 2026-11-23：按《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4 **P11｜APS与MES衔接** 收口：
 *   · **补「阶段 / 生产部门」服务端筛选**（稿 §4.11.3「查询：…生产部门…Stage/工序…」；后端
 *     `GET /api/mes/status` 本就支持 `stageCodes`/`departmentCodes`，此前前端没暴露）⇒ 走服务端筛选，
 *     选项取已加载批行的去重阶段码/部门码（读面不给字典/部门名，页面已注明）。
 *   · 已对齐、无需改：顶部四项（授权范围/当前 ACTIVE/页面刷新）＋快照同步面四源时间分别注明；
 *     三层状态（下发 CREATED≠开工、报工 reported=false=未判定）；点批展开工序行；无逐 Task 下发/批准流。
 *   ⚠️ **仍未闭合（已出函 5号位）**：①**Stage级说明行**（无Routing Stage LT、无需 MES）尚未纳入清单
 *     （现只覆盖有下发集的批）；②**业务分类位**（需MES/无需MES/暂不可下发，`mesRequirementCategory` 恒 null）
 *     与按此筛选；③**设备 / MES执行状态**筛选；④真实出荷指示执行身份（P11 亦需）。见 P11 函。
 *
 * 2026-11-23：按《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4 **P12｜资源负荷与Setup** 核对：
 *   · **补「日期」筛选**（稿 §P12「可按日期/设备/部门查询」；原只有设备关键词+部门）——本窗口内按
 *     `businessDate` 在**同一批行内**收窄（纯前端，与部门/关键词同法，不重发请求；窗口外日期=0 行照实）。
 *   · 已对齐、无需改：①日历负荷率=后端 `calendarLoadRatePct`（零可用小时=`notApplicableReason`→「不适用」，
 *     不转 0；有可用小时而当日无排产=0%＋「当日无排产」）、②16h=后端 `fixed16LoadRatePct`（固定分母）、
 *     ③Setup=后端 `setupLossRatePct`（V1 恒 null→「未具备数据条件」，Q-b 裁定 Solver 无持久 Setup 列，不代算）；
 *     部门级汇总=Σ分子÷Σ分母（不平均百分率、不跨域）；点「设备×日」行→同 PV P04 回钻；设备按台分算、人工槽不套设备率。
 *   · 负荷**量**热力图（11-02 用户要求）保留：明写「暂无产能口径，暂不标超载」，不拿任务数冒充产能/OEE。
 *
 * 2026-11-24：车间计划员（`aps.supervisor.workshop`）登录后的两处读面修正：
 *   · **部门 lookup 端点 403**：`GET /api/governance/lookups/departments` 挂在
 *     **aps.setup.view**（SetupRuleController）——只持排产权限的账号会 403 ⇒
 *     ① `loadDeptFactoryDict()` **先判权限码**：无 `aps.setup.view` 就**不发这个请求**，
 *        改走「资源行自映射」（`resourceDeptFactoryName`，设备行自带 `factoryName`）；
 *        ② `refresh()` 里把本函数挪到 `loadUserInfo()` **之后**（判权限码需要 userInfo）。
 *   · **P12 负荷表出现非授权部门**：负荷行的「部门」取 **设备归属部门**
 *     （Resource→ProductionDepartment），而业务范围按 **任务执行部门** 判定
 *     ⇒ 会出现「设备归属部门不在你授权范围、但它跑的是你部门的活」的行（如 722-16 归 720HL、
 *       跑 722HL/723HL 的活）⇒ **不是越权泄漏**（工时/任务数已按授权部门收窄），
 *       但页面必须自证：在**部门列**加「（设备归属部门，不在你的授权范围）」标注。
 *
 * 2026-11-25：「**资源负荷**」页签（P12）按**角色**显隐（依据
 *   APS_V1_P01-P13_业务故事线_分角色讲解与操作手册初版_v0.1_20261121.md §7.13
 *   「使用者：车间计划员、管理者、PMC 按授权」）：
 *   · 班组（`aps.supervisor.teamlead`，生产部门班组长）**不是 P12 使用者** ⇒ 页签对其隐藏，
 *     只留手册 §2 班组长主链「P05→P06→P04→P11」四个页签（甘特图 / 任务清单 / MES 衔接 + 行内任务详情）。
 *     采购担当（`aps.coordinator.material`）同样不在 P12 使用者之列 ⇒ 一并隐藏。
 *   · 判据用**角色码白名单** `LOAD_VIEW_ROLES`（admin.system / planner / supervisor.workshop /
 *     viewer.management）；34 个权限码里没有「看负荷视图」的专用码
 *     （`aps.resource_calendar.view` 是资源日历**维护页**的码，PMC/车间计划员都不持 ⇒ 不能当判据）。
 *   · `viewTab` 切到 'load' 时再兜一道：无权即退回 'gantt'，不留在不可达页签上。
 *   · ⚠️ 本次**只动页签可见性**，不改数据口径（负荷行仍按既有授权部门标注规则显示）。
 *
 * 2026-11-25：「**甘特图**」（P04）与「**MES 衔接**」（P11）两个页签按**角色**显隐（同上甲方案第二批，
 *   依据同手册 §7.4 / §7.12 与 §2 角色链）：
 *   · **生产部门员工**（自建角色，§2 链路只有「P05→必要 P06」）⇒ 看不到甘特图、也看不到 MES 衔接，
 *     进本页只剩「任务清单」页签（P06 任务详情抽屉从清单行点开，仍可用）⇒ 与手册链路一致。
 *   · **生产部门班组长**（`aps.supervisor.teamlead`）⇒ 甘特图 / 任务清单 / MES 衔接 三个页签都在
 *     （仍是 §2「P05→P06→P04→P11」，且**无**资源负荷页签）。
 *   · 判据仍是**角色码白名单**：`GANTT_VIEW_ROLES`（admin.system / admin.aps / planner /
 *     supervisor.workshop / supervisor.teamlead / viewer.management）、`MES_VIEW_ROLES`
 *     （同上去掉 viewer.management —— §7.12 P11 使用者不含统计/管理者）。
 *     采购担当（`aps.coordinator.material`）两处都看不到（§2 链路无 P04/P11）⇒ 进本页只剩任务清单。
 *   · 兜底：`isTabVisible()` 统一判可见性；`fallbackTab()` 给退回落点（任务清单恒可见）；
 *     `watch(viewTab)` 拦「停在不可达页签」，`refresh()` 首屏也按可见性归位（默认甘特 → 任务清单）。
 *   · ⚠️ **页签隐藏 ≠ 不取数**：甘特体仍会加载（资源/部门筛选下拉的选项取自甘特体，
 *     手册 §4.1 要求 P05 能按设备筛选）⇒ 无甘特页签的角色浏览器里仍有甘特数据，
 *     但**行仍按其业务范围（域 + 部门）由后端收窄**，不构成越权。
 *
 * 2026-11-25：P11 读面后端**改挂 `aps.mes.view`**（R1：绑码 → 改码，同批）
 *   （依据 APS_V1_3号位致5号位_三裁落码核证收执_PL2甲PL3甲OR3丙落码属实_OR2未落按裁_护栏154闭环_收执_v1.0_20261125.md
 *    §五 R1「两行 `[Authorize]` 改 `aps.mes.view`（P11 读面）| 候 4号位 绑码完成知会 → 同日同批」；
 *    及 5号位-2026-11-25-复函4号位-R1两条GET已改挂aps.mes.view_policy改码已完成_1件候提交_死码回告_mes.view转活_mes.dispatch有端点-给4号位抄3号位.md）：
 *   - 本页 MES 页签的读面端点（`GET /api/mes/status` + `/status/batch`）**全站只有本文件一处调用**
 *     ⇒ 后端一改 `[Authorize]`，`MES_VIEW_ROLES` 的 5 个角色**必须都持 `aps.mes.view`**，否则页签 403 断读。
 *   - 4号位已把该码绑到 dev 运行库：admin.aps 20→21 码 / supervisor.workshop 6→7 码 / planner 9→10 码
 *     （admin.system、supervisor.teamlead 本已持有）；采购担当与生产部门员工不在白名单 ⇒ 不绑。
 *   - **后端已改挂并落码（r14450，`MesDispatchController.cs`；POST dispatch 仍挂 `aps.mes.dispatch`）**；
 *     **dev 运行侧实测已是新码**：反例账号（持 `aps.plan.view`、**不持** `aps.mes.view`：`ws_proc01` 采购担当 /
 *     `ws_emp01` 生产部门员工）调 `GET /api/mes/status?planVersionId=999473` ⇒ **403**；持 `aps.mes.view` 的
 *     `ws_lead01`／`pmc` ⇒ **200** ⇒ 「先绑后改」红线在 dev **已闭环**。
 *   - ✅ **前端零 403 暴露**：这两个读端点**只在 MES 页签激活时才发**（`watch(viewTab)` ＋ 换版本/换计划窗
 *     三处均判 `viewTab === 'mes'`）⇒ 不持 `aps.mes.view` 的角色（采购担当/生产部门员工）**根本不会发这两个请求**。
 *   - ⚠️ **页签判据仍用角色码白名单**（`MES_VIEW_ROLES`），**不改成 `aps.mes.view` 权限码**：
 *     生产/验收环境的绑码归部署侧（我方只对 dev 运行库有写权），未全部绑齐前改判据会把页签藏掉
 *     ⇒ 待各环境绑齐后再议（5号位 同意后置）。
 *
 * 2026-11-25：P12「资源负荷」页签的**行宇宙（PL5）**——5号位 复函确认 **乙′（并集）可落**，但**裁定权归 3号位**
 *   （依据 5号位-2026-11-25-复函4号位-PC1PL5两前置明示_连接键存在系采样毛刺_344of345与485同物料对_A9可用时间列系写入缺口非漏投影_乙prime可落-给4号位抄3号位0号位.md）：
 *   - 5号位 事实：乙′＝**设备归属在授权范围 ∪ 窗内有授权任务** ⇒ **722-16 保住**（纯乙会消失，我方不接受）、
 *     **分母白名单自动跟随宇宙**（`additionalAllowedResourceIds = universe`）⇒ 闲机行的可用小时/负荷率直接可算；
 *     后端侧 ≈半天。
 *   - ⚠️ **我方零自决**：行集合由 `GET /api/schedule/resource-load/{planVersionId}` 决定 ⇒ 本页**只渲染端点返回的行**
 *     （不造行、不补行、不按设备清单自行展开）；乙′ 落地前后**前端零改动**。
 *   - 另请 3号位 裁乙′ 时**一并修订 PL3 分母纳入条件的口径文字**（现文字＝「窗内有授权任务（分子>0）」，
 *     现实现＝「分母白名单＝设备宇宙」）——文字与实现的分叉在乙′ 下自然消除。
 *   - 待 3号位 裁定后我方在**运行侧重建 ≥ r14414** 后复跑 V1/V2（车间计划员/管理员两账号逐位对拍）并附数字回告。
 *
 * 2026-11-25：P12「资源负荷」页签落 **PL1–PL4**（依据
 *   APS_V1_3号位致4号位5号位_P12资源负荷部门口径_PL1裁两列都出_PL3裁甲分子分母同按任务执行部门_PL4显式清单过授权_PL2形状方向甲_回执_v1.0_20261124.md）：
 *   - **PL1（两列都出）**：负荷表「部门」列改名**「设备归属部门」**（= `Resource.ProductionDepartmentId`，
 *     回答「设备归谁管」），**另立「任务执行部门」列**（= `Task.ProductionDepartmentId`，回答「这批活是谁的」）
 *     ⇒ 两个不同事实不再压进同一字段；行上 `executingDepartments[]`（PL2 甲多值）由 5号位 11-25 落码（r14409～r14414）。
 *   - **PL1 §一.4（P04 一并裁）**：甘特泳道第三段的部门＝**设备归属部门** ⇒ 泳道悬停加「设备归属部门：」；
 *     任务悬停卡把原来的「部门：」拆成「任务执行部门：」＋（两者不同时）「设备归属部门：」；
 *     **P04 行级不新增列**（按裁）。
 *   - **PL2 甲（多值）**：一行可跨多个执行部门 ⇒ 列内用「、」连接、悬停给全；空数组且当日无任务 ⇒「当日无排产」，
 *     空数组但当日有任务 ⇒「未提供」（读面未投影该键）。
 *   - **PL3 甲（分子分母同按任务执行部门）**：分母纳入条件＝该设备窗内有授权任务（分子>0）
 *     ⇒ 车间计划员的 722-16（归属 720HL、跑 722HL 的活）分母**恢复可算**（dev 实测 11-25：可用 9 h／率 80.2%）；
 *     `notApplicableReason` 由三类收为两类（「按授权范围剔除」在部门维已消失，工厂维仍在）。
 *   - **PL4（显式 resourceIds 同过授权）**：前端「资源」多选会把越权设备**静默过滤掉**（整行不出、非报错）
 *     ⇒ 页面不新增提示（那是授权事实，不是取数失败）。
 *   - ⚠️ **部门级汇总分组键仍按「设备归属部门」**：任务执行部门是**多值**，前端拿不到「按执行部门拆分的工时」
 *     ⇒ 按执行部门归组会把同一行工时**重复计到每个执行部门** ⇒ 该口径**待 3号位 裁**（我方 11-25 函 §四）。
 *
 * 2026-11-29：P05 任务清单补**工序服务端筛选**（依据
 *   5号位-2026-11-23-复函4号位-九函逐项裁决_下批可落十件.md §一.6「`/tasks` 补 `operationCodes`
 *   （逗号串，与 `stageCodes` 同形）；`total` 随过滤 —— `Task.OperationCode` 原生列」）：
 *   - 清单筛选条加「全部工序」多选 ⇒ 请求带 `operationCodes=`（**服务端**过滤，计数随之变）。
 *   - 选项取**已加载行的去重工序**（读面不给工序字典）⇒ 与阶段/部门同一取法，
 *     并按 §二.4「取已加载行去重＝V1 口径（页面常驻注明即合规）」在控件 title 上注明。
 *   - ⚠️ 与甘特工具栏的「只看工序」是**两套**：工具栏那个是**前端**过滤（已加载范围内），
 *     这里这个是**服务端**过滤 ⇒ 口径不同，**不合并、不互相改名**。
 *
 * 2026-11-29：P11 MES 衔接页签补**设备 / MES 工单状态**两个服务端筛选（依据
 *   5号位-2026-11-23-复函4号位-九函批十件落码候提交_键名逐字清单 §一.10「P11 H3 筛选：
 *   `mes/status` 补 `resourceIds`（设备 Id 逗号）＋`workOrderStatuses`（四词逗号；批内任一工单命中）；
 *   `total` 随过滤」）：
 *   - 「设备」多选 ⇒ `resourceIds`（**只列设备**：生效时人工槽行整侧退出）；
 *     选项取本页甘特体已见过的设备（MES 读面不给设备字典，同「取已加载行去重」口径）。
 *   - 「工单状态」多选 ⇒ `workOrderStatuses`（四词表，已下发/生产中/已关闭/已删除；批内任一命中即入选）。
 *   - dev 实测（计划版本 999473）：base 522 批全为 IN_PROGRESS；RELEASED/CLOSED/DELETED ⇒ 0 批；
 *     设备 6487 ⇒ 19 批、"6487,6488" ⇒ 28 批 ⇒ 两个筛选都真过滤。
 *
 * 2026-11-29：P06 任务详情抽屉补 **Run 身份三键** ＋ **MES 实际执行事实块**（依据
 *   5号位-2026-11-23-复函4号位-九函批十件落码候提交_键名逐字清单 §一.9 键 #8 / #9）：
 *   - Run 身份（#9）：`sourceRunId`（源 = `PlanVersion.SourceScheduleRunId`，显「Run #id」）＋
 *     `sourceRunType`（走 `RUN_TYPE_LABEL`）＋`runTriggeredBy`（走 `triggerSourceLabel`）；
 *     **无源 Run ⇒ 三键整键省略** ⇒ 显「未提供」，**不拿计划版本号顶替 Run**。
 *   - MES 实际执行（#8）：原「未提供（读面未提供 MES 工单状态 / 工序报工）」整块换成**逐项三态**：
 *     工单状态（四词）＋报工状态 ＋ 计划/良品/报废/返工/剩余五个报工量 ＋ 最近报工时间。
 *     ⚠️ **下发态 ≠ 执行态**（UI-22）：不拿 `mesDispatchStatus`（下发态）冒充执行态。
 *     ⚠️ `mesReported=false` ＝ 该运行有效但**报工数为零** ⇒ 各量「未判定」，**不等于「未开工」**。
 *   - dev 实测（计划版本 999473 / taskId 11838283）：已到 `sourceRunId`=999423、
 *     `sourceRunType`=FULL_SCHEDULE、`runTriggeredBy`=Hangfire、`mesReported`、`mesPlannedQtyReported`、
 *     `mesGoodQty`、`mesRemainingQty`；**未到** `mesWorkOrderStatus` / `mesScrapQty` / `mesReworkQty` /
 *     `mesLastReportTime` ⇒ 这几项显「未提供」，**不拿 0 顶替**。
 *
 * 2026-11-29：P04 甘特补**服务端部门 / 订单定位**（P04 H2；依据
 *   5号位-2026-11-23-复函4号位-九函批十件落码候提交_键名逐字清单.md §一.9 键 #4：
 *   「`gantt` 补 `departmentIds`（逗号）＋`orderNo`（模糊 EXISTS 不扇出）；
 *     `totalTasks` 随过滤（三消费点同一 `GanttUserFilterTail` 文本）」）：
 *   - 工具栏「全部生产部门」多选**升级为服务端筛选**：所选部门的 Id 以 `departmentIds`（逗号串）发给后端
 *     ⇒ 覆盖**整个计划窗口**（不再是「已加载的那批」），「共 N 条」随之变成**过滤后**的数。
 *     ⚠️ 仍保留页面内过滤：所选部门**全部带 Id**时两层同口径（幂等）；一旦选中「未配置部门」分组
 *       （无 Id、服务端表达不了）⇒ **不提交服务端**，只做页面内筛选（提交了反而丢行）。
 *   - 工具栏新增「**订单号定位**」输入框 ⇒ `orderNo` 发后端（服务端筛选整个计划的该订单任务）；
 *     与旁边那个「关键词搜索」框**不是一回事**（后者＝页面内过滤、已加载范围）⇒ 两框 title 分别注明。
 *   - 切版本**清掉**服务端定位参数（同 `resourceIds`：新版本没有这些部门/订单 ⇒ 否则恒空）。
 *   - 空态新增「**当前筛选条件下没有排程任务**」：服务端筛选生效时空是**被筛掉了**，
 *     与「窗口空」给的建议不同（放宽筛选 vs 换时间窗）⇒ 不混说。
 *   - dev 实测（计划版本 999473 / 2026-11-01～11-30）：`departmentIds=1083` ⇒ totalTasks 13729→163、
 *     返回行全部落在该部门 ⇒ 服务端部门筛选生效。
 *   - ⚠️ **服务端 `orderNo` 谓词有缺陷（5号位侧）**：实测传任务行自带的订单号（O20569995）⇒ totalTasks=0
 *     （同窗基线 13729）⇒ 后端谓词写成 `og.OrderNo LIKE '% ' + @GanttOrderNo + '%'`（多一个空格）
 *     ⇒ 真实订单号不含「空格+订单号」⇒ 该筛选**恒空**。前端按契约照传，待 5号位 修正谓词后即生效。
 *   - ⚠️ 正式部署（8081）当前构建 ∈ [r14322, r14364)，**不含**本批键面 ⇒ 那里两个定位参数会被静默忽略
 *     （页面内部门筛选仍生效 ⇒ 不会静默显示错数据，但「共 N 条」不是过滤后的数）⇒ 待重建后复验。
 *
 * 2026-11-29：P04 甘特接**人工能力槽成资源行**（P04 H3；依据
 *   5号位-2026-11-23-复函4号位-九函批十件落码候提交_键名逐字清单.md §一.9 键 #5：
 *   「`resources[]` 增 `resourceKind`（EQUIPMENT/MANUAL_SLOT）；**人工槽行 `resourceId = -ManualSlotId`**
 *     （负数，与设备正 Id 空间天然分隔，泳道键不撞）；`resourceName`=SlotCode｜部门｜OperationName；
 *     任务行 `manualSlotCode`」）：
 *   - **资源多选下拉只列设备**：`resources[]` 现在混两类行，而 `resourceIds` 后端只对设备生效
 *     （生效时人工槽行整侧退出）⇒ 人工槽行进下拉＝选中即 0 条（静默错数据）⇒ 按 `resourceKind` 过滤掉。
 *   - **人工槽按槽成行**（不再「同部门合并成一行」）：组织方式②按资源、组织方式③的部门→资源子行，
 *     行身份＝**负槽 Id**（与后端资源行同一身份）；取不到槽行才退回「按部门合并的人工行」兜底。
 *     ⚠️ 两处泳道 id（`lanes` 与 `getTaskGroupKey`）**必须同源**，否则任务条找不到父行、静默丢数据。
 *   - 悬停卡「资源」行对人工槽显**槽编码**（甘特体带 `manualSlotCode`）。
 *   - dev 实测（计划版本 999473，2026-11-01～11-30）：`resources[]` 421 行＝设备 319 ＋ 人工槽 102
 *     （槽行 `resourceId` 为负，如 -33511；`resourceName` =「线外捆包_SLOT_01 | 部门 | 线外捆包」）。
 *
 * 2026-11-29：P04 H3 收口——**人工槽泳道的悬停文案**不再写「设备名称 / 设备归属部门」
 *   （依据同上 §一.9 键 #5；槽不是设备，写成设备＝口径错误）：
 *   - 泳道行新增 `kind`（`EQUIPMENT` / `MANUAL_SLOT`，取后端 `resources[].resourceKind`）；
 *     人工槽行悬停写「**人工槽：**…」「**所属部门：**…」，设备行文案**一字不动**
 *     （PL1 §一.4 已冻结「设备归属部门」，不因本轮改动）。
 *   - 任务悬停卡「资源」行对人工槽显槽编码（同上）。
 *
 * 2026-11-30：P04 收**深链接入参**（P03 订单结构页 → P04；依据
 *   《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4 P03「深层节点检索」＋ §P04）：
 *   - `?planVersionId=`：切到那一版（**只在可见版本列表里才切** ⇒ 不在就不动，
 *     并由 `incomingVersionMissing` 如实提示「这一版看不到」，**不静默改看别的版本**）。
 *     ⚠️ 必须排在 `loadVersions()` **之后** —— 它会把选中版本重置成「第一个 ACTIVE 版本」。
 *   - `?stageCode=`：预置 P05「任务清单」的**阶段筛选**（服务端 `stageCodes`）并落到该页签。
 *     ⚠️ 阶段筛选在本页**只有 P05 这一个落点**（甘特图本体没有阶段筛选控件）⇒ 不能只切维度。
 *   - 本路由 `noCache: true` ⇒ 每次进入都是新实例 ⇒ `onMounted` 里读 query 即可。
 *
 * 2026-12-02：按用户 2026-12-02 指示改**资源负荷页签 ＋ 甘特悬停卡 ＋ 任务清单 ＋ 任务详情**
 *   （前端能自落的全落；须后端的已出函 5号位，见
 *    `frontNew/docs/4号位致5号位_甘特读面与资源负荷七项回执_工序名与Stage名投影_执行批投影_订单侧字段_数量小数口径_Setup持久列_拆批与BOM层级定因_v1.0_20261202.md`）：
 *   · **①资源负荷热力图换口径**：旧的「任务数热力图」（`/buckets`）**整块撤除**
 *     —— ①任务数衡量产能占用失真（一批拆成多个执行批 ⇒ 任务数被放大）；
 *        ②`/buckets` 混进「人工（未指定设备）」等**人工行**（用户明令资源负荷不得混入人工资源）。
 *     改挂 `/api/schedule/resource-load/{pv}` 的**日历负荷率热力图**（设备 × 业务日）：
 *     色深＝**①日历负荷率**（已排工时 ÷ 可用日历小时），**有分母**；斜纹＝分母未判定；
 *     留白＝当日无排产。图例与**统计周期口径**都写在图上方。
 *   · **②日历依据可见**：`LoadRateHeatCell` 增 `calendarSource`（`Resource`/`Department`/`Factory`）
 *     ⇒ 悬停卡加一行「日历依据」⇒ **部门兜底这一级现在看得见**（设备→部门→工厂三级继承，
 *     后端 `ResolvePreviewAsync` 已实现，不是接口缺口）。
 *   · **③Setup 列讲清「为什么没数」**：悬停卡不再只显「未具备数据条件」，改为写明
 *     「后端没有换型时长的持久列（1号位 Solver 产物未落库）⇒ 该率按裁定恒不计算
 *     （不代算、不拿时长代），**不是 0%**」⇒ 不让页面缺陷被误读成数据结论。
 *   · **④工序名称**：甘特悬停卡原本**只能显工序码**（甘特 SQL 未投影 `t.OperationName`）
 *     ⇒ 本轮用**任务清单同一权威列**（`Task.OperationName`）做补齐表，**名在前、码在后**，
 *       名取不到就明说「工序名未提供」，**不拿工序码冒充工序名**；根治项已出函（甘特读面补投影）。
 *   · **⑤执行批（拆批身份/批次数量）文案**：悬停卡补「执行批数量」行，与「拆成几条」对齐。
 *   · **⑥任务清单「为什么看着重复？」**：表头加说明入口 —— ①**每道工序各占一行**
 *     （同批同量、只有工序与结束时间不同）②**一批拆成多个执行批**（dev 实测 3+2 且并行开排）；
 *     「任务号」列改称「**任务号（执行批）**」⇒ 任务号是**执行批**业务号，不是任务行号。
 *   · **⑦任务详情补「订单信息」区块**：顶层订单号（**可点＝按订单号反查**，把订单号写进工具栏
 *     搜索框并做**服务端**模糊 EXISTS 过滤，覆盖整个计划版本，不是只筛已加载行）、
 *     订单数量、型号（任务侧物料）、客户交期 ＋ **顶层订单关联标记**
 *     （必须严守／自己补库单／未提供 三态，语义对齐 P07 需求供给页「根订单＝SALES_ORDER／PRODUCTION_INSTRUCTION」）。
 *     ⚠️ 订单数量后端**未投影** ⇒ 显「未提供（后端未投影订单数量）」，**不拿任务侧计划数量顶替**。
 *   · **⑧数量小数按后端原值显示**（良率折算出来的小数是真实值，不四舍五入成整数）。
 *
 * 2026-12-02（第二轮）：用户截图圈**甘特左表首列的工序码**（`J101`）问「没有工序名称」。
 *   · **⑨左表首列改版**：`工序名(工序码)·阶段|生产指示号 | 物料编码`
 *     （首列表头同步改为「工序 / 阶段 / 指示号 / 物料」，见 `components/DhxGantt/src/DhxGantt.vue`）。
 *     工序名只从**可证来源**取：清单读面 `operationName`（同一权威列 `Task.OperationName`），
 *     **taskId 精确命中 → (MaterialId, ProductionDepartmentId, OperationCode) 三元键命中**；
 *     取不到**只显工序码**（不猜译名、不拿别的物料的名顶替）。
 *     ⚠️ 「工序码 → 工序名」**不是一对一**（dev 实测 `M202` → 套杆密/ASSY/组装1/活塞挤压/导杆衬套ASSY）
 *       ⇒ **不许按码建表**（会把别的物料的名安到本行头上）。
 *     阶段走**全站唯一**字典 `stageLabelOf`（冻结 07 §1.9 StageDict；未收录码原样透出）。
 *     ⚠️ 阶段**不是 BOM 层级**（BOM 层级未在任务读面落地，见致 5号位 R7）。
 *   · **覆盖率的硬约束（dev 实测，决定了只能兜底）**：清单读面**每页硬上限 200 行**
 *     （`pageSize` 传 500/1000/5000 一律回 200）、窗口内 66,418 行 ⇒ 需 332 页，单页实测 10～16 秒；
 *     甘特前 4,000 行里清单第 1 页只覆盖 **202 行（5%）**；前 4,000 行含 1,690 个订单、1,329 个物料
 *     ⇒ 逐订单/逐物料取名皆不成立；`/api/governance/routing-operations` 需 `aps.rule.view`（计划员 403）。
 *     ⇒ **根治＝后端在甘特读面补投影 `t.OperationName`**（该列库里已有；本地实体镜像落后），
 *       已列致 5号位 R1（连同 `sd.StageName` 的 `ext_MES_StageDict` join）。
 *
 * 2026-12-02（第三轮）：按 5号位 2026-12-02《复4号位抄0号位·甘特与资源负荷七项回执》接 **R1/R2/R3**
 *   （r14613～r14616 已落码；dev 实测甘特/清单两读面已带新键）：
 *   · **R1 工序名/阶段名改「后端直给优先」**：甘特行自带 `operationName` / `stageName`
 *     ⇒ 工序名**不再靠清单回补**（清单三元键表降级为兜底，覆盖率问题随之消解）；
 *     阶段优先 `stageName`，回落冻结字典 `stageLabelOf`。左表首列与悬停卡同步。
 *     ✅ **实看（dev 本机 4001）**：左表首列 **8/8 行**＝「名(码)·阶段」（有名 8 / 只显码 0），
 *     样例 `NC(J101)·CN机加`、`MC(J101)·CN机加`、`ASSY(M102)·CN组立`。
 *   · **R2 执行批两列**：清单读面 `stageExecutionBatchKey` / `stageExecutionBatchQty` ⇒
 *     清单**新增「执行批数量」列**（整批数量）⇒ 与「计划数量」（本行数量）分列摆，
 *     「一批 136 拆成 68/68」一眼可见（R6 已定因：批次量＝`TaskSplitRuleConfig` 的
 *     Min/Max/Preferred；**并行开排**是否预期仍等 1号位 给口径）。
 *   · **R3 订单侧字段**：
 *     ① 甘特/清单新增 `rootOrderNo` + `rootOrderCount` ⇒ 清单**新增「顶层订单号」列**
 *        （顶层订单＝根订单，语义对齐 P07 需求供给页）；**多根不择一**
 *        （后端给 null + count>1 ⇒ 显「N 个根订单共担」）；count=0 = 无根订单。
 *     ② A5 详情新增 `orderNo` / `orderQuantity` / `orderMaterialCode` / `orderMaterialName`
 *        ⇒ 详情「订单信息」区块补「**所属订单号**」「**订单数量**」「**型号（订单侧）**」，
 *        并保留「型号（任务侧物料）」——**订单侧与任务侧分别给、不互相顶替**。
 *     ③ 甘特悬停卡加「顶层订单」行（多根只说共担几个）。
 *   · **R4 小数口径**：后端已确认 `Task.Quantity = PlannedProcessQty = round(netQty×100/yieldPct, 4)`
 *     （良率折算、4 位保留、同一任务两列同值）⇒ 页面继续**按原值显示、不四舍五入**，
 *     列头说明改成已确认口径（链路权威文本仍待 0/1号位）。
 *   · **R5 Setup**：归 1号位（Solver 产物落库）；后端读侧就绪、列一落即出 ⇒ 前端零改动，
 *     已在复函中请 5号位 转 1号位 给四项口径（列名/单位/是否已含在 Duration/按哪条 SS 级落）。
 *   · **R7 前序阶段**：已按 5号位 建议核对——**层①结构树 `/bom-structure`** 才是
 *     「订单 → BOM 层级 → 阶段」的权威读面（订单页左栏已用它，节点带 `childRequiredStageCode`）；
 *     **任务页只看本单工艺链**（本文件左表首列的阶段＝**本工序所属的那个阶段**，**不是 BOM 层级**）。
 *   · ⚠️ **A5 详情端点 dev 现返 500**（`[Order]` 无 `MaterialName` 列 ⇒ R3 订单侧 SQL 取了该列）
 *     ⇒ 详情四字段暂取不到（页面显示「未提供」）；已出函 5号位（见 20261202 复函）。
 *
 * 2026-12-02（第四轮）：**工具栏两个搜索框合并成一个**（依据 用户 2026-12-02 指令
 *   「这两者有啥关系，能不能统一，把前面这个去掉，放在后面里也能搜的」）：
 *   - **合并前两者不是一回事**（这点必须留在页面文案里）：
 *     ①「关键词搜索」＝**纯前端**过滤**已加载**的那批任务（九路字段命中）；
 *     ②「订单号定位」＝**后端**过滤（甘特端点 `orderNo` 模糊 LIKE，限本计划版本），
 *        覆盖**整个计划版本**的任务 ⇒ 游标截断、尚未加载的行也一并算进来。
 *     ⇒ 右边那个框里搜订单号**只能搜到已加载的那部分**（dev 实测 66,418 条里已加载 4,000 条），
 *        所以**直接删掉左边那个框＝丢掉「在整版里定位一张订单」的能力**。
 *   - **落地口径（一个框，两种命中）**：
 *     · 输入＝照旧在**已加载范围**内搜（甘特/泳道/清单三处同源，快，不发请求）。
 *     · 该词在已加载范围里**一条都没命中** ⇒ 提示条上出现「在整个计划里按订单号找『xxx』」
 *       （**回车同效**）⇒ 把这个词当**订单号**发后端 `/gantt?orderNo=`，覆盖整版。
 *       定位回来若整版一条都没有 ⇒ 一句大白话 + 指路「物料/任务号的全量搜索在任务清单页签的搜索框」。
 *     · ⚠️ **不自动触发**：自动触发会把甘特整批数据换成该订单的任务（用户丢当前视图），
 *       且甘特端点带 `orderNo` 时较慢 ⇒ 交给用户显式点一次。
 *     · 关键词改了 ⇒ **自动撤掉**由旧词发起的服务端定位（否则看到的和搜的不是一回事）；
 *       清空搜索框即可取消定位。
 *   - **后端契约不动**：`/gantt` 的 `orderNo` 参数照旧用（改成由关键词触发）；
 *     ⚠️ **2026-12-03 更正**（依据 5号位 2026-12-02 第四路回执 R1/R2）：任务清单端点的
 *     `keyword` **已认「所属订单号」**（第四路，**只匹配所属订单**、不匹配根订单）
 *     ⇒ **按顶层订单号**整版检索**仍只有甘特端点这一条路**（要按根订单找需另立参数）。
 *   - 详情面板的「按订单号反查」（根订单号 / 所属订单号可点）改写同一个框 + 服务端定位，行为不变。
 *
 * 2026-12-03：**维度下拉去重 + 阶段标签中文化 + 筛选口径统一**（依据 用户 2026-12-03 指令）：
 *   - **「按订单」整档撤除**：它与「按根订单→阶段→部门→任务」（组织方式①）的**第一层是同一个键**
 *     （两边同走 `orderGroupValue`＝`t.orderNo`）⇒ 纯重复视角，独有信息为零
 *     ⇒ 下拉由 7 项收为 6 项。
 *     ⚠️ 订单视角仍可达：组织方式①的第一层就是**根订单行**（行名另带「共担 N 条」提示）。
 *   - **「按阶段」泳道标签改中文名**：原先显**裸阶段码**（`BJ_ASSY`），而**同一页**的任务行首列阶段
 *     （`gridLabelOf`→`stageNameOf`）与悬停卡都走 `stageLabelOf` 中文名
 *     ⇒ 同一维度两套说法 ⇒ 本档改走 `stageLabelOf`（未收录阶段码**原样透出**，不自造译名）。
 *   - **筛选口径统一**：「按资源」的泳道集合原先取 `data.tasks`（**未过滤**），其余六档取 `filteredTasks`
 *     （命中「只看延期 / 工序 / 生产部门 / 关键词」）⇒ 同一页两个维度下筛选表现不一致
 *     （开「只看延期」时按资源仍铺满全部设备空行，切到别的维度只剩命中的行）
 *     ⇒ 本档改走 `filteredTasks`（**只影响显示行集合与行序**，不动任务流、不动后端取数）。
 *
 * 2026-12-03：**维度下拉文案瘦身**（依据 用户 2026-12-03 截图批注「去掉箭头后面的任务/时间顺序」）：
 *   - ①「按根订单→阶段→部门→任务」⇒「按根订单→阶段→部门」
 *     ②「按资源→时间顺序」⇒「按资源」③「按生产部门→资源→任务」⇒「按生产部门→资源」
 *   - ⚠️ **只改 `label` 文字**：`value`、分组键、泳道层级、行 id 一律不动
 *     （末段本来就是「任务条」这一层，摆出来必然在最后一行 ⇒ 不必写进档名）。
 * 2026-12-03：全站「大工艺」术语统一改「阶段」（依据 用户 2026-12-03 指令）⇒ 本页 UI 文案同步；
 *   ⚠️ **只改中文显示词**：字段（`stageCode` / `stageName`）、接口契约、字典键一律不动。
 *
 * 2026-12-03：**「按资源」泳道第三段改显「本行任务的执行部门」**（依据 用户 2026-12-03 裁决）：
 *   - 原第三段＝**设备归属部门**（`Resource.ProductionDepartmentId`，主数据，回答「这台设备归谁管」）
 *     ⇒ 用户实看截图指出：看甘特要答的是「这台设备现在替谁干活」，第三段给的却是另一个事实 ⇒ 易误读
 *     （实测 dev 999692 / 12-03~12-09：815 个设备行里 **33 行（4%）**的任务执行部门不止一个，
 *       最极端一台跨 **6** 个部门 ⇒ **设备本身没有「执行部门」**，行标签不能硬绑一个）。
 *   - 现第三段＝**本行任务的执行部门**（`Task.ProductionDepartmentId`，按行聚合）：
 *     单部门直显；多部门显「<任务数最多的部门> 等 N 个部门」；取不到显「—」（不拿归属部门顶替）。
 *   - ⚠️ **设备归属部门不丢**：移进行悬停（「设备归属部门：…」）⇒ 行标签与悬停**两个事实分列标注**。
 *   - ⚠️ 与 **PL1 §一.4**（2026-11-24 回执「甘特泳道第三段的部门＝设备归属部门」）**有偏差**：
 *     未变的是「设备归属部门 / 任务执行部门是两个事实、必须分列标注」这条口径；变的是第三段取哪一个
 *     ⇒ 本次为 4号位 自主裁决（用户 2026-12-03），是否知会 3号位由用户定。
 *
 * 2026-12-03：**计划版本可见性门**（依据 5号位-2026-12-03《复4号位-甘特复验通过收讫…》§五 Q1，
 *   后端 r14688～r14690）：后端对**非 ACTIVE/ARCHIVED** 的版本，甘特读面**五个端点**
 *   （`gantt` / `gantt/buckets` / `tasks` / `resource-load` / `summary`）返
 *   **HTTP 200 + 信封 code=409 + message**。
 *   - ⇒ 页面上新增 `versionBlockedNotice`：**照后端 message 原文**说明「这一版当前读不了」，
 *     **不做成「加载失败」**、不弹错误 toast、**不自动重试**（重试只是把同一版再拒一次）。
 *   - ⚠️ 原来「加载失败 / 加载更多失败 / 负荷率取数失败 / 清单加载失败」四类话术**在本状态下让位**：
 *     那都是「查询出错」的说法，而 409 的含义是**这一版当前不可读**（不是故障）。
 *   - ⚠️ **版本下拉仍含 FAILED / BUILDING 版本**（与后端口径一致：可选、可列，选中后被 409 拒）。
 *   - ⚠️ `/versions`（版本下拉）**不加门**（后端明说）⇒ 该端点的 409 仍按普通错误处理。
 *
 * 2026-12-03：**P05 任务清单 keyword 第四路（所属订单号）＋ 清单新增「所属订单号」列**
 *   （依据 5号位-2026-12-02《复4号位-P05任务清单keyword补订单号第四路回执…》，
 *   后端 r14657～r14658 已落码）：
 *   - **R1 四路**：`/tasks` 的 `keyword` 现在匹配 物料编码 / 物料名称 / 任务号 / **所属订单号**
 *     （第四路走 `EXISTS` ⇒ **只匹配所属订单**）⇒ 搜索框 placeholder 与旧注释同步更正。
 *   - **R2 裁定**＝**只匹配所属订单**（不 OR 根订单）⇒ **按顶层订单号整版检索仍只有
 *     甘特端点 `/gantt?orderNo=` 一条路**（要按根订单找需另立 `rootOrderNo` 参数，本期不做）。
 *   - **R4**：后端实测**带 keyword 6.8s → 9～10s** ⇒ 前端**带 keyword 时超时放宽到 60s**
 *     （见 `api/aps-v1/schedule.ts` 的 `getTasks`）⇒ 慢但正常的响应不被前端掐成「超时」。
 *   - **清单新增「所属订单号」列**（用户 2026-12-03 裁决「补『所属订单号』列」）：
 *     与既有「顶层订单号」列**是两个不同的数**，**分两列各显、不混显**
 *     （「所属订单」＝这张任务挂在哪张订单上；「顶层订单」＝它替哪个根订单供的货）。
 *     ⚠️ **后端 `orderNo` 键尚未落码**（回执 §七：可页内富化顺带补键，≤200 行/页，
 *       **等我方一句再落**）⇒ 本前端**先按可选键登记**，缺键显「未提供」，**不造单号**、
 *       不拿内部 Id（`orderId`）顶替。
 */

import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { storeToRefs } from 'pinia'
import { useRoute, useRouter } from 'vue-router'
import { ElMessage } from 'element-plus'
import dayjs from 'dayjs'
import { formatUtcDate, formatUtcDateTimeSec, formatLocalDateTimeSec } from '@/utils/datetime'
import { resourceCodeNameParts } from '@/utils/apsResource'
import { DhxGantt } from '@/components/DhxGantt'
import type {
  DhxGanttTask,
  DhxGanttDragPayload,
  DhxGanttDragRejectedPayload,
  DhxGanttLoadBand,
  DhxGanttScaleUnit
} from '@/components/DhxGantt/src/types'
import { useScheduleStore } from '@/store/modules/aps/schedule'
import { useApsAuthStore } from '@/store/modules/aps/auth'
import { useDomainStore } from '@/store/modules/aps/domain'
import { useMesStatusStore } from '@/store/modules/aps/mesStatus'
import {
  departmentLookupApi,
  domainApi,
  triggerBusinessEntry,
  businessEntryErrorText,
  scheduleApi
} from '@/api/aps-v1'
import type { BusinessEntrySubmission } from '@/api/aps-v1'
import DomainUnavailableBadge from './components/DomainUnavailableBadge.vue'
import GanttAdjustDialog from './components/GanttAdjustDialog.vue'
import ResourceRescheduleDialog from './components/ResourceRescheduleDialog.vue'
import DomainRescheduleDialog from './components/DomainRescheduleDialog.vue'
import {
  PLAN_VERSION_STATUS_LABELS,
  TASK_STATUS_LABELS,
  roleLabelOf,
  type DomainKey,
  type GanttBucketUnit,
  type GanttResourceDto,
  type GanttTaskDelayReason,
  type GanttTaskDto,
  type MesStatusBatchRowDto,
  type PlanVersionStatus,
  type PlanVersionSummaryDto,
  type ResourceLoadRowDto,
  type RoleKey,
  type RunType,
  type TaskDetailResultDto,
  type TaskListItemDto,
  type TaskShareDetailDto,
  type TaskShareLine,
  type TaskStatus
} from '@/api/aps-v1/types'
import { SETUP_SOURCE_META, type SetupSource } from '@/api/aps-v1/types/setup'
import { reasonLabelOf } from '@/api/aps-v1/types/explanation'
import { stageLabelOf } from '@/api/aps-v1/types/stage'
import {
  MES_DISPATCH_STATUS_OPTIONS,
  MES_WORK_ORDER_STATUSES,
  mesDispatchStatusLabel,
  mesFailureCodeLabel,
  mesWorkOrderStatusLabel,
  mesWorkOrderTypeLabel
} from '@/api/aps-v1/types/mes'
import { RUN_TYPE_LABEL, triggerSourceLabel } from '@/store/modules/aps/run'

import {
  ElAlert,
  ElButton,
  ElCheckbox,
  // 2026-11-21：任务清单「自选时间窗」用 <ElDatePicker>（v0.2 P05 第一屏）——
  //   **本项目无 Element Plus 自动导入**，漏 import ⇒ 控件静默不渲染（选「自选」时没有日期选择器）。
  ElDatePicker,
  ElDescriptions,
  ElDescriptionsItem,
  ElDivider,
  ElDropdown,
  ElDropdownMenu,
  ElDropdownItem,
  ElEmpty,
  ElIcon,
  ElInput,
  ElOption,
  ElOptionGroup,
  ElPagination,
  ElPopover,
  ElSelect,
  ElTable,
  ElTableColumn,
  ElTag,
  ElTooltip
} from 'element-plus'

const scheduleStore = useScheduleStore()
const {
  versions,
  displayedVersions,
  currentVersionId,
  ganttData,
  loading,
  error,
  versionBlocked,
  taskListLoading,
  taskListError,
  taskListLoadedKeyword
} = storeToRefs(scheduleStore)

/**
 * **计划版本可见性门**的页内提示（2026-12-03）
 *
 * 依据 5号位-2026-12-03《复4号位-甘特复验通过收讫…》§五 Q1（后端 r14688～r14690）：
 *   甘特读面五个端点对**非 ACTIVE/ARCHIVED** 的计划版本返 409 + 原因，
 *   「计划版本已失败（FAILED），不可作为有效计划查看」这类**后端原话**直接摆出来。
 *
 * ⚠️ 刻意**不做**成「加载失败」：这不是查询出错，是**这一版当前读不了**
 *   ⇒ 不弹错误 toast、页面不整块变红、**不自动重试**（重试只会把同一版再拒一次）。
 * ⚠️ 措辞用后端 message **原文**（不二次翻译，避免与后端口径打架），只补一句「换一版看」。
 */
const versionBlockedNotice = computed<{ type: 'warning'; text: string } | null>(() => {
  const msg = versionBlocked.value
  if (!msg) return null
  return { type: 'warning', text: `${msg}（请换一个计划版本查看）` }
})

/**
 * ElSelect v-model 不接受 null，用一个本地 ref 桥接 store.currentVersionId
 */
const selectedVersionId = ref<number | undefined>(undefined)
watch(
  currentVersionId,
  (v) => {
    selectedVersionId.value = v ?? undefined
  },
  { immediate: true }
)
watch(selectedVersionId, (v) => {
  if (v !== undefined && v !== currentVersionId.value) {
    scheduleStore.selectVersion(v, currentGanttWindow())
  }
})

/* ===== 时间尺度（窗口 + 刻度合并成一个控件）===== */

/**
 * 「时间尺度」＝ **看多少天**（窗口）+ **一格多长**（刻度），由同一个下拉决定。
 *
 * ⚠️ 合并前是两个控件：「时间范围」radio（今日/7/30/90 天）+「刻度」下拉（小时/天/周/月）。
 *   两者是 1:1 对应（今日=小时、7 天=天、30 天=周、90 天=月）且互相自动纠正
 *   ⇒ 同一个轴写了两遍：改刻度后 radio 自动取消选中，用户只会以为「时间范围失灵了」。
 *   现在只留一个下拉：一档 = 一个 (窗口跨度, 刻度粒度) 组合，行为不变、认知减半。
 *
 * - 窗口：决定向后端要哪一段数据（取多少条任务）
 * - 刻度：决定画布上一格多长 ⇒ 列宽 ⇒ 任务条能不能写字
 *   （领导反馈「条太细看不见」⇒ 必须能按小时看，4 小时的条才有可读的宽度）
 */
const zoomUnit = ref<DhxGanttScaleUnit>('day')

/** 各尺度的默认窗口跨度（自然日）：小时看 1 天、天看 7 天、周看 30 天、月看 90 天
 *  ⚠️ 小时档必须是 1 天：2 天 = 48 个 28px 小时列，「00:00」标签实际宽 36~40px
 *     ⇒ 每格都溢出、刻度挤成一团（2026-11-05 实测）。1 天时列被拉宽到 ~56px 才放得下。 */
const SCALE_SPAN_DAYS: Record<DhxGanttScaleUnit, number> = {
  hour: 1,
  day: 7,
  week: 30,
  month: 90
}

/**
 * 当前时间窗（自定义）。
 *
 * null ＝ 默认窗（今天起、按当前尺度的跨度）；
 * 非 null ＝ 实际窗口（换尺度时锚在用户当前视野）。
 */
const ganttWindow = ref<{ from: string; to: string; spanDays: number } | null>(null)

/**
 * 窗口参数一律发**朴素墙钟**串（不带 Z）。
 *
 * ⚠️ 后端按朴素字面量比较 from/to（dev 2026-10-30 实测：`from=2026-10-28T12:00:00`
 *   与 `from=2026-10-28T12:00:00.000Z` 的 `totalTasks` 逐位相同 ⇒ Z 被忽略、不做时区换算；
 *   两个端点 `/gantt` 与 `/buckets` 口径一致）。
 * ⇒ 早前用 `toISOString()` 会把本地午夜折成 UTC（前一天 16:00），数据窗比可见轴早 8 小时：
 *   可见轴最后 8 小时没有数据、左边多出 8 小时的任务落在轴外看不见。
 *   甘特条本身按朴素串本地解析（`dayjs(naive)`），桶起点同理 ⇒ 四者现在同一墙钟基准。
 */
function wallClock(d: dayjs.Dayjs): string {
  return d.format('YYYY-MM-DDTHH:mm:ss')
}

/**
 * 时间轴窗口 + 刻度。
 * - 窗口（from/to）：自定义窗优先，否则默认窗（今天起 + 当前尺度的跨度）
 * - 刻度（scaleUnit）：始终由 **zoomUnit**（「时间尺度」）决定
 */
const dateRange = computed<{
  from: string
  to: string
  scaleUnit: DhxGanttScaleUnit
}>(() => {
  if (ganttWindow.value) {
    return {
      from: ganttWindow.value.from,
      to: ganttWindow.value.to,
      scaleUnit: zoomUnit.value
    }
  }
  const start = dayjs().startOf('day')
  const spanDays = SCALE_SPAN_DAYS[zoomUnit.value] ?? 7
  return {
    from: wallClock(start),
    to: wallClock(start.add(spanDays, 'day')),
    scaleUnit: zoomUnit.value
  }
})

/** 当前窗口跨度（自然日）：自定义窗取实际跨度，默认窗取当前尺度的跨度 */
const currentSpanDays = computed<number>(
  () => ganttWindow.value?.spanDays ?? SCALE_SPAN_DAYS[zoomUnit.value] ?? 7
)

/** 当前可视窗 → 后端加载窗口
 *  2026-10-29 起**一律窗口加载**（不再整版本全量）：百万级版本整包会压死后端，
 *  且 5号位 新契约下裸调只返回 8000 条默认页。
 *  2026-11-29（P04 H2）：加服务端定位参数 `departmentIds`（逗号串）＋`orderNo`。 */
function currentGanttWindow(): {
  from: string
  to: string
  resourceIds: number[]
  departmentIds?: number[]
  orderNo?: string
} {
  return {
    from: dateRange.value.from,
    to: dateRange.value.to,
    resourceIds: selectedResourceIds.value,
    departmentIds: serverDepartmentIds.value,
    orderNo: serverOrderNo.value.trim() || undefined
  }
}

/* ===== 视图切换：甘特图 / 资源负荷 / 任务清单 / MES 衔接 =====
 *  前三者看同一份数据、同一时间窗：
 *    - 甘特图：任务条（排程结果，条 = 计划占用区间）
 *    - 资源负荷：资源 × 时间桶的**负荷量**（资源级聚合，不受甘特条已加载条数影响）
 *    - 任务清单：同一批任务的列表形态
 *  第四个页签是 P11 MES 衔接（v0.2 §1.2 落位表：P11 = 生产排程工作空间 MES 衔接入口/Tab），
 *  走**独立只读端点**（`/api/mes/status`），与甘特体不是同一份数据。
 *  ⇒ 同页 Tab：默认甘特占满整屏，切过去才出现，零额外请求。 */
const viewTab = ref<'gantt' | 'load' | 'tasks' | 'mes'>('gantt')

/**
 * P12「资源负荷」页签的可见角色（2026-11-25 甲方案收口）
 *
 * 依据：《APS_V1 P01-P13 业务故事线 分角色讲解与操作手册 v0.1》§7.13
 *   「使用者：车间计划员、管理者、PMC 按授权」——班组长（`aps.supervisor.teamlead`）
 *   与采购担当（`aps.coordinator.material`）**不是 P12 使用者**。
 *   ⇒ 班组看设备负荷率（产能决策口径）易误判成「是我们班产能不够」；
 *     采购看负荷热力图易误判成「设备忙所以该催单」。
 *
 * ⚠️ 为什么按**角色码**而不是权限码：34 个权限码里没有「看负荷视图」的专用码
 *   （`aps.resource_calendar.view` 是资源日历**维护页**的码，PMC/车间计划员都不持 ⇒ 不能当判据）。
 * ⚠️ 新增角色若需看 P12，往下面这一行加角色码即可（与 /aps/procurement 的白名单同源维护）。
 */
const LOAD_VIEW_ROLES: RoleKey[] = [
  'aps.admin.system', // 系统管理员（排障/核对需要）
  'aps.planner', // PMC 计划员
  'aps.supervisor.workshop', // 生产部门计划员（车间计划员）
  'aps.viewer.management' // 管理层查看（统计人员/部门管理者，获权 P02/P05/P12）
]
const canViewLoadTab = computed(() =>
  apsAuth.roles.some((r: RoleKey) => LOAD_VIEW_ROLES.includes(r))
)

/**
 * P04「甘特图」页签的可见角色（2026-11-25 甲方案收口 · 第二批）
 *
 * 依据：《APS_V1 P01-P13 业务故事线 分角色讲解与操作手册 v0.1》
 *   - §7.4「使用者：PMC 与生产管理获权角色」
 *   - §2 角色链含 P04 的：生产部门计划员/车间计划员、生产部门班组长、管理者与统计（获权 P04）
 * 生产部门员工（§2「P05→必要 P06」）**不含 P04** ⇒ 员工看不到甘特图，只留任务清单 + 任务详情抽屉。
 * ⚠️ 与 P12 一样按**角色码**白名单：34 个权限码里没有「看甘特图」的专用码
 *   （`aps.plan.view` 同时是任务清单 P05 的读码 ⇒ 不能当判据）。
 *
 * ⚠️ 类型用 `string[]` 而不是 `RoleKey[]`：`RoleKey` 是 v1.2 DDL 的 7 个系统角色码联合，
 *   而「生产部门班组长」`aps.supervisor.teamlead` 是**用户在「角色管理」页自建**的角色码
 *   （后端 `/api/auth/me` 的 roles 就是登录时的角色 claim 原样下发，含自建角色码）
 *   ⇒ 白名单必须能装下不在 DDL 联合里的角色码。
 */
const GANTT_VIEW_ROLES: string[] = [
  'aps.admin.system', // 系统管理员
  'aps.admin.aps', // 规则/参数管理员（核对排产结果）
  'aps.planner', // PMC 计划员
  'aps.supervisor.workshop', // 生产部门计划员（车间主管）
  'aps.supervisor.teamlead', // 生产部门班组长（自建角色码）
  'aps.viewer.management' // 查看员（统计人员/部门管理者，获权 P04）
]

/**
 * P11「MES 衔接」页签的可见角色（2026-11-25 甲方案收口 · 第二批）
 *
 * 依据：同手册 §7.12「使用者：PMC/生产角色查看，管理员受控补发」
 *   ⇒ 生产角色 = 车间计划员 + 班组长；统计人员/部门管理者（viewer.management）链路里没有 P11。
 */
const MES_VIEW_ROLES: string[] = [
  'aps.admin.system', // 系统管理员（受控补发）
  'aps.admin.aps', // 规则/参数管理员
  'aps.planner', // PMC 计划员
  'aps.supervisor.workshop', // 生产部门计划员（车间主管）
  'aps.supervisor.teamlead' // 生产部门班组长
]

const canViewGanttTab = computed(() =>
  apsAuth.roles.some((r: RoleKey) => GANTT_VIEW_ROLES.includes(r))
)
const canViewMesTab = computed(() => apsAuth.roles.some((r: RoleKey) => MES_VIEW_ROLES.includes(r)))

/** 页签是否对当前角色可见（任务清单 P05 无角色门控：手册里所有生产侧角色都要它） */
function isTabVisible(v: 'gantt' | 'load' | 'tasks' | 'mes'): boolean {
  if (v === 'gantt') return canViewGanttTab.value
  if (v === 'load') return canViewLoadTab.value
  if (v === 'mes') return canViewMesTab.value
  return true
}

/** 落到不可见页签时的退回落点（顺序＝优先级；任务清单恒可见 ⇒ 一定有落点） */
function fallbackTab(): 'gantt' | 'load' | 'tasks' | 'mes' {
  const order: Array<'gantt' | 'load' | 'tasks' | 'mes'> = ['tasks', 'gantt', 'load', 'mes']
  return order.find((v) => isTabVisible(v)) ?? 'tasks'
}

// 切回甘特时让 dhtmlx 重算尺寸：隐藏期间容器宽高归零，不重算会留下一张缩成 0 宽的图
watch(viewTab, (v) => {
  // 落到角色不可见的页签（页签已隐藏，这里兜住"停在一个不可达页签"）
  if (!isTabVisible(v)) {
    viewTab.value = fallbackTab()
    return
  }
  if (v === 'gantt') nextTick(() => window.dispatchEvent(new Event('resize')))
  // 切到资源负荷 ⇒ 补取 P12 负荷率（首屏未取过 / 上次失败时重试；store 同键单飞）
  if (v === 'load') loadLoadRate()
  // 切到任务清单 ⇒ 补取服务端第一页（首屏未取过 / 上次失败时重试；store 同键单飞）
  if (v === 'tasks') loadTaskList()
  // 切到 MES 衔接 ⇒ 补取 P11 清单（首屏未取过 / 上次失败时重试）
  if (v === 'mes') loadMesStatus()
})

/* ===== 任务清单（服务端分页；5号位 2026-11-16 矩阵 A4 / r14237）=====
 *
 * ⚠️ **数据源已从「甘特体本地切片」换成服务端读面** `GET /api/schedule/tasks/{planVersionId}`：
 *   - 旧：行 = `ganttData.tasks` 本地过滤 + 本地翻页 ⇒ 只能看到**已加载**的那一部分；
 *   - 新：行 = 服务端一页，`total` = 服务端全量命中（COUNT 与列表同一 WHERE）。
 *
 * ⚠️ **窗口与资源过滤仍与甘特体同源**（同一套 `GanttWindowPredicate`：
 *   `PlannedEndTime >= from AND PlannedStartTime <= to`，计划时刻 NULL 的任务恒保留）
 *   ⇒ 两个视图的条数天然对得上，不会出现「图上有、清单里没有」。
 *   （2026-11-17 实测：该端点是**闭区间**，不是右开：`from=to=2026-11-09T08:00:00` ⇒ 236 条。）
 *
 * ⚠️ **面板自带筛选，与甘特工具栏筛选是两套**：
 *   - 工具栏「只看延期 / 只看工序 / 搜索」只作用于**甘特图**（甘特体没有延期/工序的服务端过滤）；
 *   - 本面板的筛选全部走服务端（阶段 / MES 工单三态 / 物料与任务号关键词 / 排序）。
 *   两者不可互相顶替，页面上分别标注。
 */
const TASK_LIST_PAGE_SIZE = 50
const taskListPage = ref(1)

/**
 * 本面板的服务端关键词（**四路**：物料编码 / 物料名称 / 任务号 / **所属订单号**；
 * dev 2026-11-17 实测口径，2026-12-03 后端补第四路 —— 只匹配**所属订单**，不匹配顶层订单号）
 */
const taskPaneKeyword = ref('')
/** 防抖后的关键词（真正发请求用的值） */
const taskPaneKeywordDebounced = ref('')
/**
 * MES 工单三态筛选。
 *
 * ⚠️ **三态是「工单号列有无」**，**不是**「无需 MES / 暂不可下发」分类
 *   （矩阵 A4 明确：分类位仍空，`hasWorkOrder` 不承载该语义）⇒ 选项名禁写「无需 MES」。
 */
const taskPaneHasWorkOrder = ref<'all' | 'with' | 'without'>('all')
/** 阶段多选（后端 `stageCodes` 逗号串） */
const taskPaneStages = ref<string[]>([])
/**
 * 工序多选（后端 `operationCodes` 逗号串；5号位 2026-11-23 复函 §一.6 落码）。
 *
 * ⚠️ 与甘特工具栏那个「只看工序」是**两套**：工具栏那个是**前端**过滤（已加载范围内），
 *   这里这个是**服务端**过滤（`GET /api/schedule/tasks` 的 `operationCodes`）⇒ 口径不同，不合并。
 * 选项取**已加载行的去重工序**（读面不给工序字典，与阶段/部门同一取法）。
 */
const taskPaneOperations = ref<string[]>([])
/**
 * 生产部门多选（后端 `departmentIds` 逗号串）。
 *
 * 2026-11-20 补（v0.2 §4 P05「第一屏：…授权部门…」）：后端端点本就支持 `departmentIds`，
 * 前端此前没暴露该筛选 ⇒ 部门计划员无法只看本部门的任务。
 * 选项取**已加载行的去重部门**（读面不给部门字典，与阶段选项同一取法）。
 */
const taskPaneDepartments = ref<number[]>([])
/**
 * APS 计划状态单选（后端 `status` 等值，原值透传）。
 *
 * 2026-11-20 补（v0.2 §4 P05「…任务状态及 MES 查询条件」）。
 * ⚠️ 状态原值由后端给，中文走 `TASK_STATUS_LABELS`；词典外的值原样显示后端码，不自造译名。
 */
const taskPaneStatus = ref('')
/**
 * 排序键（后端白名单：`plannedStart` / `quantity` / `materialCode` / `taskNo` / `id`）。
 *
 * 2026-11-18：**`id` 已放开**——5号位 复函 N1 认账是我方（后端）bug：`sortBy=id` 的
 *   ORDER BY 把 `t.Id` 挂了两遍（主键 + tiebreaker）⇒ SQL Server 169 ⇒ 500；
 *   修复已入 r14264（`id` 键单列收尾，主键本身全序，tiebreaker 无意义）。
 *   dev 2026-11-18 实测：`sortBy=id` ⇒ **HTTP 200**（其余四键同条件 200）⇒ 前端放开该键。
 */
const taskPaneSortBy = ref<'plannedStart' | 'quantity' | 'materialCode' | 'taskNo' | 'id'>(
  'plannedStart'
)
const taskPaneSortDir = ref<'asc' | 'desc'>('asc')

/* ===== P05 面板自己的时间窗与资源筛选（v0.2 §4 P05 第一屏；备案第 4/5 条）=====
 *
 * ⚠️ **与甘特图的筛选分家**（不是复制粘贴，是两份独立状态）：
 *   - 甘特图（P04 组织方式①②③）回答「图上看得见的排产」；
 *   - P05 回答「本部门今天及未来真实 Task 清单」，稿 P05 第一屏要求它**自己**带
 *     「今天 / 本周 / 未来与自选时间窗」+「资源设备或人工槽」。
 *   ⇒ 面板头各写各的窗口标签；两个面板各筛各的取数，互不顶替、互不冒充。
 *
 * 默认档 =「跟随甘特图」：初始状态与甘特体同窗同资源 ⇒ 打开清单不用重设就能对上。
 * 一旦本面板改了档位/资源 ⇒ 只影响本面板。
 */
type TaskPaneWindowMode = 'follow' | 'today' | 'week' | 'future' | 'custom'
const taskPaneWindowMode = ref<TaskPaneWindowMode>('follow')
/** 自选区间（`YYYY-MM-DD` 两端；undefined = 还没选。类型随 Element Plus daterange 的 model 值） */
const taskPaneCustomRange = ref<[string, string] | undefined>(undefined)
/** 本面板的资源（设备 / 人工槽）筛选；空数组 = 全部资源 */
const taskPaneResourceIds = ref<number[]>([])
/** 「未来」档的跨度（自然日）：今天起 30 天 */
const TASK_PANE_FUTURE_DAYS = 30

/* ===== P05 可选列开关（2026-11-20 补；A6）=====
 *
 * 稿 P05：「高级列允许展示 Task.Id、TaskNo、关联 PI 或真实出荷指示、PlanVersion 等」
 *   ——「允许」= 可有可无。列一多（业务列 + 高级列 + MES 列），现场真正要看的
 *   「物料 / 阶段 / 部门 / 计划起止」就被挤到右边 ⇒ 给一个**显式开关**让用户自己勾。
 *
 * 口径：
 *  - 默认**全开**（= 维持现状），不擅自替用户隐藏任何一列；
 *  - 只影响**本面板的表格显示**，不影响取数、不影响甘特图、不影响导出内容口径
 *    （导出按当前页表格数据走，列显隐是显示层的事）；
 *  - 关闭某列只是不显示，**不代表该字段没有值**（值仍在接口里）。
 */
const TASK_PANE_OPTIONAL_COLUMNS = [
  { key: 'taskNo', label: '任务号' },
  { key: 'instructionNo', label: '生产指示号' },
  { key: 'rootOrderNo', label: '顶层订单号' },
  { key: 'orderNo', label: '所属订单号' },
  { key: 'batchQty', label: '执行批数量' },
  { key: 'taskId', label: 'Task.Id' },
  { key: 'planVersion', label: '计划版本' },
  { key: 'mesWorkOrder', label: 'MES 工单号' },
  { key: 'mesDispatch', label: 'MES 下发' },
  { key: 'mesCategory', label: 'MES 衔接分类' }
] as const

type TaskPaneOptionalColumnKey = (typeof TASK_PANE_OPTIONAL_COLUMNS)[number]['key']

/** 各可选列的显隐；默认全开 */
const taskPaneOptionalColumns = ref<Record<TaskPaneOptionalColumnKey, boolean>>({
  taskNo: true,
  instructionNo: true,
  rootOrderNo: true,
  orderNo: true,
  batchQty: true,
  taskId: true,
  planVersion: true,
  mesWorkOrder: true,
  mesDispatch: true,
  mesCategory: true
})

/** 列是否显示（未登记的键一律显示 ⇒ 将来加列不用同步改这里） */
function taskPaneColVisible(key: TaskPaneOptionalColumnKey): boolean {
  return taskPaneOptionalColumns.value[key] !== false
}

/** 本周起点（周一）。⚠️ 不用 dayjs 的 startOf('week')：默认 locale 是 en，周日起算。 */
function weekStart(d: dayjs.Dayjs): dayjs.Dayjs {
  const offset = (d.day() + 6) % 7
  return d.subtract(offset, 'day').startOf('day')
}

/** P05 面板的时间窗（from/to + 面板自己的窗口标签） */
const taskPaneWindow = computed<{ from: string; to: string; label: string }>(() => {
  const mode = taskPaneWindowMode.value
  if (mode === 'custom' && taskPaneCustomRange.value) {
    const [a, b] = taskPaneCustomRange.value
    const from = dayjs(a).startOf('day')
    const to = dayjs(b).endOf('day')
    return {
      from: wallClock(from),
      to: wallClock(to),
      label: `${from.format('YYYY-MM-DD')} ~ ${to.format('YYYY-MM-DD')}`
    }
  }
  if (mode === 'today') {
    const d = dayjs().startOf('day')
    return {
      from: wallClock(d),
      to: wallClock(d.endOf('day')),
      label: `${d.format('YYYY-MM-DD')}（今天）`
    }
  }
  if (mode === 'week') {
    const from = weekStart(dayjs())
    const to = from.add(6, 'day').endOf('day')
    return {
      from: wallClock(from),
      to: wallClock(to),
      label: `${from.format('YYYY-MM-DD')} ~ ${to.format('YYYY-MM-DD')}（本周）`
    }
  }
  if (mode === 'future') {
    const from = dayjs().startOf('day')
    const to = from.add(TASK_PANE_FUTURE_DAYS - 1, 'day').endOf('day')
    return {
      from: wallClock(from),
      to: wallClock(to),
      label: `${from.format('YYYY-MM-DD')} 起 ${TASK_PANE_FUTURE_DAYS} 天（未来）`
    }
  }
  // 跟随甘特图当前窗口（默认档）
  return { from: dateRange.value.from, to: dateRange.value.to, label: windowLabel.value }
})

/** 时间窗档位下拉项（文案写实际含义，不写「自定义」这种空词） */
const TASK_PANE_WINDOW_OPTIONS: Array<{ value: TaskPaneWindowMode; label: string }> = [
  { value: 'follow', label: '跟随甘特图窗口' },
  { value: 'today', label: '今天' },
  { value: 'week', label: '本周' },
  { value: 'future', label: `未来 ${TASK_PANE_FUTURE_DAYS} 天` },
  { value: 'custom', label: '自选区间' }
]

/**
 * 当前窗口的文字标签：**一律显示实际起止日**。
 *
 * 合并前有「预设档名」（未来 7 天）和「自定义起止日」两种口径 ⇒ 拿档位名冒充实际窗口会骗人
 * （窗口可能被换尺度挪过）。
 */
const windowLabel = computed<string>(() => {
  const from = dayjs(dateRange.value.from).format('MM-DD')
  const span = currentSpanDays.value
  // 1 天时起止是同一天，写成「11-05 ~ 11-05」既冗长又像笔误
  if (span === 1) return `${from}（1 天）`
  const to = dayjs(dateRange.value.to).subtract(1, 'day').format('MM-DD')
  return `${from} ~ ${to}（${span} 天）`
})

const ganttResourceMap = computed(() => {
  const map = new Map<number, GanttResourceDto>()
  for (const r of ganttData.value?.resources ?? []) map.set(r.resourceId, r)
  return map
})

/**
 * 资源多选筛选：**后端早就支持 `resourceIds`**（dev 2026-11-03 实测：
 * `resourceIds=13306` ⇒ 资源 34→1、任务 4483→13；两个 id ⇒ 资源 2、任务 1197），
 * 本页一直没把参数传上去 ⇒ 计划员无法「只看某几条产线」。
 *
 * ⚠️ 过滤后端只回**被选中**的资源 ⇒ 选项表不能跟着缩：用 `knownResources` 累积已见过的资源。
 */
const selectedResourceIds = ref<number[]>([])
/** 已见过的资源全集（过滤时只新增、不删除 ⇒ 下拉选项始终是全量） */
const knownResources = ref<GanttResourceDto[]>([])
watch(
  () => ganttData.value?.resources,
  (list) => {
    if (!list || list.length === 0) return
    const map = new Map<number, GanttResourceDto>()
    for (const r of knownResources.value) map.set(r.resourceId, r)
    for (const r of list) map.set(r.resourceId, r)
    knownResources.value = [...map.values()].sort((a, b) =>
      a.resourceCode.localeCompare(b.resourceCode)
    )
  },
  { immediate: true }
)

/**
 * 下拉选项：资源编码 + 名称（列表不显示内部 ID，见「列表不显示内部 ID」口径）
 *
 * ⚠️ P04 H3（2026-11-29）：`resources[]` 现在**混两类行**——设备（`resourceKind=EQUIPMENT`）
 *   与人工能力槽（`resourceKind=MANUAL_SLOT`，行身份＝负槽 Id）。
 *   本下拉发的是 `resourceIds`，后端只对**设备**生效（`resourceIds` 生效时人工槽行整侧退出，
 *   键名逐字清单 §一.9 键 #10 注）⇒ **人工槽行不能进这个下拉**（选中即 0 条，属静默错数据）。
 *   判据用 `resourceKind`（不是负 Id 约定）——老构建没有该键 ⇒ 不过滤，行为不变。
 */
const resourceOptions = computed(() =>
  knownResources.value
    .filter((r) => r.resourceKind !== 'MANUAL_SLOT')
    .map((r) => ({
      id: r.resourceId,
      label: resourceCodeNameParts(r).join(' ')
    }))
)

/** 资源筛选变化 ⇒ 重新按新过滤条件取数（甘特体 + 负荷桶，两端同过滤） */
watch(selectedResourceIds, () => {
  reloadCurrentWindow()
})

/** 任务清单的行/计数/分页定义在下方 `filteredTasks` 之后（清单必须与甘特条同源） */

// 切时间窗 / 切版本 → 回第一页（避免停在越界页）
watch([ganttWindow, () => ganttData.value?.planVersionId], () => {
  taskListPage.value = 1
})

/* ===== 导出任务清单（CSV）=====
 *  - 导出**当前页已加载**的那批任务（服务端分页 ⇒ 导出的就是这一页，不是全量）
 *  - 字段只取服务端读面真有的字段（客户交期 / 延期 **本读面没有**
 *    ⇒ 不导出，也不从甘特体拼凑——两套口径混算）
 *    ⚠️ 2026-12-02 第三轮：订单号**已由 R3 补上**（`rootOrderNo`＝顶层/根订单号；
 *      `orderId` 是内部 Id，**不导出**——列表不显示内部 ID）⇒ 导出列新增
 *      「顶层订单号」与「执行批数量」（R2 `stageExecutionBatchQty`）。
 *    ⚠️ 2026-12-03：导出列新增「所属订单号」（`orderNo`＝这张任务挂在哪张订单上）
 *      ⇒ 与「顶层订单号」**两个不同的数**，分列导出、不混导；
 *      ⚠️ 后端 `orderNo` 键尚未落码 ⇒ 缺键导出「未提供」（**不造单号**）。
 *  - 加 UTF-8 BOM（U+FEFF）：Excel 打开中文不乱码（无 BOM 时 Excel 按 ANSI 解码）
 *
 * 2026-11-19：**「MES下发状态」列补回**（依据 5号位 2026-11-18《复函V…》§二 R3″ 双键名过渡期）。
 *   · 该列当初被略去的原因是「本读面没有下发状态」（11-05 B2② 时 P05 读面确实没有该键）；
 *     r14281 后端补上 `TaskListItemDto.MesDispatchStatus`（实测 28,021 行中 2,694 行带键）
 *     ⇒ 原来的略去理由**已不成立**。
 *   · 取值用 **P05 位键** `mesDispatchStatus`（本导出源就是 P05 清单行 `TaskListItemDto`），
 *     **不是**甘特位键 `dispatchStatus`（那是甘特行的键，P05 行上没有）⇒ 仍是同一读面、不混口径。
 *   · 显示走词典 `mesDispatchStatusLabel`（与页面一致）；键缺 = 该任务**不在下发队列**。
 */
const EXPORT_COLUMNS = [
  '物料编码',
  '物料名称',
  '阶段',
  '部门',
  '执行资源',
  '人工槽',
  '工序编码',
  '工序名称',
  '计划数量',
  '单位',
  '计划加工量',
  '计划开始',
  '计划结束',
  'APS计划状态',
  'MES工单号',
  'MES下发状态',
  'MES衔接分类',
  '生产指示号',
  '任务号',
  '顶层订单号',
  '所属订单号',
  '执行批数量'
] as const

/** CSV 单元格转义：含分隔符/引号/换行时用双引号包起来，内部引号翻倍 */
function csvCell(value: unknown): string {
  const s = value == null ? '' : String(value)
  return /[",\n\r]/.test(s) ? `"${s.replace(/"/g, '""')}"` : s
}

function exportTaskList(): void {
  // 导出内容 = 表格实际渲染的那批行（= 当前局部已筛后的行），不是原始已加载行
  const rows = taskListLocalRows.value
  if (rows.length === 0) {
    ElMessage.warning('当前页没有可导出的任务。')
    return
  }
  const lines = [EXPORT_COLUMNS.join(',')]
  for (const t of rows) {
    const start = t.plannedStartTime ? formatUtcDateTimeSec(t.plannedStartTime) : ''
    const end = t.plannedEndTime ? formatUtcDateTimeSec(t.plannedEndTime) : ''
    lines.push(
      [
        t.materialCode ?? '未提供',
        t.materialName ?? '未提供',
        stageNameText(t),
        t.productionDepartmentName ?? '未提供',
        taskResourceText(t),
        t.manualSlotCode ?? '',
        t.operationCode,
        t.operationName ?? '未提供',
        t.quantity,
        t.uom,
        t.plannedProcessQty ?? '未提供',
        start,
        end,
        taskStatusText(t),
        t.mesWorkOrderNo ?? '未关联MES工单',
        t.mesDispatchStatus ? mesDispatchStatusLabel(t.mesDispatchStatus) : '不在下发队列',
        '未提供',
        t.mtsInstructionNo ?? '',
        t.taskNo,
        rootOrderText(t),
        ownOrderText(t),
        t.stageExecutionBatchQty ?? '未提供'
      ]
        .map(csvCell)
        .join(',')
    )
  }
  const blob = new Blob(['\uFEFF' + lines.join('\r\n')], { type: 'text/csv;charset=utf-8' })
  const url = URL.createObjectURL(blob)
  const a = document.createElement('a')
  a.href = url
  const versionCode =
    scheduleStore.currentVersion?.versionCode ?? String(currentVersionId.value ?? '')
  a.download = `任务清单_${versionCode}_${dayjs(dateRange.value.from).format('YYYYMMDD')}_${dayjs(
    dateRange.value.to
  ).format('YYYYMMDD')}_第${taskListPage.value}页.csv`
  a.click()
  URL.revokeObjectURL(url)
  ElMessage.success(
    `已导出 ${rows.length} 条（当前页；服务端全量命中 ${taskListTotalText.value} 条）。`
  )
}

/* ===== 多维度切换（U01：资源 / Stage / 工厂 / 部门 / 订单 / 物料；Domain 维度暂隐藏） =====
 *
 * 2026-11-20（v0.2 P04「同一甘特支持三种组织方式」）补齐三视角：
 *  - 组织方式①「根订单 → 阶段 → 生产部门 → Task」＝ `orderChain`（三级泳道）
 *  - 组织方式②「资源（设备/人工槽）→ 时间顺序 Task」＝ `resource`（原有，一级）
 *  - 组织方式③「生产部门 → 资源 → Task」＝ `department`（**改两级**：部门父行 + 资源子行）
 * 其余维度（阶段 / 工厂 / 单订单 / 物料）是排产员日常的另几个平铺视角，保留。
 */
type GroupByKey =
  | 'resource'
  | 'domain'
  | 'stage'
  | 'factory'
  | 'department'
  | 'orderChain'
  | 'material'
const groupBy = ref<GroupByKey>('resource')
/**
 * 组织方式下拉（v0.2 稿 §4 P04「同一甘特支持三种组织方式，不做三套甘特系统」）
 *
 * ⚠️ **前 3 项＝稿 §4 P04 点名的三种组织方式**，按稿原句的层级命名并置顶：
 *   ①按根订单 → Stage → 生产部门 → Operation Task（回答「这一订单按什么工艺时间接续」）
 *   ②按资源（设备/人工能力槽）→ 时间顺序 Task（回答「同一设备/槽的产能占用与排序」）
 *   ③按生产部门 → 资源 → Task（回答「本部门当前/未来生产安排」）
 *   ⇒ 三者**共用同一张甘特、同一份数据、同一端点**，只是泳道层级不同（**不做三套甘特系统**）。
 *   ⚠️ 2026-12-03：**下拉文案去掉末段的「任务 / 时间顺序」**（用户 12-03 截图批注）
 *     ⇒ ①「按根订单→阶段→部门→任务」改「按根订单→阶段→部门」
 *       ②「按资源→时间顺序」改「按资源」③「按生产部门→资源→任务」改「按生产部门→资源」。
 *     ⚠️ **只改 label 文字，泳道层级与分组键一律不动**（末段本来就是「任务条」这层，
 *       摆出来必然在最后一行，不必写进档名）。
 * ⚠️ 后 3 项是**同一张甘特里的补充视角**，稿未点名，保留不动
 *   （「按物料」是 2026-11-03 按现场清单 A1 落的；「按阶段」「按工厂」是日常平铺视角）。
 *   2026-12-03：「**按订单**」整档撤除 —— 它与①的**第一层是同一个键**（两边同走 `orderGroupValue`
 *   ＝`t.orderNo`）⇒ 纯重复、独有信息为零 ⇒ 下拉由 7 项收为 6 项。
 *   ⚠️ 订单视角仍可达：组织方式①的第一层就是**根订单行**（行名另带「共担 N 条」提示）。
 * 「按 Domain」仍**不放出**：现网版本全部单域（实测 999432 全量 235,738 条任务同属 BJ_FAMILY_FRL），
 * 按域分组恒只有一条泳道、无信息量。多域版本出现时再放开（domain 分支与域色板保留）。
 */
const GROUP_BY_OPTIONS: Array<{ value: GroupByKey; label: string }> = [
  { value: 'orderChain', label: '按根订单→阶段→部门' },
  { value: 'resource', label: '按资源' },
  { value: 'department', label: '按生产部门→资源' },
  { value: 'stage', label: '按阶段' },
  { value: 'factory', label: '按工厂' },
  { value: 'material', label: '按物料' }
]

/** Domain 染色（U01：ACTIVE 多 Domain 各 Domain 正确展示）
 *  - v1.2 Domain专项：键改 FAMILY_ 前缀
 *  - ⚠️ 真实 Domain 由后端字典配置（dev 上 15 个），这张表只覆盖早期 mock 键；
 *    真实域的取色走 domainColor()，不在这张表里的键不再一律灰回退。
 */
const DOMAIN_COLORS: Record<string, string> = {
  FAMILY_INJECTION: '#3b82f6',
  FAMILY_ASSEMBLY: '#8b5cf6',
  FAMILY_TEST: '#10b981',
  ALL: '#94a3b8'
}

/** 域调色板（纯展示，非业务数据）：域字典数量会变，故按字典顺序取色而非硬编码色表 */
const DOMAIN_PALETTE = [
  '#3b82f6',
  '#8b5cf6',
  '#10b981',
  '#f59e0b',
  '#ef4444',
  '#06b6d4',
  '#ec4899',
  '#84cc16',
  '#f97316',
  '#6366f1',
  '#14b8a6',
  '#a855f7',
  '#d946ef',
  '#22c55e',
  '#eab308',
  '#0ea5e9'
]

/** Domain 字典（v1.2 Domain专项：从 useDomainStore 派生） */
const domainStore = useDomainStore()
/** 登录态（含业务范围 dataScope）—— 域收敛统一走这里 */
const apsAuth = useApsAuthStore()

/**
 * domainKey → 展示色
 *  1) DOMAIN_COLORS 显式指定优先（早期 mock 域）
 *  2) 否则按域字典（definitions，登录时 bootstrap 拉全量）顺序取色 ⇒ 每个域一个稳定色
 *  3) 字典里没有（数据引用了未同步的域）⇒ 按 key 散列取色，不再灰回退
 */
function domainColor(domainKey: string): string {
  const explicit = DOMAIN_COLORS[domainKey]
  if (explicit) return explicit
  const keys: string[] = []
  for (const d of domainStore.allDefinitions) keys.push(d.domainKey)
  keys.sort((a, b) => a.localeCompare(b))
  const idx = keys.indexOf(domainKey)
  if (idx >= 0) return DOMAIN_PALETTE[idx % DOMAIN_PALETTE.length]
  let h = 0
  for (let i = 0; i < domainKey.length; i++) h = (h * 31 + domainKey.charCodeAt(i)) >>> 0
  return DOMAIN_PALETTE[h % DOMAIN_PALETTE.length]
}

/** 当前数据中真实存在的排程域（domainKey 排序）
 *  用途只剩「域分项计数」与域染色/泳道；域筛选已撤（见 versionOptionLabel 注释）。
 *
 * ⚠️ **域字典漂移（5号位 2026-11-18 复函 §五）**：dev 域字典 16 行里 BJ_FAMILY_FRL /
 *   TJ_FAMILY_FRL 是**停用态**（IsActive=false），却各自带着 ACTIVE 版本（999473 / 999447）
 *   ——「停用域在产、启用域（三联件 FAMILY_FRL）反而无版本」。
 *   停用语义（不再排？仅不入新 run？现有 ACTIVE 怎么办）**未定义，待 0号位 裁**
 *   ⇒ 前端**不自行解释停用**；但也**不能把有数据的域从分布里抹掉**
 *   ⇒ 这里**不再按域字典过滤**（启停、字典是否同步都不影响已加载数据的呈现），
 *     只按业务范围（dataScope.domainKeys）收敛；范围为空＝不限制。 */
const availableDomains = computed<DomainKey[]>(() => {
  const allowed = apsAuth.dataScope.domainKeys as readonly string[]
  const set = new Set<string>()
  ganttData.value?.tasks.forEach((t) => set.add(t.domainKey))
  return Array.from(set)
    .filter((k) => allowed.length === 0 || allowed.includes(k))
    .sort() as DomainKey[]
})

/** 排程域显示名：中文名优先，缺失回退 domainKey（与排程域维护页一致；筛选值仍为 domainKey） */
function domainLabel(dk: string): string {
  return domainStore.label(dk)
}

/** Domain 任务数（按过滤后统计；U01 一目了然） */
const domainCounts = computed<Record<string, number>>(() => {
  const counts: Record<string, number> = {}
  for (const t of filteredTasks.value) {
    counts[t.domainKey] = (counts[t.domainKey] ?? 0) + 1
  }
  return counts
})

/* ===== 关键词搜索（知名排产系统的通用能力：按任务号/订单号/物料/资源定位）=====
 *  - 纯前端过滤**已加载**的任务（不另发请求、不猜后端语义）
 *  - 甘特图、泳道、任务清单**同源**：搜索词改一处，三处同时收敛 ⇒ 不会出现「图上有、清单里没有」
 *  - 命中字段：任务号 / 生产指示号 / MES 工单号 / 订单号 / 物料编码 / 物料名称 / 工序 / 资源编码 / 资源名称
 */
const keyword = ref('')

/** 关键字归一：去空白 + 小写（大小写不敏感） */
function keywordKey(): string {
  return keyword.value.trim().toLowerCase()
}

/** 单条任务是否命中关键字 */
function matchKeyword(t: GanttTaskDto, resourceMap: Map<number, GanttResourceDto>): boolean {
  const kw = keywordKey()
  if (!kw) return true
  const r = t.resourceId == null ? undefined : resourceMap.get(t.resourceId)
  const haystack = [
    t.taskNo,
    t.mtS_InstructionNo,
    t.mesWorkOrderNo,
    t.orderNo,
    t.materialCode,
    t.materialName,
    t.operationCode,
    r?.resourceCode,
    r?.resourceName
  ]
  return haystack.some((v) => v != null && String(v).toLowerCase().includes(kw))
}

/* ===== 全计划订单定位（服务端，P04 H2；2026-12-02 并入关键词框）=====
 *
 * ⚠️ **服务端过滤**（甘特端点 `orderNo` 模糊 LIKE，限本计划版本）：覆盖整个计划版本的任务，
 *   被游标截断、尚未加载的行也一并算进来 ⇒ 「共 N 条」是过滤后的数。
 *   依据：5号位 2026-11-23《九函批十件落码候提交·键名逐字清单》§一.9 键 #4
 *     「`gantt` 补 `departmentIds`（逗号）＋`orderNo`（模糊 EXISTS 不扇出）」。
 *
 * ⚠️ 2026-12-02：原工具栏有两个搜索框（「订单号定位」＋「关键词搜索」），
 *   用户指令「这两者有啥关系，能不能统一，把前面这个去掉」⇒ **合并成一个框**。
 *   两者**原本不是一回事**，合并后仍保留这个差别（页面文案必须说清）：
 *   - 关键词搜索：纯前端，过滤**已加载**的那批任务（九路字段命中）；
 *   - 订单定位：**后端**过滤，覆盖整个计划版本 ⇒ 关键词在已加载范围里没命中时，
 *     可用它当**订单号**在整个计划里再找一次。
 */
const serverOrderNo = ref('')

/**
 * 服务端定位参数的**稳定键**（部门 Id 排序 + 订单号）。
 *
 * 用它而不是直接 watch 两个 ref：数组/字符串每次新建都可能触发一次重取，
 * 这里拼成字符串 ⇒ 只有**内容真的变了**才重取（store 内单飞键再兜一层）。
 */
const serverLocatorKey = computed(
  () => `${(serverDepartmentIds.value ?? []).join(',')}|${serverOrderNo.value.trim()}`
)

/** 服务端定位是否生效（用于空态与提示文案；部门筛选选了「未配置」分组时不生效） */
const serverLocatorOn = computed(
  () => serverDepartmentIds.value !== undefined || serverOrderNo.value.trim() !== ''
)

/**
 * 关键词在**已加载**任务里的命中条数（只算关键词，不含其它筛选）。
 *
 * ⚠️ 用途＝判「这个词在本页根本不存在」：命中 0 条才值得再往整个计划里找一次
 *   （否则用户搜的词就在眼前，再打一次服务端查询纯属浪费）。
 */
const keywordHitsInLoaded = computed(() => {
  const kw = keywordKey()
  if (!kw) return 0
  const map = ganttResourceMap.value
  let n = 0
  for (const t of ganttData.value?.tasks ?? []) {
    if (matchKeyword(t, map)) n++
  }
  return n
})

/** 是否给出「在整个计划里按订单号找」的入口（已加载范围一条都没命中时才有） */
const wholePlanOrderHint = computed(() => {
  const kw = keyword.value.trim()
  if (!kw) return false
  // 已定位中 / 已定位无果 ⇒ 不重复提示（免得同一个词一直能点、点了还是空）
  if (serverOrderNo.value.trim() !== '') return false
  return keywordHitsInLoaded.value === 0
})

/** 待判定的「全计划订单定位」（定位回来后判无果，给一句大白话） */
const pendingWholePlanOrder = ref('')

/**
 * 在整个计划里按**订单号**找（把关键词当订单号交服务端）。
 *
 * ⚠️ **不自动触发**，只作补充入口（回车 / 点提示条上的链接）：
 *   自动触发会把甘特数据整批换成该订单的任务（用户丢当前视图），
 *   且甘特端点带 `orderNo` 时较慢 ⇒ 交给用户显式点一次。
 */
function locateOrderInWholePlan(): void {
  const kw = keyword.value.trim()
  if (!kw) return
  if (serverOrderNo.value.trim() === kw) return
  serverOrderNo.value = kw
  pendingWholePlanOrder.value = kw
}

/**
 * 关键词变了 ⇒ **撤掉**由旧关键词发起的服务端订单定位。
 *
 * ⚠️ 否则页面一直显示旧订单的任务、搜索框里却是新词 ⇒ 看到的和搜的不是一回事。
 */
watch(keyword, () => {
  const applied = serverOrderNo.value.trim()
  if (applied === '') return
  if (applied === keyword.value.trim()) return
  serverOrderNo.value = ''
})

/** 定位回来了：整个计划里一条都没有 ⇒ 说清白话，并把去处指给用户 */
watch(ganttData, (d) => {
  const kw = pendingWholePlanOrder.value
  if (!kw) return
  if (serverOrderNo.value.trim() !== kw) return
  pendingWholePlanOrder.value = ''
  if ((d?.tasks.length ?? 0) === 0) {
    ElMessage.warning(
      `整个计划里没有匹配「${kw}」的订单号。物料 / 任务号的全量搜索在「任务清单」页签的搜索框里（那边是服务端全量检索）。`
    )
  }
})

/* ===== 快捷过滤（2026-11-03：主流排产系统的「只看延期 / 只看某工序」开关）=====
 *  - 「只看延期」用后端已给的 `isDelayed`（前端**不自己算**延期，延期判定归后端口径）；
 *  - 「只看工序」用后端已给的 `operationCode`；
 *  - 两项与既有筛选（排程域 / 资源多选 / 受影响 / 关键词）**同时生效（AND）**。
 *  - 工序选项取**已加载任务的去重工序**，不受过滤影响 ⇒ 打开筛选后选项不会自己消失。
 */
const onlyDelayed = ref(false)
const operationFilter = ref<string[]>([])

/** 可选工序清单（工序号 + 当前任务条数；工序号是后端原样给的编码，不自造中文名） */
const availableOperations = computed<Array<{ value: string; label: string }>>(() => {
  const counts = new Map<string, number>()
  for (const t of ganttData.value?.tasks ?? []) {
    const code = t.operationCode?.trim()
    if (!code) continue
    counts.set(code, (counts.get(code) ?? 0) + 1)
  }
  return Array.from(counts.entries())
    .sort(([a], [b]) => a.localeCompare(b))
    .map(([code, count]) => ({ value: code, label: `${code}（${count} 条）` }))
})

/* ===== 生产部门筛选（v0.2 稿 §4 P04「按Domain、部门、资源、日期及订单定位」的「部门」）=====
 *
 * ⚠️ **口径与「只看工序」完全一致**：选项与过滤都发生在**本次已加载的任务**上。
 *   工具栏右侧常驻「已加载 N 条 / 共 M 条」⇒ **不把「没筛到」说成「没有」**。
 * - 部门口径与泳道**同源**（`deptRefOf`：任务自带部门名 → 资源行部门名 → 未配置），
 *   避免筛出来的行在自己的泳道里找不到父行。
 *
 * ✅ 2026-11-29（P04 H2）：**服务端定位**已落地（5号位 2026-11-23 键名逐字清单 §一.9 键 #4）——
 *   甘特端点补 `departmentIds`（逗号串）⇒ 所选部门**能提交服务端**（覆盖整个计划窗口，
 *   不再只限于已加载的那批）⇒ `totalTasks`（共 M 条）随之变成**过滤后**的数。
 *   本控件仍**保留页面内过滤**：
 *     - 所选部门**全部带 Id** ⇒ 两层同口径（页面内那层此时是幂等的）；
 *     - 选了「未配置部门」分组（无 Id，服务端表达不了）⇒ **不提交服务端**，只做页面内筛选
 *       （提交了反而会把这些行筛掉、页面丢行）。
 */
const departmentFilter = ref<string[]>([])

/**
 * 所选部门 → **部门 Id 列表**（提交服务端 `departmentIds` 用）。
 *
 * 键格式（`deptRefOf` 定死）：`d<id>`=有部门 Id；`n<name>`=**没有部门 Id**的「未配置」分组。
 * ⇒ 只要有一个选中项是 `n<name>`，就**不能**提交服务端（服务端只认 Id）⇒ 返回 undefined。
 */
const serverDepartmentIds = computed<number[] | undefined>(() => {
  if (departmentFilter.value.length === 0) return undefined
  const ids: number[] = []
  for (const key of departmentFilter.value) {
    if (!key.startsWith('d')) return undefined
    const id = Number(key.slice(1))
    if (!Number.isInteger(id)) return undefined
    ids.push(id)
  }
  return ids
})

/** 部门键 → 名称缓存（服务端筛选生效后本页只加载了该部门的任务，选项若只取当前数据会塌成一个） */
const deptLabelCache = new Map<string, string>()

/** 可选生产部门清单（部门 + 当前任务条数；取自**已加载任务**，不铺全量部门空行） */
const availableDepartments = computed<Array<{ value: string; label: string }>>(() => {
  const map = ganttResourceMap.value
  const counts = new Map<string, number>()
  for (const t of ganttData.value?.tasks ?? []) {
    const dept = deptRefOf(t, map.get(t.resourceId ?? -1))
    deptLabelCache.set(dept.key, dept.label)
    counts.set(dept.key, (counts.get(dept.key) ?? 0) + 1)
  }
  // 服务端部门筛选生效时：当前数据里只剩被选中的部门 ⇒ 选项用**见过的部门**并集，
  // 否则用户清空筛选前再也选不到别的部门；条数是**过滤后**的数，此时不显示条数（免得误读）。
  const serverFilterOn = serverDepartmentIds.value !== undefined
  const keys = serverFilterOn ? [...deptLabelCache.keys()] : [...counts.keys()]
  return keys
    .sort((a, b) => a.localeCompare(b))
    .map((key) => {
      const label = deptLabelCache.get(key) ?? key
      const c = counts.get(key)
      return {
        value: key,
        label: serverFilterOn || c === undefined ? label : `${label}（${c} 条）`
      }
    })
})

/** 本次已加载的任务条数（游标分页后前端手里的那一批） */
const loadedTaskCount = computed(() => ganttData.value?.tasks.length ?? 0)

/**
 * 前端侧筛选是否生效（只看延期 / 工序 / 生产部门 / 关键词）。
 *
 * ⚠️ 这四项都发生在**已加载**的那一批任务上 ⇒ 生效时工具栏必须常驻
 *   「命中 N 条 / 已加载 M 条」：**M > N 说明还有没加载进来的**，
 *   **不把「没筛到」说成「没有」**（§0.2 三态：NULL/未知不得转 0）。
 */
const hasLocalFilter = computed(
  () =>
    onlyDelayed.value ||
    operationFilter.value.length > 0 ||
    departmentFilter.value.length > 0 ||
    keywordKey() !== ''
)

/** 过滤后的任务（P5：受影响筛选 + 关键词搜索；AND 关系）
 *  域不再参与筛选：版本即域，域信息在版本下拉里。 */
const filteredTasks = computed(() => {
  let tasks = ganttData.value?.tasks ?? []
  if (onlyDelayed.value) {
    tasks = tasks.filter((t) => t.isDelayed)
  }
  if (operationFilter.value.length > 0) {
    tasks = tasks.filter((t) => operationFilter.value.includes(t.operationCode))
  }
  if (departmentFilter.value.length > 0) {
    const map = ganttResourceMap.value
    tasks = tasks.filter((t) =>
      departmentFilter.value.includes(deptRefOf(t, map.get(t.resourceId ?? -1)).key)
    )
  }
  tasks = applyImpactFilter(tasks)
  if (keywordKey()) {
    const map = ganttResourceMap.value
    tasks = tasks.filter((t) => matchKeyword(t, map))
  }
  return tasks
})

/**
 * 任务清单行 = **服务端读面的一页**（矩阵 A4 / r14237）。
 *
 * ⚠️ 与甘特体是**两套读法、两个口径**，不合并：
 *   - 甘特体 `/gantt`：整窗**图**（游标分页，已加载数 ≤ limit）
 *   - 任务清单 `/tasks`：**列表**（offset 分页，`total` = 服务端全量命中）
 *   ⇒ 同一批任务的两种表达；数字不同不是 bug，是两个口径，页面上必须分列。
 * ⚠️ **行键 = `taskId`**（绝不按 `taskNo` 折叠：5号位 11-16 实测 TaskNo 混版，
 *   一个 TaskNo 可对应多条 Operation Task）。
 */
const taskListResult = computed(() => scheduleStore.taskList)
const taskListRows = computed<TaskListItemDto[]>(() => taskListResult.value?.items ?? [])
/**
 * 服务端全量命中数（= 分页器的「共 N 条」）
 *
 * ⚠️ **null = 未取到**（请求失败 / 还没回来），**不是 0**：
 *   §0.2 ②「NULL=未知，不得转 0」——把「取不到」说成「服务端命中 0 条」，
 *   还会和「该时间范围内没有任务」的空态撞车（既说失败、又说确定为零）。
 */
const taskListTotal = computed<number | null>(() => taskListResult.value?.total ?? null)
/** 命中数的显示文本（未取到 ⇒ 「未提供」） */
const taskListTotalText = computed(() =>
  taskListTotal.value === null ? '未提供' : String(taskListTotal.value)
)
/** 本页已加载行数（与「全量命中」分开显示，不许混说） */
const taskListLoadedCount = computed(() => taskListRows.value.length)
/**
 * 当前局部已筛数（2026-11-20 补；依据 v0.2 §4 P05「查询必须区分**服务端总命中数、已加载数、
 * 当前局部已筛数**，不能用『加载了200条』冒充『全部200条』」）
 *
 * 三个数各自的含义：
 *  - 服务端总命中数 = `taskListTotal`（服务端 COUNT，与列表同一 WHERE）
 *  - 已加载数       = `taskListLoadedCount`（服务端这一页取回的条数）
 *  - 当前局部已筛数 = 已加载行里**仍符合当前筛选条件**的条数（本地按同一套判据再核一遍）
 *
 * ⚠️ 本面板筛选全部走服务端 ⇒ 平时两数相等；**刚改筛选、服务端还没返回**时会短暂不等
 *   （此时表里还是旧筛选的行）⇒ 表格只渲染复核后的行，页面不会出现与当前筛选矛盾的行。
 */
const taskListLocalRows = computed<TaskListItemDto[]>(() => {
  const stages = taskPaneStages.value
  const depts = taskPaneDepartments.value
  const resIds = taskPaneResourceIds.value
  const kw = taskPaneKeywordDebounced.value.trim().toLowerCase()
  const status = taskPaneStatus.value
  const wo = taskPaneHasWorkOrder.value
  return taskListRows.value.filter((r) => {
    if (stages.length && (!r.stageCode || !stages.includes(r.stageCode))) return false
    if (depts.length) {
      if (r.productionDepartmentId == null || !depts.includes(r.productionDepartmentId))
        return false
    }
    // 资源筛选（设备/人工槽）：后端按 resourceIds 过滤；本地复核用同一判据
    // （人工槽任务没有 resourceId ⇒ 被资源筛选排除，与后端口径一致）
    if (resIds.length) {
      if (r.resourceId == null || !resIds.includes(r.resourceId)) return false
    }
    if (status && r.status !== status) return false
    if (wo === 'with' && !r.mesWorkOrderNo) return false
    if (wo === 'without' && r.mesWorkOrderNo) return false
    // ⚠️ 2026-12-03（后端第四路）：关键词**不再按本地字段逐行复核**，改按**请求键**复核。
    //   起因：服务端 `keyword` 已扩到**四路**（第四路＝**所属订单号** `t.OrderId → [Order].OrderNo`），
    //   而「所属订单号」键**尚未投影**到清单行（5号位 2026-12-02 回执 §七）⇒ 客户端**看不出**
    //   这批行是走哪一路命中的 ⇒ 按本地字段复核会把「按订单号搜出来」的行**清空**（＝假故障）。
    //   ⇒ 问 store：「这批行是不是**当前关键词**取回来的？」不是 ⇒ 一行都不渲染
    //   （与其它筛选同一口径：旧筛选的行不留在当前筛选下）。
    if (kw !== taskListLoadedKeyword.value.trim().toLowerCase()) return false
    return true
  })
})
/** 当前局部已筛数（= 表格实际渲染的行数） */
const taskListLocalCount = computed(() => taskListLocalRows.value.length)

/**
 * P05 第一屏身份三项（v0.2 P05「第一屏：真实Domain/PV/Cutoff」）。
 *  - 域   = 当前版本所属域中文名（缺键显「未提供」）
 *  - 版本 = 版本号（业务标识，不显内部自增 Id）
 *  - Cutoff = 夜间计算数据截止（与 P11 同口径：后端原值直显，不做时区换算）
 */
const taskPaneDomainText = computed(() => {
  const dom = scheduleStore.currentVersion?.domainKey
  return dom ? domainLabel(dom) : '未提供'
})
const taskPaneVersionCodeText = computed(
  () => scheduleStore.currentVersion?.versionCode ?? '未提供'
)
const currentVersionCutoffTime = computed<string | null>(
  () => scheduleStore.currentVersion?.dataCutoffTime ?? null
)

/** 阶段选项：取「已加载甘特体 ∪ 当前页行」的去重阶段码（读面本身不给阶段字典） */
const taskPaneStageOptions = computed<string[]>(() => {
  const set = new Set<string>()
  for (const t of ganttData.value?.tasks ?? []) if (t.stageCode) set.add(t.stageCode)
  for (const t of taskListRows.value) if (t.stageCode) set.add(t.stageCode)
  return [...set].sort()
})

/**
 * 工序选项：取已加载行的去重工序（工序码 + 工序名；工序名可空 ⇒ 只显编码，不猜译名）。
 *
 * ⚠️ 选项只反映**当前已加载**到哪些工序 —— 未加载到的工序选不到，属读面限制，不臆造。
 */
const taskPaneOperationOptions = computed<Array<{ value: string; label: string }>>(() => {
  const map = new Map<string, string>()
  for (const t of taskListRows.value) {
    const code = t.operationCode?.trim()
    if (!code) continue
    const name = t.operationName?.trim()
    if (!map.has(code)) map.set(code, name ? `${name}（${code}）` : code)
  }
  return [...map.entries()]
    .map(([value, label]) => ({ value, label }))
    .sort((a, b) => a.label.localeCompare(b.label, 'zh-CN'))
})

/**
 * 生产部门选项：取已加载行的去重部门（读面不给部门字典；与阶段选项同一取法）。
 *
 * ⚠️ 选项只反映**当前已加载**到哪些部门 —— 未加载到的部门选不到，属读面限制，不臆造。
 */
const taskPaneDepartmentOptions = computed<Array<{ value: number; label: string }>>(() => {
  const map = new Map<number, string>()
  for (const t of taskListRows.value) {
    if (t.productionDepartmentId == null) continue
    if (!map.has(t.productionDepartmentId)) {
      map.set(t.productionDepartmentId, t.productionDepartmentName ?? '未提供部门名')
    }
  }
  return [...map.entries()]
    .map(([value, label]) => ({ value, label }))
    .sort((a, b) => a.label.localeCompare(b.label, 'zh-CN'))
})

/** APS 计划状态选项（后端原值；中文走 `TASK_STATUS_LABELS`，未知码原样透出、不归「计划中」） */
const taskPaneStatusOptions = computed<Array<{ value: string; label: string }>>(() => {
  const set = new Set<string>()
  for (const t of taskListRows.value) if (t.status) set.add(t.status)
  return [...set]
    .map((value) => ({ value, label: TASK_STATUS_LABELS[value as TaskStatus] ?? value }))
    .sort((a, b) => a.label.localeCompare(b.label, 'zh-CN'))
})

/**
 * 本面板的服务端请求参数（不含页码：页码在 `taskListRequest` 里合成一处）。
 *
 * ⚠️ `from` / `to` 取**本面板自己的窗口**（`taskPaneWindow`，默认跟随甘特图窗口）。
 *   面板一旦切到「今天 / 本周 / 未来 / 自选」，就与甘特图**不同窗**了 ——
 *   这是稿 P05 第一屏要的（清单自带时间窗），面板头会写明当前窗口，两个口径不混说。
 */
const taskPaneFilters = computed(() => ({
  from: taskPaneWindow.value.from,
  to: taskPaneWindow.value.to,
  resourceIds: taskPaneResourceIds.value,
  stageCodes: taskPaneStages.value,
  operationCodes: taskPaneOperations.value,
  departmentIds: taskPaneDepartments.value,
  keyword: taskPaneKeywordDebounced.value.trim() || undefined,
  status: taskPaneStatus.value || undefined,
  hasWorkOrder:
    taskPaneHasWorkOrder.value === 'all'
      ? undefined
      : taskPaneHasWorkOrder.value === 'with'
        ? true
        : false,
  sortBy: taskPaneSortBy.value,
  sortDir: taskPaneSortDir.value
}))

/** 完整请求参数（筛选 + 页码）；唯一的 watch 源 ⇒ 任何变化只发一次请求 */
const taskListRequest = computed(() => ({
  ...taskPaneFilters.value,
  pageIndex: taskListPage.value,
  pageSize: TASK_LIST_PAGE_SIZE
}))

/** 取一次任务清单（store 内同键单飞 / 换参中止旧请求） */
function loadTaskList(): void {
  if (currentVersionId.value === null) return
  void scheduleStore.loadTaskList(taskListRequest.value)
}

/** 筛选变化 ⇒ 回第一页（改筛选还停在第 7 页 ⇒ 看到的是空的第 7 页） */
watch(taskPaneFilters, () => {
  taskListPage.value = 1
})
/** 请求参数变化 ⇒ 取数（筛选 / 页码 / 窗口 / 资源，任一变化都只在这里发一次） */
watch(taskListRequest, () => loadTaskList())

/**
 * 关键词防抖（400ms）：每敲一个字就发一次请求 ⇒ 后端白跑、页面闪。
 * ⚠️ 关键词**只作用于本面板**（服务端**四路**：物料编码 / 物料名称 / 任务号 / **所属订单号**；
 *   dev 2026-11-17 实测：工序码 / 资源名 / MES 工单号都命中不了）；
 *   ⚠️ 2026-12-03 更新：第四路＝**所属订单号**（后端 r14657～r14658 已落码，**只匹配所属订单**、
 *   不匹配顶层订单号）；甘特工具栏那个搜索是九路本地搜索（含订单号 / 工单号 / 资源）
 *   ——两者口径不同，页面分开标注。
 */
let taskPaneKeywordTimer: ReturnType<typeof setTimeout> | null = null
watch(taskPaneKeyword, () => {
  if (taskPaneKeywordTimer) clearTimeout(taskPaneKeywordTimer)
  taskPaneKeywordTimer = setTimeout(() => {
    taskPaneKeywordTimer = null
    taskPaneKeywordDebounced.value = taskPaneKeyword.value
  }, 400)
})

/**
 * 任务清单「执行资源」列文案。
 *
 * ✅ 2026-11-18：**读面自带 `resourceCode`**（5号位 复函 N2 补）⇒ 编码直接取本行，
 *   不必再从甘特资源表借；行内缺键（资源主数据缺行）时回退旧路径，都拿不到就只显名称（不编编码）。
 * ⚠️ 人工槽行（`manualSlotId` 有值）资源侧为空 ⇒ 显示「人工 · 槽编码」，
 *   **不写「未分配」**（人工槽任务是有安排的，只是没有设备）。
 */
function taskResourceText(row: TaskListItemDto): string {
  if (row.resourceName) {
    const r = row.resourceId == null ? undefined : ganttResourceMap.value.get(row.resourceId)
    const code = row.resourceCode ?? (r ? resourceCodeNameParts(r)[0] : '')
    return code ? `${code} ${row.resourceName}` : row.resourceName
  }
  if (row.manualSlotCode) return `人工 · ${row.manualSlotCode}`
  return '未提供'
}

/**
 * 「阶段」列文案（2026-11-20；5号位 11-20 复函 **B1** / r14321 已落码）。
 *
 * ✅ **优先后端 `stageName`**（源 = APS 内 `ext_MES_StageDict`，与冻结字典同源）；
 *   回落前端冻结字典 `stageLabelOf`（未命中码原样透出，**不自造译名**）；
 *   两者皆无 ⇒ 「未提供」。
 * ⚠️ 后端字典缺码 ⇒ null（整键省略）= **未提供**，**不是**「无此工艺」。
 */
function stageNameText(row: { stageCode?: string; stageName?: string | null }): string {
  const backend = row.stageName?.trim()
  if (backend) return backend
  if (row.stageCode) return stageLabelOf(row.stageCode)
  return '未提供'
}

/**
 * 「计划版本」列文案（v0.2 P05 高级列允许展示 PlanVersion）。
 *
 * ⚠️ 列表不显示内部自增 Id ⇒ 显示**版本号**（`versionCode`，业务标识）。
 *   ⚠️ 清单是按**当前选中版本**取的一页（`loadTaskList` 用 `currentVersionId`），
 *     所以先拿当前版本号对；`versions` 列表只取 30 条，个别行可能落在列表外。
 */
function taskPaneVersionText(row: TaskListItemDto): string {
  const current = scheduleStore.currentVersion
  if (current && current.id === row.planVersionId) return current.versionCode
  const matched = scheduleStore.versions.find((v) => v.id === row.planVersionId)
  return matched?.versionCode ?? '未提供'
}

/**
 * 「APS计划状态」列文案（v0.2 P05「时间、数量、状态 NULL 是未知，不能转换为 0 / 待开工 / 正常」）。
 *
 * ⚠️ **不用 `sanitizeStatus`**：它把 null / 未知码强行归成 `PLANNED`（甘特条着色用），
 *   放到清单里会把「没状态」显示成「计划中」= 替后端断言「正常」。
 *   - 缺键 / 空串 → 「未提供」
 *   - 已知码       → 中文表
 *   - 未知码       → 原样透出（不猜中文）
 */
function taskStatusText(row: TaskListItemDto): string {
  const raw = row.status?.trim()
  if (!raw) return '未提供'
  return TASK_STATUS_LABELS[raw as TaskStatus] ?? raw
}

/**
 * 「顶层订单号」列文案（2026-12-02 第三轮；**R3 已落码** `rootOrderNo` / `rootOrderCount`）。
 *
 * ⚠️ **三种态不可混**：
 *  - `rootOrderNo` 有值 ⇒ 单根订单（显订单号）
 *  - `rootOrderCount` > 1 且 `rootOrderNo` 为 null ⇒ **多根共担**（后端不择一 ⇒ 前端也不择一）
 *  - `rootOrderCount` = 0 ⇒ **这条没有根订单**（≠「未提供」，≠「多根」）
 */
function rootOrderText(row: TaskListItemDto): string {
  const no = row.rootOrderNo?.trim()
  if (no) return no
  const count = row.rootOrderCount ?? 0
  if (count > 1) return `${count} 个根订单共担`
  if (count === 0) return '无根订单'
  return '未提供'
}

/**
 * 「所属订单号」列文案（2026-12-03；依据 5号位-2026-12-02《P05 任务清单 keyword 补订单号
 * 第四路回执…》§七）。
 *
 * ⚠️ 与 `rootOrderText`（**顶层订单号**）是**两个不同的数**：
 *   「所属订单号」＝**这张任务挂在哪张订单上**（`Order.OrderNo` ← `Task.OrderId`）；
 *   「顶层订单号」＝**它替哪个根订单供的货**（根订单）⇒ 两列分显、不混显。
 * ⚠️ **后端 `orderNo` 键尚未落码**（回执 §七：可页内富化顺带补键，≤200 行/页，
 *   **等我方一句再落**）⇒ 缺键显「未提供」，**不造单号**、不拿内部 Id（`orderId`）顶替。
 */
function ownOrderText(row: TaskListItemDto): string {
  return row.orderNo?.trim() || '未提供'
}

/* ===== 泳道（Y 轴；按 groupBy 维度动态生成） ===== */
interface Lane {
  id: string
  label: string
  color: string
  textColor: string
  /** 资源名称（机型）。不上行标签，放悬停里看 */
  resourceName?: string
  /**
   * 泳道行的资源类别（后端 `resources[].resourceKind`）。
   *
   * ✅ P04 H3（2026-11-29）：设备行＝`EQUIPMENT`、人工能力槽行＝`MANUAL_SLOT`
   *   ⇒ 悬停里人工槽行不能写「设备名称 / 设备归属部门」（槽不是设备），
   *   设备行的文案一字不动（PL1 §一.4 已冻结「设备归属部门」）。
   */
  kind?: 'EQUIPMENT' | 'MANUAL_SLOT'
  /**
   * **设备归属部门**（`Resource.ProductionDepartmentId`，主数据）。
   *
   * 2026-11-25 补（PL1 §一.4：P04 甘特资源行一并裁同源错位）——泳道第三段就是它，
   * 为免与「任务执行部门」混淆，泳道悬停里显式标注「设备归属部门」。
   *
   * ⚠️ 2026-12-03：**泳道第三段已改显「本行任务的执行部门」**（见 `execDeptText`）
   *   ⇒ 本值**只用于悬停**（「设备归属部门：…」），不再进行标签。
   */
  ownDeptName?: string
  /**
   * **本行任务的执行部门**（`Task.ProductionDepartmentId`，按行聚合；多值时取任务数最多者 + 「等 N 个部门」）。
   *
   * 2026-12-03 新增：泳道第三段由「设备归属部门」改显本值 —— 看甘特要答的是「这台设备现在替谁干活」。
   * ⚠️ 与 `ownDeptName`（设备归属部门）是**两个不同事实** ⇒ 行标签用本值、悬停里两条分列标注。
   */
  execDeptText?: string
  /**
   * 上级泳道行 id（多级泳道用；一级泳道 = undefined ⇒ parent 取 0）。
   *
   * 2026-11-20 新增（v0.2 P04「同一甘特支持三种组织方式」）：
   *  - 组织方式③「生产部门 → 资源 → Task」＝ 部门父行 + 资源子行；
   *  - 组织方式①「根订单 → 阶段 → 生产部门 → Task」＝ 订单 / 阶段 / 部门 三级。
   * ⚠️ dhtmlx 要求**父行必须排在子行前面**（`lanes` 里按前序产出），
   *   且任务条的 `parent` 必须等于**叶子行**的 id ⇒ 两处 id 必须同源。
   */
  parent?: string
}

/**
 * 无设备资源任务（资源/桶两端形态不同、必须对齐；dev 2026-10-30 实测）：
 *  - 明细体 `/gantt`：`resourceId` **整键省略**（`WhenWritingNull`）⇒ JS 侧是 undefined；
 *  - 桶体 `/buckets`：无设备任务聚成一行 `resourceId = -1`。
 *
 * 2026-11-06 实测（TZP 版本 1 天窗口）：无设备任务 7,199 条**全部**带 `manualSlotId`，
 * 一条「既无设备也无人工槽」的都没有 ⇒ 这些是**人工槽任务**，不是「没排/没分配」。
 * 因此按资源维度时不再合成一条「未分配资源」，而是按生产部门拆成 `人工 | 工厂 | 部门`。
 */
const UNASSIGNED_RESOURCE_ID = -1
const UNASSIGNED_LANE_ID = 'lane-unassigned'
function isUnassignedTask(t: GanttTaskDto): boolean {
  return t.resourceId == null || t.resourceId === UNASSIGNED_RESOURCE_ID
}
/** 人工槽任务（无设备资源 + 有 manualSlotId；两键互斥） */
function isLaborTask(t: GanttTaskDto): boolean {
  return t.resourceId == null && t.manualSlotId != null
}
/** 人工泳道 id：按**生产部门**成行（同一部门的人工槽合并；id 不嵌标签，标签可变）
 *  ⚠️ 这是 P04 H3 之后的**兜底**行：人工能力槽已成资源行（身份＝负槽 Id）⇒ 正常路径走
 *    `laborTaskLaneId`（按槽成行），这里只在取不到槽行时用。 */
function laborLaneId(t: GanttTaskDto): string {
  return `lane-manual-${t.productionDepartmentId ?? 0}`
}

/**
 * 人工槽任务的泳道 id（组织方式②「按资源」）。
 *
 * ✅ P04 H3（2026-11-29）：人工能力槽**已成资源行**（后端 `resources[]` 增 `resourceKind`，
 *   槽行行身份＝**负槽 Id**，与设备正 Id 空间天然分隔）⇒ 人工槽**按槽成行**，
 *   不再把整个部门的人工合成一行。
 *   取不到槽行（槽不在本版本/本窗口的资源行里）⇒ 退回「按部门合并的人工行」（laborLaneId）。
 */
function laborTaskLaneId(t: GanttTaskDto, resourceMap: Map<number, GanttResourceDto>): string {
  const slotId = t.manualSlotId
  if (slotId != null && resourceMap.has(-slotId)) return `lane-${-slotId}`
  return laborLaneId(t)
}
/** 三段式泳道标签：名称 | 工厂 | 部门（设备行与人工行同一格式） */
function laneLabel(name: string, factory?: string | null, department?: string | null): string {
  return `${name} | ${factory || '—'} | ${department || '—'}`
}

/**
 * 部门 → 工厂名称（人工泳道与「工厂」维度都要用）。
 *
 * 任务明细体只带 `productionDepartmentId` + `departmentName`，**没有工厂**；
 * 工厂名从既有只读接口取：
 *  - `GET /governance/lookups/departments?limit=500`（部门 → factoryId；缺省 200 只回 200/287）
 *  - `GET /governance/factories`（factoryId → 名称）
 * 两条任一失败 ⇒ 退回「窗口资源表里同部门设备的工厂名」，再取不到就显示「—」（不伪造）。
 */
const deptFactoryName = ref(new Map<number, string>())
async function loadDeptFactoryDict(): Promise<void> {
  const factories = await domainApi
    .listFactories()
    .catch(() => [] as Array<{ id: number; name: string }>)
  const factoryById = new Map<number, string>(
    factories.map((f: { id: number; name: string }) => [f.id, f.name] as [number, string])
  )
  const map = new Map<number, string>()
  // ⚠️ 2026-11-24：部门 lookup 端点挂 **aps.setup.view**（SetupRuleController）——
  //   只持排产权限的账号（车间计划员）会 403 ⇒ 无该码就**不发这个请求**，
  //   部门→工厂改由资源行自映射兜底（见 resourceDeptFactoryName）。
  if (!apsAuth.has('aps.setup.view')) {
    deptFactoryName.value = map
    return
  }
  try {
    const depts = await departmentLookupApi.listDepartments(500)
    for (const d of depts) {
      const name = d.factoryId != null ? factoryById.get(d.factoryId) : undefined
      if (name) map.set(d.masterId, name)
    }
  } catch (err) {
    console.warn('[Gantt] 部门→工厂 lookup 取不到，改走资源行自映射', err)
  }
  deptFactoryName.value = map
}

/** 资源表兜底：同部门设备的工厂名（部门接口无权限 / 缺行时用） */
const resourceDeptFactoryName = computed(() => {
  const map = new Map<number, string>()
  for (const r of ganttData.value?.resources ?? []) {
    if (r.productionDepartmentId != null && r.factoryName) {
      map.set(r.productionDepartmentId, r.factoryName)
    }
  }
  return map
})

/** 工厂名：有设备取设备行（后端已给），人工/无资源任务按部门反查 */
function factoryNameOfTask(t: GanttTaskDto, resource: GanttResourceDto | undefined): string {
  if (resource?.factoryName) return resource.factoryName
  const deptId = t.productionDepartmentId
  if (deptId == null) return ''
  return deptFactoryName.value.get(deptId) ?? resourceDeptFactoryName.value.get(deptId) ?? ''
}

/**
 * 维度泳道（阶段 / 工厂 / 生产部门）取值。
 *
 * 有设备资源 ⇒ 用资源上的字段（后端权威）；无设备的人工任务 ⇒ 用任务自带字段
 * （`stageCode` / `departmentName`，工厂按部门反查）——不能把人工任务再丢进「未分配资源」。
 * 字段确实没配才显示「未配置」（禁英文 UNKNOWN）。
 */
const DIM_UNCONFIGURED_LABEL = '未配置'
function stageDimOf(t: GanttTaskDto, resource: GanttResourceDto | undefined): string {
  if (resource) return resource.stage || DIM_UNCONFIGURED_LABEL
  return t.stageCode?.trim() || DIM_UNCONFIGURED_LABEL
}
function factoryDimOf(t: GanttTaskDto, resource: GanttResourceDto | undefined): string {
  if (resource) return resource.factoryName || DIM_UNCONFIGURED_LABEL
  return factoryNameOfTask(t, undefined) || DIM_UNCONFIGURED_LABEL
}

/**
 * 订单 / 物料两个维度的**泳道键取值**（2026-11-03 新增）。
 *
 * ⚠️ 必须**同源**：lanes 造泳道行 id 与 getTaskGroupKey 造任务条的 parent，
 *   两边算出来的值不一致 ⇒ 任务条找不到自己的泳道行 ⇒ 整批条子不显示（静默丢数据）。
 * ⚠️ 空值兜底不能留空串：空串会造出 id 形如 `lane-order-` 的行，与真实订单号混在一起。
 */
const ORDER_UNLABELED = '未标注订单'
const MATERIAL_UNLABELED = '未标注物料'
function orderGroupValue(t: GanttTaskDto): string {
  return t.orderNo?.trim() || ORDER_UNLABELED
}
function materialGroupValue(t: GanttTaskDto): string {
  return t.materialCode?.trim() || MATERIAL_UNLABELED
}

/* ===== 多级泳道的取值助手（组织方式①③ 共用；2026-11-20 补）=====
 *
 * ⚠️ **同源纪律**：`lanes` 造泳道行 id 与 `getTaskGroupKey` 造任务条 parent，
 *   两边算出来的值不一致 ⇒ 任务条找不到自己的泳道行 ⇒ 整批条子不显示（静默丢数据）。
 *   ⇒ 本段助手**只写一遍**，两个地方都调它，不各写各的。
 */

/**
 * 部门取值：{key, label}
 *
 * key 优先用**部门 Id**（稳定，改名不漂）；没有 Id 才退回部门名。
 * label：任务自带的部门名 → 资源上的部门名 → 「未配置」。
 */
function deptRefOf(
  t: GanttTaskDto,
  r: GanttResourceDto | undefined
): { key: string; label: string } {
  const id = t.productionDepartmentId ?? r?.productionDepartmentId
  if (id != null) {
    const label = t.departmentName?.trim() || r?.productionDepartmentName?.trim() || `部门 ${id}`
    return { key: `d${id}`, label }
  }
  const name =
    t.departmentName?.trim() || r?.productionDepartmentName?.trim() || DIM_UNCONFIGURED_LABEL
  return { key: `n${name}`, label: name }
}

/**
 * 资源取值：{key, label}（组织方式③ 的第二级）
 *
 * - 设备 → `res<resourceId>`，标签「编码 名称」（与「按资源」维度同一写法）；
 * - 人工槽 → `ms<负槽Id>`（**按槽成行**，标签＝槽编码）：
 *   ✅ P04 H3（2026-11-29）人工能力槽已成资源行（后端 `resources[]` 增 `resourceKind`，
 *   槽行行身份＝**负槽 Id**）⇒ 槽编码/工序名从资源行取，不再把整个部门的人工合并成一行；
 *   取不到槽行 ⇒ 退回 `ms`（同部门合并的「人工槽」兜底行）；
 * - 既无设备又无人工槽 → `unassigned`（实测 0 条，真出现也不静默丢）。
 */
function resourceRefOf(
  t: GanttTaskDto,
  r: GanttResourceDto | undefined
): { key: string; label: string; resourceName?: string; kind?: 'MANUAL_SLOT' } {
  if (!isUnassignedTask(t)) {
    const code = r ? (resourceCodeNameParts(r)[0] ?? '') : ''
    const name = r?.resourceName?.trim() ?? ''
    const label = code
      ? name && name !== code
        ? `${code} ${name}`
        : code
      : name || `资源 #${t.resourceId}`
    return { key: `res${t.resourceId}`, label, resourceName: name && name !== code ? name : '' }
  }
  if (isLaborTask(t)) {
    // ✅ P04 H3：人工能力槽成资源行 ⇒ 资源子行按**槽**成行（身份＝负槽 Id）
    const slotId = t.manualSlotId
    if (slotId != null) {
      const slot = ganttResourceMap.value.get(-slotId)
      if (slot) {
        const code = (slot.resourceCode ?? '').trim() || `人工槽 #${slotId}`
        const name = (slot.resourceName ?? '').trim()
        return {
          key: `ms${-slotId}`,
          label: code,
          resourceName: name && name !== code ? name : '',
          kind: 'MANUAL_SLOT'
        }
      }
    }
    return { key: 'ms', label: '人工槽', kind: 'MANUAL_SLOT' }
  }
  return { key: 'unassigned', label: '未分配资源' }
}

/** 组织方式③ 的泳道行 id（资源子行；`deptKey::subKey` 用 `::` 分隔，避免与编码里的短横线撞车） */
function deptResourceLaneId(deptKey: string, subKey: string): string {
  return `lane-dept-r-${deptKey}::${subKey}`
}

/**
 * 组织方式① 的三级链：{orderKey, stageKey, deptKey, deptLabel, laneId}
 *
 * laneId = 叶子行（部门行）的 id；订单行 / 阶段行是它的祖先。
 */
function orderChainParts(
  t: GanttTaskDto,
  r: GanttResourceDto | undefined
): {
  orderKey: string
  stageKey: string
  stageLabel: string
  deptKey: string
  deptLabel: string
  laneId: string
} {
  const orderKey = orderGroupValue(t)
  const stageKey = t.stageCode?.trim() || '未标注阶段'
  const dept = deptRefOf(t, r)
  const deptKey = dept.key
  return {
    orderKey,
    stageKey,
    stageLabel: stageKey === '未标注阶段' ? stageKey : stageLabelOf(stageKey),
    deptKey,
    deptLabel: dept.label,
    // ⚠️ 叶子行 id 与泳道分支里的**行 id 必须是同一个字面量**（两边都用 `deptKey`）——
    //   任务条的 parent 靠它落到叶子行；两边字面量一旦分叉 ⇒ 整批条子静默消失。
    laneId: `lane-oc-d-${orderKey}::${stageKey}::${deptKey}`
  }
}

const lanes = computed<Lane[]>(() => {
  const data = ganttData.value
  if (!data) return []

  // 按资源：每个设备一行；人工任务按生产部门另行成行（统一格式：名称 | 工厂 | 部门）
  if (groupBy.value === 'resource') {
    // 只列「已加载**且命中当前筛选**的任务里出现过」的设备。
    // 若把后端返回的**全量资源清单**都铺成泳道，就会出现一大片没有任何任务条的空行，
    // 看起来像「设备没排任务」。任务翻页到了，对应泳道自然出现（行序见函数末尾的首现序排序）。
    // ⚠️ 2026-12-03：数据源由 `data.tasks` 改为 `filteredTasks` —— 其余六档都取 filteredTasks，
    //   本档原先取未过滤的已加载全量 ⇒ 开「只看延期 / 工序 / 部门 / 关键词」时，
    //   按资源仍铺满全部设备空行而别的维度只剩命中的行（同页两套筛选表现）。
    //   ⇒ 这里只改**显示行集合与行序**，不动任务流、不动后端取数。
    const loadedResourceIds = new Set<number>()
    for (const t of filteredTasks.value) {
      if (t.resourceId != null && t.resourceId !== UNASSIGNED_RESOURCE_ID) {
        loadedResourceIds.add(t.resourceId)
      } else if (isLaborTask(t) && t.manualSlotId != null) {
        // ✅ P04 H3（2026-11-29）：人工能力槽**已成资源行**（后端 `resources[]` 增 `resourceKind`，
        //   槽行行身份＝**负槽 Id**，与设备正 Id 空间天然分隔）⇒ 人工槽按**槽**成行，
        //   不再把整个部门的人工合成一行（部门合并行只留作「取不到槽行」时的兜底）。
        loadedResourceIds.add(-t.manualSlotId)
      }
    }
    // ⚠️ 2026-12-03：泳道第三段改显**本行任务的执行部门**（原为设备归属部门）。
    //   设备本身没有「执行部门」——执行部门是**任务**的属性，一台设备窗内可能承接多个执行部门的活
    //   （dev 999692 / 12-03~12-09 实测：815 个设备行里 33 行跨部门、最极端一台跨 6 个）
    //   ⇒ 按行聚合，单部门直显、多部门显「A 等 N 个部门」；分组键与任务挂行**同源**（`getTaskGroupKey`）。
    const resourceRowsMap = new Map<number, GanttResourceDto>(
      data.resources.map((r) => [r.resourceId, r])
    )
    const execDeptCount = new Map<string, Map<string, number>>()
    for (const t of filteredTasks.value) {
      const dept = t.departmentName?.trim()
      if (!dept) continue
      const laneKey = getTaskGroupKey(t, resourceRowsMap)
      let counts = execDeptCount.get(laneKey)
      if (!counts) {
        counts = new Map<string, number>()
        execDeptCount.set(laneKey, counts)
      }
      counts.set(dept, (counts.get(dept) ?? 0) + 1)
    }
    /** 本行任务的执行部门文案：单部门直显；多部门取任务数最多者 + 「等 N 个部门」；取不到＝空串 */
    // ⚠️ 这里**不排序**（GT66 判据：按资源分支内只允许一处 `.sort(`＝泳道行序那一处）
    //   ⇒ 取最大用一趟遍历，任务数相同时按首次出现取（Map 保序 ⇒ 结果稳定）。
    const execDeptTextOf = (laneKey: string): string => {
      const counts = execDeptCount.get(laneKey)
      if (!counts || !counts.size) return ''
      let topName = ''
      let topCount = 0
      let deptCount = 0
      for (const [name, n] of counts) {
        deptCount++
        if (n > topCount) {
          topCount = n
          topName = name
        }
      }
      if (deptCount === 1) return topName
      return `${topName} 等 ${deptCount} 个部门`
    }
    const rows: Lane[] = data.resources
      .filter((r) => loadedResourceIds.has(r.resourceId))
      .map((r) => {
        // 设备号是现场对机的唯一抓手；资源名称是机型（同类设备重名很多，如多台 CNC车床），
        // 写在行标签里只占宽度、把工厂/部门挤成半截 ⇒ 名称移到悬停
        const identity = resourceCodeNameParts(r)[0] ?? ''
        const name = (r.resourceName ?? '').trim()
        // 人工槽行**没有工厂**（槽挂部门，非设备域事实 ⇒ 后端 FactoryName 恒 null），
        //   工厂段取「部门→工厂」字典（与人工行同一取法），取不到就显「—」（不伪造）
        const factory =
          r.resourceKind === 'MANUAL_SLOT'
            ? deptFactoryName.value.get(r.productionDepartmentId ?? 0) || null
            : r.factoryName
        const laneKey = `lane-${r.resourceId}`
        const execDeptText = execDeptTextOf(laneKey)
        return {
          id: laneKey,
          // 第三段＝**本行任务的执行部门**（2026-12-03；原为设备归属部门，见文件头变更日志）
          label: laneLabel(identity, factory, execDeptText || null),
          color: '#e2e8f0',
          textColor: '#1e293b',
          resourceName: name && name !== identity ? name : '',
          // P04 H3：设备行 / 人工槽行分别标注（槽不是设备 ⇒ 悬停文案不同）
          kind: r.resourceKind === 'MANUAL_SLOT' ? 'MANUAL_SLOT' : 'EQUIPMENT',
          // 设备归属部门（`Resource.ProductionDepartmentId`）⇒ 只进悬停，行标签不再用它
          ownDeptName: r.productionDepartmentName ?? '',
          execDeptText
        }
      })
    // 人工槽任务（无设备）：**按槽成行**（槽行已在上面的 rows 里）⇒
    //   这里只收「**取不到槽行**」的人工任务，按生产部门合并成兜底行。
    //   实测无设备任务全部挂 manualSlotId（1 天窗口 7,199 条 / 38 个部门）⇒「未分配资源」是错标。
    //   人工行与设备行一起按任务流首现序排（见函数末尾），不再固定置顶。
    const slotRowIds = new Set(data.resources.map((r) => r.resourceId))
    const laborByDept = new Map<number, { dept: string; factory: string }>()
    let hasTrueUnassigned = false
    for (const t of filteredTasks.value) {
      if (!isUnassignedTask(t)) continue
      if (!isLaborTask(t)) {
        hasTrueUnassigned = true
        continue
      }
      if (t.manualSlotId != null && slotRowIds.has(-t.manualSlotId)) continue
      const deptId = t.productionDepartmentId ?? 0
      if (!laborByDept.has(deptId)) {
        const dept = t.departmentName?.trim() || ''
        laborByDept.set(deptId, { dept, factory: factoryNameOfTask(t, undefined) })
      }
    }
    const laborRows: Lane[] = [...laborByDept.entries()].map(([deptId, v]) => ({
      id: `lane-manual-${deptId}`,
      label: laneLabel('人工', v.factory, v.dept),
      color: '#e2e8f0',
      textColor: '#1e293b'
    }))
    // 兜底：理论上不存在（实测 0 条），真出现也不静默丢
    if (hasTrueUnassigned) {
      laborRows.push({
        id: UNASSIGNED_LANE_ID,
        label: laneLabel('未分配', '', ''),
        color: '#e2e8f0',
        textColor: '#1e293b'
      })
    }
    // 泳道行序 = 任务流里首次出现的顺序（2026-11-06，随后端 B 案时间序游标）。
    // 旧规则「人工泳道置顶」是给旧游标 `ISNULL(ResourceId,-1)` 兜底的 —— 那时人工任务恒在第一页；
    // 后端已改按计划开始时刻穿插（5号位 2026-11-06 裁决），再置顶人工就与任务流错位。
    // 只排**显示行序**，不动任务流：任务条仍按后端返回序追加，不本地重排。
    // ⚠️ 2026-12-03：首现序也改按 `filteredTasks`（与上面泳道集合同源）⇒ 筛掉的设备连行都不出。
    const firstSeenOrder = new Map<string, number>()
    filteredTasks.value.forEach((t: GanttTaskDto, i: number) => {
      // ⚠️ 与 `getTaskGroupKey` 同源：人工槽按**槽**成行（P04 H3），取不到槽行才退回部门合并行
      const id = isUnassignedTask(t)
        ? isLaborTask(t)
          ? laborTaskLaneId(t, resourceRowsMap)
          : UNASSIGNED_LANE_ID
        : `lane-${t.resourceId}`
      if (!firstSeenOrder.has(id)) firstSeenOrder.set(id, i)
    })
    return [...rows, ...laborRows].sort(
      (a, b) =>
        (firstSeenOrder.get(a.id) ?? Number.MAX_SAFE_INTEGER) -
        (firstSeenOrder.get(b.id) ?? Number.MAX_SAFE_INTEGER)
    )
  }

  // 以下 4 类按 Task 维度动态聚合；用 filteredTasks 做数据源
  const tasks = filteredTasks.value
  const resourceMap = new Map(data.resources.map((r) => [r.resourceId, r]))

  if (groupBy.value === 'domain') {
    const seen = new Map<string, string>()
    for (const t of tasks) {
      if (!seen.has(t.domainKey)) {
        seen.set(t.domainKey, domainColor(t.domainKey))
      }
    }
    return Array.from(seen.entries())
      .sort(([a], [b]) => a.localeCompare(b))
      .map(([dk, color]) => ({
        id: `lane-domain-${dk}`,
        label: `${domainLabel(dk)} (${tasks.filter((t) => t.domainKey === dk).length})`,
        color,
        textColor: '#ffffff'
      }))
  }

  if (groupBy.value === 'stage') {
    const seen = new Map<string, { color: string }>()
    for (const t of tasks) {
      const r = resourceMap.get(t.resourceId ?? -1)
      const stage = stageDimOf(t, r)
      if (!seen.has(stage)) {
        seen.set(stage, { color: r?.domainKey ? domainColor(r.domainKey) : '#94a3b8' })
      }
    }
    return Array.from(seen.entries())
      .sort(([a], [b]) => a.localeCompare(b))
      .map(([stage, info]) => ({
        id: `lane-stage-${stage}`,
        // ⚠️ 2026-12-03：标签改走 `stageLabelOf` 中文名（裸阶段码 `BJ_ASSY` 工厂看不懂）。
        //   与同页任务行首列阶段（`gridLabelOf`→`stageNameOf`）、悬停卡**同一口径**；
        //   未收录阶段码**原样透出**（`stageLabelOf` 内部兜底），不自造译名。
        //   ⚠️ 泳道 **id 仍用原始阶段码**（`lane-stage-${stage}`）⇒ 任务条 parent 与泳道行 id 仍同源。
        label: stageLabelOf(stage),
        color: info.color,
        textColor: '#ffffff'
      }))
  }

  if (groupBy.value === 'factory') {
    const seen = new Map<string, string>()
    for (const t of tasks) {
      const r = resourceMap.get(t.resourceId ?? -1)
      const name = factoryDimOf(t, r)
      if (!seen.has(name)) seen.set(name, '#94a3b8')
    }
    return Array.from(seen.entries())
      .sort(([a], [b]) => a.localeCompare(b))
      .map(([name, color]) => ({
        id: `lane-factory-${name}`,
        label: name,
        color,
        textColor: '#ffffff'
      }))
  }

  if (groupBy.value === 'department') {
    // 组织方式③（v0.2 P04）：**生产部门 → 资源 → Task** 两级泳道。
    //   部门是父行（回答「本部门当前/未来生产安排」），资源是子行（设备 / 人工槽）。
    //   ⚠️ 泳道 id 与 `getTaskGroupKey` 同源（都走 deptRefOf / resourceRefOf / deptResourceLaneId）。
    //   ⚠️ 只列**已加载任务里出现过**的部门与资源（与「按资源」维度同一取法，不铺全量资源空行）。
    const byDept = new Map<
      string,
      {
        label: string
        subs: Map<
          string,
          { label: string; count: number; resourceName?: string; kind?: 'MANUAL_SLOT' }
        >
      }
    >()
    for (const t of tasks) {
      const r = resourceMap.get(t.resourceId ?? -1)
      const dept = deptRefOf(t, r)
      const sub = resourceRefOf(t, r)
      let d = byDept.get(dept.key)
      if (!d) {
        d = { label: dept.label, subs: new Map() }
        byDept.set(dept.key, d)
      }
      let s = d.subs.get(sub.key)
      if (!s) {
        s = { label: sub.label, count: 0, resourceName: sub.resourceName, kind: sub.kind }
        d.subs.set(sub.key, s)
      }
      s.count++
    }
    const rows: Lane[] = []
    for (const [deptKey, d] of [...byDept.entries()].sort(([a], [b]) => a.localeCompare(b))) {
      const parentId = `lane-dept-d-${deptKey}`
      const total = [...d.subs.values()].reduce((n, s) => n + s.count, 0)
      rows.push({
        id: parentId,
        label: `${d.label}（${total} 条）`,
        color: '#e2e8f0',
        textColor: '#1e293b'
      })
      // 子行必须紧跟在父行后面（dhtmlx 按数组顺序建树）
      for (const [subKey, s] of [...d.subs.entries()].sort(([a], [b]) => a.localeCompare(b))) {
        rows.push({
          id: deptResourceLaneId(deptKey, subKey),
          parent: parentId,
          label: `${s.label}（${s.count} 条）`,
          color: '#e2e8f0',
          textColor: '#1e293b',
          resourceName: s.resourceName,
          kind: s.kind
        })
      }
    }
    return rows
  }

  if (groupBy.value === 'orderChain') {
    // 组织方式①（v0.2 P04）：**根订单 → 阶段 → 生产部门 → Task** 三级泳道。
    //   回答「这一订单按什么工艺时间接续」；阶段名走冻结文档 StageDict（`stageLabelOf`）。
    //   共享 Task：一条工序**只画一条**（不按共担订单各画一遍 ⇒ 不重复占资源），
    //   份额在悬停卡逐行给（`taskShare`），本泳道行名再标「共担 N 条」提示这里有跨订单工序。
    const orders = new Map<
      string,
      {
        stages: Map<string, { label: string; depts: Map<string, { label: string; count: number }> }>
        /** 本订单下**由多个订单共担**的工序条数 */
        sharedCount: number
      }
    >()
    for (const t of tasks) {
      const r = resourceMap.get(t.resourceId ?? -1)
      const p = orderChainParts(t, r)
      let o = orders.get(p.orderKey)
      if (!o) {
        o = { stages: new Map(), sharedCount: 0 }
        orders.set(p.orderKey, o)
      }
      if (t.taskShare && t.taskShare.length > 1) o.sharedCount++
      let s = o.stages.get(p.stageKey)
      if (!s) {
        s = { label: p.stageLabel, depts: new Map() }
        o.stages.set(p.stageKey, s)
      }
      let d = s.depts.get(p.deptKey)
      if (!d) {
        d = { label: p.deptLabel, count: 0 }
        s.depts.set(p.deptKey, d)
      }
      d.count++
    }
    const rows: Lane[] = []
    for (const [orderKey, o] of [...orders.entries()].sort(([a], [b]) => a.localeCompare(b))) {
      const orderId = `lane-oc-o-${orderKey}`
      const orderCount = [...o.stages.values()].reduce(
        (n, s) => n + [...s.depts.values()].reduce((m, d) => m + d.count, 0),
        0
      )
      rows.push({
        id: orderId,
        label: `${orderKey}（${orderCount} 条${
          o.sharedCount > 0 ? ` · 共担 ${o.sharedCount} 条` : ''
        }）`,
        color: '#e2e8f0',
        textColor: '#1e293b'
      })
      for (const [stageKey, s] of [...o.stages.entries()].sort(([a], [b]) => a.localeCompare(b))) {
        const stageId = `lane-oc-s-${orderKey}::${stageKey}`
        const stageCount = [...s.depts.values()].reduce((m, d) => m + d.count, 0)
        rows.push({
          id: stageId,
          parent: orderId,
          label: `${s.label}（${stageCount} 条）`,
          color: '#e2e8f0',
          textColor: '#1e293b'
        })
        for (const [deptKey, d] of [...s.depts.entries()].sort(([a], [b]) => a.localeCompare(b))) {
          rows.push({
            id: `lane-oc-d-${orderKey}::${stageKey}::${deptKey}`,
            parent: stageId,
            label: `${d.label}（${d.count} 条）`,
            color: '#e2e8f0',
            textColor: '#1e293b'
          })
        }
      }
    }
    return rows
  }

  // 按物料（2026-11-03）：排产员常用的另一个视角；任务行自带 materialCode ⇒ 纯前端分组，零后端依赖。
  // ⚠️ 泳道配色用中性浅灰（不用 Domain 配色）：这个维度与排程域无关，
  //   套域色会让人误以为「颜色 = 排程域」。
  // ⚠️ 2026-12-03：「按订单」整档撤除（与组织方式①第一层同键 ⇒ 纯重复）⇒ 这里只剩「按物料」。
  if (groupBy.value === 'material') {
    const counts = new Map<string, number>()
    const names = new Map<string, string>()
    for (const t of tasks) {
      const key = materialGroupValue(t)
      counts.set(key, (counts.get(key) ?? 0) + 1)
      if (!names.has(key) && t.materialName) names.set(key, t.materialName)
    }
    return Array.from(counts.entries())
      .sort(([a], [b]) => a.localeCompare(b))
      .map(([code, count]) => ({
        id: `lane-material-${code}`,
        label: `${names.get(code) ?? code}（${code}，${count} 条）`,
        color: '#e2e8f0',
        textColor: '#1e293b'
      }))
  }

  return []
})

/* ===== 状态 / 锁定 染色（仅展示，不写库） ===== */
const STATUS_COLORS: Record<TaskStatus, string> = {
  // 2026-11-06 用户指定：已排产任务条改青绿色 #7FB8B0（原灰蓝 #94a3b8）
  PLANNED: '#7FB8B0',
  RELEASED: '#3b82f6',
  IN_PROGRESS: '#8b5cf6',
  COMPLETED: '#059669',
  CANCELLED: '#64748b'
}

/** 图例：条子填充色的含义（按 Domain 分组时填充色切换为域色） */
const legendItems = computed<Array<{ label: string; color: string }>>(() => {
  if (groupBy.value === 'domain') {
    return availableDomains.value.map((dk) => ({ label: domainLabel(dk), color: domainColor(dk) }))
  }
  return (Object.keys(STATUS_COLORS) as TaskStatus[]).map((key) => ({
    label: TASK_STATUS_LABELS[key],
    color: STATUS_COLORS[key]
  }))
})

/* 注：原「四类事实标签（FACT/RESULT/ESTIMATED/RECOMMENDATION）」映射表已撤——
 * 5号位 2026-11-05 B7 裁决「不做、撤」：全部冻结文档无 Task「事实类型」定义
 * （07 的 ESTIMATED 属 Supply CommitmentStatus），故永久缺键 ⇒ 前端撤展示位、删死代码。 */

/* ===== 版本徽标（状态 + 基线）=====
 * 11-16 接 5号位《P01～P13＋采购协同 页面—接口实施矩阵 v0.1》A1 行：
 * 「Candidate/Base 版本徽标用 `planVersionStatus`+`basePlanVersionId`，禁自算」。
 *  - 状态与基线**全部取甘特端点自己返回的字段**（`GanttDataDto`），前端不比对版本号、不推断。
 *  - 基线的**版本码**从版本列表里按 id 查（只是把 id 显示成人看的码，不改变任何判定）。
 *  - ACTIVE（正式版）不挂徽标 —— 默认态不必标；CANDIDATE / ARCHIVED 才挂，避免噪声。
 */
const versionBadge = computed<{ text: string; type: 'warning' | 'info' | 'success' } | null>(() => {
  const status = ganttData.value?.planVersionStatus
  if (status === 'CANDIDATE') return { text: '候选版本', type: 'warning' }
  if (status === 'ARCHIVED') return { text: '已归档版本', type: 'info' }
  return null
})

/** 基线版本码（查不到就显示 id，不编版本码） */
const baseVersionLabel = computed<string>(() => {
  const id = ganttData.value?.basePlanVersionId
  if (id == null) return ''
  const code = versions.value?.find((x: PlanVersionSummaryDto) => x.id === id)?.versionCode
  return code ?? `#${id}`
})

/* ===== 计划版本下拉标签（状态枚举中文映射 + 所属排程域） =====
 * 版本本身隶属一个排程域（`PlanVersion.DomainKey`），历史上另有一个「排程域」多选筛选；
 * 但任务域 = COALESCE(Order.DomainKey, 版本域)，现网版本全单域 ⇒ 该筛选恒只有 1 个选项、
 * 全选与清空结果相同，纯空转，且切版本时残留会把新版本过滤成 0 条。
 * 2026-11-04 用户拍板：撤掉筛选，把域写进版本下拉，用户选版本时就能看到域。 */
function versionOptionLabel(v: PlanVersionSummaryDto): string {
  const label = PLAN_VERSION_STATUS_LABELS[v.status as PlanVersionStatus] ?? v.status
  const domain = v.domainKey ? domainLabel(v.domainKey) : ''
  return `${v.versionCode}（${label}）${domain ? ` · ${domain}` : ''}`
}

/**
 * 版本项悬停信息（冻结 01 §77A②：看清当前 PlanVersion / 生成时间 / DataCutoffTime / 触发方式 / ACTIVE / Candidate / Base / Run）
 *  - 只渲染 `PlanVersionSummaryDto` 已有字段；无来源 Run 的版本这三项缺键 ⇒ 写「未提供」，不伪造
 *  - 走悬停而不是页面元信息条：甘特主视图要占满高度（10-27 版本信息条加完即撤）
 */
function versionOptionTitle(v: PlanVersionSummaryDto): string {
  const status = PLAN_VERSION_STATUS_LABELS[v.status as PlanVersionStatus] ?? v.status
  const base =
    v.basePlanVersionId != null
      ? (versions.value?.find((x: PlanVersionSummaryDto) => x.id === v.basePlanVersionId)
          ?.versionCode ?? `#${v.basePlanVersionId}`)
      : ''
  return [
    `版本：${v.versionCode}（${status}）`,
    `排程域：${v.domainKey ? domainLabel(v.domainKey) : '未提供'}`,
    `生成时间：${v.computedAt ? formatUtcDateTimeSec(v.computedAt) : '未提供'}`,
    `创建时间：${v.createdAt ? formatUtcDateTimeSec(v.createdAt) : '未提供'}`,
    v.activatedAt ? `激活时间：${formatUtcDateTimeSec(v.activatedAt)}` : '',
    // 冻结 01 §77A 第 6 项：DataCutoffTime / 触发方式（5号位 2026-11-05 B10 已落码）
    `数据截止时间：${v.dataCutoffTime ? formatUtcDateTimeSec(v.dataCutoffTime) : '未提供'}`,
    `触发方式：${v.runType ? (RUN_TYPE_LABEL[v.runType as RunType] ?? v.runType) : '未提供'}`,
    `触发来源：${v.triggeredBy || '未提供'}`,
    `来源排程运行：${v.sourceScheduleRunId != null ? `Run #${v.sourceScheduleRunId}` : '未提供'}`,
    `基线版本：${base || '无（非候选/归档版本）'}`,
    `任务数：${v.totalTasks != null ? v.totalTasks : '未提供'}`
  ]
    .filter(Boolean)
    .join('\n')
}

/**
 * 版本下拉分组（10-31 审计缺口 #3；2026-11-17 按矩阵 §0.1 补 isDefault 锚表）
 *  - ①「常用版本」= store 的 `displayedVersions`：**全部域内当前生效版本**（`isDefault`）
 *    → 最近 3 条 CANDIDATE → 2 条 FAILED → 当前已选兜底
 *  - ②「其他版本」= 其余全部
 * ⚠️ **其余版本仍可达**：分组只是让"常用/失败/历史"分得开，不做版本裁剪
 *   （dev 实测 14 个版本，其中 10 个 FAILED —— 平铺时用户分不出哪条能看，
 *    但若只留 displayedVersions 就再也选不到 999334 等其它 ACTIVE 版本，属能力回退）。
 * ⚠️ 列表条数变多（take=100 ⇒ dev 61 条）后下拉可**输入筛选**（`filterable`），
 *   否则用户要在一屏里翻几十条。
 */
const versionGroups = computed<{ key: string; label: string; items: PlanVersionSummaryDto[] }[]>(
  () => {
    const pinned: PlanVersionSummaryDto[] = displayedVersions.value ?? []
    const all: PlanVersionSummaryDto[] = versions.value ?? []
    const pinnedIds = new Set<number>(pinned.map((v) => v.id))
    const rest = all.filter((v) => !pinnedIds.has(v.id))
    return [
      { key: 'pinned', label: '常用版本', items: pinned },
      { key: 'rest', label: '其他版本', items: rest }
    ].filter((g) => g.items.length > 0)
  }
)

/* ===== 文档第 16 节：MES 下发资格展示 =====
 * 后端 `GanttTaskDto.MesEligible` **不是任何表的列**（全库无此列，`Task` 表 30 列里也没有），
 * 是「接口先占位、真值未落盘」的产物 —— 5号位 2026-10-17 回执 §三 已查库确认。
 * 该函已把它从 **`bool` + `CAST(0 AS BIT)` 恒 false 改为 `bool?` + `CAST(NULL AS BIT)`**
 * （`GanttDataDto.cs:163`；同型的 `CrossDomainBlocked` 一并改）：不改则「判定为否」与「未判定」不可区分。
 *
 * ⇒ 契约下 `null`（未接入期）经 `WhenWritingNull` **整个键不出现**，实测 v2 203/203 无该键。
 *   无论 `false` 还是缺键，本页一律呈现「未接入」：不宣称可/不可下发，只说明判定能力尚未接入。
 *   后端给出真值（true/false 或三态字符串）后，这里按新契约自动放开，无需改判定逻辑。 */
function mesEligibilityOf(task: GanttTaskDto | null): 'ELIGIBLE' | 'INELIGIBLE' | 'UNKNOWN' {
  const raw = task?.mesEligible
  return raw === 'ELIGIBLE' || raw === 'INELIGIBLE' || raw === 'UNKNOWN' ? raw : 'UNKNOWN'
}
const MES_ELIGIBLE_LABEL = {
  ELIGIBLE: '可下发',
  INELIGIBLE: '不可下发',
  UNKNOWN: '未接入'
} as const
const MES_ELIGIBLE_TYPE = {
  ELIGIBLE: 'success',
  INELIGIBLE: 'error',
  UNKNOWN: 'info'
} as const

/* ===== 换型时间来源（4 态，`SetupOptimizer.cs:60-72`）=====
 * 后端落库值仅 EXACT / DEFAULT / SETUP_RULE_MISSING_ZERO_FALLBACK / INITIAL_SETUP_STATE。
 * 未知值原样展示，绝不 `SETUP_SOURCE_META[x].tag` 直取 —— 取到 undefined 会抛 TypeError，
 * 整个详情 Drawer 会白屏。 */
function setupSourceMetaOf(
  raw: string | null | undefined
): { label: string; tag: 'info' | 'success' | 'warning' | 'danger' } | null {
  if (!raw) return null
  return SETUP_SOURCE_META[raw as SetupSource] ?? { label: raw, tag: 'info' }
}

/* ===== 文档第 11 节：异常与原因解释 — 根因展示标签 =====
 * 2026-10-17：标签改为复用冻结 `07 v5.1.13 §八.1` 15 码字典（`REASON_CODE_LABELS`），
 * 不再在甘特页自拟一套平行码表（原 8 码与冻结只有 DUE_DATE_RISK 一处重合，违反 U-004）。
 * 未入字典的码中性展示「待核对·<码值>」，不臆造中文名。
 * 2026-10-31：改走**全站唯一口径** `reasonLabelOf`（types/explanation.ts）——
 *   ① 空串（写方未填原因码，实库 95%）不再渲染成「待核对·」半空标签，改为「未标注原因码」；
 *   ② 消除本页与排程解释页 / CTP 页各自查表的口径漂移。 */
/** 图标为纯前端装饰，冻结未约束；只对能一眼归类的码给专属图标，其余走中性问号。 */
const DELAY_REASON_ICON: Record<string, string> = {
  MATERIAL_SHORTAGE: 'vi-mdi:package-variant',
  RESOURCE_CAPACITY_WAIT: 'vi-mdi:gauge-low',
  PRECEDENCE_WAIT: 'vi-mdi:arrow-up-bold-circle-outline',
  FROZEN_ZONE_LOCK: 'vi-mdi:lock-alert',
  CROSS_DOMAIN_VERSION_MISMATCH_RISK: 'vi-mdi:alert-octagon',
  CROSS_ORG_HANDOFF: 'vi-mdi:swap-horizontal',
  LOGISTICS_DELAY: 'vi-mdi:truck-alert',
  EQUIPMENT_BREAKDOWN_RISK: 'vi-mdi:tools',
  DUE_DATE_RISK: 'vi-mdi:clock-alert'
}
function reasonIcon(code: string): string {
  return DELAY_REASON_ICON[code] ?? 'vi-mdi:help-circle'
}
/** 冻结 `07 v5.1.13 :4938`：INFO / WARN / ERROR 三值，不含 CRITICAL */
const SEVERITY_TAG_TYPE: Record<GanttTaskDelayReason['severity'], 'info' | 'warning' | 'danger'> = {
  INFO: 'info',
  WARN: 'warning',
  ERROR: 'danger'
}
const SEVERITY_LABEL: Record<GanttTaskDelayReason['severity'], string> = {
  INFO: '提示',
  WARN: '告警',
  ERROR: '错误'
}
const ISSUE_CATEGORY_DESC: Record<NonNullable<GanttTaskDelayReason['issueCategory']>, string> = {
  DATA_ISSUE: '上游主数据 / 业务事实层面问题（PO ETA / PI Position / 库存等）',
  SCHEDULING_ISSUE: '排程引擎层面问题（产能 / 锁 / 上游工序 / 设备冲突等）'
}
/** 「其他根因」桶的说明：后端未标注问题分类（数据问题 / 排程问题）的根因统一列在这里。 */
const OTHER_CATEGORY_DESC = '未标注问题分类（数据问题 / 排程问题）的根因，统一列在这里。'

/* ===== DTO → DhxGantt 映射 ===== */
function formatDate(iso: string | undefined): string {
  if (!iso) return dayjs().format('YYYY-MM-DD HH:mm')
  return dayjs(iso).format('YYYY-MM-DD HH:mm')
}

function hoursBetween(startIso: string, endIso: string): number {
  const diff = dayjs(endIso).diff(dayjs(startIso), 'hour', true)
  return Math.max(1, Math.round(diff || 1))
}

/**
 * 4号位约束 #1：保证 status 只能是 5 种枚举之一
 * 后端理论上已是，但前端再做一次硬校验，避免 mock / 老数据渗入非法值
 */
function sanitizeStatus(input: string | undefined): TaskStatus {
  if (input && input in TASK_STATUS_LABELS) return input as TaskStatus
  return 'PLANNED'
}

/**
 * 任务条颜色
 *  - 按 Domain 分组时：Domain 色（让泳道视觉一致，U01）
 *  - 其他维度：Status 色（保持状态可读）
 */
function pickBarColor(task: GanttTaskDto, status: TaskStatus): string {
  if (groupBy.value === 'domain') {
    return domainColor(task.domainKey)
  }
  return STATUS_COLORS[status] ?? '#94a3b8'
}

/**
 * 决定任务所属泳道 ID（**必须与 lanes 里的 id 逐字一致**，否则任务条找不到自己的泳道行）
 *  - resource: lane-{resourceId}；人工槽任务 → lane-manual-{productionDepartmentId}；
 *              真·未分配（既无设备也无人工槽，实测 0 条）→ lane-unassigned
 *  - domain:   lane-domain-{domainKey}
 *  - stage:    lane-stage-{stageDimOf(...)}
 *  - factory:  lane-factory-{factoryDimOf(...)}
 *  - department（组织方式③，两级）：lane-dept-r-{deptKey}::{subKey}
 *  - orderChain（组织方式①，三级）：lane-oc-d-{orderKey}::{stageKey}::{deptKey}
 *  - material: lane-material-{materialGroupValue(...)}
 * ⚠️ 2026-12-03：「按订单」整档撤除（与组织方式①第一层同键 ⇒ 纯重复）⇒ 这里不再有 order 分支。
 * ⚠️ 三个维度泳道的 id 里嵌的是**兜底后的标签**（未配置），不是原始字段值 ——
 *   两边（lanes 的 id 与这里的 key）必须都用同一取值助手，否则空维度任务的 parent 匹配不到任何泳道行。
 */
function getTaskGroupKey(task: GanttTaskDto, resourceMap: Map<number, GanttResourceDto>): string {
  switch (groupBy.value) {
    case 'domain':
      return `lane-domain-${task.domainKey}`
    case 'stage': {
      const r = resourceMap.get(task.resourceId ?? -1)
      return `lane-stage-${stageDimOf(task, r)}`
    }
    case 'factory': {
      const r = resourceMap.get(task.resourceId ?? -1)
      return `lane-factory-${factoryDimOf(task, r)}`
    }
    case 'department': {
      // 组织方式③：两级泳道 ⇒ 任务条挂在**资源子行**上（不是部门父行）
      const r = resourceMap.get(task.resourceId ?? -1)
      const dept = deptRefOf(task, r)
      const sub = resourceRefOf(task, r)
      return deptResourceLaneId(dept.key, sub.key)
    }
    case 'orderChain': {
      // 组织方式①：三级泳道 ⇒ 任务条挂在**部门叶子行**上
      const r = resourceMap.get(task.resourceId ?? -1)
      return orderChainParts(task, r).laneId
    }
    case 'material':
      return `lane-material-${materialGroupValue(task)}`
    case 'resource':
    default:
      if (!isUnassignedTask(task)) return `lane-${task.resourceId}`
      return UNASSIGNED_LANE_ID
  }
}

/**
 * 一行订单份额的文本（v0.2 稿 §4 P04 视图①「共享Task的跨订单份额须正确解释」）。
 *
 * ⚠️ `shareRatio` 口径＝**同任务内归一**（5号位 2026-10-31 A2：ShareQty / Σ 同任务份额），
 *   不是「除以任务数量」⇒ 展示按 0–1 换算成百分比；缺键就只给数量，不推算。
 */
function shareLineText(s: TaskShareLine, uom?: string): string {
  const qty = s.shareQty != null ? `${s.shareQty}${uom ? ` ${uom}` : ''}` : '份额数量未提供'
  const ratio = s.shareRatio != null ? `${Math.round(s.shareRatio * 100)}%` : ''
  return ratio ? `${s.orderNo}：${qty}（${ratio}）` : `${s.orderNo}：${qty}`
}

/**
 * 悬浮提示行（业务口径统一在页面层，组件只负责渲染）。
 *
 * 为什么放在页面层：状态/延期/资源的**中文口径**只有页面知道（TASK_STATUS_LABELS、
 * 资源字典），组件里拼会把术语口径散到两处。
 * 行序固定 ⇒ 悬停时从上往下读得快（知名排产系统的悬浮卡就是这种固定信息结构）。
 */
/**
 * 工序名补齐表（2026-12-02 新增；**2026-12-02 第三轮降级为兜底**）。
 *
 * ✅ **甘特读面已直接下发 `operationName`**（5号位 R1，r14614/r14615 落码）⇒ 本表退居**兜底**：
 *   后端直给优先；清单已加载页的同名列只在后端没给时补上。
 *   - 同一个权威列（`Task.OperationName`，由 2号位 `PeggingOrchestrator` 按
 *     (MaterialId, ProductionDepartmentId, OperationCode) 三元唯一命中 `RoutingOperation`
 *     回填，多值/未命中一律 null）⇒ **不是两套口径拼凑**；
 *   - 取不到 ⇒ 显工序码并明说「工序名未提供」，**不猜译名**。
 */
const operationNameByTaskId = computed<Map<number, string>>(() => {
  const m = new Map<number, string>()
  for (const r of taskListRows.value) {
    const name = r.operationName?.trim()
    if (name) m.set(r.taskId, name)
  }
  return m
})

/**
 * 工序名补齐表 · **三元键**版（2026-12-02 新增；**第三轮降级为兜底**）。
 *
 * 为什么不能只按 `taskId` 命中：清单读面每页硬上限 200 行，而甘特窗口内 6.6 万行
 *   ⇒ 甘特行绝大多数**不在清单已加载页里**，按 taskId 只能命中极少部分。
 *   而「同一物料＋同一部门＋同一工序码」的工序名是**稳定事实**（后端回填规则就是这三元唯一），
 *   ⇒ 用三元键可以覆盖到「同一批工的其他行」。
 *
 * ⚠️ **「工序码 → 工序名」不是一对一**（dev 实测同码多义：M202 → 套杆密 / ASSY / 组装1 /
 *   活塞挤压 / 导杆衬套ASSY）⇒ 必须带物料与部门，**不许按码建表**（会把别的物料的名安到本行）。
 * ⚠️ 同键两名（歧义）⇒ **整键丢弃**，不挑一个蒙混。
 */
const operationNameByTriple = computed<Map<string, string>>(() => {
  const m = new Map<string, string>()
  const conflicted = new Set<string>()
  for (const r of taskListRows.value) {
    const name = r.operationName?.trim()
    if (!name || r.materialId == null || r.productionDepartmentId == null) continue
    const key = `${r.materialId}|${r.productionDepartmentId}|${r.operationCode ?? ''}`
    const prev = m.get(key)
    if (prev === undefined) m.set(key, name)
    else if (prev !== name) conflicted.add(key)
  }
  for (const k of conflicted) m.delete(k)
  return m
})

/**
 * 取工序名（**只认可证来源**）：
 *   ① **甘特读面自带** `operationName`（R1 已落码，权威）→
 *   ② 清单 taskId 精确命中 → ③ 三元键命中 → ④ 都没有＝空串。
 *
 * ⚠️ 取不到**不猜、不拿别的物料的名顶替** ⇒ 调用方显工序码。
 */
function operationNameOf(t: GanttTaskDto): string {
  const direct = t.operationName?.trim()
  if (direct) return direct
  const byId = operationNameByTaskId.value.get(t.taskId)
  if (byId) return byId
  if (t.materialId == null || t.productionDepartmentId == null) return ''
  const key = `${t.materialId}|${t.productionDepartmentId}|${t.operationCode ?? ''}`
  return operationNameByTriple.value.get(key) ?? ''
}

/**
 * 阶段中文名（2026-12-02 第三轮）。
 *
 * ✅ **优先后端 `stageName`**（R1 已落码：`sd.StageName`，与 P05 清单位同源同义）
 *   → 回落**全站唯一**冻结字典 `stageLabelOf`（未收录码原样透出，不臆造中文名）。
 */
function stageNameOf(t: GanttTaskDto): string {
  return t.stageName?.trim() || stageLabelOf(t.stageCode)
}

/**
 * 执行批（拆批身份/批次数量）文案（2026-12-02）。
 *
 * ⚠️ 口径（后端 `Task` 实体注释）：`StageExecutionBatchDraftKey` 是「Stage 内 MES 执行批归组键」，
 *   **同一归组键的 N 条 Operation Task 共享同一个 `TaskNo`**；`StageExecutionBatchQty` 是
 *   **整批数量**（与归组键成对）。
 *   ⇒ 「同一批被拆成 136/68/68 且挨着一起干」正是：N 条 Task 同 TaskNo、各自 `Quantity` 不同、
 *     共用同一批数量。悬停卡把**本任务数量**与**整批数量**分开摆 ⇒ 差异一眼可见。
 * ⚠️ 缺键 = 该 Task 没有归组键（历史行 / 1号位 未给值）⇒ 不写占位句。
 */
function ganttBatchLines(t: GanttTaskDto): string[] {
  const out: string[] = []
  if (t.stageExecutionBatchQty != null) {
    out.push(`执行批数量：${t.stageExecutionBatchQty} ${t.uom}`)
  }
  return out
}

function buildTooltipLines(t: GanttTaskDto, resource: GanttResourceDto | undefined): string[] {
  const status = sanitizeStatus(t.status)
  const lines: string[] = []
  lines.push(`任务：${t.taskNo}`)
  if (t.mtS_InstructionNo) lines.push(`生产指示号：${t.mtS_InstructionNo}`)
  if (t.orderNo) lines.push(`订单：${t.orderNo}`)
  // 共享 Task 的跨订单份额（v0.2 稿 §4 P04 视图①「共享Task的跨订单份额须正确解释，不重复占资源」）：
  //   ⚠️ **`taskShare` 缺键 = 后端未下发**，不是「本任务只有一个订单」——不写占位句，不替后端断言。
  //   有值才逐行给（订单号 + 份额数量 + 占比）；占比缺键只给数量，不猜。
  const share = t.taskShare
  if (share && share.length > 0) {
    if (share.length === 1) {
      lines.push(`订单份额：${shareLineText(share[0], t.uom)}`)
    } else {
      lines.push(`订单份额：本工序由 ${share.length} 个订单共担`)
      for (const s of share) lines.push(`  · ${shareLineText(s, t.uom)}`)
    }
  }
  // 阶段（2026-11-20 补；A3 悬停卡补项）：**优先后端 `stageName`（R1 已落码）**，
  //   回落**全站唯一**字典 `stageLabelOf`（冻结文档 07 §1.9 StageDict；未收录码原样透出，不臆造中文名）。
  if (t.stageCode || t.stageName) lines.push(`阶段：${stageNameOf(t)}`)
  // 部门（2026-11-20 补；A3）：任务自带部门名 → 资源行上的部门名 → 都没有就不显示这一行
  //   （不写「未提供」占位：悬停卡是给现场看的说明，多一行空话反而挤）。
  // ⚠️ 2026-11-25（PL1 §一.4 裁「两列都出」）：这两个是两个**不同事实**，拆开标注：
  //   · 任务执行部门＝`Task.ProductionDepartmentId`（这批活是谁的；业务范围也按它判定）；
  //   · 设备归属部门＝`Resource.ProductionDepartmentId`（这台设备归谁管；主数据固定）。
  //   二者可能不同（如 722-16 归 720HL、当日跑 722HL 的活）⇒ 只有二者不同时才补设备归属部门行。
  const execDeptName = t.departmentName?.trim()
  const ownDeptName = resource?.productionDepartmentName?.trim()
  if (execDeptName) lines.push(`任务执行部门：${execDeptName}`)
  if (ownDeptName && ownDeptName !== execDeptName) lines.push(`设备归属部门：${ownDeptName}`)
  if (t.materialName) {
    lines.push(`物料：${t.materialName}${t.materialCode ? `（${t.materialCode}）` : ''}`)
  }
  if (t.mesWorkOrderNo) lines.push(`MES 工单：${t.mesWorkOrderNo}`)
  // ⚠️ 下发状态**走同一词典**（`mesDispatchStatusLabel`）：与 P05 清单列、P11 工序行显示一致
  //   —— 同一权威位（`TaskDispatch.DispatchStatus`）在三个键名下显示同一句话（5号位 2026-11-18 复函V）。
  if (t.dispatchStatus) lines.push(`下发状态：${mesDispatchStatusLabel(t.dispatchStatus)}`)
  lines.push(
    `资源：${
      resource?.resourceCode ||
      resource?.resourceName ||
      // 无设备但挂人工槽 ⇒ 人工作业，不是「未分配」
      // ✅ P04 H3：人工槽已成资源行 ⇒ 显**槽编码**（甘特体带 manualSlotCode / 槽行带 resourceCode）
      (t.manualSlotId != null ? `人工槽 ${t.manualSlotCode ?? ''}`.trim() || '人工' : '未分配')
    }`
  )
  // 工序（2026-12-02：名在前、码在后；名取不到就明说「工序名未提供」，不拿码冒充名）
  const opName = operationNameOf(t)
  lines.push(
    opName
      ? `工序：${opName}（${t.operationCode}，第 ${t.operationSeq} 道）`
      : `工序：${t.operationCode}（第 ${t.operationSeq} 道，工序名未提供）`
  )
  // 顶层订单（2026-12-02 第三轮，R3 已落码 `rootOrderNo` / `rootOrderCount`）：
  //   ⚠️ **多根时后端给 null 且 count>1（不择一冒充）** ⇒ 只说「N 个根订单共担」，不挑一个显示。
  const rootNo = (t.rootOrderNo ?? '').trim()
  const rootCount = t.rootOrderCount ?? 0
  if (rootCount > 1) {
    lines.push(`顶层订单：本任务由 ${rootCount} 个根订单共担`)
  } else if (rootNo) {
    lines.push(`顶层订单：${rootNo}`)
  }
  // 执行批（2026-12-02：把「同一批拆成几条」讲清楚）
  lines.push(...ganttBatchLines(t))
  if (t.plannedStartTime && t.plannedEndTime) {
    lines.push(`计划：${formatDate(t.plannedStartTime)} ~ ${formatDate(t.plannedEndTime)}`)
    lines.push(`工时：${hoursBetween(t.plannedStartTime, t.plannedEndTime)} h`)
  }
  lines.push(`状态：${TASK_STATUS_LABELS[status]}`)
  if (t.isDelayed) {
    lines.push(
      t.delayHours != null
        ? `延期：${Math.round(t.delayHours)} h（计划完工晚于客户交期）`
        : '延期：是（后端未给延期时长）'
    )
  }
  if (t.plannedProcessQty != null) lines.push(`计划加工数量：${t.plannedProcessQty} ${t.uom}`)
  lines.push(`净需求：${t.netQty} ${t.uom}`)
  // 计划版本（2026-11-20 补；A3 悬停卡补项）：
  //   甘特体是**按计划版本整块取**的（`GET /api/schedule/gantt/{pv}`），所以一条任务属于哪个版本
  //   = 当前甘特体的版本，不必逐行再问后端。版本号取自版本清单；取不到 ⇒ 「未提供」
  //   （**不显内部自增 Id**——列表/提示一律给业务号）。
  const pvId = ganttData.value?.planVersionId
  if (pvId != null) {
    const matched = scheduleStore.versions.find((v) => v.id === pvId)
    lines.push(`计划版本：${matched?.versionCode ?? '未提供'}`)
  }
  return lines
}

/**
 * 左表「数量」列的单位（2026-11-06 用户要求）。
 *
 * 过滤后任务单位一致 ⇒ 单位提到表头（「数量(PS)」），格子里只写数字；
 * 单位混合或有空单位 ⇒ 返回空串，表头保持「数量」、格子带回单位——否则表头会把少数行说错。
 */
const sharedQtyUnit = computed(() => {
  let unit: string | null = null
  for (const t of filteredTasks.value) {
    const u = (t.uom ?? '').trim()
    if (!u) return ''
    if (unit === null) unit = u
    else if (unit !== u) return ''
  }
  return unit ?? ''
})

const dhxTasks = computed<DhxGanttTask[]>(() => {
  const data = ganttData.value
  if (!data) return []
  const resourceMap = new Map(data.resources.map((r) => [r.resourceId, r]))

  // 泳道行（Y 轴；按 groupBy 维度动态生成）
  // 泳道条 = 该行最早开工 → 最晚完工的占用区间（不是第一条任务的时长）
  //
  // 2026-11-20（v0.2 P04 多级泳道）：泳道可能是**多级**（组织方式③ 部门→资源；
  // 组织方式① 订单→阶段→部门）。dhtmlx 建树要求「父行数组位置在子行之前」，
  // 而 `lanes` 正是前序产出 ⇒ 这里**倒序**遍历，把子行的任务并进父行，
  // 让父行的摘要条/占用区间显示的是**后代全部任务**的真值。
  const childrenOf = new Map<string, Lane[]>()
  for (const lane of lanes.value) {
    if (!lane.parent) continue
    const list = childrenOf.get(lane.parent)
    if (list) list.push(lane)
    else childrenOf.set(lane.parent, [lane])
  }
  const laneTaskMap = new Map<string, GanttTaskDto[]>()
  for (const t of filteredTasks.value) {
    const key = getTaskGroupKey(t, resourceMap)
    const list = laneTaskMap.get(key)
    if (list) list.push(t)
    else laneTaskMap.set(key, [t])
  }
  for (const lane of [...lanes.value].reverse()) {
    const children = childrenOf.get(lane.id) ?? []
    if (!children.length) continue
    // 父行自身没有直属任务（任务挂在叶子行）⇒ 汇总 = 子行的汇总
    const merged = [...(laneTaskMap.get(lane.id) ?? [])]
    for (const child of children) merged.push(...(laneTaskMap.get(child.id) ?? []))
    laneTaskMap.set(lane.id, merged)
  }

  const laneRows: DhxGanttTask[] = lanes.value.map((lane) => {
    const laneTasks = laneTaskMap.get(lane.id) ?? []
    let spanStart: string | undefined
    let spanEnd: string | undefined
    for (const t of laneTasks) {
      if (
        t.plannedStartTime &&
        (!spanStart || dayjs(t.plannedStartTime).isBefore(dayjs(spanStart)))
      ) {
        spanStart = t.plannedStartTime
      }
      if (t.plannedEndTime && (!spanEnd || dayjs(t.plannedEndTime).isAfter(dayjs(spanEnd)))) {
        spanEnd = t.plannedEndTime
      }
    }
    const delayedCount = laneTasks.filter((t) => t.isDelayed).length
    return {
      id: lane.id,
      text: lane.label,
      start_date: formatDate(spanStart),
      duration: spanStart && spanEnd ? hoursBetween(spanStart, spanEnd) : 1,
      type: 'project',
      // 多级泳道：父行挂到上一级（`lane.parent`）；一级泳道挂根（0）
      parent: lane.parent ?? 0,
      open: true,
      readonly: true,
      color: lane.color,
      textColor: lane.textColor,
      // 左表「开始 / 结束」列：泳道行显示占用区间；无任务时留空
      // （不能走 formatDate(undefined) —— 它兜底返回「当前时间」，会在空行上显示假时间）
      startText: spanStart ? formatDate(spanStart) : '',
      endText: spanEnd ? formatDate(spanEnd) : '',
      laneEmpty: laneTasks.length === 0,
      // 泳道条 = 摘要条（2026-11-06）：比任务条矮一半，条上写「N 条」「延期 M」。
      // 不放设备编号：按资源分组时它已是左表行名首段，聚合泳道（工厂/部门/阶段…）没有单一设备。
      bar_height: 16,
      barLabel: laneTasks.length ? `${laneTasks.length} 条` : '',
      barMark: delayedCount > 0 ? 'delay' : '',
      barMarkText: delayedCount > 0 ? `延期 ${delayedCount}` : '',
      // 泳道条悬浮提示：维度 / 泳道 / 占用区间 / 任务条数 / 延期条数
      tooltipLines: [
        `维度：${GROUP_BY_OPTIONS.find((o) => o.value === groupBy.value)?.label ?? groupBy.value}`,
        `泳道：${lane.label}`,
        // P04 H3：人工槽行不是设备 ⇒ 悬停写「人工槽 / 所属部门」；设备行文案一字不动
        ...(lane.resourceName
          ? [
              lane.kind === 'MANUAL_SLOT'
                ? `人工槽：${lane.resourceName}`
                : `设备名称：${lane.resourceName}`
            ]
          : []),
        // 2026-12-03：泳道第三段已改显**本行任务的执行部门** ⇒ 设备行悬停补这一条，
        //   与「设备归属部门」**分列标注**（两个事实不混用；人工槽行的「所属部门」即其执行部门，不重复标）
        ...(lane.kind === 'EQUIPMENT' && lane.execDeptText
          ? [`本行任务执行部门：${lane.execDeptText}`]
          : []),
        // PL1 §一.4（2026-11-25）：设备归属部门＝主数据事实（这台设备归谁管），与任务执行部门分列标注
        ...(lane.ownDeptName
          ? [
              lane.kind === 'MANUAL_SLOT'
                ? `所属部门：${lane.ownDeptName}`
                : `设备归属部门：${lane.ownDeptName}`
            ]
          : []),
        laneTasks.length && spanStart && spanEnd
          ? `占用：${formatDate(spanStart)} ~ ${formatDate(spanEnd)}`
          : '占用：当前时间窗内无任务',
        `任务：${laneTasks.length} 条${delayedCount > 0 ? ` · 延期 ${delayedCount} 条` : ''}`
      ],
      details:
        laneTasks.length && spanStart && spanEnd
          ? `${lane.label}｜占用 ${formatUtcDateTimeSec(spanStart)} ~ ${formatUtcDateTimeSec(spanEnd)}｜${laneTasks.length} 个任务`
          : `${lane.label}｜当前时间窗内无任务`
    }
  })

  // 任务条（已应用 Domain 过滤器；U01/U04/U14/U06 全上）
  const taskRows: DhxGanttTask[] = filteredTasks.value.flatMap((t) => {
    const status = sanitizeStatus(t.status)
    const resource = resourceMap.get(t.resourceId ?? -1)
    const baseRow: DhxGanttTask & Record<string, unknown> = {
      id: t.taskId,
      // 左表首列「工序 · 生产指示号 / 物料」（物料并入首列，口径与任务清单/导出一致）
      text: gridLabelOf(t),
      start_date: formatDate(t.plannedStartTime),
      startText: t.plannedStartTime ? formatDate(t.plannedStartTime) : '',
      duration: hoursBetween(t.plannedStartTime!, t.plannedEndTime!),
      parent: getTaskGroupKey(t, resourceMap),
      type: 'task',
      open: true,
      // 任务条：可拖动（拖完会触发 handleTaskDragged → 弹确认 → 走 MANUAL_RESCHEDULE）
      // 全图 readonly 由 canManualReschedule 在 wrapper 层控制，VIEWER 时 dhtmlx-gantt 整图禁用 drag_move
      readonly: false,
      color: pickBarColor(t, status),
      textColor: '#ffffff',
      status,
      orderId: t.orderNo,
      materialName: t.materialName,
      // 左表「结束 / 数量」两列（2026-11-06 工厂口径）：结束用后端计划完工原值，
      // 不用 duration 反推（hoursBetween 会四舍五入到整小时，08:01:45 会被显示成 09:00）
      endText: t.plannedEndTime ? formatDate(t.plannedEndTime) : '',
      // 单位已提到表头时不重复写行内单位
      qtyText: sharedQtyUnit.value
        ? String(t.plannedProcessQty ?? t.netQty)
        : `${t.plannedProcessQty ?? t.netQty} ${t.uom}`.trim(),
      laneId: t.resourceId ? String(t.resourceId) : '',
      warningCount: t.isDelayed ? 1 : 0,
      operationCode: t.operationCode,
      operationSeq: t.operationSeq,
      netQty: t.netQty,
      plannedProcessQty: t.plannedProcessQty,
      quantity: t.quantity,
      uom: t.uom,
      isDelayed: t.isDelayed,
      // 冻结 07:3683 / 08:4249；dev 当前全 0（2号位 未标记），有值时自动触发 dhx-task-critical 样式
      isCritical: !!t.isCriticalPath,
      laneName: resource?.resourceName,
      domainKey: t.domainKey,
      // U14 跨 Domain 阻挡字段不再往下传（B4 展示位已撤；DhxGantt 侧本就未消费该字段）
      // 任务号标签：一律写在条内（条宽不足由组件省略号截断）
      barLabel: barLabelOf(t),
      // 条内状态标记（对齐主流排产系统）：已完成打勾 / 延期标 +Nh
      barMark: status === 'COMPLETED' ? 'done' : t.isDelayed ? 'delay' : '',
      barMarkText:
        status === 'COMPLETED'
          ? '✓'
          : t.isDelayed && t.delayHours
            ? `+${Math.round(t.delayHours)}h`
            : '',
      tooltipLines: buildTooltipLines(t, resource)
    }

    // U06「数量-时间拆分」子条逻辑已撤（5号位 2026-11-05 B8「不做、撤」）：
    //   taskSegments 永久缺键（无载体表），原来的「有拆分 ⇒ 追加 N 条子条」分支永不命中，属死代码。
    return [baseRow]
  })

  return [...laneRows, ...taskRows]
})

/* ===== 负荷带（资源×时间桶；5号位 2026-10-30 `/buckets`）=====
 *  背景：百万级版本按游标分页只能拿到前 N 条任务，泳道大部分是空的（首屏 8000 条只覆盖 3/208 条泳道）。
 *  负荷带是**资源级聚合**，能把整窗负荷铺到所有泳道上 ⇒ 空泳道也有信息。
 *
 *  口径（5号位 2026-10-30 复函 Q1/Q2 书面定稿）：
 *  - 桶宽按后端**实际生效**的 `bucketWidth`（不是请求值）⇒ 降级后不画错；
 *  - `bucketStart` **可早于窗口 from**（周桶锚=周一）⇒ **不裁首桶**；
 *  - 泳道只按 `resourceId` 分组；桶侧 `-1` 是所有无设备任务的聚合，**拆不到人工部门泳道**
 *    ⇒ 2026-11-06 起不在甘特上画（不把聚合负荷重复摊到 38 条人工泳道造成假信号）；
 *  - `bucketStart` 缺键 = **未排桶行**（任务无计划开始时间）⇒ 单列出来，不静默丢。
 */

/** 按窗口跨度挑桶宽（负荷带桶宽跟时间轴尺度对齐：小时/天→日桶、周→周桶、月→月桶） */
function bucketUnitForSpan(spanDays: number): GanttBucketUnit {
  if (spanDays <= 14) return 'day'
  if (spanDays <= 60) return 'week'
  return 'month'
}

/** 负荷带请求窗口（与甘特本体同窗、同墙钟口径；桶宽随时间轴粒度） */
function currentBucketWindow(): {
  from: string
  to: string
  bucket: GanttBucketUnit
  resourceIds: number[]
} {
  return {
    from: dateRange.value.from,
    to: dateRange.value.to,
    bucket: bucketUnitForSpan(currentSpanDays.value),
    resourceIds: selectedResourceIds.value
  }
}

/** 桶起点 + 桶宽 = 桶终点（自然日历：日 +1 天 / 周 +7 天 / 月 +1 个月） */
function addBucketUnit(start: string, unit: GanttBucketUnit): string {
  const d = dayjs(start)
  if (unit === 'day') return wallClock(d.add(1, 'day'))
  if (unit === 'week') return wallClock(d.add(7, 'day'))
  return wallClock(d.add(1, 'month'))
}

/** 负荷带是否可见：桶是**资源级**聚合（桶体 domainKey = 版本域，GROUP BY 无任务域维度），
 *  任务域却是订单级 ⇒ 除「按资源」外的维度无法把桶归到泳道，故不画（不硬凑）。 */
const loadBandVisible = computed(() => groupBy.value === 'resource')

const loadBands = computed<DhxGanttLoadBand[]>(() => {
  if (!loadBandVisible.value) return []
  const unit = scheduleStore.effectiveBucketWidth
  if (!unit) return []
  const out: DhxGanttLoadBand[] = []
  for (const group of scheduleStore.bucketGroups) {
    // `-1` = 全部无设备任务（人工为主）的聚合行；人工泳道已按部门拆开，无法归属 ⇒ 不画
    if (group.resourceId === UNASSIGNED_RESOURCE_ID) continue
    const laneId = `lane-${group.resourceId}`
    for (const row of group.rows) {
      if (!row.bucketStart) continue
      out.push({
        laneId,
        start: row.bucketStart,
        end: addBucketUnit(row.bucketStart, unit),
        taskCount: row.taskCount,
        loadHours: row.loadHours ?? undefined
      })
    }
  }
  return out
})

/** 未排期任务（`bucketStart` 缺键 ⇒ 该资源有「无计划开始时间」的任务）：可见去处，不静默丢 */
const unscheduledLoad = computed(() => {
  const rows = scheduleStore.unscheduledBucketRows
  const count = rows.reduce((n, r) => n + r.taskCount, 0)
  return { count, rows }
})

/* ===== 资源负荷热力图（2026-12-02 改口径）=====
 *
 * ⚠️ **旧的「任务数热力图」已撤除**（数据源 `/buckets`）：
 *   ① 色深＝任务数 ⇒ **拆批越多越虚**（一批拆成上千个任务就一片深色），不反映产能占用；
 *   ② `/buckets` 的资源行**混两类**——设备（`resourceKind=EQUIPMENT`）与人工能力槽
 *      （`MANUAL_SLOT`），另有一行「人工（未指定设备）」（`-1`）⇒ 资源负荷页**混进了人工**。
 *   ③ `/buckets` **没有分母**（无 capacity / availableHours）⇒ 本就画不出负荷率。
 *
 * ✅ 改用 **`/resource-load`**（设备 × 业务日，**只含设备**）：
 *   色深 = ①日历负荷率（当日已排工时 ÷ 当日可用日历小时）⇒ **有分母**，行与行可比。
 *   新热力图见下方「P12 负荷率」小节（`loadRateHeatmap` / `loadRateGridCells`）。
 */

/* ===== P12 负荷率（设备 × 业务日；5号位 2026-11-17 r14239；矩阵 A6/A7）=====
 *
 * 与上面的负荷**量**热力图是**两个端点、两套口径**，不合并：
 *  - `/buckets` 给负荷**量**（无分母 ⇒ 算不出率）
 *  - `/resource-load` 给**率**：①日历负荷率（分母＝三级继承解析出的当日可用小时）
 *    ②固定 16h 负荷率（恒可算，**不是**真实可用时间）③Setup 换型损失率（现无持久列）
 *
 * ⚠️ **窗口口径**（后端源码 `ScheduleQueryService.GetResourceLoadAsync` 逐行实读 + dev 实测）：
 *  - 任务过滤是**闭区间重叠**（`PlannedEndTime >= from AND PlannedStartTime <= to`）
 *    ⇒ 只传 `D ~ D` 命中不到当天白班的活，**设备宇宙会空**（dev 实测 11-09 传 `D~D` ⇒ 0 行；
 *      传 `D ~ D+1` 才有数据）⇒ 想看某一天 ⇒ 传 `D ~ D+1`。
 *  - 返回的日期网格是 `from..to` **两端都含**（后端 `for (off = 0; off <= spanDays; off++)`）
 *    ⇒ 传 `D ~ D+1` 会多出 D+1 那一行 ⇒ 前端按自己要的末日**裁掉**。
 *  - 窗口上限 31 天（`spanDays > 30` ⇒ 后端抛错 ⇒ 真 400）⇒ 这里自己夹。
 */
const LOAD_RATE_MAX_DAYS = 30

/** 负荷率查询窗：与甘特时间轴同窗；`to` 多给 1 天（闭区间重叠口径），展示时按末日裁 */
const loadRateWindow = computed(() => {
  const from = dayjs(dateRange.value.from).startOf('day')
  const wantedLast = dayjs(dateRange.value.to).startOf('day')
  const maxLast = from.add(LOAD_RATE_MAX_DAYS - 1, 'day')
  const last = wantedLast.isAfter(maxLast) ? maxLast : wantedLast
  return {
    /** 请求用窗起 */
    from: from.format('YYYY-MM-DD'),
    /** 请求用窗止＝末日+1 天（否则命中不到末日的活） */
    to: last.add(1, 'day').format('YYYY-MM-DD'),
    /** 展示用末日（请求多出来的那一行要裁掉） */
    lastDay: last.format('YYYY-MM-DD'),
    /** 是否因为端点 31 天上限被截短 */
    clamped: wantedLast.isAfter(last)
  }
})

/** 负荷率行（裁掉请求多给的那一天，并按设备/日期排序） */
const loadRateRows = computed<ResourceLoadRowDto[]>(() => {
  const d = scheduleStore.resourceLoad
  if (!d) return []
  const from = loadRateWindow.value.from
  const last = loadRateWindow.value.lastDay
  return (d.rows ?? [])
    .filter((r) => {
      const day = String(r.businessDate).slice(0, 10)
      return day >= from && day <= last
    })
    .sort((a, b) => {
      const ra = a.resourceCode || a.resourceName || String(a.resourceId)
      const rb = b.resourceCode || b.resourceName || String(b.resourceId)
      if (ra !== rb) return ra.localeCompare(rb)
      return String(a.businessDate).localeCompare(String(b.businessDate))
    })
})

/** 设备筛选（编码/名称模糊；纯前端过滤，不重发请求） */
const loadRateKeyword = ref('')
/**
 * 部门筛选（2026-11-20 补；F1：5号位 r14322 起负荷行带部门三列）。
 *
 * ⚠️ 2026-11-25（PL1 裁「两列都出」）：本筛选按**设备归属部门**（行上 `departmentCode`）收窄；
 *   任务执行部门另有一个筛选（见 `loadRateExecDeptFilter`）⇒ 页面上两个下拉分开标注，不混。
 *
 * v0.2 P12「按 Domain→生产部门→设备资源→单个日期 查询、展示」⇒ 部门可筛。
 * 纯前端过滤（同一批行内筛选），**不重发请求**。
 */
const loadRateDeptFilter = ref('')
/**
 * 任务执行部门筛选（2026-11-25 补；PL1 两列都出 + PL2 甲多值投影）。
 *
 * 候选源＝当前窗口各行 `executingDepartments[]` 的去重并集（读面只给行内投影、不给部门字典）。
 * 命中语义：**一行含任一匹配的执行部门即入选**（一行可能跨多个执行部门 ⇒ 取「任一命中」）。
 */
const loadRateExecDeptFilter = ref('')
/**
 * 日期筛选（2026-11-23 补；v0.2 P12「可按日期/设备/部门查询」）。
 *
 * 行 = 设备×业务日（当前窗口内）；这里按 `businessDate` 在**同一批行内**收窄（与设备关键词/部门
 * 同法：纯前端过滤、不重发请求）。空 = 不限。取窗口外的日期 ⇒ 0 行（计数照实，不伪造）。
 */
const loadRateDateFilter = ref('')
/** 设备归属部门下拉选项（取自当前窗口的行；列表不显示内部 Id ⇒ 用部门名/编码） */
const loadRateDeptOptions = computed(() => {
  const map = new Map<string, string>()
  for (const r of loadRateRows.value) {
    const key = r.departmentCode || r.departmentName || ''
    if (!key) continue
    map.set(key, r.departmentName || r.departmentCode || key)
  }
  return [...map.entries()]
    .map(([value, label]) => ({ value, label }))
    .sort((a, b) => a.label.localeCompare(b.label, 'zh-Hans-CN'))
})
/** 任务执行部门下拉选项（PL2 甲多值投影的去重并集） */
const loadRateExecDeptOptions = computed(() => {
  const map = new Map<string, string>()
  for (const r of loadRateRows.value) {
    for (const d of r.executingDepartments ?? []) {
      const key = d.departmentCode || d.departmentName || ''
      if (!key) continue
      map.set(key, d.departmentName || d.departmentCode || key)
    }
  }
  return [...map.entries()]
    .map(([value, label]) => ({ value, label }))
    .sort((a, b) => a.label.localeCompare(b.label, 'zh-Hans-CN'))
})
const loadRateFiltered = computed(() => {
  const kw = loadRateKeyword.value.trim().toLowerCase()
  const dept = loadRateDeptFilter.value
  const execDept = loadRateExecDeptFilter.value
  const date = loadRateDateFilter.value
  return loadRateRows.value.filter((r) => {
    if (dept && (r.departmentCode || r.departmentName || '') !== dept) return false
    if (execDept) {
      const list = r.executingDepartments ?? []
      if (!list.some((d) => (d.departmentCode || d.departmentName || '') === execDept)) return false
    }
    if (date && String(r.businessDate).slice(0, 10) !== date) return false
    if (!kw) return true
    return `${r.resourceCode ?? ''} ${r.resourceName ?? ''} ${r.resourceId}`
      .toLowerCase()
      .includes(kw)
  })
})

const LOAD_RATE_PAGE_SIZE = 50
const loadRatePage = ref(1)
const loadRateTotalPages = computed(() =>
  Math.max(1, Math.ceil(loadRateFiltered.value.length / LOAD_RATE_PAGE_SIZE))
)
const loadRatePaged = computed(() => {
  const start = (loadRatePage.value - 1) * LOAD_RATE_PAGE_SIZE
  return loadRateFiltered.value.slice(start, start + LOAD_RATE_PAGE_SIZE)
})
watch(
  [loadRateKeyword, loadRateDeptFilter, loadRateDateFilter, () => loadRateRows.value.length],
  () => {
    loadRatePage.value = 1
  }
)

/** ①日历负荷率：**不适用 / 未判定 都不是 0**；0% 是「有可用小时、当日无排产」的明确零 */
function loadRateCalendarText(row: ResourceLoadRowDto): string {
  if (row.notApplicableReason) return '不适用'
  if (row.calendarLoadRatePct == null) return '未判定'
  return `${row.calendarLoadRatePct}%`
}

/** ①是「明确零」时的补充说明（有可用小时但当日没排产） */
function loadRateCalendarHint(row: ResourceLoadRowDto): string {
  if (row.notApplicableReason) return ''
  if (row.calendarLoadRatePct === 0 && row.scheduledHours === 0 && row.taskCount === 0) {
    return '当日无排产'
  }
  return ''
}

/** 日历依据：这一行用的是哪一级日历算出来的可用小时 */
const CALENDAR_SOURCE_LABELS: Record<string, string> = {
  Resource: '设备级',
  Department: '部门级',
  Factory: '工厂级'
}
function loadRateCalendarSourceText(row: ResourceLoadRowDto): string {
  const s = row.calendarSource
  if (!s) return '未提供'
  return CALENDAR_SOURCE_LABELS[s] ?? s
}

/** ③Setup 换型损失率：现无持久列 ⇒ 恒「未具备数据条件」（0号位 Q-b 裁定；不是 0、不是未提供） */
function loadRateSetupText(row: ResourceLoadRowDto): string {
  return row.setupLossRatePct == null ? '未具备数据条件' : `${row.setupLossRatePct}%`
}

/**
 * ③Setup 悬停全文（2026-12-02：把「为什么没数」讲清楚，别让人以为是页面缺陷）。
 *
 * 定因（后端源码 `ScheduleQueryService.GetResourceLoadAsync`）：`SetupHoursAvailable` **恒 false**
 *   —— 1号位 Solver 的换型时长**没有持久列**（`Task` 上只有 `SetupSource` 标签列）
 *   ⇒ ③ 的分子缺数据源；0号位 Q-b 裁：**禁读时重匹配 SetupRule、禁拿 Duration 代**
 *   ⇒ 本端点恒返回 `setupHours=null` / `setupLossRatePct=null`（**不是 0%**）。
 * ⇒ 这一列要出数，须等 1号位把换型时长落成持久列（已列 5号位回执）。
 */
function loadRateSetupTitle(row: ResourceLoadRowDto): string {
  if (row.setupLossRatePct != null) {
    return `Setup 换型损失率 ${row.setupLossRatePct}%（Setup ${row.setupHours ?? '未提供'} h ÷ 已排 ${row.scheduledHours} h）`
  }
  return '本列暂无数据：后端没有换型时长的持久列（1号位 Solver 产物未落库）⇒ 该率按裁定恒不计算（不代算、不拿时长代），不是 0%。'
}

/**
 * 计划Setup小时（2026-11-20 补；备案第 14 条）。
 *
 * ⚠️ `setupHours` 现**恒缺键**（Q-b 裁定：不代算）⇒ 显「未具备数据条件」，
 *   **不显 0 h**（0 会被读成「这天不用换型」）。
 */
function loadRateSetupHoursText(row: ResourceLoadRowDto): string {
  return row.setupHours == null ? '未具备数据条件' : `${row.setupHours} h`
}

/** 设备显示名（列表不显示内部 ID） */
function loadRateResourceText(row: ResourceLoadRowDto): string {
  const code = row.resourceCode
  const name = row.resourceName
  if (code && name) return `${code} ${name}`
  return code || name || `资源 #${row.resourceId}`
}

/** 部门显示名（2026-11-20；F1：缺键＝该设备无归属部门 ⇒ 显「未提供」） */
/**
 * 授权部门码集合（`/api/auth/me` 的 `departments`；**空 = 该维未配置 ⇒ 不标注**）。
 *
 * ⚠️ 2026-11-24：P12 负荷行的「部门」取的是**设备归属部门**（Resource→ProductionDepartment），
 *   而业务范围按**任务执行部门**（`Task.ProductionDepartmentId`）判定 ⇒ 会出现
 *   「设备归属部门不在授权范围、但它跑的是你部门的活」的行 ⇒ 显式标注，避免被误读成越权。
 */
const authorizedDeptCodes = computed(() => {
  const codes = apsAuth.dataScope.departmentCodes ?? []
  return new Set(codes.map((c: string) => (c ?? '').trim().toUpperCase()).filter(Boolean))
})

/** 非授权设备归属部门的标注后缀（授权维未配 / 取不到部门码 ⇒ 空串＝不标注） */
function deptScopeNote(departmentCode?: string | null): string {
  const code = (departmentCode ?? '').trim().toUpperCase()
  if (!code || authorizedDeptCodes.value.size === 0) return ''
  if (authorizedDeptCodes.value.has(code)) return ''
  return '（设备归属部门，不在你的授权范围）'
}

function loadRateDeptText(row: ResourceLoadRowDto): string {
  const name = row.departmentName || row.departmentCode || '未提供'
  return `${name}${deptScopeNote(row.departmentCode)}`
}

/**
 * 任务执行部门文案（2026-11-25 补；PL1 另立列 + PL2 甲 多值投影）。
 *
 * ⚠️ 与 `loadRateDeptText`（**设备归属部门**）是**两个不同事实**，页面上分列展示：
 *   - 设备归属部门＝`Resource.ProductionDepartmentId`（主数据，回答「这台设备归谁管」）；
 *   - 任务执行部门＝`Task.ProductionDepartmentId`（排产事实，回答「这批活是谁的」）。
 *   例：722-16 归 720HL、当日跑 722HL 的活 ⇒ 两列不同。
 * - 多值用「、」连接（后端已按任务数降序）；
 * - 空数组 + 当日有任务 ⇒ 「未提供」（读面未投影该键）；
 * - 空数组 + 当日无任务 ⇒ 「当日无排产」（真实状态，不是缺源）。
 */
function loadRateExecDeptText(row: ResourceLoadRowDto): string {
  const list = row.executingDepartments ?? []
  if (!list.length) return (row.taskCount ?? 0) > 0 ? '未提供' : '当日无排产'
  return list.map((d) => d.departmentName || d.departmentCode || '未提供').join('、')
}

/** 任务执行部门悬停全文（多值时给全，不截断） */
function loadRateExecDeptTitle(row: ResourceLoadRowDto): string {
  const list = row.executingDepartments ?? []
  if (!list.length) return ''
  return list
    .map(
      (d) =>
        `${d.departmentName || d.departmentCode || '未提供'}（${d.departmentCode ?? '无编码'}）`
    )
    .join('\n')
}

/** 部门级汇总一行（F1） */
interface LoadRateDeptSummaryRow {
  /** 部门名（无部门 ⇒ 「未归属部门」） */
  departmentName: string
  /** 部门编码（缺 = 未提供） */
  departmentCode?: string
  /** 该部门在当前筛选范围内的设备数 */
  deviceCount: number
  /** 已排工时合计（分子） */
  scheduledHours: number
  /** 可用日历小时合计（分母，**仅分母已判定**的行） */
  availableHours: number
  /** 部门日历负荷率（重算＝分子÷分母；分母为 0 ⇒ null） */
  loadRatePct: number | null
  /** 分母已判定的行数（用于分辨「可用 0 h」与「分母未判定」） */
  resolvedRowCount: number
  /** 未计入分母的行数（分母未判定 / 当日合法可用小时为 0） */
  excludedRowCount: number
}

/**
 * 部门级汇总（2026-11-20 补；F1）。
 *
 * ✅ v0.2 P12 原文：「**设备资源按设备分别计算**，部门级如需汇总只能以可信同口径的分子分母重算
 *   且不跨Domain，**不允许直接平均百分比**或把人工槽强制套设备率。」
 *   ⇒ 本表 = Σ已排工时 ÷ Σ可用日历小时（**重算**，不是各设备百分率求平均）。
 * ✅ 不跨Domain：本端点按单一 `planVersionId` 取数，其 `domainKey` 唯一 ⇒ 天然不跨域。
 * ✅ 只含**设备资源**行（人工槽不在此读面 ⇒ 不套设备率）。
 * ⚠️ **分母只认「已判定」的行**：行上 `notApplicableReason` 非空（当日合法可用小时=0 /
 *   未解析出合法 Calendar 窗口 / 设备被日历解析件剔除或无登记）⇒ 不进分母。
 * ⚠️ 但这些行的**已排工时仍计入分子**（真实排产负荷，不能因日历缺失就抹掉）
 *   ⇒ 若设备当日 OFF 却有排产，部门率会 >100%（如实反映超日历排产）。
 * ⚠️ 窗口被端点 31 天上限截短、或 `resourcesTruncated`（只回前 200 台设备）时，
 *   本表覆盖范围小于全域 ⇒ 页面须提示（见模板注释）。
 */
const loadRateDeptSummary = computed<LoadRateDeptSummaryRow[]>(() => {
  const acc = new Map<
    string,
    {
      name: string
      code?: string
      devices: Set<number>
      scheduled: number
      available: number
      resolved: number
      excluded: number
    }
  >()
  for (const r of loadRateFiltered.value) {
    const key = r.departmentCode || r.departmentName || ''
    let g = acc.get(key)
    if (!g) {
      g = {
        name: r.departmentName || r.departmentCode || '未归属部门',
        code: r.departmentCode,
        devices: new Set<number>(),
        scheduled: 0,
        available: 0,
        resolved: 0,
        excluded: 0
      }
      acc.set(key, g)
    }
    g.devices.add(r.resourceId)
    g.scheduled += r.scheduledHours ?? 0
    if (!r.notApplicableReason && (r.calendarAvailableHours ?? 0) > 0) {
      g.available += r.calendarAvailableHours ?? 0
      g.resolved += 1
    } else {
      g.excluded += 1
    }
  }
  const round1 = (n: number) => Math.round(n * 10) / 10
  return [...acc.values()]
    .map((g) => ({
      departmentName: g.name,
      departmentCode: g.code,
      deviceCount: g.devices.size,
      scheduledHours: round1(g.scheduled),
      availableHours: round1(g.available),
      loadRatePct: g.available > 0 ? round1((g.scheduled / g.available) * 100) : null,
      resolvedRowCount: g.resolved,
      excludedRowCount: g.excluded
    }))
    .sort((a, b) => b.scheduledHours - a.scheduledHours)
})

/** 部门级负荷率文案：分母未判定 ⇒ 「未判定」（**不显 0%**） */
function loadRateDeptRateText(row: LoadRateDeptSummaryRow): string {
  if (row.loadRatePct == null) return '未判定'
  return `${row.loadRatePct}%`
}

/* ===== 负荷率热力图（设备 × 业务日；2026-12-02 新增）=====
 *
 * 依据用户 2026-12-02 指示：
 *  ① 「深色图形含义不清，看不出表达什么，需要标注/改清楚；用『任务数』衡量不合理
 *      （拆批拆出上千个任务会失真），建议改成负荷率/工时的柱状推移（按天、按百分比），
 *      并明确统计周期口径」；
 *  ② 「资源负荷这个页不能混入人工资源：图形/列表里出现『未指定设备』『人工』，需要过滤，只保留设备」。
 *
 * 口径（与下方明细表**同一读面** `/resource-load`，不另起一套数）：
 *  - 行 = 设备（**只含设备**：人工槽行不进本图）；
 *  - 列 = 业务日（当前时间窗内的每一天）；
 *  - 色深 = ①**日历负荷率** = 当日已排工时 ÷ 当日可用日历小时（分母三级继承：设备 → 部门 → 工厂）。
 *  - 分母未判定（`notApplicableReason` 非空 / `calendarLoadRatePct` 缺键）⇒ **单独一种斜纹底**，
 *    **不显 0%**（0% 是「有可用小时、当日无排产」的明确零，两者是两件事，不可合并）。
 *  - ⛔ **不判超载**（超载告警定位待 0号位 裁）⇒ 色深到 100% 为止；>100% 只在数字里如实显示。
 */
interface LoadRateHeatCell {
  /** ①日历负荷率（缺键/null ⇒ 分母未判定） */
  rate: number | null
  /** 分母未判定的原因（后端原话，原样透出） */
  notApplicable: string | null
  /** 当日已排工时 */
  scheduledHours: number
  /** 当日可用日历小时（缺键 ⇒ 未提供） */
  availableHours: number | null
  /** ①分母**依据哪级日历**：`Resource` / `Department` / `Factory`（缺 ⇒ 未解析出） */
  calendarSource: string | null
  /** 当日排产任务条数 */
  taskCount: number
}

const loadRateHeatmap = computed(() => {
  const rows = new Map<string, { key: string; label: string; sub: string }>()
  const columns = new Set<string>()
  const cells = new Map<string, Map<string, LoadRateHeatCell>>()
  for (const r of loadRateFiltered.value) {
    const key = String(r.resourceId)
    const day = String(r.businessDate).slice(0, 10)
    columns.add(day)
    if (!rows.has(key)) {
      rows.set(key, {
        key,
        label: loadRateResourceText(r),
        sub: r.departmentName || r.departmentCode || ''
      })
    }
    let rowCells = cells.get(key)
    if (!rowCells) {
      rowCells = new Map()
      cells.set(key, rowCells)
    }
    rowCells.set(day, {
      rate: r.calendarLoadRatePct ?? null,
      notApplicable: r.notApplicableReason ?? null,
      scheduledHours: r.scheduledHours ?? 0,
      availableHours: r.calendarAvailableHours ?? null,
      calendarSource: r.calendarSource ?? null,
      taskCount: r.taskCount ?? 0
    })
  }
  return {
    columns: [...columns].sort(),
    rows: [...rows.values()].sort((a, b) => a.label.localeCompare(b.label, 'zh-Hans-CN')),
    cells
  }
})

/** 热力图表头：MM-DD + 星期 */
function loadRateColumnLabel(day: string): string {
  const d = dayjs(day)
  return `${d.format('MM-DD')}${['日', '一', '二', '三', '四', '五', '六'][d.day()]}`
}

/** 一格的悬停全文：分子/分母都摆出来（色深是什么意思，别让人猜） */
function loadRateCellTitle(rowKey: string, day: string): string {
  const cell = loadRateHeatmap.value.cells.get(rowKey)?.get(day)
  if (!cell) return `${day}：当日没有排产记录`
  const avail = cell.availableHours != null ? `${cell.availableHours} h` : '未提供'
  const rateText =
    cell.rate != null
      ? `日历负荷率 ${cell.rate}%`
      : cell.notApplicable
        ? `分母未判定（${cell.notApplicable}）`
        : '分母未判定（当日没有可用日历小时）'
  const empty = cell.rate === 0 && cell.taskCount === 0 ? '\n当日无排产' : ''
  // 日历依据＝分母取自哪一级（设备/部门/工厂三级继承的兜底结果）——用户要看得见兜底
  const src = cell.calendarSource
    ? (CALENDAR_SOURCE_LABELS[cell.calendarSource] ?? cell.calendarSource)
    : '未提供'
  return `${day}\n已排工时 ${cell.scheduledHours} h ÷ 可用日历小时 ${avail}\n${rateText}\n日历依据 ${src}\n当日任务数 ${cell.taskCount}${empty}`
}

/** 色深：0% 最浅 → 100% 最深；分母未判定 ⇒ 斜纹底（既不是 0%、也不是空白） */
function loadRateCellStyle(cell: LoadRateHeatCell | undefined): Record<string, string> {
  if (!cell) return {}
  if (cell.rate == null) {
    return {
      background:
        'repeating-linear-gradient(135deg, rgba(148,163,184,0.22) 0 6px, rgba(148,163,184,0.06) 6px 12px)',
      color: '#64748b'
    }
  }
  const ratio = Math.min(Math.max(cell.rate, 0), 100) / 100
  if (ratio <= 0) return {}
  return {
    background: `rgba(37, 99, 235, ${(0.08 + ratio * 0.62).toFixed(3)})`,
    color: ratio > 0.55 ? '#ffffff' : '#0f172a'
  }
}

/** 负荷率网格的**扁平单元格列表**（表头行 + 每台设备行） */
const loadRateGridCells = computed(() => {
  const { columns, rows, cells } = loadRateHeatmap.value
  const out: Array<{
    key: string
    kind: 'head' | 'label' | 'value'
    text: string
    sub?: string
    title?: string
    style?: Record<string, string>
  }> = []
  out.push({ key: 'head-label', kind: 'head', text: '设备' })
  for (const c of columns) {
    out.push({ key: `head-${c}`, kind: 'head', text: loadRateColumnLabel(c) })
  }
  for (const row of rows) {
    out.push({ key: `label-${row.key}`, kind: 'label', text: row.label, sub: row.sub })
    for (const c of columns) {
      const cell = cells.get(row.key)?.get(c)
      // 0% ＝「有可用小时、当日无排产」的明确零 ⇒ 格内留白（悬停给全），免得一屏全是 0%
      const isEmptyZero = cell?.rate === 0 && cell.taskCount === 0
      out.push({
        key: `cell-${row.key}-${c}`,
        kind: 'value',
        text: isEmptyZero ? '' : cell?.rate != null ? `${cell.rate}%` : '未判定',
        title: loadRateCellTitle(row.key, c),
        style: loadRateCellStyle(cell)
      })
    }
  }
  return out
})

/**
 * P12 → P04 回钻：点「设备 × 日期」这一行 ⇒ 回到**同一计划版本**的甘特图，
 * 窗口收到那一天、资源筛选收窄到这台设备（v0.2 §4 P12「点选设备×日期回到相同 PV 的 P04
 * 实际 Task/换型来源」）。
 *
 * ⚠️ 只改**本视图页自己的**筛选状态（窗口 / 资源多选 / 页签），不动版本
 *   —— 版本由页面顶部的版本选择器统一管，负荷率行不带版本 ⇒ 换版本会让两个读面打架。
 */
function drillLoadRowToGantt(row: ResourceLoadRowDto): void {
  const day = String(row.businessDate).slice(0, 10)
  const from = dayjs(day).startOf('day')
  // ⚠️ 2026-11-20 改口径（依据 5号位 2026-11-20 复函 F2 + 备案第 13 条）：
  //   甘特定位端点的 `to` 是**闭区间**（`<= to`），要写 `D 23:59:59`；
  //   `endOf('day')` 是 23:59:59.**999**（靠 wallClock 截秒才碰巧落到 23:59:59）⇒
  //   改成显式的 23:59:59，不再依赖格式化截断。
  const to = dayjs(day).hour(23).minute(59).second(59).millisecond(0)
  ganttWindow.value = {
    from: wallClock(from),
    to: wallClock(to),
    spanDays: 1
  }
  selectedResourceIds.value = [row.resourceId]
  viewTab.value = 'gantt'
}

/** 负荷率取数（切版本 / 切窗口 / 换资源筛选时与甘特两链一起重取） */
function loadLoadRate(): void {
  const w = loadRateWindow.value
  void scheduleStore.loadResourceLoad({
    from: w.from,
    to: w.to,
    resourceIds: selectedResourceIds.value
  })
}

/* ===== P11 MES 衔接清单（只读；5号位 2026-11-17 复函B6 / r14259；矩阵 B6）=====
 *
 * 落位：v0.2 §1.2 落位表「P11 = 生产排程工作空间 MES 衔接入口/Tab」⇒ 就在本页加页签，不另建页。
 *
 * **三层状态一行给全，互不冒充**（0号位 Q-d 第四项）：
 *   ① APS 下发层（TaskDispatch 原词表分桶；「其它」桶＝建单中 + 未来新码，**不是失败**）
 *   ② MES 工单层（工单号 + 四词表状态；批内多工单**不合并**）
 *   ③ MES 报工层（数量 + `reported` 位；`reported=false` ⇒ **未判定**，不是零报工）
 *
 * ⚠️ dev 尚未部署 r14259（2026-11-17 实测 404）⇒ 现在切到该页签只会看到「取不到」的诚实提示，
 *   **不写桩、不用别处端点拼**。
 */
const mesStore = useMesStatusStore()

/** 面板筛选（服务端筛选，提交后生效；与甘特工具栏筛选是两套） */
const mesKeyword = ref('')
const mesPiNo = ref('')
const mesWorkOrderNo = ref('')
const mesDispatchStatus = ref('')
/** 阶段 / 生产部门筛选（v0.2 §4.11.3「查询：…生产部门…Stage/工序…」；后端已支持 `stageCodes`/`departmentCodes`） */
const mesStages = ref<string[]>([])
const mesDepartments = ref<string[]>([])
/**
 * MES 工单状态多选（四词表；2026-11-29 补，5号位 11-23 键面清单 §一.10「P11 H3 筛选」）。
 *
 * ⚠️ 批内**任一工单**命中即入选（不是「全部工单都要命中」）。
 */
const mesWorkOrderStatuses = ref<string[]>([])
/**
 * 设备多选（2026-11-29 补，同上：`resourceIds` = 设备 Id 逗号串）。
 *
 * ⚠️ 生效时**人工槽行整侧退出**（设备过滤器不误显人工行）⇒ 选项只列**设备**
 *   （`resourceKind === 'EQUIPMENT'`），人工槽不进这个筛选。
 * 选项取**本页甘特体已见过的设备**（MES 读面不给设备字典，同「取已加载行去重」口径）。
 */
const mesDeviceIds = ref<number[]>([])
/** 可选设备（编码 + 名称；列表不显示内部 Id） */
const mesDeviceOptions = computed(() =>
  knownResources.value
    .filter((r) => r.resourceKind === 'EQUIPMENT')
    .map((r) => ({ id: r.resourceId, label: resourceCodeNameParts(r).join(' ') }))
)

/** 阶段选项：取已加载批行的去重 `stageCode`（读面不给字典 ⇒ 与 P05 同法，只反映已加载到的阶段） */
const mesStageOptions = computed<string[]>(() => {
  const set = new Set<string>()
  for (const r of mesStore.rows) if (r.stageCode) set.add(r.stageCode)
  return [...set].sort()
})
/** 生产部门选项：取已加载批行的去重 `deptCode`（读面只给部门码，不给部门名） */
const mesDepartmentOptions = computed<string[]>(() => {
  const set = new Set<string>()
  for (const r of mesStore.rows) if (r.deptCode) set.add(r.deptCode)
  return [...set].sort()
})

/** 计划窗（与甘特时间轴同窗同源；`to` 为右开轴末端） */
const mesWindow = computed(() => ({ from: dateRange.value.from, to: dateRange.value.to }))

/** 服务端命中批数（取不到 ⇒ 「未提供」，**不用本页条数顶替**） */
const mesTotalText = computed(() => (mesStore.total === null ? '未提供' : String(mesStore.total)))
/** 本页已加载批数（≠ 总数） */
const mesLoadedCount = computed(() => mesStore.rows.length)

/** 取 P11 清单（服务端分页） */
function loadMesStatus(): void {
  const id = currentVersionId.value
  if (id === null) return
  mesRefreshedAt.value = dayjs().format('YYYY-MM-DD HH:mm:ss')
  void mesStore.load(id, mesWindow.value)
}

/* ===== P11 顶部四项（v0.2 §4.11.3）=====
 * ① 授权生产部门 / Domain ② 当前正式 ACTIVE 版本 ③ MES 事实最新同步时间
 * ④ 页面刷新时间 —— **与夜间计算 Cutoff 分别注明**（数据截至 ≠ 源系统更新时间 ≠ 页面刷新）。
 */

/** 当前正式生效版本（版本码 + 所属域；取不到显「未提供」） */
const mesCurrentVersionText = computed(() => {
  const v = versions.value.find((x: PlanVersionSummaryDto) => x.id === currentVersionId.value)
  if (!v) return '未提供'
  const label = v.domainKey ? domainStore.label(v.domainKey) : ''
  return label ? `${v.versionCode}（${label}）` : v.versionCode
})

/** 授权生产部门 / 排程域（空数组 = 该维度未限制 ⇒ 显「全部」） */
const mesScopeText = computed(() => {
  const s = apsAuth.dataScope
  const dept = s.departmentCodes.length ? s.departmentCodes.join('、') : '全部'
  const doms = s.domainKeys.length
    ? s.domainKeys.map((d) => domainStore.label(d)).join('、')
    : '全部'
  return `生产部门 ${dept} ｜ 排程域 ${doms}`
})

/** 页面刷新时间（本页最后一次取数时刻；不是源系统更新时间） */
const mesRefreshedAt = ref('')

/** 提交筛选 ⇒ 回第一页并重取 */
function applyMesFilter(): void {
  mesStore.setFilter({
    keyword: mesKeyword.value.trim(),
    piNo: mesPiNo.value.trim(),
    workOrderNo: mesWorkOrderNo.value.trim(),
    dispatchStatus: mesDispatchStatus.value,
    stageCodes: mesStages.value.join(','),
    departmentCodes: mesDepartments.value.join(','),
    workOrderStatuses: mesWorkOrderStatuses.value.join(','),
    resourceIds: mesDeviceIds.value.join(',')
  })
  loadMesStatus()
}

/** 换页（服务端分页，页码与筛选绑定） */
function onMesPageChange(p: number): void {
  mesStore.pageIndex = p
  loadMesStatus()
}

/** 展开批 ⇒ 取批内工序行（一次只展开一批） */
function onMesExpandChange(row: MesStatusBatchRowDto, expanded: unknown): void {
  const isOpen = Array.isArray(expanded)
    ? expanded.some((r) => (r as MesStatusBatchRowDto)?.taskNo === row.taskNo)
    : expanded === true
  if (!isOpen) {
    if (mesStore.batchTaskNo === row.taskNo) mesStore.closeBatch()
    return
  }
  const id = currentVersionId.value
  if (id === null || !row.taskNo) return
  void mesStore.loadBatch(id, row.taskNo)
}

/** ①下发层计数（后端 int 计数：0 是**明确零**，合法显示；缺键才「未提供」） */
function mesCount(v: number | undefined | null): string {
  return typeof v === 'number' ? String(v) : '未提供'
}

/**
 * ③报工层三态（**NULL＝未知**，0号位 §0.2 ②）：
 *  - `reported=false` ⇒ 快照里没有该 (Run,PI,Stage) 行 ⇒ 各量**未判定**（不是零报工）
 *  - `reported=true` 但该量缺键 ⇒ **未提供**
 *  - `reported` 缺键 ⇒ **未提供**
 */
function mesReportQty(
  row: MesStatusBatchRowDto,
  key: 'goodQty' | 'scrapQty' | 'reworkQty' | 'remainingQty'
): string {
  if (row.reported === false) return '未判定'
  if (row.reported !== true) return '未提供'
  const v = row[key]
  return v == null ? '未提供' : String(v)
}

/**
 * 批内工序行的报工量：**没有 reported 位**（工序级口径）⇒ 缺行＝null＝**未判定**
 * （后端 DTO 契约注：报工侧「可缺=未判定」）。
 */
function mesOpQty(v: number | null | undefined): string {
  return v == null ? '未判定' : String(v)
}

/**
 * 时间显示：**按后端原值直显，不做时区换算**。
 * ⚠️ r14259 契约未声明这批时间的时区口径（`ScheduleRun.DataCutoffTime` 是 APS 本地墙钟，
 *   MES 快照的 `SourceUpdatedAt`/`LastReportTime` 由库内 SP 从 MES 源灌入）⇒ 我方不替后端
 *   做位移（位移错了就是错 8 小时）。同一口径四列并排，用户可横向对照。
 */
function mesTime(v: string | null | undefined): string {
  if (!v) return '未提供'
  return formatLocalDateTimeSec(v)
}

/** 取数失败 ⇒ 大白话（不把后端 message 直抛给用户；原始信息留在悬停里） */
function mesErrorText(msg: string): string {
  if (/404|not\s*found|未找到/i.test(msg)) {
    return '后端还没有上线这个读面，暂时读不到 MES 衔接信息'
  }
  if (/401|unauthorized|登录|token/i.test(msg)) return '登录状态已过期，请重新登录后再看'
  if (/403|forbidden|无权|越权/i.test(msg)) return '当前账号没有查看这个版本 MES 信息的权限'
  if (/timeout|超时/i.test(msg)) return '请求超时，请稍后重试'
  return '读取失败，请稍后重试'
}

/** 面板顶部告警（取数失败 / 越权 / 版本不存在，三态互斥） */
const mesAlert = computed<{ type: 'error' | 'warning'; text: string } | null>(() => {
  if (mesStore.error) return { type: 'error', text: mesErrorText(mesStore.error) }
  if (mesStore.scopeDenied) {
    return { type: 'warning', text: '这个计划版本不在你的数据范围内，看不到 MES 衔接信息' }
  }
  if (mesStore.versionExists === false) {
    return { type: 'warning', text: '这个计划版本不存在，换一版看看' }
  }
  return null
})

/* ===== 任务详情 Drawer ===== */
const drawerVisible = ref(false)
const selectedTaskId = ref<number | null>(null)
const selectedTask = computed<GanttTaskDto | null>(() => {
  if (selectedTaskId.value === null) return null
  return ganttData.value?.tasks.find((t) => t.taskId === selectedTaskId.value) ?? null
})

/**
 * A5 单任务详情读面（5号位 2026-11-16 矩阵 A5 / r14237）
 *
 * `GET /api/schedule/task/{taskId}` —— P06 与 P04/P05 **共享同一详情组件**（v0.2 落位表），
 * 所以抽屉不能只靠甘特体：P05 清单是服务端分页，行常常不在已加载的甘特体里
 * ⇒ 详情必须走 A5 取，不能靠「在甘特体里找得到吗」来判断。
 *
 * ⚠️ **三态分报，禁混**（后端 `GetTaskDetailAsync`）：
 *  - `found=false` ⇒ 该 taskId **不存在**（不是无权限）
 *  - `found=true && scopeDenied=true` ⇒ 任务**存在但越权**（域/部门范围不足）
 *  - `found=true && scopeDenied=false` ⇒ 可读
 */
type TaskDetailState = 'LOADING' | 'ERROR' | 'NOT_FOUND' | 'DENIED' | 'OK'
const taskDetailState = ref<TaskDetailState>('LOADING')
const taskDetail = ref<TaskDetailResultDto | null>(null)
const taskDetailError = ref<string | null>(null)
let taskDetailAbort: AbortController | null = null

/** A5 行（服务端读面）；A5 不可读时整块不渲染，不拿甘特体顶替 */
const detailRow = computed<TaskListItemDto | null>(() => taskDetail.value?.task ?? null)

/** P06 计划状态是否「已知码」（决定用有色标签还是中性原码标签；缺键/空串 → 未提供） */
const detailStatusKnown = computed(
  () =>
    !!detailRow.value?.status &&
    TASK_STATUS_LABELS[detailRow.value.status as TaskStatus] !== undefined
)

/** 排程域：A5 顶层优先，甘特体兜底（两个读面都有该字段） */
const detailDomainKey = computed<string | null>(
  () => taskDetail.value?.domainKey ?? selectedTask.value?.domainKey ?? null
)

/** 订单份额：A5 逐行全量；`sharesProvided=false` = 后端未下发（≠ 无份额记录） */
const detailShares = computed<TaskShareDetailDto[]>(() => taskDetail.value?.shares ?? [])
const detailSharesProvided = computed<boolean>(() => taskDetail.value?.sharesProvided === true)

/** 抽屉标题的任务号：A5 行优先、甘特体兜底 */
const drawerTaskNo = computed<string | null>(
  () => detailRow.value?.taskNo ?? selectedTask.value?.taskNo ?? null
)

/** 版本身份四件（矩阵 A5：versionCode / domainKey / planVersionStatus / dataCutoffTime） */
const detailVersionCode = computed<string | null>(() => taskDetail.value?.versionCode ?? null)
const detailVersionStatus = computed<PlanVersionStatus | null>(
  () => taskDetail.value?.planVersionStatus ?? null
)
const detailDataCutoffTime = computed<string | null>(() => taskDetail.value?.dataCutoffTime ?? null)

/**
 * P06 H4 Run 身份（5号位-2026-11-23《键名逐字清单》§一.9 键 #9）
 *
 * ⚠️ **无源 Run ⇒ 三键整键省略** ⇒ 显「未提供」，
 *   **禁拿计划版本号顶替 Run**（PV 不再是 Run 的唯一代理）。
 */
const detailSourceRunText = computed<string | null>(() => {
  const id = taskDetail.value?.sourceRunId
  return id != null ? `Run #${id}` : null
})
const detailRunTypeText = computed<string | null>(() => {
  const t = taskDetail.value?.sourceRunType
  if (!t) return null
  return RUN_TYPE_LABEL[t as RunType] ?? t
})
const detailRunTriggerText = computed<string | null>(() => {
  const b = taskDetail.value?.runTriggeredBy
  return b ? triggerSourceLabel(b) : null
})

/**
 * P06 H3 MES 实际执行（键名清单 §一.9 键 #8）：**逐项独立三态**
 *
 * ⚠️ `mesReported=false` ＝ 该运行有效但**报工数为零** ⇒ 各量**未判定**，
 *   **不等于「未开工」**（UI-22：下发态 ≠ 执行态）。
 * ⚠️ `mesReported` 整键省略 ＝ **无源运行未提供** ⇒ 各量「未提供」（不是「未报工」）。
 * ⚠️ `mesWorkOrderStatus` 缺键 ⇒ 「未提供」，**不拿 `mesDispatchStatus`（下发态）冒充**。
 */
const detailMesRows = computed(() => {
  const d = taskDetail.value
  if (!d) return []
  const reported = d.mesReported
  const qty = (v: number | null | undefined): string => {
    if (reported === false) return '未判定'
    if (reported !== true) return '未提供'
    return v == null ? '未提供' : String(v)
  }
  return [
    {
      label: 'MES 工单状态',
      value: d.mesWorkOrderStatus
        ? mesWorkOrderStatusLabel(d.mesWorkOrderStatus)
        : '未提供（后端未投影工单状态）'
    },
    {
      label: '报工状态',
      value:
        reported === true
          ? '有报工'
          : reported === false
            ? '本次运行无报工（未判定，不等于未开工）'
            : '未提供（无源运行未提供）'
    },
    { label: '报工计划量', value: qty(d.mesPlannedQtyReported) },
    { label: '报工良品量', value: qty(d.mesGoodQty) },
    { label: '报工报废量', value: qty(d.mesScrapQty) },
    { label: '报工返工量', value: qty(d.mesReworkQty) },
    { label: '剩余量', value: qty(d.mesRemainingQty) },
    {
      label: '最近报工时间',
      value:
        reported === true && d.mesLastReportTime
          ? formatLocalDateTimeSec(d.mesLastReportTime)
          : '未提供'
    }
  ]
})

function detailErrorText(err: unknown): string {
  const msg = (err as { message?: string } | null)?.message
  return typeof msg === 'string' && msg ? msg : '未知错误'
}

/** 拉 A5 详情（切任务时中止上一次；中止的旧响应不写状态） */
async function loadTaskDetail(taskId: number): Promise<void> {
  taskDetailAbort?.abort()
  const ctrl = new AbortController()
  taskDetailAbort = ctrl
  taskDetailState.value = 'LOADING'
  taskDetail.value = null
  taskDetailError.value = null
  try {
    const res = await scheduleApi.getTaskDetail(taskId, ctrl.signal)
    if (ctrl.signal.aborted) return
    taskDetail.value = res
    if (res.found === false) taskDetailState.value = 'NOT_FOUND'
    else if (res.scopeDenied === true) taskDetailState.value = 'DENIED'
    else taskDetailState.value = 'OK'
  } catch (err) {
    if (ctrl.signal.aborted) return
    taskDetailState.value = 'ERROR'
    taskDetailError.value = detailErrorText(err)
  }
}

/** 换型时间来源标签（A5 行优先、甘特体兜底；未知值降级原样显示，不查表硬取） */
const selectedSetupSourceMeta = computed(() =>
  setupSourceMetaOf(detailRow.value?.setupSource ?? selectedTask.value?.setupSource)
)

/**
 * TaskShare 区块标题（审核 B-02 三态）：
 * 1 条 ⇒ 本任务由 1 个订单承接；多条 ⇒ 共担；0 条 ⇒ 「无份额记录」。
 * 措辞只说后端给的事实，不替后端断言「单订单任务」或「共担」。
 *
 * ⚠️ 2026-11-17 起数据源换成 **A5 `shares[]`（逐行全量）**，不再用甘特体的 `taskShare`
 *   —— 两边是同一事实的两个读面，混排会成两套口径。
 */
const taskShareTitle = computed(() => {
  const n = detailShares.value.length
  if (n === 0) return '订单份额'
  if (n === 1) return '订单份额 — 本任务由 1 个订单承接'
  return `订单份额 — 一个任务承接 ${n} 个订单`
})

/* ===== 订单关联（顶层订单）—— 2026-12-02 新增 =====
 *
 * 依据用户 2026-12-02 指示：「详情需补充订单信息：订单号、订单数量、型号、客户交期；
 * 并给出顶层订单关联/标记，用于区分『必须严守的关联顶层订单』和『自己补库单』；
 * 标记语义要与『需求供给』一致」。
 *
 * ✅ **语义与 P07 需求供给页一致**：「顶层订单」＝**根订单**（客户订单 SALES_ORDER /
 *   生产指示 PRODUCTION_INSTRUCTION），需求供给页列的就是这个（`rootOrderNo` + 订单类型）。
 *   - **关联顶层订单** ⇒ 这条任务的量被某个顶层订单占用 ⇒ **必须严守**（不能挪去补别的库）；
 *   - **自己补库单** ⇒ 不属于任何顶层订单，可以按需补。
 *
 * ⚠️ **三个读面，优先级固定**（2026-12-02 第三轮，R3 已落码）：
 *  ① A5 `shares[]` 的 `rootOrderNo`（逐行全量；**权威读面**，共享任务多根订单逐行给）；
 *  ② **A5 任务行的 `rootOrderNo`**（R3 新增；清单/详情读面都带）——多根时为 null、`rootOrderCount`>1；
 *  ③ 甘特体 `rootOrderNo` / `orderNo`（**只在**「这条任务恰好在已加载的甘特数据里」时才有 ⇒ 兜底）。
 *  取不到就说「未提供」，**不拿物料号/任务号顶替订单号**。
 * ⚠️ **多根不择一**：后端多根时给 null + `rootOrderCount`>1 ⇒ 前端只说「N 个根订单共担」，
 *   **不挑一个显示**（挑一个＝冒充唯一需求来源）。
 * ✅ **订单数量 / 订单侧型号 R3 已落码**（A5 详情 `orderQuantity` / `orderMaterialCode` / `orderMaterialName`）
 *   ⇒ 分别给，**不拿任务侧数字顶替订单侧**。
 */
const detailRootOrderNos = computed<string[]>(() => {
  const fromShares = detailShares.value
    .map((s) => (s.rootOrderNo ?? '').trim())
    .filter((s) => s !== '')
  const uniq = [...new Set(fromShares)]
  if (uniq.length) return uniq
  const rowRoot = (detailRow.value?.rootOrderNo ?? '').trim()
  return rowRoot ? [rowRoot] : []
})

/**
 * 顶层订单**个数**（R3 `rootOrderCount`；0 = 无根订单，1 = 有，>1 = 多根）。
 *
 * ⚠️ 取值顺序：A5 任务行 → 甘特行（两处都是后端给的同一权威位）。
 */
const detailRootOrderCount = computed<number>(() => {
  const fromRow = detailRow.value?.rootOrderCount
  if (fromRow != null) return fromRow
  return selectedTask.value?.rootOrderCount ?? 0
})

/** 顶层订单关联标记（三态；不替后端断言） */
const detailOrderBinding = computed<{
  text: string
  tagType: 'danger' | 'info' | 'warning'
  hint: string
}>(() => {
  const multi = detailRootOrderCount.value > 1
  if (multi) {
    return {
      text: '必须严守：关联顶层订单（多个共担）',
      tagType: 'danger',
      hint: `这条任务的量被 ${detailRootOrderCount.value} 个顶层订单共担（后端不择一），不能挪去补别的库`
    }
  }
  if (detailRootOrderNos.value.length) {
    return {
      text: '必须严守：关联顶层订单',
      tagType: 'danger',
      hint: '这条任务的量被上面的顶层订单占用，不能挪去补别的库'
    }
  }
  if (detailSharesProvided.value) {
    return {
      text: '自己补库单（未关联顶层订单）',
      tagType: 'info',
      hint: '后端份额表里没有根订单 ⇒ 这条不属于任何顶层订单'
    }
  }
  if ((selectedTask.value?.orderNo ?? '').trim()) {
    return {
      text: '关联顶层订单（取自甘特视图）',
      tagType: 'warning',
      hint: '后端未下发订单份额数据，只能拿到甘特体的主订单'
    }
  }
  return {
    text: '未提供（读面未下发订单份额数据）',
    tagType: 'info',
    hint: ''
  }
})

/**
 * 所属订单号（**任务所属订单**，与「顶层订单」不是一回事）。
 *
 * 优先级：A5 详情 `orderNo`（R3 已落码，按 `Task.OrderId` 直读 `[Order]`）→ 甘特体 `orderNo`（兜底）。
 * ⚠️ **不与顶层订单号混显**：顶层订单＝根订单（`shares[].rootOrderNo` / `rootOrderNo`）。
 */
const detailOwnOrderNo = computed<string>(() => {
  const a5 = (taskDetail.value?.orderNo ?? '').trim()
  if (a5) return a5
  return (selectedTask.value?.orderNo ?? '').trim()
})

/** 客户交期（**甘特读面**；任务不在已加载的甘特数据里 ⇒ 取不到，如实说未提供） */
const detailDueDateText = computed<string>(() => {
  const d = selectedTask.value?.customerDueDate
  return d ? formatUtcDate(d) : '未提供（该任务不在已加载的甘特数据里）'
})

/** 型号（**任务侧物料**；任务侧与订单侧**分别给**，不互相顶替） */
const detailModelText = computed<string>(() => {
  const code = detailRow.value?.materialCode
  const name = detailRow.value?.materialName
  if (code && name) return `${code} ${name}`
  return code || name || '未提供'
})

/**
 * 型号（**订单侧**，R3 已落码：A5 详情 `orderMaterialCode` / `orderMaterialName`）。
 *
 * ⚠️ 与任务侧物料**分别给**：订单要生产的东西 ≠ 这道工序在做的那个料。
 * ⚠️ A5 详情端点若报 500（后端订单侧投影取了一个库里没有的列）⇒ 取不到就如实说未提供。
 */
const detailOrderModelText = computed<string>(() => {
  const code = taskDetail.value?.orderMaterialCode?.trim()
  const name = taskDetail.value?.orderMaterialName?.trim()
  if (code && name) return `${code} ${name}`
  return code || name || '未提供'
})

/**
 * 订单数量（2026-12-02；**R3 已落码**：A5 详情 `orderQuantity`＝`[Order].Quantity`）。
 *
 * ⚠️ 这是**订单的需求净量**，与任务侧「计划数量」（`task.quantity`＝这条工序的净需求）
 *   是**两个数** ⇒ **禁拿任务侧计划数量顶替订单数量**。
 */
const detailOrderQtyText = computed<string>(() => {
  const q = taskDetail.value?.orderQuantity
  return q == null ? '未提供（后端未下发订单数量）' : String(q)
})

/**
 * 按订单号**反查**（2026-12-02）：把订单号写进甘特工具栏的搜索框并切回甘特图。
 *
 * ⚠️ 订单定位是**服务端过滤**（甘特端点 `orderNo` 模糊 EXISTS，覆盖整个计划版本，
 *   不受已加载条数影响）⇒ 反查能查到「这一版里这张订单的全部任务」，不只已加载的那几条。
 * ⚠️ 2026-12-02：订单定位框已并入关键词框 ⇒ 这里同时写 `keyword`（框里看得见）
 *   与 `serverOrderNo`（服务端按订单号过滤）。
 */
function lookupByOrderNo(orderNo: string): void {
  const no = orderNo.trim()
  if (!no) return
  keyword.value = no
  serverOrderNo.value = no
  viewTab.value = 'gantt'
  closeDrawer()
}

/** 当前 Task 关联的资源（用于展示 Resource Down / 不可用窗口） */
const selectedResource = computed(() => {
  const t = selectedTask.value
  if (!t?.resourceId) return null
  return ganttData.value?.resources.find((r) => r.resourceId === t.resourceId) ?? null
})

/** 当前 Task 的 plannedStart/End 与资源的 unavailableWindows 是否有交集（轻量客户端判定） */
const resourceImpactsSelected = computed(() => {
  const t = selectedTask.value
  const r = selectedResource.value
  if (!t?.plannedStartTime || !t?.plannedEndTime || !r?.unavailableWindows?.length) return []
  const tStart = new Date(t.plannedStartTime).getTime()
  const tEnd = new Date(t.plannedEndTime).getTime()
  return r.unavailableWindows.filter((w) => {
    const wStart = new Date(w.from).getTime()
    const wEnd = new Date(w.to).getTime()
    return wStart < tEnd && wEnd > tStart
  })
})

/**
 * Section 11：当前 Task 根因按 issueCategory 分组（数据问题 / 排程问题）
 *  - 文档第 11 节硬约束：数据问题与排程问题要分开显示
 *  - 仅展示后端下发的 ScheduleExplanationFact，前端不计算
 *  - 2026-10-31：后端 r13982 起 `delayReasons` 只带 reasonCode / severity / impactHours，
 *    **没有 issueCategory**（`ScheduleExplanationFact` 无该列，后端本期缺键）
 *    ⇒ 未分类的根因落「其他根因」桶照常出行；否则两个分类桶都空 ⇒ 整块根因区渲染成空白。
 */
const explanationReasonsByCategory = computed<{
  DATA_ISSUE: NonNullable<GanttTaskDto['delayReasons']>
  SCHEDULING_ISSUE: NonNullable<GanttTaskDto['delayReasons']>
  OTHER: NonNullable<GanttTaskDto['delayReasons']>
}>(() => {
  const reasons: GanttTaskDelayReason[] = selectedTask.value?.delayReasons ?? []
  const dataIssue = reasons.filter((r) => r.issueCategory === 'DATA_ISSUE')
  const schedulingIssue = reasons.filter((r) => r.issueCategory === 'SCHEDULING_ISSUE')
  const other = reasons.filter(
    (r) => r.issueCategory !== 'DATA_ISSUE' && r.issueCategory !== 'SCHEDULING_ISSUE'
  )
  // SCHEDULING_ISSUE 内部按 severity 倒序：ERROR > WARN > INFO（冻结 :4938 三值）
  const sevOrder = { ERROR: 3, WARN: 2, INFO: 1 } as const
  const sortBySeverity = (a: GanttTaskDelayReason, b: GanttTaskDelayReason) =>
    sevOrder[b.severity] - sevOrder[a.severity]
  dataIssue.sort(sortBySeverity)
  schedulingIssue.sort(sortBySeverity)
  other.sort(sortBySeverity)
  return { DATA_ISSUE: dataIssue, SCHEDULING_ISSUE: schedulingIssue, OTHER: other }
})

/**
 * 空态判据用「实际可渲染的根因行数」，不用 `delayReasons?.length`：
 * 两者当前相等（每条根因都落进三个桶之一），但同一来源才不会被将来的分桶改动带偏。
 */
const explanationRenderedReasonCount = computed(
  () =>
    explanationReasonsByCategory.value.DATA_ISSUE.length +
    explanationReasonsByCategory.value.SCHEDULING_ISSUE.length +
    explanationReasonsByCategory.value.OTHER.length
)

/**
 * 任务条标签：「工序|生产指示号」。
 *
 * ⚠️ 条内宽度有限（短任务只有几十像素）⇒ 条上**仍只显工序码**，
 *   工序名/阶段放左表首列（`gridLabelOf`）与悬浮提示卡。
 *
 * 2026-11-06 工厂口径：订单号在车间窗口里常常整片相同（实测版本 999428 的 8000 条任务
 * 只有 1 个订单号），写在条上等于零信息；生产指示号才是班组对单/报工用的执行身份
 * （同版本 7814 条有值、985 个不同值）。订单号改到悬停里看。
 */
function barLabelOf(t: GanttTaskDto): string {
  const instruction = t.mtS_InstructionNo?.trim()
  return `${t.operationCode}${instruction ? '|' + instruction : ''}`
}

/**
 * 左表首列标签（2026-12-02 改版；**第三轮**：工序名改后端直给优先）：「**工序名(工序码)·阶段|生产指示号 | 物料编码**」。
 *
 * - **工序名**：名在前、码在后（与悬停卡、清单同一口径）。名只从**可证来源**取
 *   （**甘特读面自带 `operationName`（R1 已落码）** → 清单 taskId 精确命中 → 三元键命中）
 *   ⇒ 取不到**只显工序码**，**不猜译名、不拿别的物料的名顶替**。
 * - **阶段**：优先后端 `stageName`（R1），回落**全站唯一**字典 `stageLabelOf`
 *   （冻结 07 §1.9 StageDict；未收录码原样透出）。
 *   ⚠️ 阶段**不是 BOM 层级**（BOM 层级不在任务读面，5号位 R7 已定：
 *     层级走**层①结构树 `/bom-structure`**，任务页只看本单工艺链），
 *     这里只是把「这条任务是哪个阶段」摆到明面上，别当层级用。
 * - 物料不再单列（列宽让给首列）；放不下时用原生 title 悬停看全文（组件统一处理）。
 */
function gridLabelOf(t: GanttTaskDto): string {
  const name = operationNameOf(t)
  const op = name ? `${name}(${t.operationCode})` : `${t.operationCode ?? ''}`
  const stage = stageNameOf(t)
  const head = stage ? `${op}·${stage}` : op
  const instruction = t.mtS_InstructionNo?.trim()
  const material = t.materialCode?.trim()
  const mid = instruction ? `${head}|${instruction}` : head
  return material ? `${mid} | ${material}` : mid
}

/* ===== P5 §12 看板提示：扫所有任务，计算受设备故障影响的 ID 集合 =====
 * 文档第 12 节：故障事实 → ImpactAssessment → ScheduleExplanationFact → RescheduleRecommendation → 看板提示
 * 实现思路：
 *  - 对每个 Task，按 resourceId 找对应的 Resource
 *  - 如果 Task 时间窗与 Resource.unavailableWindows 任一窗口相交，则该 Task 算受影响
 *  - 结果传给 DhxGantt 的 :highlight-task-ids，wrapper 自动给任务条加 dhx-task-impacted class
 *    （CSS 黄色 box-shadow 圈，已写好在 wrapper 里）*/
const impactedTaskIds = computed<number[]>(() => {
  const data = ganttData.value
  if (!data) return []
  const resourceMap = new Map(data.resources.map((r) => [r.resourceId, r]))
  const ids: number[] = []
  for (const t of data.tasks) {
    if (!t.plannedStartTime || !t.plannedEndTime) continue
    const r = resourceMap.get(t.resourceId ?? -1)
    if (!r?.unavailableWindows?.length) continue
    const tStart = new Date(t.plannedStartTime).getTime()
    const tEnd = new Date(t.plannedEndTime).getTime()
    const hit = r.unavailableWindows.some((w) => {
      const wStart = new Date(w.from).getTime()
      const wEnd = new Date(w.to).getTime()
      return wStart < tEnd && wEnd > tStart
    })
    if (hit) ids.push(t.taskId)
  }
  return ids
})

/** 受影响任务的精简信息（taskId + taskNo + 资源 code），供 KPI Tooltip 展示 */
const impactedTaskList = computed(() => {
  const data = ganttData.value
  if (!data) return []
  const resourceMap = new Map(data.resources.map((r) => [r.resourceId, r]))
  const set = new Set(impactedTaskIds.value)
  return data.tasks
    .filter((t) => set.has(t.taskId))
    .map((t) => ({
      taskId: t.taskId,
      taskNo: t.taskNo,
      resourceCode: resourceMap.get(t.resourceId ?? -1)?.resourceCode ?? '-'
    }))
})

/** P5 §12 受影响订单：点击 KPI 数字切换只看受影响任务 */
const filterImpactedOnly = ref(false)

/** 把"只看受影响"过滤器合进 filteredTasks
 *  ⚠️ 入参/返回值写死 GanttTaskDto[]：写成 `typeof filteredTasks.value` 会与 filteredTasks
 *     构成**循环类型依赖**（filteredTasks 调本函数、本函数的类型又来自 filteredTasks）⇒ t 变成隐式 any。 */
function applyImpactFilter(tasks: GanttTaskDto[]): GanttTaskDto[] {
  if (!filterImpactedOnly.value) return tasks
  const set = new Set(impactedTaskIds.value)
  return tasks.filter((t) => set.has(t.taskId))
}

function openTaskDetail(taskId: string | number) {
  // 1) 泳道行被点击（dhtmlx-gantt 把泳道当成 project 类型渲染，ID = "lane-{resourceId}"）
  //    这种点击不应该打开任务详情，应该明确告诉用户"请点任务条而不是泳道行"
  const raw = String(taskId)
  if (raw.startsWith('lane-')) {
    ElMessage.info('请点击下方的任务条（彩色矩形），泳道行不承载任务详情')
    return
  }

  // 2) 其它异常 ID（如 dhtmlx-gantt 内部 ID）
  if (raw.startsWith('lane_')) {
    ElMessage.info(`请点击下方的任务条，泳道行 ID=${raw}`)
    return
  }

  // U06：segment 子条 ID 形如 "{parentTaskId}_seg_{seq}"，点击时跳到父 Task
  const segIdx = raw.lastIndexOf('_seg_')
  let parsedId: number
  if (segIdx > 0) {
    parsedId = Number(raw.slice(0, segIdx))
  } else {
    parsedId = Number(raw)
  }
  if (!Number.isFinite(parsedId)) {
    ElMessage.warning(`任务号无法解析：${raw}`)
    return
  }
  selectedTaskId.value = parsedId

  // 3) 详情走 A5（`GET /api/schedule/task/{taskId}`），**不**再要求任务已在甘特体里：
  //    P05 清单是服务端分页，行常常不在已加载的甘特体中 ⇒ 原来那句「未找到任务」会把
  //    清单详情入口直接堵死。两态（不存在 / 越权）由 A5 自己在抽屉里分报。
  drawerVisible.value = true
  void loadTaskDetail(parsedId)
}

/* ===== 事件处理 ===== */
/**
 * 单击 → Drawer 打开
 *  - 浏览器在 dblclick 之前会派发 2 次 click 事件，若直接打开 Drawer 会"闪一下"
 *  - 用 setTimeout 延迟 ~250ms，等 dblclick 来抢
 *  - dblclick 抢到就把这个定时器清掉
 */
let pendingSingleClickTimer: number | null = null

function handleTaskClick(taskId: string | number) {
  if (pendingSingleClickTimer !== null) {
    window.clearTimeout(pendingSingleClickTimer)
  }
  pendingSingleClickTimer = window.setTimeout(() => {
    pendingSingleClickTimer = null
    openTaskDetail(taskId)
  }, 250)
}

function cancelPendingSingleClick(): void {
  if (pendingSingleClickTimer !== null) {
    window.clearTimeout(pendingSingleClickTimer)
    pendingSingleClickTimer = null
  }
}

/**
 * 4号位文档第 6 节最后一句：如需人工调整，应发起 MANUAL_RESCHEDULE 形成 Candidate，再比较、确认
 * 4号位文档第 24 节：禁止"任意拖拽直接改正式 Task"
 *
 * 现在允许拖动，但 DhxGantt 包装层永远 onBeforeTaskChanged=false → 自动回滚位置（不写库），
 * 这里只负责：拖完弹确认框 → 走 runApi.triggerReschedule（runType=LOCAL_RESCHEDULE）→ Candidate 页
 * 角色门控已通过 :readonly="!canManualReschedule" 在 dhtmlx-gantt 层拦住，VIEWER 完全拖不了
 */

/* ===== 统计 KPI ===== */
const stats = computed(() => {
  const tasks = ganttData.value?.tasks ?? []
  return {
    total: tasks.length,
    delayed: tasks.filter((t) => t.isDelayed).length,
    completed: tasks.filter((t) => sanitizeStatus(t.status) === 'COMPLETED').length,
    inProgress: tasks.filter((t) => sanitizeStatus(t.status) === 'IN_PROGRESS').length
  }
})

/* ===== 空态分类（5号位 2026-10-17 R8 新增 `scopeDenied` / `isEmpty`，回执 §六补 `versionExists`）=====
 * 三个信号现已能分清三种空态：
 *   版本不存在   → `versionExists=false`
 *   越权         → `scopeDenied=true`
 *   存在但无任务 → 两者皆真/皆假 + `isEmpty=true`（计数是真实 0）
 * ⚠️ 早期版本这里用 `versionCode === ''` 当第三信号（隐式契约），已换为后端显式位 `versionExists`
 *   （`GanttDataDto.cs:56`，DTO 注释点名「替代 versionCode === '' 隐式契约」）。
 *   兜底仍保留 `!d.versionCode`：老版本后端未部署该字段时行为不变（不退回「无任务」误判）。 */
/**
 * 当前版本的任务总数（版本列表口径，与窗口无关）——用于区分「版本本身没任务」与「当前窗口没任务」
 *
 * ⚠️ 2026-11-04 二改：曾一度**显示**在 KPI 行上（「· 版本共 N 条（整个计划区间）」），现已撤掉：
 *   用户反馈同屏数字打架 —— 「任务 N」与「任务清单」页签徽标是同一个数（纯重复），
 *   「版本共 13201」又是整个计划区间的口径，摆在按窗口看的甘特工具栏只会让人对不上。
 *   现在任务数**只在「任务清单」页签徽标**显示（且跟着筛选走）。
 *   两个数的口径差异仍需记住：
 *     - 任务清单条数 = 当前时间窗内、且**当前筛选生效**的任务数（默认窗＝今天起 7 天，天天在滚）；
 *     - `versionTotalTasks` = 整个计划区间的任务总数（不随日期变）。
 *   ⚠️ 两者口径不同但都能对上：dev 实测 999333（QT/其他）
 *     7990(10-30~11-04) + 3334(11-04~11-11) + 1877(11-11~01-28) = 13201。
 *   数据源注意：`versionTotalTasks` 来自 `/api/schedule/versions` 的 `PlanVersionSummaryDto.TotalTasks`
 *     = 实时 `COUNT(*) FROM [Task] WHERE PlanVersionId=@Id`（带部门范围谓词）；
 *     总览页版本卡那个数来自 `/api/overview/active-plan` 的 `PlanVersion.TotalTasks` **冗余列**
 *     = 排程收尾时的快照（`SchedulingOrchestrator.cs:1291`）。dev 实测两者逐位相同（13201/96/0），
 *     但来源不同 ⇒ 排程后再有任务增删时两者会分叉，属后端口径差异，不是前端算错。
 */
const versionTotalTasks = computed(
  () => versions.value.find((v) => v.id === currentVersionId.value)?.totalTasks ?? null
)

type EmptyKind =
  | 'scope-denied'
  | 'version-missing'
  | 'no-tasks'
  | 'window-empty'
  | 'filter-empty'
  | null
const emptyKind = computed<EmptyKind>(() => {
  if (loading.value || error.value) return null
  // 可见性门命中时（这一版当前读不了）⇒ 空态话术全部不成立，让位给版本提示位
  if (versionBlocked.value) return null
  const d = ganttData.value
  if (!d) return null
  if (!d.isEmpty && d.tasks.length > 0) return null
  if (d.scopeDenied) return 'scope-denied'
  if (d.versionExists === false || !d.versionCode) return 'version-missing'
  // ⚠️ P04 H2：服务端定位（部门/订单号）生效时，空是**被筛掉了**，不是「窗口空」——
  //   两者给的建议完全不同（放宽筛选 vs 换时间窗），不能混说。
  if (d.totalTasks === 0 && serverLocatorOn.value) return 'filter-empty'
  // 5号位 2026-10-29 起带过滤口径 `totalTasks`：窗口内 0 条但版本有任务 ⇒ 是「窗口空」不是「版本空」
  if (d.totalTasks === 0 && (versionTotalTasks.value ?? 0) > 0) return 'window-empty'
  return 'no-tasks'
})
const EMPTY_TEXT = computed<Record<Exclude<EmptyKind, null>, { title: string; hint: string }>>(
  () => ({
    'scope-denied': {
      title: '当前账号无权查看该版本',
      hint: '该版本不在你的排程域授权范围内。如需查看，请联系管理员开通对应排程域。'
    },
    'version-missing': {
      title: '该计划版本不存在',
      hint: '可能已被清理。请在左上角重新选择一个计划版本。'
    },
    'no-tasks': {
      title: '当前版本没有排程结果',
      hint: '该版本可能尚未算完，或算完后没有产出任务。'
    },
    'window-empty': {
      title: '当前时间范围没有排程任务',
      hint: `该版本共 ${versionTotalTasks.value ?? 0} 条任务，当前时间窗（${windowLabel.value}）内没有任务。`
    },
    'filter-empty': {
      title: '当前筛选条件下没有排程任务',
      hint: '服务端已按所选生产部门 / 订单号筛选，当前时间窗内没有匹配的任务（放宽筛选再试）。'
    }
  })
)

/* ===== 空窗兜底：把「那批任务在哪儿」摆出来，并给一键跳转 =====
 *
 * 11-04 用户反馈：「NIGHTLY_20261030_FAMILY_TZP 在甘特图上没有任务，总览里却有 96 条」。
 *   实测根因之一：这 96 条全排在 **2026-10-30 08:00 ~ 2026-11-02 08:00**，
 *   而甘特图默认窗是「今天起 7 天」（11-04 ~ 11-10）⇒ 窗口外 ⇒ 后端回 0 条（**数据事实，不是前端算错**）。
 *   但页面只写一句「当前时间范围没有排程任务」⇒ 用户无从判断「是没数据」还是「没看对时间」。
 *
 * 取任务真实区间：查一次**整个计划区间**的**桶聚合**（`/gantt/{id}/buckets?bucket=day`）。
 *   桶聚合是资源×天的计数（桶项自带 firstStart/lastEnd），**不是明细体** ⇒ 轻；
 *   明细体走全区间可能上百万条，不能走。
 */
const taskSpan = ref<{ from: string; to: string } | null>(null)
const taskSpanLoading = ref(false)
let taskSpanCtrl: AbortController | null = null

/** 当前版本的计划区间（版本级，非窗口级） */
const planHorizon = computed(() => {
  const v = versions.value.find((x: PlanVersionSummaryDto) => x.id === currentVersionId.value)
  return v ? { start: v.planHorizonStart, end: v.planHorizonEnd } : null
})

async function loadTaskSpan(): Promise<void> {
  const id = currentVersionId.value
  const hz = planHorizon.value
  if (id === null || !hz) return
  taskSpanCtrl?.abort()
  const ctrl = new AbortController()
  taskSpanCtrl = ctrl
  taskSpanLoading.value = true
  try {
    const dto = await scheduleApi.getGanttBuckets(id, {
      from: hz.start,
      to: hz.end,
      bucket: 'day',
      signal: ctrl.signal
    })
    let min: string | null = null
    let max: string | null = null
    for (const it of dto.items ?? []) {
      if (it.firstStart && (min === null || it.firstStart < min)) min = it.firstStart
      if (it.lastEnd && (max === null || it.lastEnd > max)) max = it.lastEnd
    }
    taskSpan.value = min && max ? { from: min, to: max } : null
  } catch {
    taskSpan.value = null
  } finally {
    taskSpanLoading.value = false
  }
}

/** 任务真实区间的白话文案（提示条用） */
const taskSpanText = computed(() => {
  const s = taskSpan.value
  if (!s) return ''
  return `${dayjs(s.from).format('MM-DD HH:mm')} ~ ${dayjs(s.to).format('MM-DD HH:mm')}`
})

/** 空窗 ⇒ 查一次任务真实区间；不空 / 换版本 ⇒ 清掉 */
watch(
  [emptyKind, currentVersionId],
  ([k]) => {
    if (k === 'window-empty') {
      void loadTaskSpan()
    } else {
      taskSpan.value = null
    }
  },
  { immediate: true }
)

/**
 * 跳到该版本任务所在的区间。
 * 起点挪到任务真实起点、终点盖到任务真实终点 ⇒ 甘特图 / 任务清单 / 资源负荷三处同时有数据。
 */
function jumpToTaskSpan(): void {
  const span = taskSpan.value
  if (!span) return
  const from = dayjs(span.from).startOf('day')
  const to = dayjs(span.to).endOf('day')
  ganttWindow.value = {
    from: wallClock(from),
    to: wallClock(to),
    spanDays: Math.max(1, to.diff(from, 'day') + 1)
  }
}
/** 本次是否只加载了当前窗口的前 N 条（5号位 limit 生效后；老后端无 hasMore） */
const hasMoreInWindow = computed(() => ganttData.value?.hasMore === true)

/**
 * 任务清单空态文案。
 *
 * ⚠️ **服务端读面有自己的两态**（矩阵 A4：`versionExists` / `scopeDenied`）：
 *   「版本不存在」与「无权查看」是两件事，不能混说（甘特体的 `emptyKind` 是另一套口径）。
 * ⚠️ **「筛选后为空」与「本来就没有」也要分开**：本面板可带服务端筛选
 *   （阶段 / MES 工单 / 关键词）⇒ 空是「被筛掉了」还是「本来就没有」要说清。
 */
const taskListEmptyText = computed(() => {
  const r = scheduleStore.taskList
  if (r?.versionExists === false) return '该计划版本不存在'
  if (r?.scopeDenied === true) return '当前账号无权查看该版本'
  if (taskPaneFilters.value.keyword || taskPaneStages.value.length > 0) {
    return '当前筛选条件下没有任务（可放宽筛选再试）'
  }
  switch (emptyKind.value) {
    case 'scope-denied':
      return '当前账号无权查看该版本'
    case 'version-missing':
      return '该计划版本不存在'
    case 'no-tasks':
      return '当前版本没有排程结果'
    case 'window-empty':
      return '当前时间范围内没有排程任务'
    default:
      return '该时间范围内没有任务'
  }
})

/** 纵向滑到甘特底部 → 追加下一页（去重/防抖在 store 里） */
function handleGanttNearBottom(): void {
  if (scheduleStore.canLoadMore) void scheduleStore.loadMore()
}

/** 顶部「加载更多 / 重试」按钮 */
function loadMoreGantt(): void {
  void scheduleStore.loadMore()
}

/* ===== 深链接入参（P03 → P04；2026-11-30 增）=====
 *
 * 依据 稿 v0.2 §4 P03「深层节点检索」＋ §P04「甘特图」：从订单结构页跳到甘特时
 *   要**带着上下文**过去（哪一版、哪一个阶段），否则用户落地看到的是「默认那一版的全部」。
 *
 * - `?planVersionId=`：切到那一版（**只在可见版本列表里才切** ⇒ 不在就不动，不静默看别的版本）
 * - `?stageCode=`：预置 P05「任务清单」的**阶段筛选**（服务端 `stageCodes`）
 *   ⇒ 阶段筛选在本页只有这一个落点（甘特图本体没有阶段筛选控件）⇒ 落到「任务清单」页签。
 */
const incomingVersionId = computed<number | null>(() => {
  const raw = route.query.planVersionId
  const s = Array.isArray(raw) ? raw[0] : raw
  if (!s) return null
  const n = Number(s)
  return Number.isFinite(n) && n > 0 ? n : null
})

/** 深链带来的阶段码（P03 的 Stage 表跳过来时带） */
const incomingStageCode = computed<string>(() => {
  const raw = route.query.stageCode
  const s = Array.isArray(raw) ? raw[0] : raw
  return typeof s === 'string' ? s.trim() : ''
})

/**
 * 深链带来的版本在**可见版本列表**里找不到（超出列表上限 / 不在授权范围）时如实说明，
 * 不静默改看别的版本（与 P08「运行页带来的版本不在可见列表里」同一口径）。
 */
const incomingVersionMissing = computed(
  () =>
    incomingVersionId.value != null &&
    !versions.value.some((v: PlanVersionSummaryDto) => v.id === incomingVersionId.value)
)

/* ===== 加载 =====
 * 2026-10-27 用户要求撤掉工具栏的「刷新」按钮：它会走 loadVersions()，
 * 而 loadVersions() 会把选中版本重置成「第一个 ACTIVE 版本」⇒ 手选的版本被冲掉。
 * 数据更新仍有两条路径：切版本下拉（拉该版本甘特）、整页重载。
 */
async function refresh() {
  // P0：先加载用户信息（决定按钮可见性 Section 18 角色门控）
  if (!apsAuth.userInfo) {
    await apsAuth.loadUserInfo()
  }
  // 深链带来的**阶段**：预置 P05 阶段筛选（服务端 `stageCodes`）+ 落到「任务清单」页签
  // ⚠️ 阶段筛选在本页只有 P05 这一个落点（甘特图本体没有阶段筛选控件）
  //   ⇒ 先设筛选再切页签，取数才带上这个阶段
  const urlStage = incomingStageCode.value
  if (urlStage) {
    taskPaneStages.value = [urlStage]
    viewTab.value = 'tasks'
  }
  // 页签按角色白名单显隐（2026-11-25）⇒ 首屏别停在不可见页签：
  // 默认是「甘特图」，无该页签权（生产部门员工等）⇒ 退到「任务清单」。
  if (!isTabVisible(viewTab.value)) viewTab.value = fallbackTab()
  // 部门→工厂字典：与甘特取数并行，不阻塞首屏；拿到后人工泳道标签自行补全工厂段
  // ⚠️ 2026-11-24：判权限码（aps.setup.view）要用 userInfo ⇒ 必须排在 loadUserInfo 之后
  void loadDeptFactoryDict()
  await scheduleStore.loadVersions()
  // 深链带来的**版本**：loadVersions() 会把选中版本重置成「第一个 ACTIVE 版本」⇒ 这里改回来。
  // ⚠️ **只在可见版本列表里才切**：不在（超上限 / 不在授权范围）就保持默认版，
  //   并由 `incomingVersionMissing` 如实提示，不静默看别的版本。
  const urlVersionId = incomingVersionId.value
  if (
    urlVersionId != null &&
    urlVersionId !== scheduleStore.currentVersionId &&
    versions.value.some((v: PlanVersionSummaryDto) => v.id === urlVersionId)
  ) {
    await scheduleStore.selectVersion(urlVersionId, currentGanttWindow())
  }
  if (scheduleStore.currentVersionId !== null) {
    await scheduleStore.loadCurrent(currentGanttWindow())
    // 负荷带与甘特本体是两个端点、两条独立取数链（store 内各自单飞/可中止）
    void scheduleStore.loadBuckets(currentBucketWindow())
    // P12 负荷率是第三个端点（矩阵 A6/A7）
    loadLoadRate()
    // P05 任务清单是第四个端点（矩阵 A4）：服务端分页，与甘特体同窗同资源过滤
    loadTaskList()
  }
}

// 切版本 → 按当前时间窗加载（与 refresh 的调用同键单飞，不会双发）
watch(currentVersionId, (id) => {
  if (id === null) return
  // ⚠️ 切版本必须**清掉资源多选**：resourceIds 直接发给后端，新版本没有这些资源 ⇒ 后端回 0 条。
  //   （排程域筛选已于 2026-11-04 撤销，不再需要清理；域信息在版本下拉里。）
  selectedResourceIds.value = []
  // ⚠️ P04 H2 同理：服务端定位参数（部门 Id / 订单号）也直接发给后端 ⇒ 新版本没有这些部门/订单
  //   ⇒ 一并清掉（否则切版本后甘特恒空）。清完再取数，取数用的就是清空后的窗口。
  departmentFilter.value = []
  serverOrderNo.value = ''
  void scheduleStore.loadCurrent(currentGanttWindow())
  void scheduleStore.loadBuckets(currentBucketWindow())
  loadLoadRate()
  // P05 任务清单：换版本 ⇒ 回第一页取新版本的第一页（请求源含版本外的参数，这里显式触发一次）
  taskListPage.value = 1
  loadTaskList()
  // P11 MES 衔接：换版本 ⇒ 回第一页 + 收起展开行（批/工序都属于某个版本）
  mesStore.resetPaging()
  if (viewTab.value === 'mes') loadMesStatus()
})

// 计划窗变了（自定义窗或时间尺度档位）⇒ P11 端点按计划窗过滤 ⇒ 回第一页重取
watch(mesWindow, () => {
  mesStore.resetPaging()
  if (viewTab.value === 'mes') loadMesStatus()
})

// 换尺度改了窗口 → 按新窗口重取（后端按窗口过滤，本页不再持有整版本数据）
watch(ganttWindow, () => {
  if (currentVersionId.value !== null) {
    void scheduleStore.loadCurrent(currentGanttWindow())
    void scheduleStore.loadBuckets(currentBucketWindow())
    loadLoadRate()
  }
})

/**
 * P04 H2：服务端定位参数变了（部门 / 订单号）→ 按同一时间窗重取甘特。
 *
 * ⚠️ 这两个是**后端**筛选（页面内那层覆盖不到未加载的行）⇒ 必须重取，
 *   不能只做前端过滤（否则「共 N 条」仍是未过滤的数，与所见不符）。
 * ⚠️ 与上面的切窗/切版本 watch 可能同时触发 ⇒ store 内按窗口键单飞，不会双发。
 */
watch(serverLocatorKey, () => {
  if (currentVersionId.value !== null) {
    void scheduleStore.loadCurrent(currentGanttWindow())
  }
})

/* ===== 回到今天（长时间窗横滚后一键回到今天竖线） ===== */
const ganttRef = ref<InstanceType<typeof DhxGantt> | null>(null)
function scrollToToday(): void {
  ganttRef.value?.showDate(new Date())
}

/* ===== 时间轴缩放（知名排产系统的通用能力）=====
 *  - 「时间尺度」一档 = 一个 (窗口跨度, 刻度粒度) 组合（见 SCALE_SPAN_DAYS）。
 *  - 刻度由 dhtmlx `ext.zoom` 独占下发，页面只管档位，不直接写 `gantt.config.scales`。 */
const ZOOM_OPTIONS = ['小时', '天', '周', '月'] as const
const ZOOM_UNIT_BY_NAME: Record<string, DhxGanttScaleUnit> = {
  小时: 'hour',
  天: 'day',
  周: 'week',
  月: 'month'
}
const zoomLevelName = ref<string>('天')

/**
 * 时间尺度变更的统一入口（组件侧任何改动——下拉——都会回抛 zoom-change）。
 *  - 同步页面状态（档位名 + 刻度单位）
 *  - **窗口跟着尺度一起换**：一档尺度 = 一个 (跨度, 粒度) 组合（见 SCALE_SPAN_DAYS）
 *
 * ⚠️ **程序回显不改窗口**：组件在 scaleUnit 变化后也会回抛一次 zoom-change（那是页面自己
 *   设的刻度，不是用户操作）⇒ 必须先判「档位是否真的变了」，否则会形成
 *   「改窗口 → 组件回抛 → 改窗口」的循环。
 */
function onZoomChange(name: string): void {
  const unit = ZOOM_UNIT_BY_NAME[name]
  if (!unit) return
  const userChanged = unit !== zoomUnit.value
  zoomLevelName.value = name
  zoomUnit.value = unit
  if (!userChanged) return
  applyScaleWindow(unit)
}

/**
 * 按尺度重算时间窗（换尺度时调用）。
 *
 * - 跨度：取该尺度的默认跨度（SCALE_SPAN_DAYS）——一档尺度一个跨度，不再有「窗口与刻度各自为政」
 * - 起点：**锚在用户当前视野**（当前可见行最早开始）⇒ 用户看的是哪几行，换尺度后还是哪几行
 *   （锚在「今天」会跳到空窗：排产数据常在未来几天，今天起算的窗口里一条任务都没有）
 * - 窗口一变 ⇒ watch(ganttWindow) 按新窗重取数
 */
function applyScaleWindow(unit: DhxGanttScaleUnit): void {
  const spanDays = SCALE_SPAN_DAYS[unit] ?? 7
  const anchor = ganttRef.value?.visibleRowStart?.()
  const from = (anchor ? dayjs(anchor) : dayjs().startOf('day')).startOf('day')
  ganttWindow.value = {
    from: wallClock(from),
    to: wallClock(from.add(spanDays, 'day')),
    spanDays
  }
}
function setZoomLevel(name: string): void {
  ganttRef.value?.setZoomLevelByName(name)
}

/** 按当前窗口重新取数（甘特本体 + 负荷带 + 负荷率；三个端点各自单飞） */
function reloadCurrentWindow(): void {
  if (currentVersionId.value === null) return
  void scheduleStore.loadCurrent(currentGanttWindow())
  void scheduleStore.loadBuckets(currentBucketWindow())
  loadLoadRate()
}

onMounted(refresh)

/* ===== MANUAL_RESCHEDULE（文档第 6 节最后一句 / Section 12 / Section 17 审计） ===== */
const router = useRouter()
/** 深链接入参（`?planVersionId=` / `?stageCode=`；见上方「深链接入参」段） */
const route = useRoute()

/** PMC 及以上才可发起重排（v1.2 §23.1 权限码门控）
 *  - aps.reschedule.manual：dev seed 下 aps.planner + aps.admin.system 持有
 *  - 不用角色判断的原因：与 3号位后端二次校验用同一码；前端显隐 = 后端能写
 */
const canManualReschedule = computed(() => apsAuth.has('aps.reschedule.manual'))

/** 角色徽章颜色（P2 角色切换器 — v1.2 DDL 角色码版） */
const ROLE_TAG: Record<RoleKey, 'success' | 'warning' | 'info' | 'primary' | 'danger'> = {
  'aps.viewer.management': 'info',
  'aps.planner': 'success',
  'aps.admin.aps': 'warning',
  'aps.supervisor.workshop': 'primary',
  'aps.coordinator.material': 'primary',
  'aps.service.api': 'primary',
  'aps.admin.system': 'danger'
}

/* ===== §10A 白天人工调整：本页承载 4 个独立业务入口 =====
 * 冻结文档《APS_V1_4号位页面与业务操作开发实施包 v1.4》§十A（L595-672）：
 * V1 只提供 5 个独立中文业务入口，**不提供"其它明确对象局部调整"万能入口**。
 *  - 本页：甘特图调整(10A.2) / 设备故障后重排(10A.3) / 资源日历调整后重排(10A.4) / 整 Domain 人工重排(10A.5)
 *  - Order 页：已有订单提前(10A.1)
 * 统一出口 triggerBusinessEntry → POST /api/governance/run/candidate（Policy = aps.plan.run）
 *  - 权限：canPlanRun（端点要求 aps.plan.run）；拖拽只读门控仍用 canManualReschedule
 *  - 单 Domain（P0-02）：每个入口只能选一个 domainKey，跨 Domain 由多次单 Domain 调用链式汇总
 *  - U41：Domain 选项按 apsAuth.dataScope.domainKeys 收敛——非空(受限)仅授权 Domain，空(global)全量
 *  - 载荷构建/预校验集中在 runScope.ts（validateScopeDraft / buildScope），本页只做预填与跳转
 */
type BusinessEntryKey =
  | 'GANTT_ADJUSTMENT'
  | 'EQUIPMENT_FAILURE'
  | 'RESOURCE_CALENDAR_CHANGE'
  | 'DOMAIN_MANUAL_RESCHEDULE'

/** 端点权限码（aps.plan.run）——五入口统一门控 */
const canPlanRun = computed(() => apsAuth.has('aps.plan.run'))

/**
 * §10A 四入口按 **业务场景** 细分门控（v0.2 核对稿 §4.9.1 场景表 + §3 角色表 + §7 UI-20）。
 *
 *  - 场景7/8/9（甘特图调整 / 设备故障后重排 / 资源日历调整后重排）= **车间计划员**
 *    ⇒ `aps.plan.run`（端点）**且** `aps.reschedule.manual`（甘特拖拽的技术动作码）
 *  - 场景10（整排程域人工重排）= **仅系统管理员**
 *    ⇒ `aps.plan.run`（端点）**且** 角色 `aps.admin.system`（与 /aps/run 的角色门控同源）
 *
 * ⚠️ 稿 §7 UI-20「Domain PMC 对场景7/10 无权」只在 **场景10** 上完全收口：
 *   PMC 仍持 `aps.reschedule.manual`（场景5/6 的 LOCAL+MANUAL_ADJUSTMENT 技术组合要用它），
 *   故 PMC 在甘特页仍会看到场景7～9 入口 ⇒ 服务端按稿 §8 Q11 落码后再收口。
 */
const canWorkshopScenario = computed(() => canPlanRun.value && apsAuth.has('aps.reschedule.manual'))
const canDomainManualScenario = computed(
  () => canPlanRun.value && apsAuth.hasRole('aps.admin.system')
)
/** 下拉里是否还有任何可见入口（一个都没有 ⇒ 整颗按钮禁用） */
const canAnyDaytimeEntry = computed(
  () => canWorkshopScenario.value || canDomainManualScenario.value
)

/**
 * §10A 四个入口的域选项。
 *
 * ⚠️ **域字典漂移（5号位 2026-11-18 复函 §五）**：BJ_FAMILY_FRL / TJ_FAMILY_FRL 在域字典里
 *   是**停用态**却带着 ACTIVE 版本在产。若这里只按字典 isActive 过滤，当前版本所属域
 *   就会选不中 ⇒ ElSelect 显示裸 key、弹窗默认落到别的域（用户还得自己再切一次）。
 *   停用语义未定义（0号位 待裁）⇒ 前端**不判定停用域可否排产**，只保证「有数据就选得到」。
 *   选项 = ①字典启用域 ②当前数据里真实出现的域 ③当前计划版本所属域（均须在业务范围内）。
 */
const BUSINESS_DOMAIN_OPTIONS = computed<DomainKey[]>(() => {
  const allowed = apsAuth.dataScope.domainKeys as readonly string[]
  const inScope = (k: string): boolean => allowed.length === 0 || allowed.includes(k)
  const out: DomainKey[] = []
  for (const d of domainStore.activeDomains) out.push(d.domainKey)
  const push = (k: string | undefined | null): void => {
    if (k && inScope(k) && !out.includes(k as DomainKey)) out.push(k as DomainKey)
  }
  push(
    versions.value.find((v: PlanVersionSummaryDto) => v.id === currentVersionId.value)?.domainKey
  )
  for (const dk of (ganttData.value?.tasks ?? []).map((t: GanttTaskDto) => t.domainKey).sort()) {
    push(dk)
  }
  return out
})

/**
 * 「当前页面上看得见的那个域」—— 白天人工调整 4 个入口的默认域。
 *
 * ⚠️ 工具栏入口不带任何预填（`entryDomainKey` 为 undefined）⇒ 弹窗会退到
 *   `domainOptions[0]`（dev 实测 = FAMILY_X），而当前版本所属域是 **FAMILY_QT**
 *   ⇒ 弹窗开出来「已选 0 / 0 个任务（当前排程域）」，用户得自己再切一次域。
 * 取值顺序：
 *   ① 当前计划版本的 domainKey（版本本身属一个域）② 已加载任务里第一个可见的域
 *   ③ 都没有 ⇒ undefined（弹窗退回 domainOptions[0]，保持原行为）
 * ⚠️ 必须落在 `BUSINESS_DOMAIN_OPTIONS` 内，否则 ElSelect 选不中、只显示裸 key。
 */
const currentDomainKey = computed<DomainKey | undefined>(() => {
  const opts = BUSINESS_DOMAIN_OPTIONS.value
  const versionDomain = versions.value.find(
    (v: PlanVersionSummaryDto) => v.id === currentVersionId.value
  )?.domainKey
  if (versionDomain && opts.includes(versionDomain as DomainKey)) return versionDomain as DomainKey
  const loaded = (ganttData.value?.tasks ?? [])
    .map((t: GanttTaskDto) => t.domainKey)
    .find((dk: string) => opts.includes(dk as DomainKey))
  return loaded as DomainKey | undefined
})

/** 入口 → Candidate 页 source 标签 */
const ENTRY_SOURCE: Record<BusinessEntryKey, string> = {
  GANTT_ADJUSTMENT: 'gantt-adjust',
  EQUIPMENT_FAILURE: 'equipment-failure',
  RESOURCE_CALENDAR_CHANGE: 'resource-calendar',
  DOMAIN_MANUAL_RESCHEDULE: 'domain-manual'
}

/** 当前打开的入口 Dialog（null = 全关） */
const entryDialog = ref<BusinessEntryKey | null>(null)
const entrySubmitting = ref(false)
const entryDomainKey = ref<DomainKey | undefined>(undefined)
const entryPreselectTaskIds = ref<number[]>([])
const entryPreselectTargetTime = ref<string | undefined>(undefined)
const entryPreselectResourceIds = ref<number[]>([])

/** 打开甘特图调整（拖拽 / Task Drawer 单条预填；工具栏入口无预填） */
function openGanttAdjust(taskIds: number[] = [], targetTime?: string, domainKey?: DomainKey): void {
  entryPreselectTaskIds.value = taskIds
  entryPreselectTargetTime.value = targetTime
  entryPreselectResourceIds.value = []
  entryDomainKey.value = domainKey
  entryDialog.value = 'GANTT_ADJUSTMENT'
}

/** 打开资源类入口（10A.3 / 10A.4；Resource Drawer 单条预填） */
function openResourceEntry(
  key: 'EQUIPMENT_FAILURE' | 'RESOURCE_CALENDAR_CHANGE',
  resourceIds: number[] = [],
  domainKey?: DomainKey
): void {
  entryPreselectTaskIds.value = []
  entryPreselectTargetTime.value = undefined
  entryPreselectResourceIds.value = resourceIds
  entryDomainKey.value = domainKey
  entryDialog.value = key
}

/** 打开整 Domain 人工重排（10A.5） */
function openDomainManual(): void {
  entryPreselectTaskIds.value = []
  entryPreselectTargetTime.value = undefined
  entryPreselectResourceIds.value = []
  entryDomainKey.value = undefined
  entryDialog.value = 'DOMAIN_MANUAL_RESCHEDULE'
}

/** 工具栏「白天人工调整」下拉分发 */
function onEntryCommand(key: BusinessEntryKey): void {
  if (key === 'GANTT_ADJUSTMENT') openGanttAdjust()
  else if (key === 'DOMAIN_MANUAL_RESCHEDULE') openDomainManual()
  else openResourceEntry(key)
}

/** Dialog 提交 → 统一出口 → 跳 Candidate 对比页（页面 5） */
async function submitBusinessEntry(payload: BusinessEntrySubmission): Promise<void> {
  const actor = apsAuth.userInfo?.userCode ?? 'unknown'
  entrySubmitting.value = true
  try {
    const result = await triggerBusinessEntry({
      trigger: payload.trigger,
      domainKey: payload.domainKey,
      draft: payload.draft,
      actor
    })
    ElMessage.success(
      `已发起：批次 #${result.newRunId}，候选版本 #${result.candidatePlanVersionId}。跳转对比页…`
    )
    entryDialog.value = null
    drawerVisible.value = false
    router.push({
      name: 'ApsCandidate',
      query: {
        candidatePlanVersionId: String(result.candidatePlanVersionId),
        basePlanVersionId: String(result.basePlanVersionId),
        source: ENTRY_SOURCE[payload.trigger as BusinessEntryKey] ?? 'manual'
      }
    })
  } catch (err) {
    ElMessage.error(businessEntryErrorText(err, '发起重排'))
  } finally {
    entrySubmitting.value = false
  }
}

/** mock 模式角色切换：写一个 wrapper，便于 @command 回调 */
function switchMockRole(role: RoleKey): void {
  apsAuth.mockSwitchRole(role)
  ElMessage.success(`已切换角色：${role}（仅演示模式）`)
}

/** Task 状态 → ElTag 类型映射（P3 浮窗用） */
function statusTagType(status: TaskStatus): 'success' | 'warning' | 'info' | 'primary' | 'danger' {
  switch (status) {
    case 'PLANNED':
      return 'info'
    case 'RELEASED':
      return 'primary'
    case 'IN_PROGRESS':
      return 'warning'
    case 'COMPLETED':
      return 'success'
    case 'CANCELLED':
      return 'danger'
    default:
      return 'info'
  }
}

/* ===== P3：双击任务条 → 轻量 Popover；右键任务条 → 完整菜单 ===== */
interface FloatingPopState {
  visible: boolean
  x: number
  y: number
  task: GanttTaskDto | null
}

/** 把 dhtmlx-gantt 传过来的 taskId 解析成 GanttTaskDto（兼容 lane-* / *_seg_* 前缀） */
function resolveTaskByRawId(raw: string | number): GanttTaskDto | null {
  const s = String(raw)
  if (s.startsWith('lane-') || s.startsWith('lane_')) return null
  const segIdx = s.lastIndexOf('_seg_')
  const taskId = segIdx > 0 ? Number(s.slice(0, segIdx)) : Number(s)
  if (!Number.isFinite(taskId)) return null
  return ganttData.value?.tasks.find((t) => t.taskId === taskId) ?? null
}

const dblClickPopover = ref<FloatingPopState>({ visible: false, x: 0, y: 0, task: null })
const contextMenu = ref<FloatingPopState>({ visible: false, x: 0, y: 0, task: null })

function handleTaskDblClick(taskId: string | number, e?: MouseEvent): void {
  const task = resolveTaskByRawId(taskId)
  if (!task) {
    ElMessage.info('双击无效：请双击任务条（彩色矩形），泳道 / Segment 行不承载双击交互')
    return
  }
  contextMenu.value.visible = false
  dblClickPopover.value = {
    visible: true,
    x: e?.clientX ?? Math.round(window.innerWidth / 2),
    y: e?.clientY ?? Math.round(window.innerHeight / 2),
    task
  }
}

/** P3 修复：直接在 Gantt.vue 的 gantt-area 上挂 capture 监听
 *  - 不依赖 DhxGantt 组件的 taskDblClick emit
 *  - 不依赖 dhtmlx-gantt 内部事件
 *  - 先于 gantt 内部处理（capture 阶段）
 *  - 兼容任务条的不同 class 名（gantt_task_line / gantt_task_line_full / data-task-id）
 */
function handleAreaDblClick(e: MouseEvent): void {
  const target = e.target as HTMLElement | null
  if (!target) return
  // 兼容 dhtmlx-gantt 7+ 的多种任务条渲染
  const taskBar = target.closest(
    '.gantt_task_line, .gantt_task_line_full, .gantt_row[data-task-id], .gantt_row[task_id]'
  ) as HTMLElement | null
  if (!taskBar) return
  const taskId = taskBar.getAttribute('task_id') ?? taskBar.getAttribute('data-task-id')
  if (!taskId) return
  // dblclick 抢先：取消待执行的单击（避免 Drawer 闪一下）
  cancelPendingSingleClick()
  // 关掉可能已经开着的 Drawer（双击语义：聚焦浮窗，关闭详情面板）
  drawerVisible.value = false
  handleTaskDblClick(taskId, e)
}

function handleTaskContextMenu(taskId: string | number, e: MouseEvent): void {
  const task = resolveTaskByRawId(taskId)
  if (!task) return
  dblClickPopover.value.visible = false
  // 防止 dhtmlx-gantt 默认行为抢焦点：把右键位置减去甘特图容器的 offset
  const root = document.querySelector('.aps-gantt-page') as HTMLElement | null
  const rect = root?.getBoundingClientRect()
  contextMenu.value = {
    visible: true,
    x: e.clientX - (rect?.left ?? 0),
    y: e.clientY - (rect?.top ?? 0),
    task
  }
}

/* ===== P4：软拖动 → 打开 §10A.2 甘特图调整 Dialog（预填单条 Task + 软目标时间） =====
 * 4号位文档第 6 节最后一句 + 第 24 节：禁止"任意拖拽直接改正式 Task"，必须经 Candidate 比较确认
 *  - DhxGantt wrapper 的 onBeforeTaskChanged 永远 return false → 位置自动回滚（不写库）
 *  - 拖拽只支持单 Task（payload.taskId 单值，组件不支持多 Task 拖拽）；多 Task 由 Dialog 表格多选承担
 *  - 角色门控：:readonly="!canManualReschedule"（VIEWER 在组件层就拖不动）
 */
function dhxTimeToIso(v: string): string {
  return new Date(v.replace(' ', 'T')).toISOString()
}

function handleTaskDragged(payload: DhxGanttDragPayload): void {
  const task = ganttData.value?.tasks.find((t) => t.taskId === Number(payload.taskId)) ?? null
  if (!task) {
    ElMessage.error(`未找到任务 #${payload.taskId}，请刷新页面后重试`)
    return
  }

  ElMessage.info(`任务位置已自动回滚到原计划；已在调整表单预填 ${task.taskNo} 的软目标时间`)
  openGanttAdjust([task.taskId], dhxTimeToIso(payload.targetStart), task.domainKey)
}

/** DhxGantt 包装层主动拒绝的拖动（一般不会触发，因为 wrapper 永远 onBeforeTaskChanged=false 让位置回滚） */
function handleTaskDragRejected(payload: DhxGanttDragRejectedPayload): void {
  ElMessage?.warning?.(payload.reason ?? '拖动被拒绝')
}

function closeDblClickPopover(): void {
  dblClickPopover.value.visible = false
}
function closeContextMenu(): void {
  contextMenu.value.visible = false
}
/** P3：Drawer 关闭 - 自实现 Drawer 后，click 100% 触发，直接关 */
function closeDrawer(): void {
  drawerVisible.value = false
}

/** 复制文本到剪贴板（modern API 失败时回退 execCommand） */
async function copyText(text: string, label = '已复制'): Promise<void> {
  try {
    if (navigator.clipboard?.writeText) {
      await navigator.clipboard.writeText(text)
    } else {
      const ta = document.createElement('textarea')
      ta.value = text
      ta.style.position = 'fixed'
      ta.style.opacity = '0'
      document.body.appendChild(ta)
      ta.select()
      document.execCommand('copy')
      document.body.removeChild(ta)
    }
    ElMessage.success(`${label}：${text}`)
  } catch (err) {
    ElMessage.error(`复制失败：${(err as Error)?.message ?? '未知错误'}`)
  }
}

type CtxAction = 'detail' | 'copyTaskNo' | 'copyOrderNo' | 'goOrder' | 'goPi'

function onContextMenuAction(action: CtxAction): void {
  const t: GanttTaskDto | null = contextMenu.value.task
  if (!t) {
    closeContextMenu()
    return
  }
  switch (action) {
    case 'detail':
      selectedTaskId.value = t.taskId
      drawerVisible.value = true
      void loadTaskDetail(t.taskId)
      break
    case 'copyTaskNo':
      void copyText(t.taskNo, '已复制 TaskNo')
      break
    case 'copyOrderNo':
      if (!t.orderNo) {
        ElMessage.warning('该任务无 OrderNo，无法复制')
      } else {
        void copyText(t.orderNo, '已复制 OrderNo')
      }
      break
    case 'goOrder':
      if (!t.orderNo) {
        ElMessage.warning('该任务无 OrderNo，无法跳转订单页')
      } else {
        router.push({ name: 'ApsOrder', query: { orderNo: t.orderNo } })
      }
      break
    case 'goPi':
      router.push({ name: 'ApsPi' })
      break
  }
  closeContextMenu()
}

function onDblClickCopy(): void {
  const t = dblClickPopover.value.task
  if (!t) return
  void copyText(t.taskNo, '已复制 TaskNo')
}

/** 双击浮窗 → 打开完整详情 Drawer */
function openDetailFromDblClickPopover(): void {
  const t = dblClickPopover.value.task
  if (!t) return
  selectedTaskId.value = t.taskId
  drawerVisible.value = true
  void loadTaskDetail(t.taskId)
  closeDblClickPopover()
}

/** 全局 mousedown / Esc：点击空白关闭 floating；Esc 关闭 floating + Drawer */
function handleGlobalClose(e: MouseEvent): void {
  const target = e.target as HTMLElement | null
  if (!target) return
  if (target.closest('.aps-floating-popover')) return
  if (target.closest('.aps-ctx-menu')) return
  // 点击 Drawer panel 内部不关闭（Drawer 自己处理 click）
  if (target.closest('.aps-task-drawer')) return
  closeDblClickPopover()
  closeContextMenu()
}
function handleGlobalKey(e: KeyboardEvent): void {
  if (e.key === 'Escape') {
    closeDblClickPopover()
    closeContextMenu()
    if (drawerVisible.value) closeDrawer()
  }
}
onMounted(() => {
  document.addEventListener('mousedown', handleGlobalClose)
  document.addEventListener('keydown', handleGlobalKey)
})
onBeforeUnmount(() => {
  document.removeEventListener('mousedown', handleGlobalClose)
  document.removeEventListener('keydown', handleGlobalKey)
  cancelPendingSingleClick()
  // 离开页面 → 中止在飞甘特请求（避免「前端放弃、后端白算」）
  scheduleStore.cancelGanttLoad()
})

/**
 * Task Drawer「发起重排」→ 打开 §10A.2 甘特图调整 Dialog（预填单条 Task）
 * 4号位文档第 6 节最后一句：需人工调整时发起 Candidate 运行，再比较、确认
 * P0-02：单计划域（domainKey = task.domainKey）
 * P0-03：单 Task 属局部明确范围 → LOCAL_RESCHEDULE × MANUAL_ADJUSTMENT（§10A.2）
 */
function triggerReschedule(): void {
  const task = selectedTask.value
  if (!task) return
  openGanttAdjust([task.taskId], task.plannedStartTime, task.domainKey)
}

/**
 * Resource Drawer「基于设备故障建议重排」→ 打开 §10A.3 设备故障后重排 Dialog（预填该资源）
 *
 * 4号位文档第 12 节硬约束 + 审核报告 P1-13：
 *  - 设备故障 → 仅展示影响窗口 + 提供建议重排入口，**V1 不建设 PAUSE/RESUME 状态闭环**，决策由 PMC 发起候选运行
 *  - 影响窗口 ≥1 个才允许触发（按钮 v-if 已卡住，这里再 defensive 兜底）
 * P0-02：单计划域（domainKey = resource.domainKey）
 * 载荷：changedResourceIds = [该 resourceId]（§10A.3）
 */
function triggerRescheduleForResource(): void {
  const task = selectedTask.value
  const resource = selectedResource.value
  if (!task || !resource) return

  if (resourceImpactsSelected.value.length === 0) {
    ElMessage.warning('当前资源不可用窗口不影响本任务，无需重排')
    return
  }

  openResourceEntry('EQUIPMENT_FAILURE', [resource.resourceId], resource.domainKey)
}
</script>

<template>
  <div class="aps-gantt-page">
    <!-- ===== 顶部工具栏 ===== -->
    <div class="toolbar">
      <div class="toolbar-left">
        <span class="label">版本</span>
        <ElSelect
          v-model="selectedVersionId"
          placeholder="选择计划版本"
          size="default"
          style="width: 280px"
          :loading="loading"
          :disabled="versions.length === 0"
          filterable
          title="版本列表含全部域内当前生效版本（isDefault 锚表），可输入版本号筛选"
        >
          <ElOptionGroup v-for="g in versionGroups" :key="g.key" :label="g.label">
            <ElOption
              v-for="v in g.items"
              :key="v.id"
              :label="versionOptionLabel(v)"
              :value="v.id"
              :title="versionOptionTitle(v)"
            />
          </ElOptionGroup>
        </ElSelect>

        <!-- 版本徽标（矩阵 A1）：状态与基线取甘特端点返回的 planVersionStatus / basePlanVersionId -->
        <ElTag v-if="versionBadge" :type="versionBadge.type" size="default" effect="dark">
          {{ versionBadge.text }}
        </ElTag>
        <ElTag v-if="baseVersionLabel" type="info" size="default" effect="plain">
          基线 {{ baseVersionLabel }}
        </ElTag>

        <!-- 深链接入参提示（2026-11-30 增；P03 → P04）
             · 阶段：任务清单已按该阶段收窄（服务端 stageCodes）⇒ 说清「为什么只剩这些行」
             · 版本：带来的版本不在可见列表里 ⇒ 如实说「看不到这一版」，不静默改看别的版本 -->
        <ElTag v-if="incomingStageCode" type="warning" size="default" effect="plain">
          从订单结构页跳来：只看阶段 {{ stageLabelOf(incomingStageCode) }}
        </ElTag>
        <span v-if="incomingVersionMissing" class="toolbar-note">
          带来的版本 #{{ incomingVersionId }} 不在可见版本列表里（可能超出显示上限或不在授权范围）
        </span>

        <!-- 时间尺度：一档 = 一个 (看多少天, 一格多长) 组合 ⇒ 窗口与刻度合并成一个控件 -->
        <span class="label">时间尺度</span>
        <ElSelect
          :model-value="zoomLevelName"
          class="zoom-select"
          aria-label="时间轴时间尺度"
          size="default"
          style="width: 84px"
          title="时间尺度：一档同时决定看多少天和一格多长时间（小时看日内细节，天看日计划，周月看总览）"
          @update:model-value="setZoomLevel"
        >
          <ElOption v-for="opt in ZOOM_OPTIONS" :key="opt" :label="opt" :value="opt" />
        </ElSelect>
        <ElButton size="default" text title="把时间轴滚动到今天" @click="scrollToToday">
          回到今天
        </ElButton>

        <span class="window-label" :title="'当前时间窗：' + windowLabel">{{ windowLabel }}</span>

        <span class="label">维度</span>
        <ElSelect
          v-model="groupBy"
          size="default"
          style="width: 190px"
          :title="`当前组织方式：${GROUP_BY_OPTIONS.find((o) => o.value === groupBy)?.label ?? groupBy}`"
        >
          <ElOption
            v-for="opt in GROUP_BY_OPTIONS"
            :key="opt.value"
            :label="opt.label"
            :value="opt.value"
          />
        </ElSelect>

        <!-- 域信息已并入「版本」下拉（每个版本自带所属域）⇒ 不再单设「排程域」筛选 -->
        <DomainUnavailableBadge />

        <!-- 资源多选：后端已支持 resourceIds 过滤（计划员「只看某几条产线」） -->
        <ElSelect
          v-model="selectedResourceIds"
          multiple
          collapse-tags
          collapse-tags-tooltip
          size="default"
          style="width: 190px"
          placeholder="全部资源"
          :disabled="resourceOptions.length === 0"
          aria-label="资源筛选"
        >
          <ElOption
            v-for="opt in resourceOptions"
            :key="opt.id"
            :label="opt.label"
            :value="opt.id"
          />
        </ElSelect>

        <!-- 生产部门筛选（稿 §4 P04「按Domain、部门、资源、日期及订单定位」的「部门」）
             ✅ 2026-11-29（P04 H2）：所选部门**可提交服务端**（甘特端点 departmentIds）⇒ 覆盖整个计划窗口，
                不再只限于已加载的那批，「共 N 条」随之变成过滤后的数。
                选了「未配置部门」分组（无部门 Id、服务端表达不了）⇒ 只在已加载范围内筛选。 -->
        <ElSelect
          v-model="departmentFilter"
          multiple
          collapse-tags
          collapse-tags-tooltip
          size="default"
          style="width: 190px"
          placeholder="全部生产部门"
          :disabled="availableDepartments.length === 0"
          aria-label="生产部门筛选"
          title="按生产部门定位：所选部门由服务端筛选（覆盖整个计划窗口）；「未配置部门」只能在已加载范围内筛选"
        >
          <ElOption
            v-for="opt in availableDepartments"
            :key="opt.value"
            :label="opt.label"
            :value="opt.value"
          />
        </ElSelect>

        <!-- 只看延期：后端已给 isDelayed（前端不再自己算延期） -->
        <ElCheckbox v-model="onlyDelayed" class="gantt-filter-check">只看延期</ElCheckbox>

        <!-- 只看某几道工序：工序号是后端原样给的编码 -->
        <ElSelect
          v-model="operationFilter"
          multiple
          collapse-tags
          collapse-tags-tooltip
          size="default"
          style="width: 170px"
          placeholder="全部工序"
          :disabled="availableOperations.length === 0"
          aria-label="工序筛选"
        >
          <ElOption
            v-for="opt in availableOperations"
            :key="opt.value"
            :label="opt.label"
            :value="opt.value"
          />
        </ElSelect>

        <!-- 关键词搜索：甘特图 / 泳道 / 任务清单三处同源过滤
             ⚠️ 2026-12-02：原「订单号定位」框已并入这里（两个框看着重复，其实一个是
                「已加载范围」内搜、一个是服务端「整个计划」搜）。
                现在：输入＝已加载范围内搜（九路字段命中）；
                **回车**或点右边那条「在整个计划里按订单号找」＝把这词当订单号交服务端，
                在整个计划版本里找（不受已加载条数限制）。 -->
        <ElInput
          v-model="keyword"
          class="gantt-search"
          size="default"
          clearable
          placeholder="任务号 / 指示号 / 订单号 / 物料 / 资源"
          aria-label="搜索任务"
          title="在本次已加载的任务里搜索（任务号/指示号/订单号/物料/资源）；回车＝在整个计划里按订单号找"
          @keyup.enter="locateOrderInWholePlan"
        >
          <template #prefix>
            <Icon icon="vi-ep:search" />
          </template>
        </ElInput>
        <span
          v-if="hasLocalFilter || serverLocatorOn"
          class="search-hint"
          :title="`前端筛选后命中 ${filteredTasks.length} 条；本次已加载 ${loadedTaskCount} 条。尚未加载（被游标截断）的部分筛不到 ⇒ 「没筛到」不等于「没有」。${
            serverLocatorOn ? '（服务端已按部门/订单号筛选，「共 N 条」是过滤后的数。）' : ''
          }${serverOrderNo ? '（已按订单号定位：清空搜索框即可取消）' : ''}`"
        >
          命中 {{ filteredTasks.length }} 条 / 已加载 {{ loadedTaskCount }} 条
          <template v-if="serverOrderNo"> · 已按订单号「{{ serverOrderNo }}」定位</template>
        </span>
        <ElButton
          v-if="wholePlanOrderHint"
          link
          type="primary"
          size="small"
          class="search-hint-action"
          @click="locateOrderInWholePlan"
        >
          在整个计划里按订单号找「{{ keyword.trim() }}」
        </ElButton>

        <!-- 业务按钮跟在搜索框之后：与筛选控件同一行流式排布（窄屏只多换行，不再独占一行）。
             插单入口已撤（2026-11-05 用户要求）—— 该功能仍可在 /aps/ctp 页选用途触发。 -->
        <!-- 角色指示器 + 切换器（仅 mock 模式显示；生产模式自动隐藏） -->
        <ElDropdown
          v-if="apsAuth.mockAvailableRoles.length > 0"
          trigger="click"
          @command="switchMockRole"
        >
          <ElTag
            :type="ROLE_TAG[apsAuth.mockActiveRole]"
            effect="dark"
            class="role-badge"
            title="点击切换角色（仅演示模式可用）"
          >
            <Icon icon="vi-ep:user" />
            {{ apsAuth.mockActiveRole }}
            <Icon icon="vi-ep:arrow-down" class="role-caret" />
          </ElTag>
          <template #dropdown>
            <ElDropdownMenu>
              <ElDropdownItem
                v-for="r in apsAuth.mockAvailableRoles"
                :key="r"
                :command="r"
                :disabled="r === apsAuth.mockActiveRole"
              >
                <ElTag :type="ROLE_TAG[r]" size="small" effect="plain">{{ r }}</ElTag>
                <span class="role-hint">
                  {{
                    r === 'aps.viewer.management'
                      ? '只读'
                      : r === 'aps.admin.system'
                        ? '全部权限'
                        : ''
                  }}
                </span>
              </ElDropdownItem>
            </ElDropdownMenu>
          </template>
        </ElDropdown>
        <!-- §10A 白天人工调整：5 个独立中文业务入口（本页 4 项 + Order 页「已有订单提前」）
             V1 不提供"其它明确对象局部调整"万能入口（冻结文档 §十A） -->
        <ElDropdown trigger="click" :disabled="!canAnyDaytimeEntry" @command="onEntryCommand">
          <ElButton
            type="warning"
            plain
            :disabled="!canAnyDaytimeEntry"
            title="白天人工调整 — 4 个独立业务入口"
          >
            <Icon icon="vi-mdi:account-multiple-check" />
            白天人工调整
            <Icon icon="vi-ep:arrow-down" class="role-caret" />
          </ElButton>
          <template #dropdown>
            <ElDropdownMenu>
              <!-- 场景7/8/9 = 车间计划员（v0.2 稿 §4.9.1） -->
              <ElDropdownItem v-if="canWorkshopScenario" command="GANTT_ADJUSTMENT">
                甘特图调整（多个任务）
              </ElDropdownItem>
              <ElDropdownItem v-if="canWorkshopScenario" command="EQUIPMENT_FAILURE">
                设备故障后重排（多资源）
              </ElDropdownItem>
              <ElDropdownItem v-if="canWorkshopScenario" command="RESOURCE_CALENDAR_CHANGE">
                资源日历调整后重排（多资源）
              </ElDropdownItem>
              <!-- 场景10 = 仅系统管理员 -->
              <ElDropdownItem
                v-if="canDomainManualScenario"
                command="DOMAIN_MANUAL_RESCHEDULE"
                divided
              >
                整排程域人工重排
              </ElDropdownItem>
            </ElDropdownMenu>
          </template>
        </ElDropdown>
      </div>
    </div>

    <!-- ===== 视图切换（甘特图 / 任务清单）：同一份数据，切 Tab 不重新请求 =====
         提示（错误 / 空态）与 Tab 同一行：只放一行短标题，详细说明走 title 悬停 -->
    <div class="view-bar">
      <div class="view-tabs" role="tablist" aria-label="甘特图视图切换">
        <button
          v-if="canViewGanttTab"
          type="button"
          role="tab"
          class="view-tab"
          :class="{ 'is-active': viewTab === 'gantt' }"
          :aria-selected="viewTab === 'gantt'"
          @click="viewTab = 'gantt'"
        >
          甘特图
        </button>
        <button
          v-if="canViewLoadTab"
          type="button"
          role="tab"
          class="view-tab"
          :class="{ 'is-active': viewTab === 'load' }"
          :aria-selected="viewTab === 'load'"
          @click="viewTab = 'load'"
        >
          资源负荷
          <!-- 2026-12-02：计数改＝热力图里的**设备数**（旧口径是桶聚合行数，含人工行） -->
          <span class="view-tab-count">{{ loadRateHeatmap.rows.length }}</span>
        </button>
        <button
          type="button"
          role="tab"
          class="view-tab"
          :class="{ 'is-active': viewTab === 'tasks' }"
          :aria-selected="viewTab === 'tasks'"
          @click="viewTab = 'tasks'"
        >
          任务清单
          <span
            class="view-tab-count"
            title="服务端全量命中数（同一时间窗与资源筛选；清单分页显示，本页只加载一页）"
            >{{ taskListTotalText }}</span
          >
        </button>
        <button
          v-if="canViewMesTab"
          type="button"
          role="tab"
          class="view-tab"
          :class="{ 'is-active': viewTab === 'mes' }"
          :aria-selected="viewTab === 'mes'"
          @click="viewTab = 'mes'"
        >
          MES 衔接
          <span
            class="view-tab-count"
            title="服务端全量命中批数（MES 衔接清单分页显示，本页只加载一页）"
            >{{ mesTotalText }}</span
          >
        </button>
      </div>

      <!-- 错误 / 空状态：一行短提示（悬停看完整说明） -->
      <!-- ⚠️ 可见性门命中（这一版当前读不了）⇒ 「加载失败」这类话术让位给版本提示位（见下方 ElAlert） -->
      <span
        v-if="error && !versionBlocked"
        class="view-bar-note is-error"
        :title="`加载失败：${error}`"
      >
        <Icon icon="vi-ep:warning-filled" />
        加载失败：{{ error }}
      </span>
      <span
        v-else-if="scheduleStore.moreError && !versionBlocked"
        class="view-bar-note is-error"
        :title="scheduleStore.moreError"
      >
        <Icon icon="vi-ep:warning-filled" />
        加载更多失败：{{ scheduleStore.moreError }}
        <ElButton link size="small" @click="loadMoreGantt">重试</ElButton>
      </span>
      <span v-else-if="emptyKind" class="view-bar-note" :title="EMPTY_TEXT[emptyKind].hint">
        <Icon icon="vi-ep:info-filled" />
        {{ EMPTY_TEXT[emptyKind].title }}
        <!-- 空窗但该版本确实有任务：把那批任务的真实区间摆出来，并给一键跳转
             （否则用户只看到「没有任务」，分不清是没数据还是没看对时间） -->
        <template v-if="emptyKind === 'window-empty'">
          <template v-if="taskSpan">
            该版本 {{ versionTotalTasks ?? 0 }} 条任务排在 {{ taskSpanText }}，不在当前时间窗（{{
              windowLabel
            }}）
          </template>
          <ElButton link size="small" :loading="taskSpanLoading" @click="jumpToTaskSpan">
            跳到任务所在时间
          </ElButton>
        </template>
      </span>
      <!-- 5号位 limit 生效后：窗口内任务超过单次上限时明示「已加载 / 共 N 条」，可下滑或点按钮继续 -->
      <span
        v-else-if="hasMoreInWindow"
        class="view-bar-note"
        :title="`当前时间范围共 ${ganttData?.totalTasks ?? '未知'} 条任务，已加载 ${stats.total} 条（单次上限 ${ganttData?.limit ?? 4000}）。向下滚动甘特图可继续加载。`"
      >
        <Icon icon="vi-ep:info-filled" />
        已加载前 {{ stats.total }} 条 / 共 {{ ganttData?.totalTasks ?? '?' }} 条，向下滚动继续加载
        <ElButton link size="small" :loading="scheduleStore.loadingMore" @click="loadMoreGantt">
          加载更多
        </ElButton>
      </span>

      <!-- 右侧：统计 KPI + 图例（图例只描述甘特条，任务清单页签下隐藏） -->
      <div class="view-bar-right">
        <span
          class="stat"
          :title="`资源＝当前窗口内后端返回的资源数；泳道＝当前维度下的分组行数（多级组织方式下含父级汇总行）；域分项＝当前筛选生效的任务按排程域分布（合计＝任务清单条数）`"
        >
          资源 <strong>{{ ganttData?.resources.length ?? 0 }}</strong> | 泳道
          <strong>{{ lanes.length }}</strong
          ><!-- 域分项只在 **≥2 个域** 时显示：
                单域时它恒等于「任务清单」那个数（各域之和 = 生效条数）⇒ 并排两个一样的数纯属重复。
                多域时它才是真正的「分布」信息（哪个域多少条），必须留。 -->
          <template v-if="availableDomains.length > 1"
            ><span
              v-for="dk in availableDomains"
              :key="dk"
              class="stat-domain"
              :style="{ color: domainColor(dk) }"
            >
              | {{ domainLabel(dk) }} <strong>{{ domainCounts[dk] ?? 0 }}</strong></span
            ></template
          >
          <!-- 未排期任务（桶体 bucketStart 缺键 ⇒ 无计划开始时间）：可见去处，不静默丢 -->
          <ElTooltip v-if="unscheduledLoad.count > 0" placement="bottom" :show-after="100">
            <template #content>
              <div class="impacted-tooltip">
                <div class="impacted-tooltip-title">
                  未排期任务（无计划开始时间）共 {{ unscheduledLoad.count }} 条：
                </div>
                <ul class="impacted-tooltip-list">
                  <li v-for="r in unscheduledLoad.rows.slice(0, 10)" :key="r.resourceId">
                    <span class="impacted-tooltip-res">
                      {{
                        r.resourceCode ||
                        r.resourceName ||
                        (r.resourceId === -1 ? '人工（未指定设备）' : `资源 #${r.resourceId}`)
                      }}
                    </span>
                    <span>{{ r.taskCount }} 条</span>
                  </li>
                  <li v-if="unscheduledLoad.rows.length > 10" class="impacted-tooltip-more">
                    …还有 {{ unscheduledLoad.rows.length - 10 }} 个资源
                  </li>
                </ul>
              </div>
            </template>
            <span
              class="stat-unscheduled"
              :title="`未排期任务 ${unscheduledLoad.count} 条（无计划开始时间）`"
            >
              | 未排期 <strong>{{ unscheduledLoad.count }}</strong>
            </span>
          </ElTooltip>
          <!-- P5 §12 受影响订单：现有 KPI 行内追加；0 新面板 -->
          <ElTooltip v-if="impactedTaskIds.length > 0" placement="bottom" :show-after="100">
            <template #content>
              <div class="impacted-tooltip">
                <div class="impacted-tooltip-title">
                  受设备故障影响的任务（{{ impactedTaskIds.length }} 个）：
                </div>
                <ul class="impacted-tooltip-list">
                  <li v-for="t in impactedTaskList.slice(0, 10)" :key="t.taskId">
                    <code>{{ t.taskNo }}</code>
                    <span class="impacted-tooltip-res">@ {{ t.resourceCode }}</span>
                  </li>
                  <li v-if="impactedTaskList.length > 10" class="impacted-tooltip-more">
                    …还有 {{ impactedTaskList.length - 10 }} 个
                  </li>
                </ul>
              </div>
            </template>
            <span
              class="stat-impacted"
              :class="{ 'is-active': filterImpactedOnly }"
              role="button"
              :title="filterImpactedOnly ? '点击取消只看受影响' : '点击只看受影响任务'"
              @click="filterImpactedOnly = !filterImpactedOnly"
            >
              <Icon icon="vi-mdi:alert-circle" />
              | 受影响 <strong>{{ impactedTaskIds.length }}</strong>
            </span>
          </ElTooltip>
        </span>

        <div v-show="viewTab === 'gantt'" class="gantt-legend" aria-hidden="true">
          <span v-for="item in legendItems" :key="item.label" class="legend-item">
            <i class="legend-swatch" :style="{ background: item.color }"></i>{{ item.label }}
          </span>
        </div>
      </div>
    </div>

    <!-- ===== 计划版本可见性门（2026-12-03）：这一版当前读不了（后端 409）=====
         摆在整个视图区**上方**（三个页签共用一条）：照后端原话说明，
         不是「加载失败」⇒ 不弹错误、不重试（重试只是把同一版再拒一次）。 -->
    <ElAlert
      v-if="versionBlockedNotice"
      :type="versionBlockedNotice.type"
      :closable="false"
      show-icon
      :title="versionBlockedNotice.text"
      class="version-blocked-alert"
    />

    <!-- ===== 甘特图 =====
         软拖动（4号位文档第 6 节最后一句 + 第 24 节）：
         - VIEWER 角色 :readonly=true，整图不可拖
         - PMC+ 角色   :readonly=false，任务条可拖（lane 行仍然 task.readonly=true）
         - 拖完不直接写库：DhxGantt wrapper 的 onBeforeTaskChanged 永远 return false → 自动回滚位置
         - 然后 emit taskDragEnd → 这里弹确认 → 走 runApi.triggerReschedule（runType=LOCAL_RESCHEDULE）→ Candidate 页 -->
    <div v-show="viewTab === 'gantt'" class="gantt-area" @dblclick.capture="handleAreaDblClick">
      <DhxGantt
        ref="ganttRef"
        :tasks="dhxTasks"
        :readonly="!canManualReschedule"
        :allow-resize="false"
        :allow-progress="false"
        :scale-unit="dateRange.scaleUnit"
        :date-from="dateRange.from"
        :date-to="dateRange.to"
        :show-compare="false"
        :show-actual="false"
        :highlight-task-ids="impactedTaskIds"
        :load-bands="loadBands"
        :qty-unit="sharedQtyUnit"
        @task-click="handleTaskClick"
        @task-dbl-click="handleTaskDblClick"
        @task-context-menu="handleTaskContextMenu"
        @task-drag-end="handleTaskDragged"
        @task-drag-rejected="handleTaskDragRejected"
        @near-bottom="handleGanttNearBottom"
        @zoom-change="onZoomChange"
      />
    </div>

    <!-- ===== 资源负荷视图（行=设备 × 列=业务日，色深=①日历负荷率）=====
         数据源 = 5号位 `/resource-load`（设备 × 业务日；矩阵 A6/A7）——**只含设备**。
         ⚠️ 2026-12-02 改口径：旧的「任务数热力图」（`/buckets`）已撤除，
            原因：① 任务数不是产能占用（拆批越多越虚）；② `/buckets` 的资源行混进了
            人工能力槽与「人工（未指定设备）」行 ⇒ 资源负荷页不该有人工。 -->
    <div v-show="viewTab === 'load'" class="load-pane">
      <!-- 这张图是什么 + 图例 + 统计周期口径（2026-12-02：图例必须写清色深代表什么） -->
      <div class="load-note">
        <b>每格＝1 台设备 × 1 个业务日；色深＝当日日历负荷率</b>
        （当日已排工时 ÷ 当日可用日历小时）。<b>只画设备</b>，人工槽不在本图内。
        <span class="load-legend">
          <span class="load-legend-bar" aria-hidden="true"></span>
          <span class="load-legend-text">浅＝低负荷，深＝高负荷（0% → 100%）</span>
          <span class="load-legend-na" aria-hidden="true"></span>
          <span class="load-legend-text">斜纹＝分母未判定（当日没有可用日历，算不出率）</span>
          <span class="load-legend-blank" aria-hidden="true"></span>
          <span class="load-legend-text">留白＝当日无排产</span>
        </span>
        <span class="load-note-caliber">
          统计周期＝<b>{{ loadRateWindow.from }} ~ {{ loadRateWindow.lastDay }}</b
          >（当前时间窗，最多 30 天；负荷率端点窗口上限 31 天）。 分母「当日可用日历小时」按<b
            >设备 → 部门 → 工厂三级继承</b
          >取：设备自己没登记就取部门日历，
          部门也没有就取工厂日历（这就是部门／工厂兜底）；三级都没有 ⇒ 分母未判定（图上斜纹，
          <b>不是 0%</b>）。16 小时是<b>固定口径的满负荷参照</b>（②16h 负荷率），
          <b>不等于</b>实际可用时间。Setup 换型时长后端没有持久列 ⇒ 不进本图的分子分母。
        </span>
      </div>

      <!-- 筛选（设备 / 部门 / 日期）：热力图与下方明细表**共用**同一套筛选 -->
      <div class="load-rate-tools">
        <ElInput
          v-model="loadRateKeyword"
          placeholder="按设备编码 / 名称筛选"
          clearable
          size="small"
          style="width: 220px"
        />
        <!-- 设备归属部门筛选（2026-11-20；F1）：v0.2 P12「可按日期/设备/部门查询」
             ⚠️ 2026-11-25（PL1 两列都出）：本下拉按**设备归属部门**收窄，
             任务执行部门另有独立下拉（PL2 甲多值，任一命中即入选）⇒ 两个下拉分开标注。 -->
        <ElSelect
          v-model="loadRateDeptFilter"
          placeholder="全部设备归属部门"
          clearable
          size="small"
          style="width: 190px"
          aria-label="负荷表设备归属部门筛选"
        >
          <ElOption
            v-for="d in loadRateDeptOptions"
            :key="d.value"
            :label="d.label"
            :value="d.value"
          />
        </ElSelect>
        <!-- 任务执行部门筛选（2026-11-25 补；PL1 两列都出 + PL2 甲多值投影） -->
        <ElSelect
          v-model="loadRateExecDeptFilter"
          placeholder="全部任务执行部门"
          clearable
          size="small"
          style="width: 190px"
          aria-label="负荷表任务执行部门筛选"
        >
          <ElOption
            v-for="d in loadRateExecDeptOptions"
            :key="d.value"
            :label="d.label"
            :value="d.value"
          />
        </ElSelect>
        <!-- 日期筛选（2026-11-23 补；v0.2 P12「可按日期/设备/部门查询」）：本窗口内按业务日收窄 -->
        <ElDatePicker
          v-model="loadRateDateFilter"
          type="date"
          size="small"
          value-format="YYYY-MM-DD"
          placeholder="全部日期"
          clearable
          style="width: 160px"
          aria-label="负荷表日期筛选"
        />
        <span class="load-rate-count">
          共 {{ loadRateFiltered.length }} 行
          <template v-if="loadRateRows.length !== loadRateFiltered.length">
            （已按筛选，自 {{ loadRateRows.length }} 行）
          </template>
        </span>
        <ElButton
          v-if="scheduleStore.resourceLoad?.resourcesTruncated"
          size="small"
          type="warning"
          plain
          title="窗内排产设备超过 200 台，后端只返回了前 200 台；用上方「资源」多选可收窄"
        >
          设备已截断（只统计前 200 台）
        </ElButton>
      </div>

      <ElAlert
        v-if="loadRateWindow.clamped"
        type="warning"
        :closable="false"
        show-icon
        title="负荷率端点窗口上限 31 天，这里只统计了前 30 天"
        class="load-rate-alert"
      />
      <ElAlert
        v-if="scheduleStore.resourceLoadError"
        type="error"
        :closable="false"
        show-icon
        :title="`负荷率取数失败：${scheduleStore.resourceLoadError}`"
        class="load-rate-alert"
      />
      <ElAlert
        v-else-if="scheduleStore.resourceLoad?.scopeDenied"
        type="warning"
        :closable="false"
        show-icon
        title="这个计划版本不在你的数据范围内（越权），看不到负荷率"
        class="load-rate-alert"
      />
      <ElAlert
        v-else-if="scheduleStore.resourceLoad && scheduleStore.resourceLoad.versionExists === false"
        type="warning"
        :closable="false"
        show-icon
        title="这个计划版本不存在，换一版看看"
        class="load-rate-alert"
      />

      <div v-if="scheduleStore.resourceLoadLoading" class="load-rate-loading">负荷率加载中…</div>
      <ElEmpty
        v-else-if="!loadRateFiltered.length"
        :description="
          scheduleStore.resourceLoad
            ? '这个时间窗里没有设备负荷数据。换个时间窗，或在上方选几台设备再试。'
            : '负荷率暂无数据。'
        "
        :image-size="60"
      />
      <div v-else class="load-grid-wrap">
        <div
          class="load-grid"
          :style="{
            gridTemplateColumns: `220px repeat(${loadRateHeatmap.columns.length}, minmax(48px, 1fr))`
          }"
        >
          <div
            v-for="cell in loadRateGridCells"
            :key="cell.key"
            class="load-cell"
            :class="
              cell.kind === 'value'
                ? 'load-value'
                : cell.kind === 'label'
                  ? 'load-row-label'
                  : 'load-head'
            "
            :style="cell.style"
            :title="cell.title"
          >
            <template v-if="cell.kind === 'label'">
              <span class="load-row-name">{{ cell.text }}</span>
              <span v-if="cell.sub" class="load-row-sub">{{ cell.sub }}</span>
            </template>
            <template v-else>{{ cell.text }}</template>
          </div>
        </div>
      </div>

      <!-- ===== P12 负荷率（设备 × 业务日；5号位 2026-11-17 r14239；矩阵 A6/A7）===== -->
      <div class="load-rate">
        <div class="load-rate-head">
          <span class="load-rate-title">负荷率明细（设备 × 日）</span>
          <span class="load-rate-caliber">
            ①日历负荷率＝当日已排 ÷
            当日可用日历小时（分母按设备/部门/工厂三级继承，见「日历依据」）； ②16h 负荷率＝当日已排
            ÷ 16 小时（固定口径，不等于实际可用时间）； ③Setup 换型损失率暂无数据条件。
            「设备归属部门」＝这台设备归哪个课室管（主数据固定）；
            「任务执行部门」＝当日在这台设备上干活的课室（一行可能有多个，用「、」分隔）。
            <strong class="load-rate-drill-hint"
              >点任意一行可回到甘特图看当天该设备的实际排产</strong
            >
          </span>
          <span class="load-rate-caliber-detail">
            <b>三个量各是什么</b>：<b>日历可用时间</b>＝设备当天真正能排产的小时数（按设备 → 部门 →
            工厂三级继承解析，设备没登记就往上取；三级都没有＝<b>分母未判定</b>，不是 0）；
            <b>排产量</b>＝当天实际排出去的工时（任务工时按日切分）；
            <b>Setup 占用</b>＝换型时间，后端<b>没有持久列</b> ⇒ ③列恒显「未具备数据条件」，
            换型时长也<b>不进</b>①②的分子分母。
            <b>16 小时</b>是<b>固定口径的满负荷参照</b>（②列＝当日已排 ÷ 16），
            用来跨设备比「排得满不满」，<b>不等于</b>某台设备的实际可用时间（那台设备可能只有 8
            小时班）。
          </span>
        </div>

        <!-- ⚠️ 2026-12-02：筛选行 / 告警条 / 加载态 / 空态已上移到热力图上方
             （同一套筛选同时作用于热力图与下方明细表 ⇒ 两块永远一致）。 -->

        <template v-if="!scheduleStore.resourceLoadLoading && loadRateFiltered.length">
          <!-- 部门级汇总（2026-11-20 补；F1）
               v0.2 P12：「设备资源按设备分别计算，部门级如需汇总只能以可信同口径的分子分母重算
               且不跨Domain，不允许直接平均百分比」⇒ 本表＝Σ已排工时 ÷ Σ可用日历小时（页面重算）。
               ⚠️ 2026-11-25（PL1 两列都出）：分组键＝**设备归属部门**（与行表主列一致）；
               「任务执行部门」是**多值**且前端拿不到「按执行部门拆分的工时」⇒ 不能在前端按执行部门汇总
               （按多值归组会把同一行工时重复计到每个执行部门）⇒ 该口径待 3号位 裁（见我方 11-25 函）。 -->
          <div class="load-rate-dept-summary">
            <div class="load-rate-dept-summary-head">
              <span class="load-rate-dept-summary-title"
                >部门级汇总（按设备归属部门分组 · 当前筛选范围重算）</span
              >
              <span
                class="load-rate-count"
                title="部门负荷率＝部门已排工时合计 ÷ 部门可用日历小时合计（把各设备的分子分母分别相加后再相除，不是把各设备的百分率求平均）。分母只算分母已判定的设备行；分母未判定的行其已排工时仍计入分子。分母纳入条件＝该设备窗内有授权任务（PL3 甲：分子分母同按任务执行部门判定）。"
              >
                分子分母重算，非各设备百分率平均
              </span>
            </div>
            <ElTable
              :data="loadRateDeptSummary"
              size="small"
              border
              max-height="240"
              style="width: 100%"
            >
              <ElTableColumn label="设备归属部门" min-width="190" show-overflow-tooltip>
                <template #default="{ row }">
                  {{ row.departmentName }}{{ deptScopeNote(row.departmentCode) }}
                </template>
              </ElTableColumn>
              <ElTableColumn label="设备数" width="90" align="right">
                <template #default="{ row }">{{ row.deviceCount }}</template>
              </ElTableColumn>
              <ElTableColumn label="已排工时" width="110" align="right">
                <template #default="{ row }">{{ row.scheduledHours }} h</template>
              </ElTableColumn>
              <ElTableColumn label="可用日历小时" width="130" align="right">
                <template #default="{ row }">
                  {{ row.resolvedRowCount > 0 ? `${row.availableHours} h` : '未提供' }}
                </template>
              </ElTableColumn>
              <ElTableColumn label="部门日历负荷率" width="140" align="right">
                <template #default="{ row }">{{ loadRateDeptRateText(row) }}</template>
              </ElTableColumn>
              <ElTableColumn label="分母未判定的行" width="140" align="right">
                <template #default="{ row }">{{ row.excludedRowCount }}</template>
              </ElTableColumn>
            </ElTable>
            <p class="load-rate-dept-note">
              「分母未判定的行」＝该设备当日没有合法可用日历（含日历当天休息、设备无日历登记，
              或工厂维不在授权范围被剔除）；这些行的已排工时仍计入分子，因此部门负荷率可能超过
              100%。
            </p>
          </div>
          <!-- 点行 = P12 → P04 回钻（同一版本、窗口收到该日、资源收窄到该设备） -->
          <ElTable
            :data="loadRatePaged"
            size="small"
            border
            max-height="420"
            style="width: 100%"
            class="load-rate-drill"
            @row-click="drillLoadRowToGantt"
          >
            <ElTableColumn label="设备" min-width="170" show-overflow-tooltip>
              <template #default="{ row }">
                {{ loadRateResourceText(row) }}
              </template>
            </ElTableColumn>
            <!-- 设备归属部门（2026-11-20 补；F1：5号位 r14322 起负荷行带部门三列）
                 ⚠️ 2026-11-25（PL1 裁「两列都出」）：本列＝**设备归属部门**（主数据，回答「设备归谁管」），
                 任务执行部门另立一列（回答「这批活是谁的」）⇒ 两列不可再压进同一字段。 -->
            <ElTableColumn label="设备归属部门" min-width="170" show-overflow-tooltip>
              <template #default="{ row }">{{ loadRateDeptText(row) }}</template>
            </ElTableColumn>
            <!-- 任务执行部门（2026-11-25 补；PL1 两列都出 + PL2 甲多值投影） -->
            <ElTableColumn label="任务执行部门" min-width="170" show-overflow-tooltip>
              <template #default="{ row }">
                <span :title="loadRateExecDeptTitle(row)">{{ loadRateExecDeptText(row) }}</span>
              </template>
            </ElTableColumn>
            <ElTableColumn label="日期" width="110">
              <template #default="{ row }">
                {{ String(row.businessDate).slice(0, 10) }}
              </template>
            </ElTableColumn>
            <ElTableColumn label="排产工时" width="100" align="right">
              <template #default="{ row }"> {{ row.scheduledHours }} h </template>
            </ElTableColumn>
            <ElTableColumn label="任务数" width="90" align="right">
              <template #default="{ row }">
                {{ row.taskCount }}
              </template>
            </ElTableColumn>
            <ElTableColumn label="可用日历小时" width="120" align="right">
              <template #default="{ row }">
                {{
                  row.calendarAvailableHours != null ? `${row.calendarAvailableHours} h` : '未提供'
                }}
              </template>
            </ElTableColumn>
            <ElTableColumn label="日历依据" width="100">
              <template #default="{ row }">
                {{ loadRateCalendarSourceText(row) }}
              </template>
            </ElTableColumn>
            <ElTableColumn label="①日历负荷率" width="130" align="right">
              <template #default="{ row }">
                <span :title="row.notApplicableReason ?? ''">{{ loadRateCalendarText(row) }}</span>
                <span v-if="loadRateCalendarHint(row)" class="load-rate-hint">
                  {{ loadRateCalendarHint(row) }}
                </span>
              </template>
            </ElTableColumn>
            <ElTableColumn label="②16h 负荷率" width="110" align="right">
              <template #default="{ row }">
                {{ row.fixed16LoadRatePct != null ? `${row.fixed16LoadRatePct}%` : '未提供' }}
              </template>
            </ElTableColumn>
            <ElTableColumn label="③Setup 换型损失率" width="150">
              <template #default="{ row }">
                <span :title="loadRateSetupTitle(row)">{{ loadRateSetupText(row) }}</span>
              </template>
            </ElTableColumn>
            <!-- 计划Setup小时（2026-11-20 补；备案第 14 条）：
                 读 `setupHours`（Q-b：恒 null，不代算）⇒ 缺键显「未具备数据条件」（不是 0 h） -->
            <ElTableColumn label="计划Setup小时" width="120" align="right">
              <template #default="{ row }">{{ loadRateSetupHoursText(row) }}</template>
            </ElTableColumn>
          </ElTable>

          <div class="load-rate-pager">
            <ElButton :disabled="loadRatePage <= 1" @click="loadRatePage = 1">首页</ElButton>
            <ElButton :disabled="loadRatePage <= 1" @click="loadRatePage = loadRatePage - 1">
              上一页
            </ElButton>
            <span class="load-rate-count">第 {{ loadRatePage }} / {{ loadRateTotalPages }} 页</span>
            <ElButton
              :disabled="loadRatePage >= loadRateTotalPages"
              @click="loadRatePage = loadRatePage + 1"
            >
              下一页
            </ElButton>
          </div>
        </template>
      </div>
    </div>

    <!-- ===== 任务清单（服务端读面；5号位 2026-11-16 矩阵 A4 / r14237）=====
         与甘特时间轴同窗；行 = 服务端一页；只展示读面真有的字段，缺键显「未提供」 -->
    <div v-show="viewTab === 'tasks'" class="task-list-pane">
      <!-- 面板自带的服务端筛选（与甘特工具栏筛选是两套，页面上分开标注） -->
      <div class="task-list-filters">
        <!-- 时间窗（v0.2 P05 第一屏「今天/本周/未来与自选时间窗」；备案第 5 条） -->
        <ElSelect
          v-model="taskPaneWindowMode"
          size="small"
          style="width: 150px"
          aria-label="任务清单时间窗"
          title="清单自己的时间窗：默认跟随甘特图窗口，改动只影响本面板"
        >
          <ElOption
            v-for="opt in TASK_PANE_WINDOW_OPTIONS"
            :key="opt.value"
            :label="opt.label"
            :value="opt.value"
          />
        </ElSelect>
        <ElDatePicker
          v-if="taskPaneWindowMode === 'custom'"
          v-model="taskPaneCustomRange"
          type="daterange"
          size="small"
          value-format="YYYY-MM-DD"
          range-separator="至"
          start-placeholder="开始日期"
          end-placeholder="结束日期"
          style="width: 230px"
          aria-label="任务清单自选时间窗"
        />
        <ElInput
          v-model="taskPaneKeyword"
          class="task-pane-keyword"
          size="small"
          clearable
          placeholder="物料编码 / 物料名称 / 任务号 / 所属订单号"
          aria-label="任务清单关键词"
        >
          <template #prefix>
            <Icon icon="vi-ep:search" />
          </template>
        </ElInput>
        <ElSelect
          v-model="taskPaneHasWorkOrder"
          size="small"
          style="width: 150px"
          placeholder="MES 工单"
          aria-label="MES 工单筛选"
          title="按「有没有 MES 工单号」过滤（不是「无需 MES」分类——后端未提供该分类）"
        >
          <ElOption label="全部工单情况" value="all" />
          <ElOption label="有 MES 工单号" value="with" />
          <ElOption label="无 MES 工单号" value="without" />
        </ElSelect>
        <ElSelect
          v-model="taskPaneStages"
          multiple
          collapse-tags
          collapse-tags-tooltip
          size="small"
          style="width: 180px"
          placeholder="全部阶段"
          :disabled="taskPaneStageOptions.length === 0"
          aria-label="阶段筛选"
          title="阶段选项取已加载数据的去重阶段（中文名按冻结文档 StageDict 翻，未收录则显示原码）"
        >
          <ElOption
            v-for="code in taskPaneStageOptions"
            :key="code"
            :label="stageLabelOf(code)"
            :value="code"
          />
        </ElSelect>
        <!-- 工序（2026-11-29 补；5号位 11-23 复函 §一.6）：服务端 operationCodes（逗号串）
             ⚠️ 与甘特工具栏那个「只看工序」是两套：那个是前端过滤，这个是服务端过滤 -->
        <ElSelect
          v-model="taskPaneOperations"
          multiple
          collapse-tags
          collapse-tags-tooltip
          size="small"
          style="width: 180px"
          placeholder="全部工序"
          :disabled="taskPaneOperationOptions.length === 0"
          aria-label="工序筛选"
          title="工序选项取已加载任务的去重工序（读面不给工序字典；工序名缺失时只显示工序编码）"
        >
          <ElOption
            v-for="opt in taskPaneOperationOptions"
            :key="opt.value"
            :label="opt.label"
            :value="opt.value"
          />
        </ElSelect>
        <!-- 生产部门（2026-11-20 补；v0.2 P05「第一屏：…授权部门…」）：服务端 departmentIds -->
        <ElSelect
          v-model="taskPaneDepartments"
          multiple
          collapse-tags
          collapse-tags-tooltip
          size="small"
          style="width: 190px"
          placeholder="全部部门"
          :disabled="taskPaneDepartmentOptions.length === 0"
          aria-label="生产部门筛选"
          title="部门选项取已加载任务的去重部门（读面不给部门字典）"
        >
          <ElOption
            v-for="opt in taskPaneDepartmentOptions"
            :key="opt.value"
            :label="opt.label"
            :value="opt.value"
          />
        </ElSelect>
        <!-- 资源（设备 / 人工槽）（2026-11-20 补；v0.2 P05「第一屏：…资源设备或人工槽…」；备案第 4 条）
             服务端 `resourceIds`（重复键）⇒ 与甘特图顶部的资源筛选**分开**：这里改只影响本面板 -->
        <ElSelect
          v-model="taskPaneResourceIds"
          multiple
          collapse-tags
          collapse-tags-tooltip
          size="small"
          style="width: 190px"
          placeholder="全部资源"
          :disabled="resourceOptions.length === 0"
          aria-label="任务清单资源筛选"
          title="按设备/人工槽筛选任务（服务端过滤；选项取页面已见过的资源全集）"
        >
          <ElOption
            v-for="opt in resourceOptions"
            :key="opt.id"
            :label="opt.label"
            :value="opt.id"
          />
        </ElSelect>
        <!-- APS 计划状态（2026-11-20 补；v0.2 P05「…任务状态…」） -->
        <ElSelect
          v-model="taskPaneStatus"
          size="small"
          clearable
          style="width: 130px"
          placeholder="全部状态"
          :disabled="taskPaneStatusOptions.length === 0"
          aria-label="APS 计划状态筛选"
          title="按 APS 计划状态过滤（后端原值等值匹配）"
        >
          <ElOption
            v-for="opt in taskPaneStatusOptions"
            :key="opt.value"
            :label="opt.label"
            :value="opt.value"
          />
        </ElSelect>
        <ElSelect
          v-model="taskPaneSortBy"
          size="small"
          style="width: 130px"
          aria-label="排序字段"
          title="「按任务 ID」是内部任务序号（后端 2026-11-18 r14264 修复后可用）；业务排序用「按任务号」"
        >
          <ElOption label="按计划开始" value="plannedStart" />
          <ElOption label="按计划数量" value="quantity" />
          <ElOption label="按物料编码" value="materialCode" />
          <ElOption label="按任务号" value="taskNo" />
          <ElOption label="按任务 ID" value="id" />
        </ElSelect>
        <ElSelect v-model="taskPaneSortDir" size="small" style="width: 96px" aria-label="排序方向">
          <ElOption label="升序" value="asc" />
          <ElOption label="降序" value="desc" />
        </ElSelect>
        <span class="task-list-muted">
          上方工具栏的「只看延期 / 只看工序 / 搜索」只作用于甘特图；本面板的时间窗、资源与部门筛选
          只作用于本面板
        </span>
      </div>

      <!-- 第一屏身份（v0.2 P05「真实Domain/PV/Cutoff」）：排程域 / 计划版本 / 数据截至 -->
      <div class="task-list-identity">
        <span
          >排程域 <strong>{{ taskPaneDomainText }}</strong></span
        >
        <span
          >计划版本 <strong>{{ taskPaneVersionCodeText }}</strong></span
        >
        <span
          >数据截至 <strong>{{ mesTime(currentVersionCutoffTime) }}</strong></span
        >
      </div>

      <!-- 三个数分列（§0.2 ③ + v0.2 P05「服务端总命中数 / 已加载数 / 当前局部已筛数」必须分列） -->
      <div class="task-list-head">
        <span>任务清单（{{ taskPaneWindow.label }}）</span>
        <span class="task-list-counts">
          服务端总命中 <strong>{{ taskListTotalText }}</strong> ｜ 已加载
          <strong>{{ taskListLoadedCount }}</strong> ｜ 当前局部已筛
          <strong>{{ taskListLocalCount }}</strong>
        </span>
        <!-- 2026-12-02：把「为什么看着一大片重复」讲清楚（用户 2026-12-02 反馈）
             ⚠️ 事实（后端 `Task` 实体注释 + dev 实测 PV 999692）：
             ① **一道工序一行** —— 同一执行批（同一「任务号（执行批）」）下，每道工序各占一行，
                数量/执行批数量相同，**只有工序与起止时间不同** ⇒ 不是重复数据；
             ② **一批可能拆成多个执行批** —— 同订单同物料同工序会有多个不同任务号、数量不同的行
                （dev 实测：同订单 FINAL_FG-CDU16-30D / M201 被拆成 3 + 2，且两批开始时间相同＝并行）。
             ⚠️ 2026-12-02 第三轮：**拆批依据已定因**（5号位 R6）—— 批次量来自
                `TaskSplitRuleConfig`（Min／Max／Preferred；实测 136/68/68 ＝ Max=136、Min=68）
                ⇒ 「执行批数量」列（整批数量）与「计划数量」列（本行数量）**分列摆**，
                差异一眼可见；**并行开排**是否预期仍等 1号位 给口径。 -->
        <ElTooltip
          placement="bottom-start"
          :width="400"
          content="为什么这一片行看起来几乎一样？① 每道工序各占一行：同一「任务号（执行批）」下，工序不同、起止时间不同，数量相同——不是重复数据。② 一批也可能被拆成多个执行批：同订单同物料同工序会出现几个任务号、数量不同的行（例如 136 拆成 68 + 68）。拆批依据＝批次规则（最小/最大/建议批量，例如最大 136、最小 68）；「执行批数量」列是整批数量，「计划数量」列是这一行的数量，对照即知拆了几份。"
        >
          <span class="task-list-why">
            <Icon icon="vi-mdi:information-outline" /> 为什么看着重复？
          </span>
        </ElTooltip>
        <!-- 列开关（2026-11-20 补；A6）：只控制本面板哪些列显示，不改取数、不改甘特图 -->
        <span class="task-list-head-actions">
          <ElPopover placement="bottom-end" :width="180" trigger="click">
            <template #reference>
              <ElButton
                size="small"
                plain
                title="勾选要显示的列（默认全开；关掉只是不显示，数据仍在）"
              >
                <Icon icon="vi-ep:tickets" />
                列开关
              </ElButton>
            </template>
            <div class="task-list-col-switch">
              <ElCheckbox
                v-for="col in TASK_PANE_OPTIONAL_COLUMNS"
                :key="col.key"
                v-model="taskPaneOptionalColumns[col.key]"
              >
                {{ col.label }}
              </ElCheckbox>
            </div>
          </ElPopover>
          <!-- 导出按钮跟着任务清单走：导出内容就是当前页这张表 -->
          <ElButton
            size="small"
            plain
            title="导出当前页已加载的任务（CSV；服务端是分页的，本页不等于全部）"
            @click="exportTaskList"
          >
            <Icon icon="vi-ep:download" />
            导出本页
          </ElButton>
        </span>
      </div>

      <ElAlert
        v-if="taskListError"
        :title="`任务清单加载失败：${taskListError}`"
        type="error"
        :closable="false"
        show-icon
        class="task-list-error"
      />

      <!-- 空态只在服务端明确说「命中 0 条」时出现；取数失败只留错误条，不说「没有任务」（§0.2 ②④） -->
      <ElEmpty
        v-if="!taskListLoading && !taskListError && taskListTotal === 0"
        :description="taskListEmptyText"
        :image-size="60"
      />
      <ElTable
        v-else
        :data="taskListLocalRows"
        size="small"
        border
        max-height="520"
        v-loading="taskListLoading"
        row-key="taskId"
        style="width: 100%"
      >
        <!-- 列序按「车间看单」的读法重排（0号位 2026-11-07 审核 B-01）：
             物料 → 阶段 → 部门 → 资源/人工槽 → 工序 → 数量 → 时间 → 状态 → MES。
             ⚠️ 订单号 / 客户交期 / 延期 / 下发状态 **本读面没有**（矩阵 A4 的 25 字段里没有）
             ⇒ 不显示，也不从甘特体拼凑（两套口径混算）。任务号 / 生产指示号挪到表尾。 -->
        <ElTableColumn label="物料" min-width="170" show-overflow-tooltip>
          <template #default="{ row }">
            <span>{{ row.materialCode ?? '未提供' }}</span>
            <span v-if="row.materialName" class="task-list-muted">{{ row.materialName }}</span>
          </template>
        </ElTableColumn>
        <!-- 阶段（Stage）：优先后端 `stageName`（5号位 11-20 复函 B1 / r14321），
             回落冻结文档 StageDict 字典（`stageLabelOf`），未收录则显示原码 -->
        <ElTableColumn label="阶段" width="120" show-overflow-tooltip>
          <template #default="{ row }">
            <span v-if="row.stageCode || row.stageName">{{ stageNameText(row) }}</span>
            <span v-else class="task-list-muted">未提供</span>
          </template>
        </ElTableColumn>
        <ElTableColumn label="部门" min-width="160" show-overflow-tooltip>
          <template #default="{ row }">{{ row.productionDepartmentName ?? '未提供' }}</template>
        </ElTableColumn>
        <!-- 执行资源：设备显「编码 名称」（编码从甘特资源表补），人工显「人工 · 槽编码」 -->
        <ElTableColumn label="执行资源" min-width="150" show-overflow-tooltip>
          <template #default="{ row }">{{ taskResourceText(row) }}</template>
        </ElTableColumn>
        <!-- 工序（2026-12-02 改：**名称在前、码在后**；工序名缺失时明说「工序名未提供」，不拿码冒充名）
             ⚠️ 工序名源 = `/api/schedule/tasks` 的 `operationName`（后端按
             (MaterialId, ProductionDepartmentId, OperationCode) 三元唯一命中 RoutingOperation，
             多值/未命中一律 null ⇒ 不猜译名）。 -->
        <ElTableColumn label="工序" width="170" show-overflow-tooltip>
          <template #default="{ row }">
            <span v-if="row.operationName">{{ row.operationName }}</span>
            <span v-if="row.operationName" class="task-list-muted"
              >（{{ row.operationCode }}）</span
            >
            <span v-else-if="row.operationCode">
              {{ row.operationCode }}<span class="task-list-muted">（工序名未提供）</span>
            </span>
            <span v-else class="task-list-muted">未提供</span>
          </template>
        </ElTableColumn>
        <!-- 计划数量 = 净需求（quantity）；缺键即「未提供」，不拿别的顶替
             ⚠️ 2026-12-02：**按后端原值显示，不做四舍五入**（良率折算出来的小数是真实值，
             前端擅自取整＝改数）。
             ✅ 口径已由 5号位 2026-12-02 R4 确认：`Task.Quantity = PlannedProcessQty
             = round(netQty×100/yieldPct, 4)`（良率折算，**4 位保留**）⇒ 小数是真实值，
             **同一任务两种列同值**；多道工序值相同 ≠ 重复数据。 -->
        <ElTableColumn
          label="计划数量"
          width="120"
          align="right"
          title="净需求（Task.Quantity）＝净量经良率折算后的工序投入量（后端 4 位小数，原值显示、不四舍五入）"
        >
          <template #default="{ row }">
            <span v-if="row.quantity != null">{{ row.quantity }} {{ row.uom ?? '' }}</span>
            <span v-else class="task-list-muted">未提供</span>
          </template>
        </ElTableColumn>
        <!-- 计划加工量 = 含良率补偿的加工数（后端可选键，缺键即「未提供」，不拿净需求顶替）
             ⚠️ 2026-12-02（R4 已确认）：本列与「计划数量」**同一权威值**
             （`PlannedProcessQty = round(netQty×100/yieldPct, 4)`）⇒ 良率不是 100% 时两列必然相等。 -->
        <ElTableColumn
          label="计划加工量"
          width="120"
          align="right"
          title="计划加工量 = 净需求 ÷ 良率（后端 4 位小数，原值显示）；与「计划数量」同源同值"
        >
          <template #default="{ row }">
            <span v-if="row.plannedProcessQty != null"
              >{{ row.plannedProcessQty }} {{ row.uom ?? '' }}</span
            >
            <span v-else class="task-list-muted">未提供</span>
          </template>
        </ElTableColumn>
        <ElTableColumn label="计划开始" width="160">
          <template #default="{ row }">{{
            row.plannedStartTime ? formatUtcDateTimeSec(row.plannedStartTime) : '未提供'
          }}</template>
        </ElTableColumn>
        <ElTableColumn label="计划结束" width="160">
          <template #default="{ row }">{{
            row.plannedEndTime ? formatUtcDateTimeSec(row.plannedEndTime) : '未提供'
          }}</template>
        </ElTableColumn>
        <!-- APS 计划状态（v0.2 P05「时间、数量、状态 NULL 是未知，不能转换为 0 / 待开工 / 正常」）：
             缺键 / 空串 ⇒ 「未提供」；已知码走中文表；未知码原样透出，不冒充「计划中」 -->
        <ElTableColumn label="APS计划状态" width="110">
          <template #default="{ row }">{{ taskStatusText(row) }}</template>
        </ElTableColumn>
        <!-- MES 工单号（源=Task.MESWorkOrderNo，JSON 键 mesWorkOrderNo）
             缺键 = **未关联 MES 工单**；它不表示「无需 MES」也不表示「不可下发」 -->
        <ElTableColumn
          v-if="taskPaneColVisible('mesWorkOrder')"
          label="MES 工单号"
          min-width="160"
          show-overflow-tooltip
        >
          <template #default="{ row }">
            <code v-if="row.mesWorkOrderNo" class="code-tag">{{ row.mesWorkOrderNo }}</code>
            <span v-else class="task-list-muted" title="该任务尚未关联 MES 工单">未关联</span>
          </template>
        </ElTableColumn>
        <!-- MES 下发状态（5号位 2026-11-18 复函 N2 补：TaskDispatch.DispatchStatus）
             ⚠️ null 的语义 = **该 Task 不在下发队列**（≠「未下发」、≠「无需 MES」）
             ⚠️ 本列读的是 **P05 位键** `mesDispatchStatus`（终名）；同页详情/悬停读的是
               **甘特位键** `dispatchStatus`；P11 工序行读的是**第三个键名** `dispatchStatus`
               （`MesStatusOperationRowDto`）—— 三者**同一权威位**（`TaskDispatch.DispatchStatus`）、
               **同一词典**（`mesDispatchStatusLabel`）⇒ 显示必然一致。
               过渡期三键并存（统一归 V1.1 破坏窗），前端**不得自行合并或改名**；
               📌 统一目标 = `mesDispatchStatus`（5号位 2026-11-19 复函 §二 映射表三键版：
               ①甘特位 → ②终名；③P11 工序行随①一批改名；收口批次 = V1.1 破坏窗，0号位核准后执行）。 -->
        <ElTableColumn v-if="taskPaneColVisible('mesDispatch')" label="MES 下发" width="120">
          <template #default="{ row }">
            <ElTag v-if="row.mesDispatchStatus" size="small" type="info">
              {{ mesDispatchStatusLabel(row.mesDispatchStatus) }}
            </ElTag>
            <ElTooltip
              v-else
              content="后端口径：没有下发记录 = 该任务不在下发队列（不等于未下发，也不等于无需 MES）"
              placement="top"
            >
              <span class="task-list-muted">不在下发队列</span>
            </ElTooltip>
          </template>
        </ElTableColumn>
        <!-- MES 衔接分类位：**后端未提供**（矩阵 A4：分类位仍空，hasWorkOrder 不承载该语义） -->
        <ElTableColumn v-if="taskPaneColVisible('mesCategory')" label="MES 衔接分类" width="120">
          <template #default>
            <span class="task-list-muted" title="后端未提供「无需 MES / 暂不可下发」分类标志位"
              >未提供</span
            >
          </template>
        </ElTableColumn>
        <!-- 高级列（审核 B-01：任务号 / 生产指示号挪到表尾，不占前视线）
             ⚠️ 2026-12-02：任务号 ＝ **执行批业务号**（后端 `Task` 实体注释：
             「同一 StageExecutionBatchDraftKey 的 N 条 Operation Task 共享同一个 TaskNo」）
             ⇒ **同一任务号下的多行不是重复数据，是同一执行批的多道工序**（每道工序一行）。
             这正是「明细行看起来完全一样、仅工序不同」的成因 ⇒ 悬停说清楚，别让人误判成脏数据。
             dev 实测（PV 999692，2026-12-02）：同一 TaskNo 下 3 行＝工序 M201 / M202 / M301，
             数量与执行批数量相同、只有工序与结束时间不同。 -->
        <ElTableColumn
          v-if="taskPaneColVisible('taskNo')"
          prop="taskNo"
          label="任务号（执行批）"
          min-width="150"
          show-overflow-tooltip
        >
          <template #default="{ row }">
            <span>{{ row.taskNo }}</span>
          </template>
        </ElTableColumn>
        <ElTableColumn
          v-if="taskPaneColVisible('instructionNo')"
          label="生产指示号"
          min-width="150"
          show-overflow-tooltip
        >
          <template #default="{ row }">{{ row.mtsInstructionNo ?? '未提供' }}</template>
        </ElTableColumn>
        <!-- 顶层订单号（2026-12-02 第三轮；**R3 已落码** `rootOrderNo` / `rootOrderCount`）
             ⚠️ 顶层订单＝**根订单**（客户订单 / 生产指示），语义对齐 P07 需求供给页。
             ⚠️ **多根不择一**：后端多根时给 null + count>1 ⇒ 只说「N 个根订单共担」，
               **不挑一个显示**（挑一个＝冒充唯一需求来源）。
             ⚠️ count=0 = **这条没有根订单**（≠「未提供」）。 -->
        <ElTableColumn
          v-if="taskPaneColVisible('rootOrderNo')"
          label="顶层订单号"
          min-width="150"
          show-overflow-tooltip
        >
          <template #default="{ row }">
            <code v-if="row.rootOrderNo" class="code-tag">{{ row.rootOrderNo }}</code>
            <span v-else class="task-list-muted">{{ rootOrderText(row) }}</span>
          </template>
        </ElTableColumn>
        <!-- 所属订单号（2026-12-03；依据 5号位-2026-12-02《P05 任务清单 keyword 补订单号第四路回执…》§七）
             ⚠️ 与上一列「顶层订单号」是**两个不同的数**，不混显：
               所属订单＝**这张任务挂在哪张订单上**；顶层订单＝**它替哪个根订单供的货**。
             ⚠️ 后端 `orderNo` 键尚未落码 ⇒ 缺键显「未提供」（不造单号、不拿内部 Id 顶替）。 -->
        <ElTableColumn
          v-if="taskPaneColVisible('orderNo')"
          label="所属订单号"
          min-width="150"
          show-overflow-tooltip
          title="这张任务挂在哪张订单上（与「顶层订单号」不是同一个数）"
        >
          <template #default="{ row }">
            <code v-if="row.orderNo" class="code-tag">{{ row.orderNo }}</code>
            <span v-else class="task-list-muted">{{ ownOrderText(row) }}</span>
          </template>
        </ElTableColumn>
        <!-- 执行批数量（2026-12-02 第三轮；**R2 已落码** `stageExecutionBatchQty`＝`Task.StageExecutionBatchQty`）
             ⚠️ 这是**整批的数量**，与左边「计划数量」（本行这道工序的数量）是**两个数**：
               一批 136 被拆成 68/68 时 ⇒ 本行 68、整批 136 ⇒ 拆批差异一眼可见。
             批次量依据（Min/Max/Preferred）＝`TaskSplitRuleConfig`（5号位 R6 已定因，1号位 口径）。 -->
        <ElTableColumn
          v-if="taskPaneColVisible('batchQty')"
          label="执行批数量"
          width="120"
          align="right"
          title="整批的数量（同一执行批的多道工序共享同一个任务号与同一个整批数量）；与本行「计划数量」不同"
        >
          <template #default="{ row }">
            <span v-if="row.stageExecutionBatchQty != null">
              {{ row.stageExecutionBatchQty }} {{ row.uom ?? '' }}
            </span>
            <span v-else class="task-list-muted">未提供</span>
          </template>
        </ElTableColumn>
        <!-- 高级列（v0.2 P05「高级列允许展示 Task.Id、TaskNo、关联PI或真实出荷指示、PlanVersion 等」；
             备案第 1/2/3 条）—— 放表尾，不占前视线 -->
        <ElTableColumn
          v-if="taskPaneColVisible('taskId')"
          prop="taskId"
          label="Task.Id"
          width="100"
          align="right"
        />
        <ElTableColumn
          v-if="taskPaneColVisible('planVersion')"
          label="计划版本"
          width="150"
          show-overflow-tooltip
        >
          <template #default="{ row }">{{ taskPaneVersionText(row) }}</template>
        </ElTableColumn>
        <ElTableColumn label="操作" width="90" align="center" fixed="right">
          <template #default="{ row }">
            <ElButton size="small" text type="primary" @click="openTaskDetail(row.taskId)">
              详情
            </ElButton>
          </template>
        </ElTableColumn>
      </ElTable>
      <!-- 分页器只在拿到服务端命中数时才出现：总数未知时不摆「共 0 条」的假分页（§0.2 ②） -->
      <div v-if="taskListTotal !== null" class="task-list-pager">
        <ElPagination
          v-model:current-page="taskListPage"
          :page-size="TASK_LIST_PAGE_SIZE"
          :total="taskListTotal"
          layout="total, prev, pager, next, jumper"
          small
          background
        />
      </div>
    </div>

    <!-- ===== P11 MES 衔接清单（只读；5号位 2026-11-17 复函B6 / r14259；矩阵 B6）=====
         行 = Stage 执行批（TaskNo）；三层状态一行给全、互不冒充；
         点行展开批内工序行（工序级下发 + 失败码/原因原值 + 同键报工） -->
    <div v-show="viewTab === 'mes'" class="mes-pane">
      <div class="mes-head">
        <span class="mes-title">MES 衔接清单（Stage 执行批 · {{ windowLabel }}）</span>
        <!-- 两个数分列（§0.2 ③）：服务端全量命中 / 本页已加载 -->
        <span class="mes-counts">
          服务端命中 <strong>{{ mesTotalText }}</strong> ｜ 本页已加载
          <strong>{{ mesLoadedCount }}</strong>
        </span>
      </div>

      <!-- 顶部四项（v0.2 §4.11.3）：授权部门/Domain、当前正式 ACTIVE 版本、页面刷新时间 -->
      <div class="mes-top">
        <span>授权范围 {{ mesScopeText }}</span>
        <span
          >当前正式生效版本 <strong>{{ mesCurrentVersionText }}</strong></span
        >
        <span
          >页面刷新时间 <strong>{{ mesRefreshedAt || '未提供' }}</strong></span
        >
        <!-- 「刷新最新 MES 事实」只读按钮（2026-11-20 补；备案 P11 附加条）：
             **只重取 MES 读面**（/api/mes/status），不碰甘特体 / 任务清单 / 负荷率，
             也不做任何写入 —— P11 是只读面，没有下发动作。 -->
        <ElButton
          size="small"
          plain
          :loading="mesStore.loading"
          title="只重新拉一次 MES 工单/工序事实，不改任何计划"
          @click="loadMesStatus"
        >
          <Icon icon="vi-ep:refresh" />
          刷新最新 MES 事实
        </ElButton>
      </div>

      <!-- 快照同步面：四个源更新时间（后端原值直显，不做时区换算） -->
      <div class="mes-sync" title="以下时间按后端返回的原值显示（未做时区换算）">
        <span
          >夜间计算数据截至 <strong>{{ mesTime(mesStore.sync?.dataCutoffTime) }}</strong></span
        >
        <span
          >MES 工单源更新
          <strong>{{ mesTime(mesStore.sync?.woSnapshotSourceUpdatedAt) }}</strong></span
        >
        <span
          >MES 工序源更新
          <strong>{{ mesTime(mesStore.sync?.opsSnapshotSourceUpdatedAt) }}</strong></span
        >
        <span
          >下发最近入队 <strong>{{ mesTime(mesStore.sync?.dispatchMaxCreatedAt) }}</strong></span
        >
      </div>

      <!-- 面板自带的服务端筛选（与甘特工具栏筛选是两套，页面上分开标注） -->
      <div class="mes-filters">
        <ElInput
          v-model="mesKeyword"
          size="small"
          clearable
          placeholder="物料编码 / 任务号 / 生产指示号"
          aria-label="MES 衔接关键词"
          style="width: 230px"
          @keyup.enter="applyMesFilter"
          @clear="applyMesFilter"
        />
        <ElInput
          v-model="mesPiNo"
          size="small"
          clearable
          placeholder="生产指示号"
          aria-label="生产指示号筛选"
          style="width: 150px"
          @keyup.enter="applyMesFilter"
          @clear="applyMesFilter"
        />
        <ElInput
          v-model="mesWorkOrderNo"
          size="small"
          clearable
          placeholder="MES 工单号"
          aria-label="MES 工单号筛选"
          style="width: 150px"
          @keyup.enter="applyMesFilter"
          @clear="applyMesFilter"
        />
        <!-- 阶段 / 生产部门（v0.2 §4.11.3「查询：…生产部门…Stage/工序…」；服务端 stageCodes/departmentCodes） -->
        <ElSelect
          v-model="mesStages"
          multiple
          collapse-tags
          collapse-tags-tooltip
          size="small"
          placeholder="全部阶段"
          :disabled="mesStageOptions.length === 0"
          aria-label="阶段筛选"
          title="阶段选项取已加载批行的去重阶段码（读面不给字典）"
          style="width: 170px"
        >
          <ElOption
            v-for="code in mesStageOptions"
            :key="code"
            :label="stageLabelOf(code)"
            :value="code"
          />
        </ElSelect>
        <ElSelect
          v-model="mesDepartments"
          multiple
          collapse-tags
          collapse-tags-tooltip
          size="small"
          placeholder="全部部门"
          :disabled="mesDepartmentOptions.length === 0"
          aria-label="生产部门筛选"
          title="部门选项取已加载批行的去重部门码（读面只给部门码）"
          style="width: 170px"
        >
          <ElOption v-for="code in mesDepartmentOptions" :key="code" :label="code" :value="code" />
        </ElSelect>
        <ElSelect
          v-model="mesDispatchStatus"
          size="small"
          clearable
          placeholder="全部下发状态"
          aria-label="下发状态筛选"
          title="按「批内含该态工序行」筛选（不是只看批汇总的计数）"
          style="width: 150px"
        >
          <ElOption
            v-for="code in MES_DISPATCH_STATUS_OPTIONS"
            :key="code"
            :label="mesDispatchStatusLabel(code)"
            :value="code"
          />
        </ElSelect>
        <!-- MES 工单状态（2026-11-29 补；5号位 11-23 键面清单 §一.10）：四词表，批内任一工单命中即入选 -->
        <ElSelect
          v-model="mesWorkOrderStatuses"
          multiple
          collapse-tags
          collapse-tags-tooltip
          size="small"
          placeholder="全部工单状态"
          aria-label="MES 工单状态筛选"
          title="按批内 MES 工单状态筛选（批内任一工单命中即入选；四词表：已下发/生产中/已关闭/已删除）"
          style="width: 170px"
        >
          <ElOption
            v-for="code in MES_WORK_ORDER_STATUSES"
            :key="code"
            :label="mesWorkOrderStatusLabel(code)"
            :value="code"
          />
        </ElSelect>
        <!-- 设备（2026-11-29 补；同 §一.10）：只列设备；生效时人工槽行整侧退出 -->
        <ElSelect
          v-model="mesDeviceIds"
          multiple
          collapse-tags
          collapse-tags-tooltip
          size="small"
          placeholder="全部设备"
          :disabled="mesDeviceOptions.length === 0"
          aria-label="MES 设备筛选"
          title="按批内任务所在设备筛选（只列设备；人工槽行不参与这个筛选）"
          style="width: 190px"
        >
          <ElOption
            v-for="opt in mesDeviceOptions"
            :key="opt.id"
            :label="opt.label"
            :value="opt.id"
          />
        </ElSelect>
        <ElButton size="small" type="primary" @click="applyMesFilter">查询</ElButton>
        <span class="mes-muted">筛选走服务端；甘特工具栏的筛选只作用于甘特图</span>
      </div>

      <!-- 取数失败 / 越权 / 版本不存在：三条各自说清楚，绝不拿「空列表」当答案 -->
      <div v-if="mesAlert" :title="mesStore.error ?? ''">
        <ElAlert
          :type="mesAlert.type"
          :closable="false"
          show-icon
          class="mes-alert"
          :title="mesAlert.text"
        />
      </div>

      <!-- 空态：只在服务端明确说「命中 0 批」时出现；取数失败只留错误条 -->
      <ElEmpty
        v-if="!mesStore.loading && !mesStore.error && mesStore.total === 0"
        description="这个时间窗内没有 MES 衔接批记录。注意：本版只覆盖有下发集的批，无工艺路线的阶段级说明行还没纳入"
        :image-size="60"
      />
      <ElTable
        v-else
        :data="mesStore.rows"
        size="small"
        border
        max-height="520"
        v-loading="mesStore.loading"
        row-key="taskNo"
        style="width: 100%"
        @expand-change="onMesExpandChange"
      >
        <ElTableColumn type="expand" width="40">
          <template #default="{ row }">
            <div class="mes-expand">
              <!-- 一次只展开一批：本行不是当前批时不显示别人的工序行 -->
              <template v-if="mesStore.batchTaskNo === row.taskNo">
                <div v-if="mesStore.batchLoading" class="mes-expand-loading">
                  批内工序行加载中…
                </div>
                <ElAlert
                  v-else-if="mesStore.batchError"
                  type="warning"
                  :closable="false"
                  show-icon
                  class="mes-expand-alert"
                  :title="mesStore.batchError"
                />
                <ElTable v-else :data="mesStore.batchRows" size="small" border>
                  <ElTableColumn label="工序" min-width="170" show-overflow-tooltip>
                    <template #default="{ row: op }">
                      <span>{{ op.operationCode || '未提供' }}</span>
                      <span v-if="op.operationName" class="mes-muted">{{ op.operationName }}</span>
                    </template>
                  </ElTableColumn>
                  <!-- 下发状态（**第三个键名** `dispatchStatus`，来自 P11 批次工序行 DTO；
                       权威位仍是 `TaskDispatch.DispatchStatus`，词典同源 ⇒ 与 P05 列显示一致。
                       ⚠️ **行驱动**（5号位 2026-11-19 复函 §二 键③ + 护栏语义表 r14286 第 19 行）：
                         本键是**非空 string**，**行在则值必在**；「缺键」只表示**该行不在本批列表**
                         （= 没有这一行），**≠**键①②的「队列外 Task 缺键」——**差一拍**。
                         ⇒ 我方按**行**渲染：行在即显词典值（空值兜「未提供」），
                         **不把①②的分类文案（「不在下发队列」）套到③上**。
                       📌 统一目标 = `mesDispatchStatus`（破坏窗内随①一批改名；核准前前端不改名）。 -->
                  <ElTableColumn label="下发状态" width="100">
                    <template #default="{ row: op }">
                      {{ mesDispatchStatusLabel(op.dispatchStatus) }}
                    </template>
                  </ElTableColumn>
                  <ElTableColumn label="MES 工单号" min-width="150" show-overflow-tooltip>
                    <template #default="{ row: op }">{{ op.mesWorkOrderNo || '未提供' }}</template>
                  </ElTableColumn>
                  <ElTableColumn label="数量" width="100" align="right">
                    <template #default="{ row: op }">
                      <span v-if="op.quantity != null">{{ op.quantity }} {{ op.uom ?? '' }}</span>
                      <span v-else class="mes-muted">未提供</span>
                    </template>
                  </ElTableColumn>
                  <ElTableColumn label="资源" min-width="130" show-overflow-tooltip>
                    <template #default="{ row: op }">{{ op.resourceCode || '未提供' }}</template>
                  </ElTableColumn>
                  <ElTableColumn label="计划起止" width="200">
                    <template #default="{ row: op }">
                      <span>{{ op.plannedStart ? mesTime(op.plannedStart) : '未提供' }}</span>
                      <span v-if="op.plannedEnd" class="mes-muted">
                        ~ {{ mesTime(op.plannedEnd) }}</span
                      >
                    </template>
                  </ElTableColumn>
                  <ElTableColumn label="失败码" min-width="200" show-overflow-tooltip>
                    <template #default="{ row: op }">
                      <span v-if="op.failureCode">
                        {{ mesFailureCodeLabel(op.failureCode) }}
                        <span class="mes-muted">{{ op.failureCode }}</span>
                      </span>
                      <span v-else class="mes-muted">无</span>
                    </template>
                  </ElTableColumn>
                  <ElTableColumn label="失败原因" min-width="180" show-overflow-tooltip>
                    <template #default="{ row: op }">{{ op.failureReason || '无' }}</template>
                  </ElTableColumn>
                  <ElTableColumn label="报工（良品/废品/返工/剩余）" min-width="200">
                    <template #default="{ row: op }">
                      {{ mesOpQty(op.goodQty) }} / {{ mesOpQty(op.scrapQty) }} /
                      {{ mesOpQty(op.reworkQty) }} / {{ mesOpQty(op.remainingQty) }}
                    </template>
                  </ElTableColumn>
                  <ElTableColumn label="最后报工" width="160">
                    <template #default="{ row: op }">
                      {{ op.lastReportTime ? mesTime(op.lastReportTime) : '未判定' }}
                    </template>
                  </ElTableColumn>
                </ElTable>
              </template>
              <div v-else class="mes-expand-loading">批内工序行正在按批加载，请点开要看的批</div>
            </div>
          </template>
        </ElTableColumn>

        <ElTableColumn label="批号（任务号）" min-width="180" show-overflow-tooltip>
          <template #default="{ row }">
            <code class="code-tag">{{ row.taskNo || '未提供' }}</code>
          </template>
        </ElTableColumn>
        <ElTableColumn label="生产指示号" min-width="150" show-overflow-tooltip>
          <template #default="{ row }">{{ row.piNo || '未提供' }}</template>
        </ElTableColumn>
        <ElTableColumn label="阶段" width="110" show-overflow-tooltip>
          <template #default="{ row }">
            <span v-if="row.stageCode">{{ stageLabelOf(row.stageCode) }}</span>
            <span v-else class="mes-muted">未提供</span>
          </template>
        </ElTableColumn>
        <!-- 部门（2026-11-20 补；备案第 9 条）：批级行已含 deptCode（原值透出） -->
        <ElTableColumn label="部门" min-width="140" show-overflow-tooltip>
          <template #default="{ row }">{{ row.deptCode || '未提供' }}</template>
        </ElTableColumn>
        <ElTableColumn label="物料编码" min-width="140" show-overflow-tooltip>
          <template #default="{ row }">{{ row.materialCode || '未提供' }}</template>
        </ElTableColumn>
        <ElTableColumn label="工单类型" width="100">
          <template #default="{ row }">{{ mesWorkOrderTypeLabel(row.workOrderType) }}</template>
        </ElTableColumn>
        <ElTableColumn label="批数量" width="100" align="right">
          <template #default="{ row }">
            <span v-if="row.batchQty != null">{{ row.batchQty }}</span>
            <span v-else class="mes-muted">未提供</span>
          </template>
        </ElTableColumn>
        <ElTableColumn label="工序数" width="80" align="right">
          <template #default="{ row }">
            <span v-if="row.operationCount != null">{{ row.operationCount }}</span>
            <span v-else class="mes-muted">未提供</span>
          </template>
        </ElTableColumn>
        <ElTableColumn label="计划起止" width="210">
          <template #default="{ row }">
            <span>{{ row.plannedStart ? mesTime(row.plannedStart) : '未提供' }}</span>
            <span v-if="row.plannedEnd" class="mes-muted"> ~ {{ mesTime(row.plannedEnd) }}</span>
          </template>
        </ElTableColumn>
        <!-- ① APS 下发层：四桶计数（后端原词表分桶；「其它」含建单中，不是失败） -->
        <ElTableColumn label="① APS 下发层" min-width="210">
          <template #default="{ row }">
            <div class="mes-layer">
              <span
                >已建单 {{ mesCount(row.createdCount) }} ｜ 待下发
                {{ mesCount(row.pendingCount) }}</span
              >
              <span>
                建单中/其它 {{ mesCount(row.otherCount) }} ｜ 下发失败
                {{ mesCount(row.failedCount) }}
              </span>
            </div>
          </template>
        </ElTableColumn>
        <!-- ② MES 工单层：批内多工单**不合并** -->
        <ElTableColumn label="② MES 工单层" min-width="200">
          <template #default="{ row }">
            <div class="mes-layer">
              <span v-if="row.workOrderNo">
                {{ row.workOrderNo }}（{{ mesWorkOrderStatusLabel(row.workOrderStatus) }}）
              </span>
              <span v-else class="mes-muted">工单号未提供</span>
              <span v-if="row.workOrderStatusMixed" class="mes-warn">
                批内多工单，状态不一致，未合并
              </span>
              <span
                v-else-if="row.workOrderCount != null && row.workOrderCount > 1"
                class="mes-warn"
              >
                批内 {{ row.workOrderCount }} 个工单
              </span>
            </div>
          </template>
        </ElTableColumn>
        <!-- ③ MES 报工层：reported=false ⇒ 未判定（不是零报工） -->
        <ElTableColumn label="③ MES 报工层" min-width="240">
          <template #default="{ row }">
            <div class="mes-layer">
              <span>
                良品 {{ mesReportQty(row, 'goodQty') }} ｜ 废品 {{ mesReportQty(row, 'scrapQty') }}
              </span>
              <span>
                返工 {{ mesReportQty(row, 'reworkQty') }} ｜ 剩余
                {{ mesReportQty(row, 'remainingQty') }}
              </span>
              <span class="mes-muted">
                最后报工
                {{
                  row.lastReportTime
                    ? mesTime(row.lastReportTime)
                    : row.reported === false
                      ? '未判定'
                      : '未提供'
                }}
              </span>
            </div>
          </template>
        </ElTableColumn>
        <!-- MES 需求分类：后端恒 null（Q-a 未裁）⇒ 显示「未提供」，禁由工单号空反推 -->
        <ElTableColumn label="MES 需求分类" width="120">
          <template #default>
            <span
              class="mes-muted"
              title="后端未提供「需MES / 无需MES / 暂不可下发」分类标志位，不能由工单号为空反推"
              >未提供</span
            >
          </template>
        </ElTableColumn>
      </ElTable>

      <!-- 分页器只在拿到服务端命中数时才出现：总数未知时不摆假分页 -->
      <div v-if="mesStore.total !== null" class="mes-pager">
        <ElPagination
          :current-page="mesStore.pageIndex"
          :page-size="mesStore.pageSize"
          :total="mesStore.total"
          layout="total, prev, pager, next, jumper"
          small
          background
          @current-change="onMesPageChange"
        />
      </div>
    </div>

    <!-- ===== P3：双击任务条 → 轻量浮窗（Task 摘要 + 复制 TaskNo） ===== -->
    <div
      v-if="dblClickPopover.visible && dblClickPopover.task"
      class="aps-floating-popover"
      :style="{ left: dblClickPopover.x + 'px', top: dblClickPopover.y + 'px' }"
    >
      <div class="popover-arrow"></div>
      <div class="popover-title">
        <Icon icon="vi-ep:pointer" class="popover-icon" />
        <span class="popover-taskno">{{ dblClickPopover.task.taskNo }}</span>
        <ElTag size="small" type="info" effect="plain">
          {{ dblClickPopover.task.domainKey }}
        </ElTag>
      </div>
      <ElDivider class="popover-divider" />
      <div class="popover-row">
        <span class="row-label">订单号：</span>
        <span class="row-val">
          {{ dblClickPopover.task.orderNo ?? '—' }}
        </span>
      </div>
      <div class="popover-row">
        <span class="row-label">计划开始：</span>
        <span class="row-val">
          {{ formatDate(dblClickPopover.task.plannedStartTime) }}
        </span>
      </div>
      <div class="popover-row">
        <span class="row-label">状态：</span>
        <ElTag size="small" :type="statusTagType(dblClickPopover.task.status)">
          {{ TASK_STATUS_LABELS[dblClickPopover.task.status] ?? dblClickPopover.task.status }}
        </ElTag>
      </div>
      <ElDivider class="popover-divider" />
      <div class="popover-actions">
        <ElButton size="small" type="primary" plain @click="onDblClickCopy">
          <Icon icon="vi-ep:copy-document" /> 复制 TaskNo
        </ElButton>
        <ElButton size="small" @click="openDetailFromDblClickPopover">
          <Icon icon="vi-ep:view" /> 查看完整详情
        </ElButton>
      </div>
    </div>

    <!-- ===== P3：右键任务条 → 完整菜单（5 个动作） ===== -->
    <div
      v-if="contextMenu.visible && contextMenu.task"
      class="aps-ctx-menu"
      :style="{ left: contextMenu.x + 'px', top: contextMenu.y + 'px' }"
      @click.stop
    >
      <div class="ctx-menu-header">
        <Icon icon="vi-ep:pointer" />
        <span>{{ contextMenu.task.taskNo }}</span>
      </div>
      <ul class="ctx-menu-list">
        <li class="ctx-menu-item" @click="onContextMenuAction('detail')">
          <Icon icon="vi-ep:view" /> 查看任务详情
        </li>
        <li class="ctx-menu-item" @click="onContextMenuAction('copyTaskNo')">
          <Icon icon="vi-ep:copy-document" /> 复制 TaskNo
          <code class="ctx-menu-code">{{ contextMenu.task.taskNo }}</code>
        </li>
        <li
          class="ctx-menu-item"
          :class="{ 'is-disabled': !contextMenu.task.orderNo }"
          :title="contextMenu.task.orderNo ? '' : '该任务无 OrderNo'"
          @click="onContextMenuAction('copyOrderNo')"
        >
          <Icon icon="vi-ep:document" /> 复制 OrderNo
          <code v-if="contextMenu.task.orderNo" class="ctx-menu-code">
            {{ contextMenu.task.orderNo }}
          </code>
          <span v-else class="ctx-menu-empty">—</span>
        </li>
        <li
          class="ctx-menu-item"
          :class="{ 'is-disabled': !contextMenu.task.orderNo }"
          :title="contextMenu.task.orderNo ? '' : '该任务无 OrderNo'"
          @click="onContextMenuAction('goOrder')"
        >
          <Icon icon="vi-ep:position" /> 跳转到订单页
          <Icon icon="vi-ep:arrow-right" class="ctx-menu-arrow" />
        </li>
        <li class="ctx-menu-item" @click="onContextMenuAction('goPi')">
          <Icon icon="vi-ep:data-board" /> 跳转到 PI 页
          <Icon icon="vi-ep:arrow-right" class="ctx-menu-arrow" />
        </li>
      </ul>
    </div>

    <!-- ===== 任务详情 Drawer（自实现 v-if + Transition + Teleport，避开 Element Plus append-to-body + slot 的 click 不触发 bug） =====
         设计要点：
         1. 不依赖 ElDrawer：自渲染 panel，自己捕获 click，绝对不会被全局 Header 用户头像遮挡
         2. mask 仍设 pointer-events: none，让双击任务条能穿透到 Gantt 任务条（drawerVisible 由 handleAreaDblClick 先置 false 再触发 popover）
         3. Esc 关闭由 handleGlobalKey 统一处理（已有）— 只需把 drawerVisible 也置 false
         4. 关闭按钮是原生 <button>，不依赖 Element Plus 的 click 事件链路 -->
    <Teleport to="body">
      <Transition name="aps-drawer-slide">
        <div
          v-if="drawerVisible"
          class="aps-task-drawer-mask"
          aria-hidden="false"
          @click.self="closeDrawer"
        >
          <div class="aps-task-drawer" role="dialog" aria-label="任务详情" @click.stop>
            <!-- 顶部 header：自渲染，绝对不会被全局 Header 遮挡 -->
            <div class="aps-drawer-header">
              <span class="aps-drawer-title">
                <Icon icon="vi-ep:tickets" class="aps-drawer-title-icon" />
                任务详情
                <ElTag
                  v-if="drawerTaskNo"
                  size="small"
                  type="info"
                  effect="plain"
                  class="aps-drawer-taskno"
                >
                  {{ drawerTaskNo }}
                </ElTag>
              </span>
              <button
                type="button"
                class="aps-drawer-close-btn"
                aria-label="关闭 Drawer"
                @click="closeDrawer"
              >
                <Icon icon="vi-ep:close" />
                <span>关闭</span>
              </button>
            </div>

            <!-- Drawer 主体（可滚动） -->
            <div class="aps-drawer-body">
              <!-- A5 状态条（5号位矩阵 A5：两态分报，禁混说） -->
              <ElAlert
                v-if="taskDetailState === 'LOADING'"
                title="正在读取任务明细…"
                type="info"
                :closable="false"
                show-icon
                class="task-detail-state"
              />
              <ElAlert
                v-else-if="taskDetailState === 'ERROR'"
                :title="`任务明细读取失败：${taskDetailError ?? '未知错误'}`"
                type="error"
                :closable="false"
                show-icon
                class="task-detail-state"
              />
              <ElAlert
                v-else-if="taskDetailState === 'NOT_FOUND'"
                title="该任务不存在"
                description="后端按该任务号未找到对应任务。请回到清单核对任务号，或确认计划版本是否已切换。"
                type="warning"
                :closable="false"
                show-icon
                class="task-detail-state"
              />
              <ElAlert
                v-else-if="taskDetailState === 'DENIED'"
                title="当前账号无权查看该任务"
                description="该任务存在，但不在你所属排程域 / 部门的可见范围内。如需查看，请联系排程管理员调整授权范围。"
                type="warning"
                :closable="false"
                show-icon
                class="task-detail-state"
              />

              <template v-else>
                <!-- 区块一：任务明细（服务端读面 A5 = GET /api/schedule/task/{taskId}）
                     ⚠️ 本块只放 A5 真有的字段；订单号 / 客户交期 / 延期 / 下发状态
                        **不在 A4/A5 读面里** ⇒ 归入下方「甘特视图补充」，不混排。 -->
                <div class="detail-section">
                  <ElDescriptions :column="1" border size="small">
                    <!-- Task.Id：P06 的主对象身份（v0.2 §4 P06「P04 与 P05 点击任意 Operation Task
                         均进入同一个详情组件：Task.Id、TaskNo/Stage 执行批…」）
                         ⚠️ 详情面板给内部 Id 是为了让人能指名道姓地问「这条任务」；
                           列表页仍不显示内部 Id。 -->
                    <ElDescriptionsItem label="任务 ID">
                      {{ detailRow?.taskId ?? '未提供' }}
                    </ElDescriptionsItem>
                    <ElDescriptionsItem label="任务编号">{{
                      detailRow?.taskNo ?? '未提供'
                    }}</ElDescriptionsItem>
                    <ElDescriptionsItem label="排程域">
                      <ElTag v-if="detailDomainKey" size="small" effect="plain">{{
                        detailDomainKey
                      }}</ElTag>
                      <span v-else class="muted-text">未提供</span>
                    </ElDescriptionsItem>
                    <ElDescriptionsItem label="计划版本">
                      <span>{{ detailVersionCode ?? '未提供' }}</span>
                      <ElTag
                        v-if="detailVersionStatus"
                        size="small"
                        effect="plain"
                        style="margin-left: 6px"
                      >
                        {{ PLAN_VERSION_STATUS_LABELS[detailVersionStatus] }}
                      </ElTag>
                    </ElDescriptionsItem>
                    <ElDescriptionsItem label="快照数据截止">
                      {{ detailDataCutoffTime ?? '未提供' }}
                    </ElDescriptionsItem>
                    <!-- P06 H4 Run 身份（5号位-2026-11-23《键名逐字清单》§一.9 键 #9）：
                         PV 不再是 Run 的唯一代理；**无源 Run ⇒ 三键整键省略** ⇒ 显「未提供」，
                         **不拿计划版本号顶替 Run**。 -->
                    <ElDescriptionsItem label="来源排程运行">
                      <span v-if="detailSourceRunText">{{ detailSourceRunText }}</span>
                      <span v-else class="muted-text">未提供</span>
                    </ElDescriptionsItem>
                    <ElDescriptionsItem label="运行类型">
                      <span v-if="detailRunTypeText">{{ detailRunTypeText }}</span>
                      <span v-else class="muted-text">未提供</span>
                    </ElDescriptionsItem>
                    <ElDescriptionsItem label="触发来源">
                      <span v-if="detailRunTriggerText">{{ detailRunTriggerText }}</span>
                      <span v-else class="muted-text">未提供</span>
                    </ElDescriptionsItem>
                    <ElDescriptionsItem label="物料">
                      <span>{{ detailRow?.materialCode ?? '未提供' }}</span>
                      <span v-if="detailRow?.materialName" class="muted-text">
                        {{ detailRow.materialName }}
                      </span>
                    </ElDescriptionsItem>
                    <ElDescriptionsItem label="阶段">
                      <span v-if="detailRow?.stageCode || detailRow?.stageName">{{
                        stageNameText(detailRow)
                      }}</span>
                      <span v-else class="muted-text">未提供</span>
                    </ElDescriptionsItem>
                    <!-- 阶段类目（5号位 11-20 复函 B1 / r14321）：阶段类目中文名；
                         字典缺码 ⇒ null = 未提供（不是「无类目」） -->
                    <ElDescriptionsItem label="阶段类目">
                      {{ detailRow?.stageCategoryName ?? '未提供' }}
                    </ElDescriptionsItem>
                    <ElDescriptionsItem label="生产部门">
                      {{ detailRow?.productionDepartmentName ?? '未提供' }}
                    </ElDescriptionsItem>
                    <ElDescriptionsItem label="执行资源">
                      {{ detailRow ? taskResourceText(detailRow) : '未提供' }}
                    </ElDescriptionsItem>
                    <!-- 工序（2026-12-02 改：**名称在前、码在后**；名缺失时明说「工序名未提供」，
                         不拿工序码冒充工序名） -->
                    <ElDescriptionsItem label="工序">
                      <span v-if="detailRow?.operationName">
                        {{ detailRow.operationName }}
                        <span class="muted-text">（{{ detailRow.operationCode }}）</span>
                      </span>
                      <span v-else-if="detailRow?.operationCode">
                        {{ detailRow.operationCode }}
                        <span class="muted-text">（工序名未提供）</span>
                      </span>
                      <span v-else class="muted-text">未提供</span>
                    </ElDescriptionsItem>
                    <ElDescriptionsItem label="计划数量">
                      <span class="qty-cell">
                        <span class="qty-net">
                          计划数量 <strong>{{ detailRow?.quantity ?? '未提供' }}</strong>
                          {{ detailRow?.uom ?? '' }}
                        </span>
                        <!-- 2026-10-17：后端恒返 null（ScheduleQueryService.cs:158 CAST(NULL AS ...)），
                             拿不到就不展示这半段，避免出现「计划加工」后面空着、或被误读成"没有良率补偿" -->
                        <template v-if="detailRow?.plannedProcessQty != null">
                          <span class="qty-arrow">→</span>
                          <span class="qty-plan">
                            计划加工 <strong>{{ detailRow.plannedProcessQty }}</strong>
                            {{ detailRow.uom ?? '' }}
                          </span>
                        </template>
                        <ElTooltip
                          v-if="detailRow?.plannedProcessQty != null"
                          :content="`计划加工 = 净需求 ÷ 良率；两者不可混用`"
                          placement="top"
                        >
                          <ElTag size="small" type="info" effect="plain" style="margin-left: 6px">
                            说明
                          </ElTag>
                        </ElTooltip>
                      </span>
                    </ElDescriptionsItem>
                    <ElDescriptionsItem label="计划开始">
                      {{ detailRow?.plannedStartTime ?? '未提供' }}
                    </ElDescriptionsItem>
                    <ElDescriptionsItem label="计划结束">
                      {{ detailRow?.plannedEndTime ?? '未提供' }}
                    </ElDescriptionsItem>
                    <ElDescriptionsItem label="计划工时">
                      <span v-if="detailRow?.duration != null">{{ detailRow.duration }} 小时</span>
                      <span v-else class="muted-text">未提供</span>
                    </ElDescriptionsItem>
                    <!-- 前后依赖（v0.2 §4 P06 要求含「前后依赖」）：
                         ⚠️ 后端 `TaskDetailResultDto` **没有**依赖字段（已出函 5号位 C1 索取）。
                           前端**不造**依赖关系 ⇒ 显「未提供」，等后端投影后本项自动补上。 -->
                    <ElDescriptionsItem label="前后依赖">
                      <span class="muted-text">未提供（后端未投影依赖关系）</span>
                    </ElDescriptionsItem>
                    <!-- 锁定与连续性（v0.2 §4 P06 要求「锁定与连续性」）：
                         ⚠️ 锁定位 `Task.IsLocked` 实库恒 false（写方写死）⇒ 显「未锁定」= 替系统断言
                            「这条不是不可移动」⇒ 只显「未提供」并写明原因；连续性后端无字段。
                            （与 P05 同判：5号位 2026-10-31 D1-c；已出函 5号位问真值来源） -->
                    <ElDescriptionsItem label="锁定与连续性">
                      <span class="muted-text"
                        >未提供（锁定状态实库恒 false、无真值；连续性后端未投影）</span
                      >
                    </ElDescriptionsItem>
                    <!-- APS 计划状态（v0.2 P05「状态 NULL 是未知」同一口径：缺键/空串 → 未提供，
                         未知码原样透出，不归「计划中」） -->
                    <ElDescriptionsItem label="APS 计划状态">
                      <ElTag
                        v-if="detailRow && detailStatusKnown"
                        :color="STATUS_COLORS[sanitizeStatus(detailRow.status)]"
                        size="small"
                        style="color: #fff"
                      >
                        {{ taskStatusText(detailRow) }}
                      </ElTag>
                      <ElTag
                        v-else-if="detailRow && detailRow.status"
                        size="small"
                        type="info"
                        effect="plain"
                      >
                        {{ taskStatusText(detailRow) }}
                      </ElTag>
                      <span v-else class="muted-text">未提供</span>
                    </ElDescriptionsItem>
                    <ElDescriptionsItem label="MES 工单号">
                      <code v-if="detailRow?.mesWorkOrderNo" class="code-tag">{{
                        detailRow.mesWorkOrderNo
                      }}</code>
                      <span v-else class="muted-text">未提供</span>
                    </ElDescriptionsItem>
                    <!-- MES 衔接分类：后端未建立权威分类标志位 ⇒ 显「未提供」，
                         不得由「无工单号」反推成「无需 MES」（矩阵 A4 明确禁等同） -->
                    <ElDescriptionsItem label="MES 衔接分类">
                      <span class="muted-text">未提供</span>
                    </ElDescriptionsItem>
                    <!-- MES 实际执行（工单状态 / 工序报工）—— v0.2 §4 P06「MES工单与真实执行事实…」：
                         5号位-2026-11-23《键名逐字清单》§一.9 键 #8 已补执行事实位
                         （`mesWorkOrderStatus` 四词 ＋ `mesReported` 三态 ＋ 五个报工量 ＋ `mesLastReportTime`）。
                         ⚠️ **下发态 ≠ 执行态**（UI-22）：不拿 `mesDispatchStatus`（下发态）冒充执行态；
                           ⚠️ `mesReported=false` ＝ 该运行有效但报工数为零 ⇒ 各量「未判定」，**不等于「未开工」**。 -->
                    <ElDescriptionsItem label="MES 实际执行">
                      <div v-if="detailMesRows.length" class="detail-mes-rows">
                        <div v-for="r in detailMesRows" :key="r.label" class="detail-mes-row">
                          <span class="detail-mes-k">{{ r.label }}</span>
                          <span class="detail-mes-v">{{ r.value }}</span>
                        </div>
                      </div>
                      <span v-else class="muted-text"
                        >未提供（读面未提供 MES 工单状态 / 工序报工）</span
                      >
                    </ElDescriptionsItem>
                    <ElDescriptionsItem label="生产指示号">
                      {{ detailRow?.mtsInstructionNo ?? '未提供' }}
                    </ElDescriptionsItem>
                    <ElDescriptionsItem label="换型时间来源">
                      <ElTag
                        v-if="selectedSetupSourceMeta"
                        :type="selectedSetupSourceMeta.tag"
                        size="small"
                        effect="dark"
                      >
                        {{ selectedSetupSourceMeta.label }}
                      </ElTag>
                      <ElTooltip
                        v-if="detailRow?.setupSource === 'SETUP_RULE_MISSING_ZERO_FALLBACK'"
                        content="有前后产品但没有换型规则 → 按 0 分钟兜底，属数据质量问题，已进入「缺失规则查询」"
                        placement="top"
                      >
                        <ElTag size="small" type="info" effect="plain" style="margin-left: 6px">
                          兜底
                        </ElTag>
                      </ElTooltip>
                      <span v-else-if="!detailRow?.setupSource" class="muted-text">未提供</span>
                      <ElTooltip
                        v-if="detailRow?.setupSource === 'INITIAL_SETUP_STATE'"
                        content="没有上一产品（班头首单 / 冷启动）按 0 分钟计，属正常生产事实，不是数据质量问题"
                        placement="top"
                      >
                        <ElTag size="small" type="info" effect="plain" style="margin-left: 6px">
                          说明
                        </ElTag>
                      </ElTooltip>
                    </ElDescriptionsItem>
                  </ElDescriptions>
                </div>

                <!-- 区块一之二：订单信息与「顶层订单关联」标记（2026-12-02 新增）
                     依据用户 2026-12-02 指示：「详情需补充订单信息：订单号、订单数量、型号、客户交期；
                     并给出顶层订单关联/标记，用于区分『必须严守的关联顶层订单』和『自己补库单』；
                     标记语义要与『需求供给』一致」。
                     ⚠️ 标记语义＝P07 需求供给页的**根订单**（客户订单 SALES_ORDER / 生产指示
                       PRODUCTION_INSTRUCTION）：关联顶层订单 ⇒ 这条量的去向被订单占着，**必须严守**；
                       没有 ⇒ 自己补库单，可以按需补。 -->
                <div class="detail-section order-info-section">
                  <div class="detail-section-title">
                    <Icon icon="vi-mdi:cart-outline" />
                    订单信息
                    <ElTag
                      :type="detailOrderBinding.tagType"
                      size="small"
                      effect="dark"
                      class="order-binding-tag"
                    >
                      {{ detailOrderBinding.text }}
                    </ElTag>
                  </div>
                  <p v-if="detailOrderBinding.hint" class="muted-text order-binding-hint">
                    {{ detailOrderBinding.hint }}
                  </p>
                  <ElDescriptions :column="1" border size="small">
                    <!-- 顶层订单号（权威读面 = A5 `shares[].rootOrderNo`；次之 A5 任务行 `rootOrderNo`；
                         R3 已落码）。点订单号 = **反查**：把这张订单号写进甘特工具栏的搜索框并做
                         服务端模糊匹配 ⇒ 能查到这一版里这张订单的**全部**任务（不只已加载的那几条）。
                         ⚠️ **多根不择一**：后端多根时给 null + `rootOrderCount`>1 ⇒ 只说共担几个。 -->
                    <ElDescriptionsItem label="顶层订单号">
                      <span v-if="detailRootOrderNos.length === 0" class="muted-text">
                        {{
                          detailRootOrderCount > 1
                            ? `${detailRootOrderCount} 个根订单共担（后端不择一）`
                            : '未提供'
                        }}
                      </span>
                      <span v-for="no in detailRootOrderNos" :key="no" class="order-no-item">
                        <ElButton size="small" type="primary" link @click="lookupByOrderNo(no)">
                          {{ no }}
                        </ElButton>
                        <ElTooltip
                          content="点这个订单号 → 回到甘特图，并按这张订单过滤出这一版里它的全部任务"
                          placement="top"
                        >
                          <ElIcon class="muted-text order-no-hint">
                            <Icon icon="vi-mdi:magnify" />
                          </ElIcon>
                        </ElTooltip>
                      </span>
                    </ElDescriptionsItem>
                    <!-- 所属订单号（**任务所属订单**；R3 已落码 A5 `orderNo`）——
                         与「顶层订单号」是**两个不同的数**：这张任务挂在哪张订单上 ≠ 它替哪个根订单供的货。 -->
                    <ElDescriptionsItem label="所属订单号">
                      <span v-if="!detailOwnOrderNo" class="muted-text">未提供</span>
                      <ElButton
                        v-else
                        size="small"
                        type="primary"
                        link
                        @click="lookupByOrderNo(detailOwnOrderNo)"
                      >
                        {{ detailOwnOrderNo }}
                      </ElButton>
                    </ElDescriptionsItem>
                    <!-- 订单数量（R3 已落码 `[Order].Quantity`）⇒ 如实给订单侧的值，
                         不拿任务侧计划数量顶替（那是这道工序的净需求） -->
                    <ElDescriptionsItem label="订单数量">
                      <span class="muted-text">{{ detailOrderQtyText }}</span>
                    </ElDescriptionsItem>
                    <!-- 型号：**订单侧与任务侧分别给**（R3 已落码订单侧型号） -->
                    <ElDescriptionsItem label="型号（订单侧）">
                      {{ detailOrderModelText }}
                    </ElDescriptionsItem>
                    <ElDescriptionsItem label="型号（任务侧物料）">
                      {{ detailModelText }}
                    </ElDescriptionsItem>
                    <!-- 客户交期：甘特读面；任务不在已加载的甘特数据里 ⇒ 取不到，如实说未提供 -->
                    <ElDescriptionsItem label="客户交期">
                      {{ detailDueDateText }}
                    </ElDescriptionsItem>
                  </ElDescriptions>
                </div>

                <!-- 区块二：订单份额（A5 `shares[]` 逐行全量；矩阵 A5：共享 Task 多根订单逐行给全，
                     禁贴单一订单为唯一需求来源） -->
                <div class="taskshare-section">
                  <div class="taskshare-title">
                    <Icon icon="vi-mdi:share-variant" />
                    {{ taskShareTitle }}
                  </div>
                  <!-- 三态（审核 B-02）：未下发 / 已下发但空 / 有行 -->
                  <div v-if="!detailSharesProvided" class="muted-text">
                    <Icon icon="vi-mdi:link-variant" /> 未提供订单份额数据
                  </div>
                  <div v-else-if="detailShares.length === 0" class="muted-text">
                    <Icon icon="vi-mdi:information-outline" /> 无份额记录（不等于 0 需求）
                  </div>
                  <ElTable v-else :data="detailShares" size="small" border>
                    <ElTableColumn prop="allocationSequence" label="分配顺序" width="100">
                      <template #default="scope">
                        <span v-if="scope?.row?.allocationSequence != null">{{
                          scope.row.allocationSequence
                        }}</span>
                        <span v-else class="muted-text">未提供</span>
                      </template>
                    </ElTableColumn>
                    <ElTableColumn prop="demandType" label="需求类型" width="110">
                      <template #default="scope">
                        <span v-if="scope?.row?.demandType">{{ scope.row.demandType }}</span>
                        <span v-else class="muted-text">未提供</span>
                      </template>
                    </ElTableColumn>
                    <!-- 需求键（2026-11-20 补；备案第 7 条）：A5 `shares[]` 已含 `demandKey`
                         ⇒ 共享 Task 的「关联多个 Demand」逐行看得见（不新造、不从根订单号顶替） -->
                    <ElTableColumn
                      prop="demandKey"
                      label="需求键"
                      min-width="160"
                      show-overflow-tooltip
                    >
                      <template #default="scope">
                        <code v-if="scope?.row?.demandKey" class="code-tag">{{
                          scope.row.demandKey
                        }}</code>
                        <span v-else class="muted-text">未提供</span>
                      </template>
                    </ElTableColumn>
                    <ElTableColumn prop="rootOrderNo" label="根订单号" min-width="160">
                      <template #default="scope">
                        <code v-if="scope?.row?.rootOrderNo" class="code-tag">{{
                          scope.row.rootOrderNo
                        }}</code>
                        <span v-else class="muted-text">未提供</span>
                      </template>
                    </ElTableColumn>
                    <ElTableColumn prop="shareQty" label="份额数量" width="120" align="right">
                      <template #default="scope">
                        <span v-if="scope?.row?.shareQty != null">{{ scope.row.shareQty }}</span>
                        <span v-else class="muted-text">未提供</span>
                      </template>
                    </ElTableColumn>
                  </ElTable>
                </div>

                <!-- 区块三：甘特视图补充（**只有该任务在当前已加载的甘特数据里才有**）。
                     订单号 / 客户交期 / 延期 / 关键路径 / 下发状态 / 原因解释 / MES 资格
                     都在甘特读面里，不在 A4/A5 清单读面里 ⇒ 与上方 A5 读面分开摆，不混排。 -->
                <div v-if="selectedTask" class="detail-section gantt-extra">
                  <div class="gantt-extra-title">
                    <Icon icon="vi-mdi:chart-timeline" />
                    甘特视图补充（取自当前已加载的甘特数据）
                  </div>
                  <ElDescriptions :column="1" border size="small">
                    <ElDescriptionsItem label="主订单">{{
                      selectedTask.orderNo ?? '未提供'
                    }}</ElDescriptionsItem>
                    <ElDescriptionsItem label="客户交期">
                      {{ formatUtcDate(selectedTask.customerDueDate) }}
                    </ElDescriptionsItem>
                    <ElDescriptionsItem label="是否延期">
                      <ElTag :type="selectedTask.isDelayed ? 'danger' : 'success'" size="small">
                        {{ selectedTask.isDelayed ? '是' : '否' }}
                      </ElTag>
                      <!-- 延期时长取后端 `delayHours`（自然小时：交日零点 → 计划完工），
                           不在前端用交期与完工时间相减重算 -->
                      <span v-if="selectedTask.delayHours != null" class="delay-hours">
                        延 {{ selectedTask.delayHours.toFixed(1) }} 小时
                      </span>
                    </ElDescriptionsItem>
                    <!-- 关键路径三态（5号位 2026-11-05 B5 读侧已落码）：
                         true=判定为是 / false=判定为否 / 缺键=未判定（不再拿恒 false 冒充「不是关键路径」） -->
                    <ElDescriptionsItem label="关键路径">
                      <ElTag
                        v-if="selectedTask.isCriticalPath === true"
                        type="danger"
                        size="small"
                        effect="dark"
                      >
                        关键路径
                      </ElTag>
                      <ElTag
                        v-else-if="selectedTask.isCriticalPath === false"
                        type="info"
                        size="small"
                        effect="plain"
                      >
                        非关键路径
                      </ElTag>
                      <span v-else class="muted-text">未判定</span>
                    </ElDescriptionsItem>
                    <!-- 下发状态（**甘特位键** `dispatchStatus`；权威位 = `TaskDispatch.DispatchStatus`）
                         ⚠️ 走**同一词典** `mesDispatchStatusLabel`（与 P05 清单列、P11 工序行同源）——
                           同一权威位在三个键名下必须显示同一句话；未知码原样透出。
                         键缺语义（5号位 2026-11-19 复函 §二 键① + 护栏语义表 r14286 第 18 行）：
                         **该 Task 不在下发队列** ⇒ 与 P05 清单列、清单 CSV **显示同一句话**
                         「不在下发队列」；**禁**解释成「未下发」/「无需 MES」。 -->
                    <ElDescriptionsItem label="下发状态">
                      <span v-if="selectedTask.dispatchStatus">{{
                        mesDispatchStatusLabel(selectedTask.dispatchStatus)
                      }}</span>
                      <span v-else class="muted-text">不在下发队列</span>
                    </ElDescriptionsItem>
                  </ElDescriptions>

                  <!-- Section 十一：异常与原因解释 — 根因展示（4号位文档第 11 节硬约束）
                       文档原文："页面必须优先显示根因...不要只显示 DUE_DATE_RISK。
                       数据问题与排程问题要分开显示。"
                       根因类型（reasonCode）来自 ScheduleExplanationFact，4号位只展示不计算。 -->
                  <div class="explanation-section">
                    <div class="explanation-title">
                      <Icon icon="vi-mdi:comment-question-outline" />
                      原因解释
                      <ElTooltip
                        content="优先展示具体根因（如采购料到货晚 / 设备无产能 / 上游工序完成晚 / 固定任务占用关键窗口等），并按「数据问题」与「排程问题」分开列出。"
                        placement="top"
                      >
                        <ElIcon class="explanation-hint">
                          <Icon icon="vi-mdi:information-outline" />
                        </ElIcon>
                      </ElTooltip>
                    </div>

                    <!-- 无任何根因 -->
                    <div
                      v-if="explanationRenderedReasonCount === 0 && !selectedTask.isDelayed"
                      class="explanation-empty"
                    >
                      <Icon icon="vi-mdi:check-circle-outline" />
                      当前任务无延期根因
                    </div>

                    <!-- 分类渲染：先数据问题，再排程问题（文档第 11 节第三段硬约束） -->
                    <template v-else>
                      <!-- 数据问题 -->
                      <div
                        v-if="explanationReasonsByCategory.DATA_ISSUE.length > 0"
                        class="explanation-category is-data"
                      >
                        <div class="explanation-category-title">
                          <Icon icon="vi-mdi:database-alert" />
                          数据问题（{{ explanationReasonsByCategory.DATA_ISSUE.length }}）
                          <ElTooltip :content="ISSUE_CATEGORY_DESC.DATA_ISSUE" placement="top">
                            <ElIcon class="explanation-hint">
                              <Icon icon="vi-mdi:information-outline" />
                            </ElIcon>
                          </ElTooltip>
                        </div>
                        <ul class="explanation-reason-list">
                          <li
                            v-for="(r, idx) in explanationReasonsByCategory.DATA_ISSUE"
                            :key="`data-${idx}`"
                            class="explanation-reason-item"
                          >
                            <Icon :icon="reasonIcon(r.reasonCode)" class="reason-type-icon" />
                            <span class="reason-type-label">
                              {{ reasonLabelOf(r.reasonCode) }}
                            </span>
                            <ElTag
                              size="small"
                              :type="SEVERITY_TAG_TYPE[r.severity]"
                              effect="plain"
                            >
                              {{ SEVERITY_LABEL[r.severity] }}
                            </ElTag>
                            <!-- 订单级事实：后端按 TaskId 透传到该单每个任务（5号位 11-05 Q2-a）-->
                            <ElTag
                              v-if="r.objectType === 'ORDER'"
                              size="small"
                              type="info"
                              effect="plain"
                              title="这条原因挂在订单上（订单级），不是该任务独有的"
                            >
                              订单级
                            </ElTag>
                            <span v-if="r.description" class="reason-desc">{{
                              r.description
                            }}</span>
                            <span v-if="r.relatedObjectRef" class="reason-ref">
                              <code class="code-tag">{{ r.relatedObjectRef }}</code>
                            </span>
                            <span v-if="r.impactHours" class="reason-impact">
                              延 {{ r.impactHours }}h
                            </span>
                          </li>
                        </ul>
                      </div>

                      <!-- 排程问题 -->
                      <div
                        v-if="explanationReasonsByCategory.SCHEDULING_ISSUE.length > 0"
                        class="explanation-category is-scheduling"
                      >
                        <div class="explanation-category-title">
                          <Icon icon="vi-mdi:chart-timeline" />
                          排程问题（{{ explanationReasonsByCategory.SCHEDULING_ISSUE.length }}）
                          <ElTooltip
                            :content="ISSUE_CATEGORY_DESC.SCHEDULING_ISSUE"
                            placement="top"
                          >
                            <ElIcon class="explanation-hint">
                              <Icon icon="vi-mdi:information-outline" />
                            </ElIcon>
                          </ElTooltip>
                        </div>
                        <ul class="explanation-reason-list">
                          <li
                            v-for="(r, idx) in explanationReasonsByCategory.SCHEDULING_ISSUE"
                            :key="`sched-${idx}`"
                            class="explanation-reason-item"
                          >
                            <Icon :icon="reasonIcon(r.reasonCode)" class="reason-type-icon" />
                            <span class="reason-type-label">
                              {{ reasonLabelOf(r.reasonCode) }}
                            </span>
                            <ElTag
                              size="small"
                              :type="SEVERITY_TAG_TYPE[r.severity]"
                              effect="plain"
                            >
                              {{ SEVERITY_LABEL[r.severity] }}
                            </ElTag>
                            <!-- 订单级事实：后端按 TaskId 透传到该单每个任务（5号位 11-05 Q2-a）-->
                            <ElTag
                              v-if="r.objectType === 'ORDER'"
                              size="small"
                              type="info"
                              effect="plain"
                              title="这条原因挂在订单上（订单级），不是该任务独有的"
                            >
                              订单级
                            </ElTag>
                            <span v-if="r.description" class="reason-desc">{{
                              r.description
                            }}</span>
                            <span v-if="r.relatedObjectRef" class="reason-ref">
                              <code class="code-tag">{{ r.relatedObjectRef }}</code>
                            </span>
                            <span v-if="r.impactHours" class="reason-impact">
                              延 {{ r.impactHours }}h
                            </span>
                          </li>
                        </ul>
                      </div>

                      <!-- 其他根因：后端未给 issueCategory（r13982 起本期缺键）时，根因仍要出行，
                           不能因为分不了类就把整块根因区渲染成空白 -->
                      <div
                        v-if="explanationReasonsByCategory.OTHER.length > 0"
                        class="explanation-category is-other"
                      >
                        <div class="explanation-category-title">
                          <Icon icon="vi-mdi:help-circle" />
                          其他根因（{{ explanationReasonsByCategory.OTHER.length }}）
                          <ElTooltip :content="OTHER_CATEGORY_DESC" placement="top">
                            <ElIcon class="explanation-hint">
                              <Icon icon="vi-mdi:information-outline" />
                            </ElIcon>
                          </ElTooltip>
                        </div>
                        <ul class="explanation-reason-list">
                          <li
                            v-for="(r, idx) in explanationReasonsByCategory.OTHER"
                            :key="`other-${idx}`"
                            class="explanation-reason-item"
                          >
                            <Icon :icon="reasonIcon(r.reasonCode)" class="reason-type-icon" />
                            <span class="reason-type-label">
                              {{ reasonLabelOf(r.reasonCode) }}
                            </span>
                            <ElTag
                              size="small"
                              :type="SEVERITY_TAG_TYPE[r.severity]"
                              effect="plain"
                            >
                              {{ SEVERITY_LABEL[r.severity] }}
                            </ElTag>
                            <!-- 订单级事实：后端按 TaskId 透传到该单每个任务（5号位 11-05 Q2-a）-->
                            <ElTag
                              v-if="r.objectType === 'ORDER'"
                              size="small"
                              type="info"
                              effect="plain"
                              title="这条原因挂在订单上（订单级），不是该任务独有的"
                            >
                              订单级
                            </ElTag>
                            <span v-if="r.description" class="reason-desc">{{
                              r.description
                            }}</span>
                            <span v-if="r.relatedObjectRef" class="reason-ref">
                              <code class="code-tag">{{ r.relatedObjectRef }}</code>
                            </span>
                            <span v-if="r.impactHours" class="reason-impact">
                              延 {{ r.impactHours }}h
                            </span>
                          </li>
                        </ul>
                      </div>

                      <!-- 仅有 isDelayed 但没具体根因：如实说明「后端没有任务级原因」，
                           不谎称走了 DUE_DATE_RISK 兜底（5号位 2026-10-17 R5：解释事实目前落在订单级，
                           任务级仅 63 行，查询层起填解决不了） -->
                      <div
                        v-if="explanationRenderedReasonCount === 0 && selectedTask.isDelayed"
                        class="explanation-no-detail"
                      >
                        <Icon icon="vi-mdi:clock-alert-outline" />
                        当前任务已延期，但系统尚未提供任务级延期原因。
                        可到「排程解释」页按订单查看订单级原因。
                      </div>
                    </template>
                  </div>

                  <!-- Section 十六：MES 下发资格（取 mesEligibilityOf，bool 契约已归一为「未判定」） -->
                  <ElAlert
                    :type="MES_ELIGIBLE_TYPE[mesEligibilityOf(selectedTask)]"
                    :closable="false"
                    show-icon
                    class="mes-eligible-alert"
                  >
                    <template #title>
                      <span class="mes-eligible-title">
                        MES 下发资格：
                        <strong>{{ MES_ELIGIBLE_LABEL[mesEligibilityOf(selectedTask)] }}</strong>
                      </span>
                    </template>
                    <template v-if="mesEligibilityOf(selectedTask) === 'INELIGIBLE'">
                      <ul class="mes-reason-list">
                        <li v-for="r in selectedTask.mesIneligibleReasons ?? []" :key="r">
                          {{ r }}
                        </li>
                      </ul>
                      <div class="mes-note">页面仅展示与调用下发服务，不直接写 MES 接口表。</div>
                    </template>
                    <template v-else-if="mesEligibilityOf(selectedTask) === 'ELIGIBLE'">
                      已满足下发条件，可通过 MES Dispatch 服务下发。
                    </template>
                    <template v-else>
                      后端尚未接入 MES 资格判定，页面不显示「可下发 / 不可下发」。
                      待资格判定落地后，这里会按真实结果展示。
                    </template>
                  </ElAlert>

                  <!-- U14：跨 Domain 共享设备阻挡 —— 展示位已撤（B4）。
                       5号位 2026-11-05 答复：判定语义无冻结明文、`Pegging.IsCrossDomain` 是边属性非阻挡判定，
                       V1 不做（字段恒缺键）⇒ 与 B6/B7/B8 同判撤除，不留永不出现的告警位。 -->

                  <!-- U04：TaskShare 三态（审核 B-02）的展示位已上移 ——
                       2026-11-17 起份额改用 **A5 `shares[]`（逐行全量）**，见上方「区块二：订单份额」。
                       甘特体自带的 `taskShare`（带占比）不再单独渲染：同一事实两个读面并排 = 两套口径。 -->

                  <!-- 注：U06「数量-时间拆分」整块已撤（5号位 2026-11-05 B8 裁决「不做、撤」）：
                       无载体表，冻结 01 §76 的分段属 Supply 跨域事实、不是 Task 内拆分 ⇒ 永久缺键。
                       不再留「等它有」的预期位，也不再渲染中性占位文案。 -->
                  <!-- Section 十二 / U20：设备故障影响（仅展示 + 建议；V1 不建设 PAUSE/RESUME 状态闭环，由 PMC 发起 LOCAL_RESCHEDULE） -->
                  <div
                    v-if="selectedResource?.unavailableWindows?.length"
                    class="resource-down-section"
                  >
                    <div class="resource-down-title">
                      <Icon icon="vi-mdi:tools" />
                      资源不可用窗口（{{ selectedResource.resourceCode }}）
                    </div>
                    <ElTable :data="selectedResource.unavailableWindows" size="small" border>
                      <ElTableColumn label="开始" width="170">
                        <template #default="scope">
                          <span v-if="scope?.row">{{ scope.row.from?.slice(0, 16) }}</span>
                        </template>
                      </ElTableColumn>
                      <ElTableColumn label="结束" width="170">
                        <template #default="scope">
                          <span v-if="scope?.row">{{ scope.row.to?.slice(0, 16) }}</span>
                        </template>
                      </ElTableColumn>
                      <ElTableColumn label="原因" min-width="200">
                        <template #default="scope">
                          <span v-if="scope?.row" class="muted-text">{{ scope.row.reason }}</span>
                        </template>
                      </ElTableColumn>
                      <ElTableColumn label="是否影响本任务" width="140" align="center">
                        <template #default="scope">
                          <ElTag
                            v-if="
                              scope?.row &&
                              resourceImpactsSelected.some(
                                (w) => w.from === scope.row.from && w.to === scope.row.to
                              )
                            "
                            type="warning"
                            size="small"
                          >
                            影响
                          </ElTag>
                          <span v-else class="muted-text">-</span>
                        </template>
                      </ElTableColumn>
                    </ElTable>
                    <div class="resource-down-note">
                      <Icon icon="vi-mdi:information-outline" />
                      排产只展示不可用窗口并提供重排入口，不会直接改动任务状态。
                    </div>

                    <!-- P1：基于设备故障建议重排（Section 12 入口）
                         - 仅在有 ≥1 个影响窗口时显示
                         - 走与 P0 同一 runApi.triggerReschedule（runType=LOCAL_RESCHEDULE），但 objectRefType=RESOURCE
                         - 2026-11-21：场景8 归「车间计划员」⇒ 门控由 canManualReschedule 收紧为
                           canWorkshopScenario（端点码 aps.plan.run 也要有） -->
                    <div
                      v-if="canWorkshopScenario && resourceImpactsSelected.length > 0"
                      class="resource-down-action"
                    >
                      <ElDivider />
                      <div class="resource-down-action-row">
                        <ElButton type="danger" @click="triggerRescheduleForResource">
                          <Icon icon="vi-mdi:tools" />
                          基于设备故障建议重排（{{ resourceImpactsSelected.length }} 个影响窗口）
                        </ElButton>
                        <ElTooltip
                          content="设备故障只做展示与建议重排，不会直接改动任务状态。提交后由计划员在候选版本对比页确认采用。"
                          placement="top"
                        >
                          <ElIcon class="action-hint">
                            <Icon icon="vi-mdi:information-outline" />
                          </ElIcon>
                        </ElTooltip>
                      </div>
                      <div class="resource-down-action-note">
                        将对资源 <strong>{{ selectedResource.resourceCode }}</strong> 所属排程域
                        (<ElTag size="small" effect="plain">{{ selectedResource.domainKey }}</ElTag
                        >) 发起重排，将重排该资源涉及的任务
                      </div>
                    </div>
                  </div>

                  <!-- 文档第 6 节最后一句 + §10A.2：人工调整单 Task 走「甘特图调整」入口 → Candidate → 确认
                       2026-11-21：场景7 归「车间计划员」⇒ 门控由 canPlanRun 收紧为 canWorkshopScenario -->
                  <div v-if="canWorkshopScenario" class="action-section">
                    <ElDivider />
                    <div class="action-row">
                      <ElButton type="warning" @click="triggerReschedule">
                        <Icon icon="vi-mdi:restart-alert" />
                        发起甘特图调整
                      </ElButton>
                      <ElTooltip
                        content="人工调整不会直接改动当前生效的计划：系统先算出一版候选计划，由计划员对比确认后才采用。整排程域等较大范围入口在工具栏「白天人工调整」下拉。"
                        placement="top"
                      >
                        <ElIcon class="action-hint">
                          <Icon icon="vi-mdi:information-outline" />
                        </ElIcon>
                      </ElTooltip>
                    </div>
                    <div class="action-note">
                      当前账号：<strong>{{
                        apsAuth.userInfo?.userName ?? apsAuth.userInfo?.userCode ?? '-'
                      }}</strong>
                      （角色：<span class="role-tag">{{
                        apsAuth.roles.map(roleLabelOf).join(' / ') || '无'
                      }}</span
                      >） · 触发后会跳到候选版本对比页，由计划员确认后才生效
                    </div>
                  </div>
                  <div v-else class="action-section">
                    <ElDivider />
                    <div class="action-note readonly-note">
                      <Icon icon="vi-mdi:lock-outline" />
                      当前账号没有手工调整计划的权限，无法发起重排。如需调整，请联系计划员操作。
                    </div>
                  </div>
                </div>
                <!-- 该任务不在当前已加载的甘特数据里（P05 清单是服务端分页，行常在窗口外） -->
                <div v-else class="detail-section">
                  <span class="muted-text">
                    <Icon icon="vi-mdi:information-outline" />
                    该任务不在当前已加载的甘特数据中，下方「甘特视图补充」暂无。
                  </span>
                </div>

                <!-- 区块四：后端尚未提供的读面（矩阵 A5：前后依赖边、MES 执行事实=未提供，不造） -->
                <div class="detail-section">
                  <ElAlert
                    title="以下内容后端尚未提供，页面不猜不填"
                    type="info"
                    :closable="false"
                    show-icon
                  >
                    <ul class="not-provided-list">
                      <li>前后依赖边（上游 / 下游工序关系）：未提供</li>
                      <li>MES 执行事实（实际开工 / 完工 / 报工）：未提供</li>
                    </ul>
                  </ElAlert>
                </div>
              </template>
            </div>
          </div>
        </div>
      </Transition>
    </Teleport>

    <!-- ===== §10A 白天人工调整：4 个独立业务入口 Dialog =====
         冻结文档《APS_V1_4号位页面与业务操作开发实施包 v1.4》§十A（L595-672）：
         LOCAL/MANUAL 候选运行 → 统一出口 triggerBusinessEntry → 跳 Candidate 对比页确认
         （已订单提前 §10A.1 在 Order 页；本页承载 §10A.2-10A.5） -->
    <GanttAdjustDialog
      :visible="entryDialog === 'GANTT_ADJUSTMENT'"
      :submitting="entrySubmitting"
      :domain-options="BUSINESS_DOMAIN_OPTIONS"
      :tasks="filteredTasks"
      :preselected-task-ids="entryPreselectTaskIds"
      :preselect-target-time="entryPreselectTargetTime"
      :default-domain-key="entryDomainKey ?? currentDomainKey"
      @update:visible="(v) => (entryDialog = v ? 'GANTT_ADJUSTMENT' : null)"
      @submit="submitBusinessEntry"
    />

    <ResourceRescheduleDialog
      :visible="entryDialog === 'EQUIPMENT_FAILURE'"
      :submitting="entrySubmitting"
      trigger="EQUIPMENT_FAILURE"
      :domain-options="BUSINESS_DOMAIN_OPTIONS"
      :resources="ganttData?.resources ?? []"
      :preselected-resource-ids="entryPreselectResourceIds"
      :default-domain-key="entryDomainKey ?? currentDomainKey"
      @update:visible="(v) => (entryDialog = v ? 'EQUIPMENT_FAILURE' : null)"
      @submit="submitBusinessEntry"
    />

    <ResourceRescheduleDialog
      :visible="entryDialog === 'RESOURCE_CALENDAR_CHANGE'"
      :submitting="entrySubmitting"
      trigger="RESOURCE_CALENDAR_CHANGE"
      :domain-options="BUSINESS_DOMAIN_OPTIONS"
      :resources="ganttData?.resources ?? []"
      :preselected-resource-ids="entryPreselectResourceIds"
      :default-domain-key="entryDomainKey ?? currentDomainKey"
      @update:visible="(v) => (entryDialog = v ? 'RESOURCE_CALENDAR_CHANGE' : null)"
      @submit="submitBusinessEntry"
    />

    <DomainRescheduleDialog
      :visible="entryDialog === 'DOMAIN_MANUAL_RESCHEDULE'"
      :submitting="entrySubmitting"
      :domain-options="BUSINESS_DOMAIN_OPTIONS"
      :default-domain-key="entryDomainKey ?? currentDomainKey"
      @update:visible="(v) => (entryDialog = v ? 'DOMAIN_MANUAL_RESCHEDULE' : null)"
      @submit="submitBusinessEntry"
    />
  </div>
</template>

<style lang="less" scoped>
.aps-gantt-page {
  display: flex;
  flex-direction: column;
  height: calc(100vh - 140px);
  padding: 0;
  overflow: hidden;
  background: #f5f7fa;
  gap: 12px;
}

/* 工具栏：单行流式排布（业务按钮跟在搜索框之后）
   （2026-11-05 用户要求：按钮不再独占一行，窄屏下少占一行） */
.toolbar {
  display: flex;
  align-items: center;
  padding: 8px 12px;
  background: #fff;
  border-radius: 8px;
  box-shadow: 0 1px 4px rgb(0 0 0 / 6%);
  gap: 8px;

  .toolbar-left {
    display: flex;
    align-items: center;
    gap: 8px;
    flex-wrap: wrap;
    flex: 1;
    min-width: 0;
  }

  .label {
    font-size: 12px;
    color: #64748b;
  }

  /* 当前时间窗标签（一律显示实际起止日） */
  .window-label {
    font-size: 12px;
    color: #475569;
    white-space: nowrap;
  }

  /* 深链提示（2026-11-30 增）：带来的版本看不到时说清楚 */
  .toolbar-note {
    font-size: 12px;
    color: #b45309;
  }

  /* 关键词搜索框 */
  .gantt-search {
    width: 220px;
  }

  /* 搜索命中计数 */
  .search-hint {
    font-size: 12px;
    color: #2563eb;
    white-space: nowrap;
  }

  /* 「在整个计划里按订单号找」补充入口（2026-12-02：已加载范围没命中时才出现） */
  .search-hint-action {
    padding: 0;
    font-size: 12px;
    white-space: nowrap;
  }
}

/* 统计 KPI（视图切换行右侧：资源 / 泳道 / 各域任务数） */
.stat {
  margin: 0;
  font-size: 11px;
  color: #94a3b8;
  white-space: nowrap;

  strong {
    color: #1e293b;
  }

  .stat-domain {
    font-weight: 500;

    strong {
      font-family: 'Courier New', monospace;
      font-weight: 700;
    }
  }

  /* P5 §12：受影响 KPI 项（点切换只看受影响） */
  .stat-impacted {
    display: inline-flex;
    padding: 1px 8px;
    margin-left: 8px;
    font-size: 12px;
    color: #dc2626;
    cursor: pointer;
    background: #fef2f2;
    border: 1px solid #fecaca;
    border-radius: 10px;
    transition: all 0.12s ease;
    align-items: center;
    gap: 2px;

    strong {
      margin-left: 2px;
      font-family: 'Courier New', monospace;
      font-weight: 700;
    }

    &:hover {
      background: #fee2e2;
      border-color: #fca5a5;
    }

    &.is-active {
      color: #fff;
      background: #dc2626;
      border-color: #dc2626;

      strong {
        color: #fff;
      }
    }
  }

  /* 未排期任务（桶体 bucketStart 缺键 ⇒ 无计划开始时间） */
  .stat-unscheduled {
    display: inline-flex;
    padding: 1px 8px;
    margin-left: 8px;
    font-size: 12px;
    color: #b45309;
    background: #fffbeb;
    border: 1px solid #fde68a;
    border-radius: 10px;
    align-items: center;
    gap: 2px;

    strong {
      margin-left: 2px;
      font-family: 'Courier New', monospace;
      font-weight: 700;
    }
  }
}

/* P5 §12 Tooltip 内容 */
.impacted-tooltip {
  max-width: 280px;
  font-size: 12px;
  line-height: 1.6;
}

.impacted-tooltip-title {
  margin-bottom: 4px;
  font-weight: 600;
  color: #1e293b;
}

.impacted-tooltip-list {
  padding: 0;
  margin: 0;
  list-style: none;

  li {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 1px 0;

    code {
      padding: 0 4px;
      font-family: 'Courier New', monospace;
      font-size: 11px;
      color: #dc2626;
      background: #fef2f2;
      border-radius: 3px;
    }
  }
}

.impacted-tooltip-res {
  font-size: 11px;
  color: #64748b;
}

.impacted-tooltip-more {
  margin-top: 4px;
  font-style: italic;
  color: #94a3b8;
}

/* 视图切换（甘特图 / 任务清单） */

/* 视图切换行：Tab 与提示同一行，整体压到一行高 */
.view-bar {
  display: flex;
  align-items: center;
  gap: 12px;
  min-height: 26px;
  flex-wrap: nowrap;
}

/* 视图切换行右侧：统计 KPI + 图例（靠右对齐，不占图表高度） */
.view-bar-right {
  display: flex;
  min-width: 0;
  margin-left: auto;
  align-items: center;
  justify-content: flex-end;
  gap: 24px;
  flex-wrap: nowrap;

  .gantt-legend {
    padding-left: 16px;
    overflow: hidden;
    border-left: 1px solid #e2e8f0;
  }
}

.view-tabs {
  display: flex;
  align-items: center;
  gap: 2px;
  padding: 2px;
  background: #fff;
  border-radius: 6px;
  box-shadow: 0 1px 4px rgb(0 0 0 / 6%);
}

.view-tab {
  display: inline-flex;
  padding: 3px 12px;
  font-size: 13px;
  line-height: 1.4;
  color: #475569;
  cursor: pointer;
  background: transparent;
  border: 0;
  border-radius: 4px;
  align-items: center;
  gap: 4px;

  &:hover {
    color: #1e293b;
    background: #f1f5f9;
  }

  &.is-active {
    font-weight: 600;
    color: #2563eb;
    background: #eff6ff;
  }
}

.view-tab-count {
  padding: 0 5px;
  font-size: 11px;
  font-weight: 400;
  color: #475569;
  background: #e2e8f0;
  border-radius: 8px;
}

/* 行内短提示（错误 / 空态）：一行标题，详细说明挂 title 悬停 */
.view-bar-note {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  min-width: 0;
  font-size: 12px;
  color: #64748b;
  cursor: help;

  &.is-error {
    color: #f56c6c;
  }
}

/* 甘特图区 */
.gantt-area {
  position: relative;
  flex: 1;
  min-height: 0;
  overflow: hidden;
  background: #fff;
  border-radius: 8px;
  box-shadow: 0 1px 4px rgb(0 0 0 / 6%);

  :deep(.dhx-gantt-root) {
    height: 100%;
  }
}

/* 图例：视图切换行右侧，紧跟在统计 KPI 之后（与知名排产系统的图例位置一致） */
.gantt-legend {
  display: flex;
  align-items: center;
  gap: 10px;
  flex-wrap: nowrap;
  font-size: 11px;
  line-height: 16px;
  color: #475569;
  white-space: nowrap;
}

.legend-item {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  white-space: nowrap;
}

.legend-swatch {
  width: 10px;
  height: 10px;
  border-radius: 2px;
}

/* 详情 */
.detail-section {
  display: flex;
  padding: 0 4px;
  flex-direction: column;
  gap: 14px;
}

.detail-empty {
  padding: 40px 0;
  color: #94a3b8;
  text-align: center;
}

/* P06 H3：MES 实际执行事实（工单状态 / 报工三态 / 五个报工量） */
.detail-mes-rows {
  display: flex;
  flex-direction: column;
  gap: 4px;
}

.detail-mes-row {
  display: flex;
  gap: 10px;
  font-size: 12px;
  line-height: 1.6;
}

.detail-mes-k {
  flex: 0 0 96px;
  color: #94a3b8;
}

.detail-mes-v {
  color: #475569;
}

/* U05：净需求 vs 计划加工 */
.qty-cell {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  font-size: 12px;
}

.qty-net {
  color: #94a3b8;

  strong {
    font-weight: 600;
    color: #475569;
  }
}

.qty-arrow {
  font-weight: 600;
  color: #cbd5e1;
}

.qty-plan {
  color: #1e293b;

  strong {
    font-weight: 700;
    color: #1e293b;
  }
}

/* U04：TaskShare */
.taskshare-section {
  padding: 12px;
  margin-top: 4px;
  background: #f8fafc;
  border: 1px solid #e2e8f0;
  border-radius: 6px;
}

/* A5：抽屉顶部状态条（读取中 / 失败 / 不存在 / 越权） */
.task-detail-state {
  margin-bottom: 12px;
}

/* A5：甘特视图补充块标题 */
.gantt-extra-title {
  display: flex;
  font-size: 13px;
  font-weight: 600;
  color: #1e293b;
  align-items: center;
  gap: 6px;
}

/* A5：后端未提供位清单 */
.not-provided-list {
  padding-left: 18px;
  margin: 4px 0 0;
  font-size: 12px;
  line-height: 1.9;
  color: #475569;
}

.taskshare-title {
  display: flex;
  margin-bottom: 10px;
  font-size: 13px;
  font-weight: 600;
  color: #1e293b;
  align-items: center;
  gap: 6px;
}

/* 订单信息区块（2026-12-02 新增：订单号/订单数量/型号/客户交期 + 顶层订单关联标记） */
.detail-section-title {
  display: flex;
  align-items: center;
  gap: 6px;
  font-size: 13px;
  font-weight: 600;
  color: #1e293b;
}

.order-binding-tag {
  margin-left: 4px;
}

.order-binding-hint {
  margin: 4px 0 0;
  font-size: 12px;
  line-height: 1.6;
}

.order-no-item {
  display: inline-flex;
  align-items: center;
  gap: 2px;
  margin-right: 10px;
}

.order-no-hint {
  font-size: 13px;
}

/* 注：U06「数量-时间拆分」样式随展示位一并撤除（5号位 2026-11-05 B8「不做、撤」）。 */

/* Section 16：MES 下发资格 */
.mes-eligible-alert {
  margin-top: 4px;
}

/* Section 11：异常与原因解释 — 根因展示 */
.explanation-section {
  padding: 12px;
  background: linear-gradient(180deg, #fefce8 0%, #fef9c3 100%);
  border: 1px solid #fde68a;
  border-radius: 6px;
}

.explanation-title {
  display: flex;
  margin-bottom: 10px;
  font-size: 13px;
  font-weight: 600;
  color: #92400e;
  align-items: center;
  gap: 6px;

  .explanation-hint {
    font-size: 14px;
    color: #94a3b8;
    cursor: help;
  }
}

.explanation-empty {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  font-size: 12px;
  color: #059669;
}

.explanation-category {
  padding: 8px 10px;
  margin-top: 8px;
  background: #fff;
  border-left: 3px solid #94a3b8;
  border-radius: 4px;
}

.explanation-category.is-data {
  border-left-color: #d97706;
}

.explanation-category.is-scheduling {
  border-left-color: #6366f1;
}

.explanation-category.is-other {
  border-left-color: #64748b;
}

.explanation-category-title {
  display: flex;
  margin-bottom: 6px;
  font-size: 12px;
  font-weight: 600;
  color: #1e293b;
  align-items: center;
  gap: 6px;

  .explanation-hint {
    font-size: 13px;
    color: #94a3b8;
    cursor: help;
  }
}

.explanation-reason-list {
  padding: 0;
  margin: 0;
  list-style: none;
}

.explanation-reason-item {
  display: flex;
  padding: 4px 0;
  font-size: 12px;
  line-height: 1.5;
  color: #1e293b;
  border-bottom: 1px dashed #fde68a;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px;

  &:last-child {
    border-bottom: none;
  }

  .reason-type-icon {
    font-size: 14px;
    color: #6366f1;
  }

  .reason-type-label {
    font-weight: 600;
  }

  .reason-desc {
    padding-left: 22px;
    font-size: 11px;
    color: #475569;
    flex-basis: 100%;
  }

  .reason-ref {
    margin-left: auto;
    font-size: 11px;
    color: #64748b;
  }

  .reason-impact {
    padding: 0 6px;
    font-size: 11px;
    font-weight: 600;
    color: #92400e;
    background: #fef3c7;
    border-radius: 3px;
  }
}

.explanation-no-detail {
  display: flex;
  padding: 8px 10px;
  margin-top: 8px;
  font-size: 12px;
  line-height: 1.5;
  color: #92400e;
  background: #fff7ed;
  border: 1px dashed #fdba74;
  border-radius: 4px;
  align-items: flex-start;
  gap: 6px;
}

/* 注：上游 Stage 阻挡样式随展示位一并撤除（5号位 2026-11-05 B6「不做」）。 */

.mes-eligible-title {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  font-size: 13px;

  strong {
    font-weight: 700;
  }
}

.mes-reason-list {
  padding-left: 20px;
  margin: 4px 0 0;
  font-size: 12px;
  color: #7f1d1d;

  li {
    margin: 2px 0;
  }
}

.mes-note {
  margin-top: 4px;
  font-size: 11px;
  color: #94a3b8;
}

/* Section 12 / U20：资源故障影响 */
.resource-down-section {
  padding: 12px;
  margin-top: 4px;
  background: #fee2e2;
  border: 1px solid #fecaca;
  border-radius: 6px;
}

.resource-down-title {
  display: flex;
  margin-bottom: 10px;
  font-size: 13px;
  font-weight: 600;
  color: #991b1b;
  align-items: center;
  gap: 6px;
}

.resource-down-note {
  display: inline-flex;
  margin-top: 8px;
  font-size: 11px;
  color: #7f1d1d;
  align-items: center;
  gap: 4px;
}

/* P1：设备故障建议重排 - 操作区（红色调，与上方故障区视觉一致） */
.resource-down-action {
  padding-top: 4px;
  margin-top: 10px;
}

.resource-down-action-row {
  display: flex;
  align-items: center;
  gap: 8px;
}

.resource-down-action-note {
  margin-top: 6px;
  font-size: 11px;
  line-height: 1.6;
  color: #7f1d1d;

  strong {
    font-weight: 700;
    color: #991b1b;
  }
}

/* Section 6 + Section 12 + Section 17 + 审核报告 P0-02/P0-03：LOCAL_RESCHEDULE 操作区 */
.action-section {
  padding-top: 4px;
  margin-top: 8px;
}

.action-row {
  display: flex;
  align-items: center;
  gap: 8px;
}

.action-hint {
  font-size: 16px;
  color: #94a3b8;
  cursor: help;
}

.action-note {
  margin-top: 6px;
  font-size: 11px;
  line-height: 1.6;
  color: #64748b;

  strong {
    color: #1e293b;
  }
}

.role-tag {
  display: inline-block;
  padding: 1px 6px;
  margin: 0 2px;
  font-family: 'Courier New', monospace;
  font-size: 11px;
  font-weight: 600;
  color: #3730a3;
  background: #e0e7ff;
  border-radius: 8px;
}

/* P2 角色徽章（P2 mock 角色切换器） */
.role-badge {
  display: inline-flex;
  padding: 4px 10px;
  font-size: 12px;
  letter-spacing: 0.5px;
  cursor: pointer;
  transition: transform 0.15s ease;
  align-items: center;
  gap: 4px;

  &:hover {
    transform: translateY(-1px);
  }
}

.role-caret {
  font-size: 10px;
  opacity: 0.7;
}

.role-hint {
  margin-left: 8px;
  font-size: 11px;
  color: #94a3b8;
}

.readonly-note {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  color: #94a3b8;
}

.muted-text {
  display: inline-flex;
  font-size: 12px;
  color: #94a3b8;
  align-items: center;
  gap: 4px;
}

.delay-hours {
  margin-left: 8px;
  font-size: 12px;
  color: #ef4444;
}

.share-bar-wrap {
  position: relative;
  display: flex;
  height: 18px;
  overflow: hidden;
  background: #e2e8f0;
  border-radius: 4px;
  align-items: center;
  gap: 8px;
}

.share-bar {
  height: 100%;
  background: linear-gradient(90deg, #3b82f6, #6366f1);
  border-radius: 4px;
}

.share-ratio {
  position: absolute;
  right: 8px;
  font-family: 'Courier New', monospace;
  font-size: 11px;
  font-weight: 600;
  color: #1e293b;
}

.code-tag {
  padding: 2px 6px;
  font-family: 'Courier New', monospace;
  font-size: 12px;
  color: #475569;
  background: #f1f5f9;
  border-radius: 3px;
}

/* 甘特任务条：U04 / U14 / U06 视觉标记 */
:deep(.gantt_task_line) {
  /* P4 软拖动：PMC+ 角色下任务条可拖，鼠标变 grab 提示 */
  cursor: grab;

  &:active {
    cursor: grabbing;
  }

  &.share-marked {
    border: 2px dashed #6366f1 !important;
    box-shadow: inset 0 0 0 2px rgb(99 102 241 / 15%);
  }

  &.domain-blocked {
    background-image: repeating-linear-gradient(
      45deg,
      transparent,
      transparent 4px,
      rgb(255 255 255 / 35%) 4px,
      rgb(255 255 255 / 35%) 8px
    ) !important;
    border: 2px solid #ef4444 !important;
    box-shadow: 0 0 0 1px #ef4444;
  }

  &.segment-bar {
    border: 1px dashed rgb(0 0 0 / 40%) !important;
    border-top-style: solid;
    border-bottom-style: solid;
    opacity: 0.85;
    box-shadow: inset 0 0 0 1px rgb(255 255 255 / 25%);
  }
}

:deep(.gantt_marker.cross_domain_block) {
  color: #fff !important;
  background: #ef4444 !important;
}

/* ===== P3 重写：自实现 Drawer（避开 Element Plus append-to-body + slot click bug） ===== */

/* mask：半透明视觉遮罩，但 pointer-events: none 让 dblclick 穿透到任务条
 * 用户在 mask 区域双击任务条会先关 drawer 再出 popover（handleAreaDblClick 已实现） */
.aps-task-drawer-mask {
  position: fixed;
  z-index: 2999;
  display: flex;
  pointer-events: none;
  background: rgb(15 23 42 / 18%);
  inset: 0;
  justify-content: flex-end;
}

/* panel：右侧抽屉本体，绝对不会被全局 Header 遮挡 */
.aps-task-drawer {
  position: relative;
  display: flex;
  width: 420px;
  height: 100%;
  max-width: 90vw;
  overflow: hidden;
  pointer-events: auto;
  background: #fff;
  box-shadow: -4px 0 24px rgb(15 23 42 / 18%);
  flex-direction: column;
}

/* 顶部 header：自渲染，绝对不会被全局 Header 遮挡 */
.aps-drawer-header {
  display: flex;
  width: 100%;
  padding: 14px 16px;
  background: #fff;
  border-bottom: 1px solid #e2e8f0;
  flex-shrink: 0;
  align-items: center;
  justify-content: space-between;
}

.aps-drawer-title {
  display: flex;
  min-width: 0;
  font-size: 15px;
  font-weight: 600;
  color: #1e293b;
  align-items: center;
  gap: 8px;
  flex: 1;
}

.aps-drawer-title-icon {
  color: #2563eb;
  flex-shrink: 0;
}

.aps-drawer-taskno {
  margin-left: 4px;
  font-family: 'Courier New', monospace;
}

/* 主体：可滚动 */
.aps-drawer-body {
  min-height: 0;
  padding: 16px;
  overflow-y: auto;
  flex: 1;
}

/* 自实现关闭按钮：原生 <button>，避免 Element Plus ElButton 的 click 事件丢失 */
.aps-drawer-close-btn {
  display: inline-flex;
  padding: 5px 12px;
  font-family: inherit;
  font-size: 13px;
  font-weight: 500;
  color: #1e293b;
  cursor: pointer;
  background: #fff;
  border: 1px solid #cbd5e1;
  border-radius: 4px;
  transition: all 0.15s ease;
  align-items: center;
  gap: 4px;

  &:hover {
    background: #f1f5f9;
    border-color: #94a3b8;
  }

  &:active {
    background: #e2e8f0;
  }
}

/* 抽屉滑入动画 */
.aps-drawer-slide-enter-active,
.aps-drawer-slide-leave-active {
  transition: opacity 0.22s ease;
}

.aps-drawer-slide-enter-active .aps-task-drawer,
.aps-drawer-slide-leave-active .aps-task-drawer {
  transition: transform 0.22s ease;
}

.aps-drawer-slide-enter-from,
.aps-drawer-slide-leave-to {
  opacity: 0;
}

.aps-drawer-slide-enter-from .aps-task-drawer,
.aps-drawer-slide-leave-to .aps-task-drawer {
  transform: translateX(100%);
}

/* ===== P3：双击任务条 → 轻量浮窗 ===== */
.aps-floating-popover {
  position: fixed;
  z-index: 3000;
  max-width: 360px;
  min-width: 280px;
  padding: 12px 14px;
  font-size: 13px;
  color: #1e293b;
  background: #fff;
  border-radius: 6px;
  box-shadow:
    0 4px 16px rgb(15 23 42 / 18%),
    0 0 0 1px rgb(15 23 42 / 6%);
  user-select: none;
}

.popover-arrow {
  position: absolute;
  top: -6px;
  left: 16px;
  width: 12px;
  height: 12px;
  background: #fff;
  transform: rotate(45deg);
  box-shadow: -1px -1px 1px rgb(15 23 42 / 4%);
}

.popover-title {
  display: flex;
  align-items: center;
  gap: 8px;
  font-weight: 600;
}

.popover-icon {
  color: #2563eb;
}

.popover-taskno {
  font-family: 'Courier New', monospace;
  color: #1e293b;
}

.popover-divider {
  margin: 8px 0 !important;
}

.popover-row {
  display: flex;
  align-items: center;
  gap: 6px;
  margin: 4px 0;
  line-height: 1.6;
}

.row-label {
  flex-shrink: 0;
  width: 80px;
  font-size: 12px;
  color: #64748b;
}

.row-val {
  font-size: 13px;
  color: #1e293b;
}

.popover-actions {
  display: flex;
  gap: 8px;
  margin-top: 4px;
}

/* ===== P3：右键任务条 → 完整菜单 ===== */
.aps-ctx-menu {
  position: fixed;
  z-index: 3000;
  min-width: 220px;
  overflow: hidden;
  font-size: 13px;
  background: #fff;
  border-radius: 6px;
  box-shadow:
    0 4px 16px rgb(15 23 42 / 18%),
    0 0 0 1px rgb(15 23 42 / 6%);
  user-select: none;
}

.ctx-menu-header {
  display: flex;
  padding: 8px 14px;
  font-family: 'Courier New', monospace;
  font-weight: 600;
  color: #1e293b;
  background: #f1f5f9;
  border-bottom: 1px solid #e2e8f0;
  align-items: center;
  gap: 6px;
}

.ctx-menu-list {
  padding: 4px 0;
  margin: 0;
  list-style: none;
}

.ctx-menu-item {
  display: flex;
  padding: 8px 14px;
  color: #1e293b;
  cursor: pointer;
  transition: background-color 0.12s ease;
  align-items: center;
  gap: 8px;

  &:hover {
    background: #f1f5f9;
  }

  &.is-disabled {
    color: #94a3b8;
    cursor: not-allowed;

    &:hover {
      background: transparent;
    }
  }
}

.ctx-menu-code {
  padding: 1px 6px;
  margin-left: auto;
  font-family: 'Courier New', monospace;
  font-size: 11px;
  color: #3730a3;
  background: #e0e7ff;
  border-radius: 4px;
}

.ctx-menu-empty {
  margin-left: auto;
  color: #cbd5e1;
}

.ctx-menu-arrow {
  margin-left: auto;
  color: #94a3b8;
}

/* ===== 任务清单（今日 / 未来） ===== */

/* ===== 资源负荷视图（资源 × 时间桶热力格）===== */
.load-pane {
  display: flex;
  min-height: 0;
  padding: 12px 16px;

  /* 上下两块（负荷量热力图 + 负荷率表）⇒ 整块可滚，不再让热力图独占高度 */
  overflow-y: auto;
  background: #fff;
  border-radius: 8px;
  box-shadow: 0 1px 4px rgb(0 0 0 / 6%);
  flex: 1;
  flex-direction: column;
  gap: 8px;
}

.load-note {
  font-size: 12px;
  color: #64748b;
}

.load-note-warn {
  color: #b45309;
}

/* 2026-12-02：图例（色深＝负荷率）与统计周期口径 */
.load-note b {
  color: #0f172a;
}

.load-note-caliber {
  display: block;
  margin-top: 4px;
  line-height: 1.7;
  color: #475569;
}

.load-legend {
  display: inline-flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px 10px;
  margin-top: 6px;
}

.load-legend-text {
  color: #475569;
}

/* 色阶：浅 → 深（0% → 100%） */
.load-legend-bar {
  width: 96px;
  height: 12px;
  background: linear-gradient(to right, rgb(37 99 235 / 8%), rgb(37 99 235 / 70%));
  border: 1px solid #e2e8f0;
}

/* 分母未判定＝斜纹底 */
.load-legend-na {
  width: 20px;
  height: 12px;
  background: repeating-linear-gradient(
    135deg,
    rgb(148 163 184 / 22%) 0 6px,
    rgb(148 163 184 / 6%) 6px 12px
  );
  border: 1px solid #e2e8f0;
}

/* 当日无排产＝留白 */
.load-legend-blank {
  width: 20px;
  height: 12px;
  background: #f8fafc;
  border: 1px solid #eef2f7;
}

/* 三个量（可用时间 / 排产量 / setup）的关系说明 */
.load-rate-caliber-detail {
  display: block;
  margin-top: 4px;
  font-size: 12px;
  line-height: 1.7;
  color: #475569;
}

.load-grid-wrap {
  flex: none;
  max-height: 45%;
  min-height: 0;
  overflow: auto;
}

/* ===== P12 负荷率（设备 × 日） ===== */
.load-rate {
  flex: none;
  display: flex;
  flex-direction: column;
  gap: 8px;
  padding-top: 8px;
  border-top: 1px solid #e2e8f0;
}

.load-rate-head {
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.load-rate-title {
  font-size: 14px;
  font-weight: 600;
  color: #1e293b;
}

.load-rate-caliber {
  font-size: 12px;
  line-height: 1.6;
  color: #64748b;
}

/* P12 → P04 回钻提示 + 可点行 */
.load-rate-drill-hint {
  margin-left: 8px;
  font-weight: 600;
  color: #2563eb;
}

.load-rate-drill :deep(.el-table__row) {
  cursor: pointer;
}

.load-rate-tools {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px 16px;
}

.load-rate-count {
  font-size: 12px;
  color: #64748b;
}

/* 部门级汇总（2026-11-20；F1） */
.load-rate-dept-summary {
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.load-rate-dept-summary-head {
  display: flex;
  align-items: baseline;
  gap: 12px;
  flex-wrap: wrap;
}

.load-rate-dept-summary-title {
  font-size: 13px;
  font-weight: 600;
  color: #1e293b;
}

.load-rate-dept-note {
  margin: 0;
  font-size: 12px;
  line-height: 1.6;
  color: #94a3b8;
}

.load-rate-loading {
  padding: 8px 0;
  font-size: 13px;
  color: #94a3b8;
}

.load-rate-alert {
  margin: 0;
}

/* 计划版本可见性门提示（2026-12-03）：贴在视图区上方一行，不挤压甘特图高度 */
.version-blocked-alert {
  margin: 0;
}

.load-rate-hint {
  margin-left: 4px;
  font-size: 12px;
  color: #94a3b8;
}

.load-rate-pager {
  display: flex;
  align-items: center;
  gap: 8px;
  padding-top: 4px;
}

.load-grid {
  display: grid;
  gap: 1px;
  align-content: start;
}

.load-cell {
  display: flex;
  align-items: center;
  justify-content: center;
  min-height: 26px;
  padding: 2px 4px;
  font-size: 12px;
  background: #f8fafc;
  border: 1px solid #eef2f7;
}

.load-head {
  position: sticky;
  top: 0;
  z-index: 2;
  font-weight: 600;
  color: #475569;
  background: #eef4ff;
}

.load-row-label {
  justify-content: flex-start;
  gap: 6px;
  overflow: hidden;
  text-align: left;
  background: #fff;
}

.load-row-name {
  overflow: hidden;
  color: #1e293b;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.load-row-sub {
  flex-shrink: 0;
  font-size: 11px;
  color: #94a3b8;
}

.load-value {
  font-weight: 600;
  color: #1e293b;
  cursor: default;
}

.task-list-pane {
  min-height: 0;
  padding: 12px 16px;
  overflow: auto;
  background: #fff;
  border-radius: 8px;
  box-shadow: 0 1px 4px rgb(0 0 0 / 6%);
  flex: 1;

  .task-list-filters {
    display: flex;
    flex-wrap: wrap;
    gap: 8px;
    align-items: center;
    margin-bottom: 8px;
  }

  .task-pane-keyword {
    width: 240px;
  }

  .task-list-head {
    display: flex;
    margin-bottom: 8px;
    font-size: 14px;
    font-weight: 600;
    color: #1e293b;
    justify-content: space-between;
    align-items: center;
  }

  /* 面板头右侧的按钮组（列开关 + 导出本页） */
  .task-list-head-actions {
    display: flex;
    align-items: center;
    gap: 8px;
  }

  /* 列开关浮层里的复选框列表：竖排一行一个 */
  .task-list-col-switch {
    display: flex;
    flex-direction: column;
    gap: 6px;
  }

  /* 第一屏身份：排程域 / 计划版本 / 数据截至（v0.2 P05「真实Domain/PV/Cutoff」） */
  .task-list-identity {
    display: flex;
    margin-bottom: 8px;
    font-size: 12px;
    color: #64748b;
    flex-wrap: wrap;
    gap: 16px;
  }

  /* 三个数分列：服务端全量命中 / 本页已加载 / 当前局部已筛（§0.2 ③ + v0.2 P05） */
  .task-list-counts {
    flex: 1;
    margin-left: 16px;
    font-size: 12px;
    font-weight: 400;
    color: #64748b;
  }

  /* 「为什么看着重复？」提示入口（2026-12-02） */
  .task-list-why {
    display: inline-flex;
    align-items: center;
    gap: 3px;
    font-size: 12px;
    color: #2563eb;
    cursor: help;
  }

  .task-list-error {
    margin-bottom: 8px;
  }

  .task-list-pager {
    display: flex;
    justify-content: flex-end;
    margin-top: 10px;
  }

  .task-list-muted {
    color: #cbd5e1;
  }
}

/* ===== P11 MES 衔接清单 ===== */
.mes-pane {
  min-height: 0;
  padding: 12px 16px;
  overflow: auto;
  background: #fff;
  border-radius: 8px;
  box-shadow: 0 1px 4px rgb(0 0 0 / 6%);
  flex: 1;
}

.mes-head {
  display: flex;
  margin-bottom: 6px;
  font-size: 14px;
  font-weight: 600;
  color: #1e293b;
  align-items: center;
}

/* 两个数分列：服务端全量命中 / 本页已加载（§0.2 ③） */
.mes-counts {
  flex: 1;
  margin-left: 16px;
  font-size: 12px;
  font-weight: 400;
  color: #64748b;
}

/* 快照同步面：四个源更新时间（后端原值直显） */
.mes-sync {
  display: flex;
  padding: 6px 0 8px;
  margin-bottom: 8px;
  font-size: 12px;
  color: #64748b;
  border-bottom: 1px solid #f1f5f9;
  flex-wrap: wrap;
  gap: 4px 20px;
}

/* P11 顶部四项（v0.2 §4.11.3）：授权范围 / 当前正式生效版本 / 页面刷新时间 */
.mes-top {
  display: flex;
  flex-wrap: wrap;
  gap: 4px 20px;
  padding: 6px 0;
  font-size: 12px;
  color: #475569;
}

.mes-filters {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  align-items: center;
  margin-bottom: 8px;
}

.mes-alert {
  margin: 0 0 8px;
}

.mes-muted {
  font-size: 12px;
  color: #94a3b8;
}

/* 三层状态：每层一格多行 */
.mes-layer {
  display: flex;
  font-size: 12px;
  line-height: 1.7;
  color: #334155;
  flex-direction: column;
}

/* 多工单/状态不一致：提示但不合并 */
.mes-warn {
  font-size: 12px;
  color: #d97706;
}

.mes-expand {
  padding: 8px 12px;
  background: #f8fafc;
}

.mes-expand-loading {
  padding: 6px 0;
  font-size: 13px;
  color: #94a3b8;
}

.mes-expand-alert {
  margin: 0;
}

.mes-pager {
  display: flex;
  justify-content: flex-end;
  margin-top: 10px;
}

/* ===== §10A 入口 Dialog 已抽为独立组件（GanttAdjustDialog / ResourceRescheduleDialog /
   DomainRescheduleDialog），此处不再保留 Drawer 样式 ===== */
</style>
