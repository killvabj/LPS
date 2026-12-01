<script setup lang="ts">
/**
 * APS V1 4号位 — 供需追溯（Supply/Pegging 追溯）
 *
 * 2026-11-30：**收地址栏带参**（P03 → P07 按真实 Supply 身份转过来）
 *   （依据稿 v0.2 §P02 第 162 行第 ⑤ 条「可按真实 Supply/Allocation 转 P07」）：
 *   - 只认后端**已支持**的筛选键：`materialCode` / `supplyDocumentNo` / `supplyFactoryCode` / `orderNo`
 *     ⇒ 不造参数名、不塞占位值（带哪个就落哪个，不带的不动用户自己的筛选）。
 *   - ⚠️ `setPlanVersion` 会**清空筛选** ⇒ 落地址栏筛选必须在切版本**之后**。
 *   - 定位参数缺失时不报错、不改筛选（照常打开本页）。
 *
 * 冻结依据：
 *  - `06 v1.38 §7.2` 5号位向4号位提供「Supply/Pegging追溯」
 *  - `09 v2.0 §六` 用户输出验收「Supply/Pegging追溯」
 *  - `03 v2.0` 用户输出边界「Supply/Pegging追溯」
 *  - `13 v1.8 §七` 页面展示「Supply/Pegging追溯」
 *  - `01 v1.13:1913` 历史 PlanVersion 下对应 Pegging 关系
 *
 * 数据面（全部真实端点，本页**零写调用、零前端重算**）：
 *  - 版本下拉  GET /api/schedule/versions
 *  - 汇总      GET /api/pegging-trace/summary      （总分配数 + 供给类型/承诺状态分布）
 *  - 列表      GET /api/pegging-trace               （服务端分页，ORDER BY AllocationSequence）
 *
 * ---- 2026-11-13 工厂视角改版（这一版是给「计划员/物料员」用的）----
 *
 * 工厂用户在这一页只问两个问题：
 *  ① 「我这张订单的料，是从哪来的？齐了吗？还差多少？」
 *  ② 「这个物料 / 这张在制单，给了谁？」
 *  ⇒ 页面按这两个问题重排：
 *  - **来源指标条**：库存 / 在制 / 在途 / 跨厂订单四个可点卡片（条数取后端真分布），
 *    点一下就按来源筛；工厂用户第一眼要知道「我的料从哪来」。
 *  - **搜索条一行**：订单号、订单 ID、物料编码、来源单据号、承诺状态；**改了就生效**
 *    （文字去抖 400ms，下拉即时），不再让人记得点「筛选」。
 *  - **两种读法自动切换**：
 *      · 没指定订单 ⇒ 「分配明细」表，一行一笔分配（原始事实），分页浏览；
 *      · 指定了订单 ⇒ 「订单齐套」表，一行一种物料：需求 / 已分配 / **缺口** / 来源。
 *    缺口只在订单口径下给：那时取数是完整的（一次 take=500，不分页），缺口才算得对；
 *    分页浏览时跨页的订单会被切碎，缺口会算错 ⇒ 不给。
 *    ⚠️ **2026-11-26 更正**：上面这句「订单口径取数完整」**只对「按根订单号查」成立**。
 *      按**当前订单号**查（后端 LIKE 命中 CurrentOrderNo）取到的是根订单分配的**一部分**，
 *      而需求量是根订单全量 ⇒ 相减出**假缺口**（实测 42/6/36，真缺口 0）⇒ 详见文件头 2026-11-26 段。
 *
 * 几条刻意的口径：
 *  - 列表端点**不返 total** ⇒ **无筛选时**总页数用 summary 的全版本条数换算；
 *    **有筛选时算不出来就不显示**（编总数＝说谎）
 *  - summary 的 COUNT **不过用户数据范围**（列表 SQL 带 `DemandFactoryCode IN @AllowedFactories`，
 *    summary 不带）⇒ 受限账号看到的总页数是**全版本页数**；翻到末页后前端改用
 *    **账号实际可见**的条数（那时才确知）
 *  - 「总分配数」是**当前选中的这个计划版本**的全部分配笔数（summary 只按 PlanVersionId 计数，
 *    不是所有版本相加），筛选后不再代表当前结果条数 —— 页面明确标注
 *  - `supplyType` / `commitmentStatus` 的筛选项**从 summary 的分布里取**，不套用别处的枚举：
 *    实测值域（INVENTORY / PIPELINE / WIP / INTER_FACTORY_ORDER）与文档第 13 节那套
 *    「供给来源分类」不是同一集合，硬套会筛出空结果
 *  - 未知值一律原样显示（中文标签查不到就展示原始码），不隐藏、不猜
 *  - **订单号**：后端 `orderNo` LIKE 命中 `RootOrderNo`/`CurrentOrderNo`。dev 2026-11-13 实测
 *    当前已生效版本的 `RootOrderNo` **已回填**（如 O20714667）⇒ 可按订单号直接查；
 *    较早版本仍全为空（写入侧历史遗留），那种版本下订单号查不到，属实情不是故障。
 *  - **订单 ID**：根订单 Id 精确匹配（后端 `RootOrderId = @RootOrderId`），老版本也能查。
 *  - 承诺状态的 `UNKNOWN` 是后端把 NULL 归并出来的名字；5号位 2026-10-19 已把汇总与列表
 *    统一到同一条口径（`@CommitmentStatus='UNKNOWN'` 特判命中 `CommitmentStatus IS NULL`），
 *    实测 `commitmentStatus=UNKNOWN` 能筛出数据 ⇒ 保留为筛选项（探针 PT03b 锁这一点）。
 *
 * 权限：`aps.plan.view`（后端 `PeggingTraceController` 同名 Policy），页面只读。
 *
 * ---- 2026-11-16 跨厂「供给工厂码」口径裁定后（3号位 回执 v1.0）----
 *
 * 3号位 裁定：`SupplyFactoryCode` ＝**供给方（发货厂）**；源厂未得时落 NULL，**不用目标厂顶替**；
 * 落码在 **2号位**（数量关系唯一修改者），查询侧在 5号位 ⇒ 本页改的是**展示**：
 *  - 对方厂码取到（`supplyFactoryCode ≠ demandFactoryCode`）⇒ 显示「需求厂 → 对方厂码」+「跨厂」标
 *  - 取不到（源厂未得 / 后端未落码）⇒ 如实写「跨厂（对方工厂未提供）」，不拿目标厂冒充
 *  - **跨厂判定仍只看供给类型**（INTER_FACTORY_ORDER），不改成比两个厂码
 *
 * ---- 2026-11-16 5号位《P01～P13＋采购协同 页面—接口实施矩阵 v0.1》A8 行 ----
 *
 * 直连端点不变（`/api/pegging-trace` + `/count` + `/summary`），把**空态**拆成矩阵要的三态：
 *  - total>0 但筛后空 → 「没有符合当前筛选条件的分配记录」
 *  - total=0 → 「这一版没有可见的分配记录」（还没发令 / 排产失败 / 不在数据范围）
 *  - **源批缺** → 这个版本没记录到来源排程批次（`sourceScheduleRunId` 为空）⇒
 *    分配按「当前批次」代理归集，源批没了就归集不到 ⇒ 空态单独说清，不混进「没数据」
 *
 * ---- 2026-11-17 5号位 r14240/r14241：供给批次**显式位**已落码（A8 换判据）----
 *
 * 后端在 `/api/pegging-trace/summary` 给了 `supplyBatchPresent` / `supplyBatchNo`：
 *  - `supplyBatchPresent=true` ⇒ 供给批次在 ⇒ 这一版 0 笔是**明确零**（供给在、只是还没归集到分配）
 *  - `supplyBatchPresent=false` ⇒ **源批缺**（供给侧缺源）⇒ 空态说清「没有可用的供给事实批次」
 *  - `supplyBatchPresent` 缺/null ⇒ **未判定** ⇒ 页面不替它下结论，**不落「源批缺」**
 *
 * 这层与「版本级 `sourceScheduleRunId` 为空」**并存、不合并**（两层说的不是一回事）：
 * 前者＝供给事实批次在不在；后者＝这个版本有没有记到来源排程批次。
 *
 * ---- 2026-11-20 5号位 复函 D1：仓库改走**供给事实行**（不再用 PSA 的 supplyWarehouseCode）----
 *
 * 依据 5号位-2026-11-20-复函-P01-P13收口v0.2清单十七项逐条裁决_三条可投影已落码B1F1J1_其余不可原因与后移给足-给4号位抄3号位.md §一 D1：
 *  - PSA 的 `supplyWarehouseCode` 实测 **99,564/99,564 为空（全 0 填充）** ⇒ **不得**当仓库显示
 *    （显示它等于凭空断言「这批货在 X 仓」）⇒ 抽屉里的「供给工厂 / 仓库」改走
 *    `composables/useSupplyWarehouse.ts`（按 PO × 物料到供给事实行查仓码/仓名）。
 *  - 查不到 / 同一 PO+物料命中**多个不同仓库** ⇒ 显「未提供」+ 说明，**不猜**。
 *
 * ---- 2026-11-21：按《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4 **P03** 补「跳订单独立详情」----
 *
 * 稿 §4 P03 原文：「来自采购协同或P07时可携带**具体 Demand 节点定位**，
 *   **找不到标明原因，不静默跳到另一个订单**」⇒ 本页两张表各加一个「订单结构」列：
 *   · 订单齐套（订单 × 物料）⇒ 定位键 = 根订单 Id ＋ 物料编码 ＋ 组内首笔分配序号
 *   · 分配明细（一行一笔分配）⇒ 定位键 = 根订单 Id ＋ 物料编码 ＋ 该笔分配序号
 *
 * ⚠️ 定位键与订单树 `demands` **同源同列**：两边都读 `PeggingSupplyAllocation.AllocationSequence`
 *   （订单树 SQL：`FROM PeggingSupplyAllocation WHERE RootOrderId = @Or`；
 *     本页列表 SQL：`FROM PeggingSupplyAllocation`）⇒ 能落到 P03 里的同一条需求行。
 * ⚠️ 根订单 Id 缺失（老版本没回填 `RootOrderId`）⇒ 显「定位不到」并说明原因，**不跳**。
 *
 * ---- 2026-11-23：按《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4 **P07** 收口（读面补显示）----
 *
 * 稿 §4 P07：「保留真实供给时间和**承诺性**」「来源单据**类型** 与号码」⇒ 分配明细表补两项：
 *  · **承诺状态列**：逐笔显示 `commitmentStatus`（真实承诺性；缺键 = UNKNOWN，不判「已承诺」）。
 *    （此前只在筛选条与汇总标签里出现，明细行本身看不见每笔的承诺性。）
 *  · **来源单据类型**：在「来源单据」列附带单据类型中文（`supplyDocumentTypeLabel`，有类型才显示、不猜）。
 * ⚠️ **筛选维度缺口**（稿 P07「按物料、工厂、仓库代码/名称、来源单据类型/号码、PV 查」）：
 *   `/api/pegging-trace` 现有参数只有 materialCode / supplyType / commitmentStatus / orderNo /
 *   rootOrderId / supplyDocumentNo ⇒ **工厂 / 仓库（代码·名称）/ 来源单据类型 三个筛选维度缺失**，
 *   服务端分页下前端不能本地假筛（计数与 total 会撒谎）⇒ 已出函 5号位；未落地前页面不摆这三个假筛。
 * ⚠️ **非承诺/未闭合结果**（规划占位、无PI新增生产规划、跨域SH/PI未闭合净量，稿 UI-11/UI-14）：
 *   读面无可查询分类 ⇒ 已出函 5号位，前端不伪造成正式 Supply。
 *
 * ---- 2026-11-26 缺口「跨口径假缺口」止血（前端零后端依赖）----
 *
 * 现象（dev 实看，pmc，计划版本 #999473）：
 *   · 订单号筛 **P17245210**（当前订单）⇒ 物料 ASSY-25A-P36202031A 那组显示
 *     「需求量 42 / 已分配 6 / **缺口 36**」；
 *   · 订单号筛 **O20673069**（根订单）⇒ 同一物料显示「需求量 42 / 已分配 42 / **缺口 —**」
 *     ⇒ **真缺口 = 0**，36 是假数。
 * 根因：`demandQty`＝根订单整条线需求（组内 max），`allocatedQty`＝筛选命中子集之和，
 *   两个范围不同 ⇒ 相减必多算（后端 `orderNo` LIKE 命中 RootOrderNo **或** CurrentOrderNo）。
 * 本次改动：
 *   · 口径不完整的组（命中当前订单 / 叠加来源·承诺状态·来源单据号筛选 / 取数被 500 截断）
 *     ⇒ **缺口列不落数字**（显示「—」+ 悬停说明），「已分配」列注明是筛选范围内合计，
 *     表格上方出一条黄条提示「真实缺口请按根订单号单独查询」。
 *   · 根治在 5号位：`orderNo` 命中 CurrentOrderNo 时应返回该根订单**全部分配**，
 *     或 DTO 增「全量已分配」列（**拟出函 5号位，尚未发**）。
 *
 * ---- 2026-11-29：P07 筛选补齐（5号位 11-23 复函 §一.9/§一.10）+ supplyType 第五值中文 ----
 *
 * 依据 5号位-2026-11-23-复函4号位-九函逐项裁决_下批可落十件.md：
 *  - §一.9 **P07 H1 工厂筛选**：后端补 `demandFactoryCode` / `supplyFactoryCode`
 *    （**两参独立**，各自一个谓词 ⇒ 同时给时取**交集**；回执明令**不合成「任一命中」**）。
 *    dev 实测（admin，计划版本 999473）：单给 `demandFactoryCode=BJ` ⇒ 99,564 行；
 *    给 `demandFactoryCode=BJ` + `supplyFactoryCode=ZZZ` ⇒ 0 行 ⇒ 交集成立。
 *  - §一.10 **P07 H3 来源单据类型**：后端补 `supplyDocumentType`（**逗号串**），
 *    但该列实库存 **6,067,270/6,067,270 全 NULL** ⇒ 现值域下**任何取值都返回空**
 *    ⇒ 筛选条旁常驻说明「选了会没有结果」（数据缺口已由 5号位 登记、请 0 分派补数）。
 *  - §一.5 **P07 H4-② supplyType 值域**：实存 5 值，本页与全站词典补
 *    `UPSTREAM_DOMAIN_PRODUCTION` → 「跨域上游生产」（此前原样透出后端码）。
 * ⚠️ 三个新筛选同时进**列表与 count**（store 的 `currentFilterParams` 是两者唯一来源）。
 *
 * ---- 2026-11-30：按稿 v0.2 §4 **P07**（第 230 行）补「顶层 SO/PI」与「来源（Supply）承接」读面 ----
 *
 * 稿 §4 P07 原文：「从**真实 Supply 出发**，支持按物料、工厂、**仓库代码/名称**、
 *   来源单据类型/号码、PV 查 **Supply→Allocation→Demand→受影响顶层 SO/PI**；亦可自 P02 节点反向进入，
 *   **支持共享 Supply 的多 Demand 承接核账**。」
 *
 * 本次落地（**零后端依赖**的部分）：
 *  ① **订单类型（SO/PI）列**：两张表各补一列，取 `orderType`
 *     （dev 实测 500/500 有值：生产指示 453 / 客户订单 47 ⇒ 不是恒空列；
 *       中文名取全站词典 `codeLabels.ts` 的 `orderTypeLabel`，不各造一份）。
 *     ⇒ 稿要求的「受影响顶层 **SO/PI**」在列表上直接看得见，不再只能从订单号前缀猜。
 *  ② **来源（Supply）承接小结**（新增一张小表）：按**来源单据号**把分配行归组，
 *     给出「这一来源被几笔分配承接 / 覆盖几种物料 / 影响几张顶层订单（客户订单·生产指示各几张）
 *     / 承接掉多少量 / 承诺性 / 最早可用时间」
 *     ⇒ 稿的「共享 Supply 的多 Demand 承接核账」有了读面
 *     （dev 实测真实存在共享：采购在途单 `POT-26110718` 被 88 笔分配、88 张生产指示承接）。
 *     ⚠️ 这张小表用**独立类名** `.pt-supply-table`（不叫 `.pt-table`）
 *     ⇒ 探针按 `.pt-table` 取「结果表」的行/列时不会被这张小表串味。
 *
 * ⚠️ 本页**仍然不做**的（后端读面缺 ⇒ 不编，已去函 5号位）：
 *  - **仓库代码/名称筛选**：后端查询参数里没有仓码/仓名这一项（传了也不生效，
 *    dev 实测传 `supplyWarehouseCode=ZZZ-NOT-EXIST` 行数与计数都不变）⇒ 页面不摆这个假筛选。
 *  - **来源单据类型筛选**：谓词已上线，但该列实测 500/500 缺键 ⇒ 现值域下必然筛出 0 行
 *    （筛选条旁已常驻说明）。
 *  - **非正式/未闭合结果**（规划采购占位、无 PI 新生产规划、跨域 SH/PI 未闭合净量）：
 *    承诺性实测 500/500 全「已承诺」⇒ 读面里根本没有未承诺结果可显示 ⇒ 不伪造。
 *  - **PI Position 跳转**：本页 PI 侧订单号是 ERP 单号（如 `P16397033`），
 *    而 `/api/pi-position` 的 `productionInstructionNo` 是纯数字（如 `15826083`）
 *    ⇒ 两边对不上，本页无法定位到 PI 的内部位置 ⇒ 需后端给定位键。
 *
 * ---- 2026-12-01：按稿 v0.2 §4 **P07** 改成 **Supply-first** 读面（用户 2026-12-01 拍板 5 条）----
 *
 * 依据《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4 P07 第 228–239 行
 *   + 5号位 2026-11-30 4号位件 P07-R4 / P07-R6 / P07-R8 的落码。
 *
 * 用户拍板（本轮 5 条）：
 *  ① **追溯链用展开行**（不另开抽屉）；
 *  ② **承接不用行条**（分配带），直接写**文字数字**（承接 N 笔 · 需求 M 条 · 影响 K 张顶层订单）；
 *  ③ **非承诺区放独立页签**；
 *  ④ **主表只留默认 8 列**；
 *  ⑤ **不要「只看待落实 / 只看待核」快捷筛选**。
 *
 * 页面改法：
 *  - 顶部加**事实口径条**（产品域 / 计划版本 / 数据截至 / 版本状态 / 供给批次 / 分配笔数），
 *    让用户先看清「这一版是什么、截止到什么时候」再谈追溯。
 *  - 主体改成三个**页签**：
 *    ①「供给清单」（默认）＝ **Supply-first 主表**：一行 = 一个来源（Supply），
 *      **展开行**显示逐笔追溯链（供给 → 承接 → 需求 → 顶层订单）；
 *    ②「分配明细」＝ 原有的「订单齐套 / 分配明细」两张表（按订单号自动切换），原样保留；
 *    ③「非承诺结果」＝ **独立页签**：未闭合结果（`/api/pegging-trace/unresolved`）
 *      ＋ 非承诺分配（承诺性为估算 / 未承诺的行）。
 *  - ⚠️ **未闭合结果单列，不与正式 Supply / Allocation / PI / SH 混表**
 *    （稿第 235 行原文：「非正式、非承诺结果作为辅助说明/未闭合结果显示，
 *    不伪装成正式 Supply/Allocation/PI/SH 单据」）。
 *  - ⚠️ 供给清单是**前端按供给来源归组**（后端**没有归组端点**）⇒ 归组口径必须写在页面上：
 *    · **有来源单据号** ⇒ 按「供给类型 + 工厂 + 单据号」归一行
 *      （dev 实测：在途有 PO 号、在制有 PI 号、跨厂有订单号）；
 *    · **没有来源单据号** ⇒ 按「供给类型 + 工厂 + 物料编码」归一行
 *      （dev 实测：库存行 767,999 笔里 706,159 笔**没有单据号** ⇒ 按单据号归会全塌成一桶）。
 *    ⇒ 同一类库存会合并成一行（不是丢了，是合成一行），页面上写明。
 *  - ⚠️ 供给清单取数走**独立窗口**（同一批筛选条件、不分页、取前 200 笔）
 *    ⇒ 分配明细翻页时供给清单**不跟着跳**；取满窗口时页面写明「可能有来源未列全」。
 *  - ⚠️ 三张小表各用**独立类名**（`.pt-supply-table` / `.pt-unresolved-table` /
 *    `.pt-noncommitted-table`）⇒ 探针按 `.pt-table` 取明细表行/列时不会被它们串味。
 *
 * 本轮**仍然不做**的（后端读面缺 ⇒ 不编）：
 *  - 仓库**筛选**（后端查询参数无仓码/仓名这一项）；
 *  - **晚到**判定（逐笔需求时点 `NeedBy` 没有投影到分配行 ⇒ 无从比较；
 *    未闭合结果里有 `needByTime`，但那是另一张表的口径，不混用）；
 *  - 供给侧**可用量**（后端未提供 ⇒ 只给「被承接量」并写明它不是可用量）。
 *
 * ---- 2026-12-01：「来源单据类型」下拉的**值域**改按冻结五值（写侧未落值，仍筛不出行）----
 *
 * 依据 `4号位致5号位_函_P07供需追溯读面五项后端待改_仓库筛选与来源单据类型值域与供给侧可用量与晚到判定与供给清单服务端归组_请回执_v1.1_20261201.md`
 *   §二 **R10**（我方本轮即改下拉，请贵方确认写侧落的就是这五个）。
 *  - 冻结 `07 v5.1.17` §5 PSA 表第 **4221** 行：`SupplyDocumentType` ＝
 *    `STOCK / SHIPPING_INSTRUCTION / PURCHASE_ORDER / PRODUCTION_INSTRUCTION / PIPELINE`。
 *  - ⚠️ 此前下拉借的是**「供给类型」那套七码**（INVENTORY / WIP / … / NEW_REQUIREMENT）
 *    ⇒ 2号位 一旦按冻结五值落列，下拉选任何一项都**静默筛不出行**（值域对不上）。
 *    ⇒ 下拉与行内取词统一改走共享词典 `codeLabels.ts` 的 `SUPPLY_DOCUMENT_TYPE_LABELS`
 *    （本轮已把那份词典换成冻结五值）。
 *  - ⚠️ **写侧未落值**（该列实库全 NULL）⇒ 现在选了仍必然空 ⇒ 筛选条旁常驻说明保留；
 *    已去函请 2号位 落值、5号位 确认写侧码集（若写侧要落别的码，我方同步改一处）。
 */

import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { storeToRefs } from 'pinia'
import { useRoute, useRouter } from 'vue-router'
import {
  usePeggingTraceStore,
  type PeggingGroupRow,
  type PeggingSupplyListRow
} from '@/store/modules/aps/peggingTrace'
import { useDomainStore } from '@/store/modules/aps/domain'
import {
  commitmentStatusLabel,
  orderTypeLabel,
  supplyDocumentTypeLabel,
  SUPPLY_DOCUMENT_TYPE_LABELS
} from '@/api/aps-v1/codeLabels'
import { formatUtcDateTime } from '@/utils/datetime'
import { useSupplyWarehouse } from './composables/useSupplyWarehouse'
import { peggingTraceApi, type PeggingTraceDto, type UnresolvedSupplyResultDto } from '@/api/aps-v1'
import {
  ElAlert,
  ElButton,
  ElCard,
  ElDescriptions,
  ElDescriptionsItem,
  ElDrawer,
  ElEmpty,
  ElInput,
  ElMessage,
  ElOption,
  ElSelect,
  ElTabPane,
  ElTable,
  ElTableColumn,
  ElTabs,
  ElTag,
  ElTooltip
} from 'element-plus'

const store = usePeggingTraceStore()
const domainStore = useDomainStore()
const router = useRouter()
const route = useRoute()
const {
  versions,
  planVersionId,
  versionsLoading,
  summary,
  summaryLoading,
  list,
  loading,
  error,
  filter,
  pageIndex,
  pageSize,
  hasMore,
  orderScopeTruncated,
  currentVersion,
  isOrderScope,
  totalAllocations,
  totalPages,
  filteredTotal,
  supplyTypeOptions,
  commitmentOptions,
  groupRows,
  hasIncompleteGapScope,
  supplyList,
  supplyWindowTruncated,
  supplyWindowTake
} = storeToRefs(store)

/* ===== 三态（矩阵 A8）：total>0 / total=0 / 源批缺 =====
 * 「源批缺」＝ 这个计划版本**没有记录到来源排程批次**（`sourceScheduleRunId` 为空）。
 * 判据取后端给的版本字段，不自算；追调用例里的 `IsActive=现批代理` 正是这个意思：
 * 分配行是按「当前批次」代理归集的，源批都没了 ⇒ 归集不到这一版的分配。
 */
const sourceBatchMissing = computed(() => {
  const v = currentVersion.value
  if (!v) return false
  return v.sourceScheduleRunId == null
})

/* ===== 供给批次三态（2026-11-17 5号位 r14240/r14241 落码，矩阵 A8）=====
 *
 * 供给侧给的是**显式位** `summary.supplyBatchPresent`（三态，不是布尔）：
 *   true ⇒ 供给批次在（有可归集的供给事实来源）；`supplyBatchNo` 给出批次号
 *   false ⇒ **源批缺**：没有可用的供给事实批次 ⇒ 这一版归集不到分配记录
 *   null / 键缺 ⇒ **未判定**：后端没给这一位 ⇒ 页面不得替它下结论（不落「源批缺」）
 *
 * ⚠️ 与上面的版本级 `sourceBatchMissing`（版本有没有记到来源排程批次）是**两层判据**：
 *   一层说「供给事实批次在不在」，一层说「这个版本有没有源 Run」⇒ 两层并存，不合并成一句话。
 */
type SupplyBatchState = 'present' | 'absent' | 'unknown'

const supplyBatchState = computed<SupplyBatchState>(() => {
  const s = summary.value
  if (!s) return 'unknown'
  const p = s.supplyBatchPresent
  if (p === true) return 'present'
  if (p === false) return 'absent'
  return 'unknown'
})

/** 供给批次号（后端给了才显示，不自己编） */
const supplyBatchNo = computed<string | null>(() => summary.value?.supplyBatchNo ?? null)

/** 供给批次这一行怎么说（三态各有各的话，不共用一句） */
const supplyBatchText = computed(() => {
  switch (supplyBatchState.value) {
    case 'present':
      return supplyBatchNo.value ? `供给批次 ${supplyBatchNo.value}` : '供给批次在'
    case 'absent':
      return '供给批次缺失（没有可用的供给事实批次）'
    default:
      return summary.value ? '供给批次未判定（后端未给这一位）' : '供给批次未判定（汇总暂不可用）'
  }
})

/* ===== 字典（未知值原样显示）===== */
const SUPPLY_TYPE_LABELS: Record<string, string> = {
  INVENTORY: '库存',
  PIPELINE: '在途',
  WIP: '在制',
  INTER_FACTORY_ORDER: '跨厂订单',
  PRODUCTION_INSTRUCTION: '生产指示',
  SHIPPING_INSTRUCTION: '发运指示',
  ARRIVED_NOT_RECEIVED: '到厂未收货',
  PURCHASE_IN_TRANSIT: '采购在途',
  OPEN_PO_REMAINING: '未结 PO 余量',
  VMI_ONSITE: '现场 VMI',
  // 5号位 2026-11-23 复函 §一.5：P07 H4-② 实存 5 值之一（349 行），此前无映射
  UPSTREAM_DOMAIN_PRODUCTION: '跨域上游生产'
}
const supplyTypeLabel = (v: string | null | undefined): string =>
  v ? (SUPPLY_TYPE_LABELS[v] ?? v) : '未标注'

/**
 * 跨厂供给判定：**看供给类型**，不看两个厂码是否不同。
 * 后端 pegging 落库时 `DemandFactoryCode` 与 `SupplyFactoryCode` 写的是同一个值
 * （`PeggingOrchestrator` 两处都取 `a.FactoryCode`），跨厂出荷指示入池时取的又是
 * **目标厂**（= 需求厂）⇒ 两码恒等，比不出跨厂（dev 实测 500 行 0 例不同）。
 *
 * 2026-11-16 3号位 裁定（口径已定，落码在 2号位）：
 *  - `SupplyFactoryCode` ＝**供给方（发货厂）**；源厂未得时落 NULL，**不用目标厂顶替**
 *  - ⇒ 落码后跨厂行的供给厂码会变成真值（≠ 需求厂）；落码前仍是老样（两码相等）
 *  - **跨厂判定口径不变**：仍只看供给类型，不改成比两个厂码
 *    （源厂未得时两个码都可能取不到，比不出来）
 */
const isCrossSupply = (row: PeggingTraceDto): boolean => row.supplyType === 'INTER_FACTORY_ORDER'

/**
 * 对方工厂码（跨厂供给的发货厂）：取不到就返回 null
 *  - 行内 `supplyFactoryCode` 与 `demandFactoryCode` 不同 ⇒ 认定是对方厂
 *  - 源厂未得（后端落 NULL）或仍是老样（两码相等）⇒ null ⇒ 页面如实写「对方工厂未提供」
 */
const otherFactoryCode = (row: PeggingTraceDto): string | null => {
  const s = row.supplyFactoryCode
  const d = row.demandFactoryCode
  return s && s !== d ? s : null
}

/** 履约承诺文案走全站共用词典（订单页 / 采购协同页同源，不各造一份） */
const commitmentLabel = (v: string | null | undefined): string => commitmentStatusLabel(v)
const COMMITMENT_TAG_TYPE: Record<string, 'success' | 'warning' | 'danger' | 'info'> = {
  COMMITTED: 'success',
  CONFIRMED: 'success',
  ESTIMATED: 'warning',
  NOT_COMMITTED: 'danger',
  UNKNOWN: 'info'
}
const commitmentTagType = (
  v: string | null | undefined
): 'success' | 'warning' | 'danger' | 'info' => (v ? (COMMITMENT_TAG_TYPE[v] ?? 'info') : 'info')

/** 版本状态的大白话（与订单页同一套说法） */
const VERSION_STATUS_LABELS: Record<string, string> = {
  ACTIVE: '已生效',
  CANDIDATE: '算完待确认',
  BUILDING: '还没发令',
  Computing: '计算中',
  FAILED: '排产失败',
  ARCHIVED: '已被顶替'
}
const versionStatusLabel = (v: string | null | undefined): string =>
  v ? (VERSION_STATUS_LABELS[v] ?? v) : '状态未知'

/**
 * 版本下拉文案：版本号 · 状态 · 域（工厂用户靠域区分不同产品线）
 *
 * 域显示中文名（内部 domainKey 不给用户看）；字典取不到时回退原码，
 * 那是「后端没给中文名」的实情，不猜。
 */
function versionLabel(v: {
  versionCode: string
  status?: string | null
  domainKey?: string | null
}): string {
  const parts = [v.versionCode, versionStatusLabel(v.status)]
  if (v.domainKey) parts.push(domainStore.label(v.domainKey))
  return parts.join(' · ')
}

const num = (v: number | null | undefined): string =>
  v == null ? '-' : Number(v).toLocaleString('zh-CN', { maximumFractionDigits: 3 })

/**
 * 总分配笔数的显示文本
 *
 * ⚠️ null = **汇总取不到**（不是 0）：§0.2 ②「NULL=未知，不得转 0」。
 *   汇总接口失败时写「未提供」，不写 0 笔（那会说成「这一版明确没有分配」）。
 */
const totalAllocationsText = computed(() =>
  totalAllocations.value === null ? '未提供' : num(totalAllocations.value)
)

/** 数量（可能带小数，去掉无意义的尾零） */
const qty = (v: number | null | undefined): string =>
  v == null ? '-' : Number(v).toLocaleString('zh-CN', { maximumFractionDigits: 6 })

/** 分配记录写入时间（同一版本内所有行相同 ⇒ 放版本条里说明，不占表格列） */
const allocWriteTime = computed(() =>
  list.value[0] ? formatUtcDateTime(list.value[0].createdAt) : ''
)

/** 版本状态提示：用户看到空页面时，第一反应是「系统坏了」，其实是这一版没发令/失败 */
const versionNotice = computed<{ type: 'error' | 'warning' | 'info'; text: string } | null>(() => {
  const v = currentVersion.value
  if (!v) return null
  switch (v.status) {
    case 'FAILED':
      return {
        type: 'error',
        text: '这一版排产失败，没有分配结果。订单本身还在，换一版看。'
      }
    case 'Computing':
      return { type: 'warning', text: '这一版还在计算中，分配结果可能不完整，过一会儿再看。' }
    case 'BUILDING':
      return { type: 'warning', text: '这一版还没发令，所以没有供需分配记录。换一版看。' }
    case 'ARCHIVED':
      return { type: 'info', text: '这一版已经被更新的版本顶替，看到的是当时的分配结果。' }
    default:
      return null
  }
})

/* ===== 筛选：改了就生效（文字去抖，下拉即时）===== */
let debounceTimer: number | undefined
function scheduleApply(delay = 400): void {
  if (debounceTimer !== undefined) window.clearTimeout(debounceTimer)
  debounceTimer = window.setTimeout(() => {
    debounceTimer = undefined
    void store.applyFilter()
  }, delay)
}
watch(
  () => [
    filter.value.orderNo,
    filter.value.rootOrderId,
    filter.value.materialCode,
    filter.value.supplyDocumentNo,
    filter.value.demandFactoryCode,
    filter.value.supplyFactoryCode
  ],
  () => scheduleApply()
)
onBeforeUnmount(() => {
  if (debounceTimer !== undefined) window.clearTimeout(debounceTimer)
})

/** 下拉类筛选：立即生效 */
function applyNow(): void {
  if (debounceTimer !== undefined) {
    window.clearTimeout(debounceTimer)
    debounceTimer = undefined
  }
  void store.applyFilter()
}

/* ===== 供应单据类型（逗号串；5号位 2026-11-23 复函 §一.10 键面）=====
 *
 * 后端参数是**逗号串**（`supplyDocumentType=STOCK,PURCHASE_ORDER`）⇒ 多选值在这里拼。
 * ⚠️ **值域＝冻结 07 v5.1.17 §5 PSA 表第 4221 行的五值**（`SUPPLY_DOCUMENT_TYPE_LABELS`）：
 *   2026-12-01 起不再借「供给类型」那套七码（借错域 ⇒ 2号位 落冻结五值后静默筛不出行）；
 *   依据 4号位致5号位 2026-12-01 函 §二 R10。
 * ⚠️ 实库存该列**全 NULL** ⇒ 现在选任何值仍筛不出行；
 *   页面在筛选条旁常驻说明，不让用户以为是自己操作错了（写侧落值进度见该函 R10）。
 */
const supplyDocumentTypeOptions = Object.entries(SUPPLY_DOCUMENT_TYPE_LABELS).map(
  ([value, label]) => ({ value, label })
)
const supplyDocumentTypes = computed<string[]>({
  get: () => (filter.value.supplyDocumentType || '').split(',').filter(Boolean),
  set: (v) => {
    filter.value.supplyDocumentType = v.join(',')
    applyNow()
  }
})

/* ===== 详情 Drawer ===== */
const selected = ref<PeggingTraceDto | null>(null)
const drawerOpen = ref(false)
/**
 * 供给侧仓库解析（2026-11-20；D1）。
 *
 * ⚠️ **PSA 的 `supplyWarehouseCode` 全 0 填充**（5号位 11-20 复函 D1）⇒ 不再拿它当仓库显示；
 *   仓库改由**供给事实行**（采购在途档案的存储地点）解析 ⇒ 查不到显「未提供」。
 */
const {
  resolve: resolveWarehouses,
  warehouseOf,
  warehouseText,
  warehouseHint
} = useSupplyWarehouse()
function openDetail(row: PeggingTraceDto): void {
  selected.value = row
  drawerOpen.value = true
  void resolveWarehouses([
    { poNo: row.supplyDocumentNo, materialCode: row.materialCode, materialId: row.materialId }
  ])
}

/** 齐套视图里点某一种物料 ⇒ 打开该物料第一笔分配的明细 */
function openGroupDetail(row: { allocations: PeggingTraceDto[] }): void {
  if (row.allocations.length) openDetail(row.allocations[0])
}

/**
 * 供给清单里点「只看这个来源」⇒ 按这个来源单据号查明细。
 *
 * 稿 §4 P07 第 230 行「从**真实 Supply 出发**」：清单是「哪个来源承接了什么」的汇总，
 * 点它就是**从这个来源往下走**（落到逐笔分配明细）。
 *
 * ⚠️ 没有来源单据号的组（归到「类型 + 工厂」桶）**没有可查的单据号** ⇒ 不给这个入口。
 */
function focusSupplySource(row: PeggingSupplyListRow): void {
  if (!row.supplyDocumentNo) {
    ElMessage.warning('这一组没有来源单据号（按来源单据号查不到它）')
    return
  }
  filter.value.supplyDocumentNo = row.supplyDocumentNo
  void store.applyFilter()
}

/* ===== 页签（2026-12-01 Supply-first 改版）=====
 *
 * ①「供给清单」：Supply-first 主表（默认），展开行看逐笔追溯链；
 * ②「分配明细」：原有的「订单齐套 / 分配明细」两张表（按订单号自动切换），原样保留；
 * ③「非承诺结果」：独立页签（未闭合结果 + 非承诺分配）。
 *
 * ⚠️ 用户填了订单号 ⇒ 自动切到②（订单口径的读法在那边）。
 */
type PeggingTab = 'supply' | 'detail' | 'uncommitted'
const activeTab = ref<PeggingTab>('supply')
watch(isOrderScope, (v) => {
  if (v) activeTab.value = 'detail'
})

/* ===== 事实口径条（2026-12-01）=====
 *
 * 用户打开这一页先要回答三件事：**这是哪个域的哪一版、数据截止到什么时候、这一版是什么状态**。
 * 后端给了就显示（版本 DTO：`domainKey` / `versionCode` / `dataCutoffTime` / `status`），
 * 没给就写「未提供」，不猜。
 */
const factDomain = computed(() => {
  const v = currentVersion.value
  return v?.domainKey ? domainStore.label(v.domainKey) : '未提供'
})
const factVersion = computed(() => currentVersion.value?.versionCode ?? '未提供')
const factCutoff = computed(() => {
  const t = currentVersion.value?.dataCutoffTime
  return t ? formatUtcDateTime(t) : '未提供'
})
const factStatus = computed(() => versionStatusLabel(currentVersion.value?.status))

/* ===== 供给清单：仓库（按组解析，展开时才查）=====
 *
 * ⚠️ 仓库的权威在**供给事实行**（采购在途档案的存储地点），PSA 的 `supplyWarehouseCode` 全 0 填充
 *   ⇒ 不拿它当仓库显示（5号位 2026-11-20 复函 D1）。
 * ⚠️ 每行都去查会打出几十个并行请求 ⇒ **展开哪一行才查哪一行**，
 *   没展开的组显示「展开后显示」。
 */
const expandedGroupKeys = ref<string[]>([])

function onGroupExpand(row: PeggingSupplyListRow): void {
  if (expandedGroupKeys.value.includes(row.key)) return
  expandedGroupKeys.value = [...expandedGroupKeys.value, row.key]
  void resolveWarehouses(
    row.rows.map((r) => ({
      poNo: r.supplyDocumentNo,
      materialCode: r.materialCode,
      materialId: r.materialId
    }))
  )
}

/**
 * 这一组（一个来源）的仓库文案。
 *
 * 一组里可能横跨多种物料 ⇒ 可能对应多个仓库 ⇒ 命中多个就写「多个仓库」，**不挑一个冒充**。
 */
function groupWarehouseText(row: PeggingSupplyListRow): string {
  if (!expandedGroupKeys.value.includes(row.key)) return '展开后显示'
  const codes = new Map<string, string | undefined>()
  for (const r of row.rows) {
    const w = warehouseOf({
      poNo: r.supplyDocumentNo,
      materialCode: r.materialCode,
      materialId: r.materialId
    })
    if (w.storageCode) codes.set(w.storageCode, w.storageName ?? undefined)
  }
  if (codes.size === 0) return '未提供'
  if (codes.size > 1) return '多个仓库'
  const [code, name] = [...codes.entries()][0]
  return name ? `${name}（${code}）` : code
}

/** 这一组仓库为什么是这么个说法（悬停说明） */
function groupWarehouseHint(row: PeggingSupplyListRow): string {
  if (!expandedGroupKeys.value.includes(row.key)) {
    return '展开这一行时，才会按来源单据号去供给事实行（采购在途档案）查仓库。'
  }
  const codes = new Set<string>()
  for (const r of row.rows) {
    const w = warehouseOf({
      poNo: r.supplyDocumentNo,
      materialCode: r.materialCode,
      materialId: r.materialId
    })
    if (w.storageCode) codes.add(w.storageCode)
  }
  if (codes.size > 1)
    return '这一来源下这个物料对应多个仓库，无法确定是哪一个；请到来源事实行核对。'
  return warehouseHint({
    poNo: row.rows[0]?.supplyDocumentNo,
    materialCode: row.rows[0]?.materialCode,
    materialId: row.rows[0]?.materialId
  })
}

/* ===== 非承诺结果页签（2026-12-01）=====
 *
 * 稿 §4 P07 第 235 行：「非正式、非承诺结果作为辅助说明/未闭合结果**显示**，
 * **不伪装成正式 Supply/Allocation/PI/SH 单据**」⇒ 独立页签呈现。
 *
 * 两块内容：
 *  ① **未闭合结果** ← `GET /api/pegging-trace/unresolved`（源＝`APS_UnresolvedCrossFactorySupplyResult`）
 *  ② **非承诺分配** ← 列表端点按承诺状态取（`ESTIMATED` 估算 / `NOT_COMMITTED` 未承诺）；
 *     ⚠️ 后端 `commitmentStatus` 是**单值等值**谓词（不是逗号串）⇒ 两个状态要分两次取。
 */
const unresolvedRows = ref<UnresolvedSupplyResultDto[]>([])
const unresolvedTotal = ref<number | null>(null)
const unresolvedLoading = ref(false)
const unresolvedError = ref<string | null>(null)
const nonCommittedRows = ref<PeggingTraceDto[]>([])
const nonCommittedLoading = ref(false)
const nonCommittedError = ref<string | null>(null)
const uncommittedLoaded = ref(false)

/**
 * 非承诺状态候选（只取「估算 / 未承诺」两个真非承诺码）。
 *
 * ⚠️ `UNKNOWN` 是后端把 NULL 归并出来的名字（承诺性**未知**，不是"非承诺"）⇒ 不并进来。
 * ⚠️ 候选取自 summary 的**真实分布** ⇒ 这一版没有这类状态时**一次请求都不发**。
 */
const nonCommittedStatuses = computed(() =>
  commitmentOptions.value
    .map((o) => o.commitmentStatus)
    .filter((s) => s === 'ESTIMATED' || s === 'NOT_COMMITTED')
)

async function loadUnresolved(): Promise<void> {
  const pv = planVersionId.value
  if (pv == null) return
  unresolvedLoading.value = true
  unresolvedError.value = null
  try {
    const q = {
      planVersionId: pv,
      materialCode: filter.value.materialCode.trim() || undefined,
      skip: 0,
      take: 100
    }
    const [rows, total] = await Promise.all([
      peggingTraceApi.unresolved(q),
      peggingTraceApi.unresolvedCount(q).catch(() => null)
    ])
    unresolvedRows.value = rows
    unresolvedTotal.value = total
  } catch (err) {
    unresolvedRows.value = []
    unresolvedTotal.value = null
    unresolvedError.value =
      err instanceof Error ? err.message : '未闭合结果取不到（端点不可用或权限不足）'
  } finally {
    unresolvedLoading.value = false
  }
}

async function loadNonCommitted(): Promise<void> {
  const pv = planVersionId.value
  if (pv == null) return
  nonCommittedLoading.value = true
  nonCommittedError.value = null
  try {
    const rows: PeggingTraceDto[] = []
    for (const st of nonCommittedStatuses.value) {
      const part = await peggingTraceApi.list({
        planVersionId: pv,
        commitmentStatus: st,
        skip: 0,
        take: 100
      })
      rows.push(...part)
    }
    nonCommittedRows.value = rows
  } catch (err) {
    nonCommittedRows.value = []
    nonCommittedError.value =
      err instanceof Error ? err.message : '非承诺分配取不到（端点不可用或权限不足）'
  } finally {
    nonCommittedLoading.value = false
  }
}

async function loadUncommitted(): Promise<void> {
  await Promise.all([loadUnresolved(), loadNonCommitted()])
  uncommittedLoaded.value = true
}

/** 切到非承诺页签时才取数（不预先打接口） */
watch(activeTab, (t) => {
  if (t === 'uncommitted' && !uncommittedLoaded.value) void loadUncommitted()
})

/** 物料筛选变了 ⇒ 未闭合结果跟着变（已加载过才重取） */
watch(
  () => filter.value.materialCode,
  () => {
    if (uncommittedLoaded.value) void loadUncommitted()
  }
)

/** 切版本 ⇒ 非承诺页签的数据作废（换版本了） */
function resetUncommitted(): void {
  unresolvedRows.value = []
  unresolvedTotal.value = null
  nonCommittedRows.value = []
  uncommittedLoaded.value = false
}

/** 列表空态文案（三态：筛后空 / 这一版没记录 / 供给批次缺）——供给清单与分配明细共用 */
const listEmptyText = computed(() => {
  if (isOrderScope.value) {
    return '这张订单没有供需分配记录。可换订单号，或改用物料编码 / 来源单据号查。'
  }
  if (totalAllocations.value === null) {
    return '这一版的分配汇总取不到，所以不知道它一共该有多少笔；下面查明细的结果是空的。换一版看看。'
  }
  if (totalAllocations.value) {
    return '没有符合当前筛选条件的分配记录。换个条件或点「重置」。'
  }
  if (supplyBatchState.value === 'absent') {
    return '这一版没有可用的供给事实批次（源批缺失），归集不到分配记录；也可能这些分配不在你的数据范围内。换一版看看。'
  }
  if (supplyBatchState.value === 'unknown') {
    return '这一版的供给批次未判定，无法确定是否有分配记录；也可能这些分配不在你的数据范围内。换一版看看。'
  }
  if (sourceBatchMissing.value) {
    return '这个计划版本没有记录到来源排程批次（版本无源 Run），也就归集不到这一版的分配记录；也可能这些分配不在你的数据范围内。换一版看看。'
  }
  return '当前账号在这一版没有可见的分配记录。可能是这一版还没发令、排产失败，或这些分配不在你的数据范围内，换一版看看。'
})

/** 未闭合结果的空态文案（区分「明确零」与「取不到」） */
const unresolvedEmptyText = computed(() => {
  if (unresolvedError.value) return '未闭合结果取不到（端点不可用或当前账号没有读这一块的权限）。'
  if (unresolvedTotal.value === 0) return '这一版没有未闭合结果（明确零，不是查不到）。'
  return '这一版没有可查询的未闭合结果。'
})

/** 非承诺分配（承诺性＝估算/未承诺）的空态文案 */
const nonCommittedEmptyText = computed(() => {
  if (nonCommittedError.value) return '非承诺分配取不到（端点不可用或当前账号没有读这一块的权限）。'
  if (!nonCommittedStatuses.value.length) {
    return '这一版的分配记录里没有「估算 / 未承诺」这类承诺状态（非承诺结果不在分配表里 ⇒ 看上面的「未闭合结果」）。'
  }
  return '这一版没有非承诺的分配记录。'
})

/* ===== 跳 P03 订单独立详情（稿 §4 P03：来自 P07 时可携带具体 Demand 节点定位）=====
 *
 * 定位键 = **根订单 Id + 物料编码 + 分配序号**（`PeggingSupplyAllocation.AllocationSequence`）：
 *   后端订单树的 `demands` 与本页的分配行**读的是同一张表的同一列**
 *   （`OrderQueryRepository` 的订单树 SQL 与 `PeggingTraceRepository` 的列表 SQL
 *     都 `FROM PeggingSupplyAllocation`，订单树按 `RootOrderId` 过滤）
 *   ⇒ 这三个键在 P03 里能落到**同一条需求行**上。
 *
 * ⚠️ **定位不到就说清楚，不静默跳到另一个订单**（稿 §4 P03 原文）：
 *   根订单 Id 缺失（老版本没回填 `RootOrderId`）⇒ 当场说明，**不跳**。
 */
function openOrderIndependent(row: {
  orderId: number | null
  materialCode: string
  seq?: number | null
}): void {
  const pv = planVersionId.value
  if (!row.orderId) {
    ElMessage.warning('这一行定位不到订单结构：这一版没有回填根订单号')
    return
  }
  if (!pv) {
    ElMessage.warning('先选择计划版本，才能打开订单独立详情')
    return
  }
  void router.push({
    path: '/aps/order-detail',
    query: {
      planVersionId: String(pv),
      orderId: String(row.orderId),
      materialCode: row.materialCode,
      ...(row.seq != null ? { allocSeq: String(row.seq) } : {}),
      from: 'pegging-trace'
    }
  })
}

/* ===== 加载 ===== */
async function onVersionChange(id: number): Promise<void> {
  await store.setPlanVersion(id)
  // 换版本 ⇒ 非承诺页签的数据作废（换版本了）；已展开的供给清单组也作废（仓库是按旧版查的）
  resetUncommitted()
  expandedGroupKeys.value = []
}

async function onPageSizeChange(size: number): Promise<void> {
  await store.setPageSize(size)
}

/* ===== 地址栏带参（P03 → P07 带真实 Supply 身份进来）===== */
function textParam(v: unknown): string {
  const raw = Array.isArray(v) ? v[0] : v
  return typeof raw === 'string' ? raw.trim() : ''
}

function numParam(v: unknown): number | null {
  const raw = Array.isArray(v) ? v[0] : v
  const n = Number(raw)
  return Number.isFinite(n) && n > 0 ? n : null
}

/**
 * 把地址栏里的筛选落进 store（**只落带参的那几项**，不带的不动用户自己筛的）
 *
 * ⚠️ 必须在切版本**之后**调（`setPlanVersion` 会清空筛选）。
 * @returns 是否落了筛选（有筛选要重取列表）
 */
function applyUrlFilter(): boolean {
  const q = route.query
  const materialCode = textParam(q.materialCode)
  const supplyDocumentNo = textParam(q.supplyDocumentNo)
  const supplyFactoryCode = textParam(q.supplyFactoryCode)
  const orderNo = textParam(q.orderNo)
  if (materialCode) filter.value.materialCode = materialCode
  if (supplyDocumentNo) filter.value.supplyDocumentNo = supplyDocumentNo
  if (supplyFactoryCode) filter.value.supplyFactoryCode = supplyFactoryCode
  if (orderNo) filter.value.orderNo = orderNo
  return !!(materialCode || supplyDocumentNo || supplyFactoryCode || orderNo)
}

onMounted(async () => {
  // 域字典：版本下拉里显示中文域名；字典取不到时回退原码（实情，不猜）
  if (!domainStore.loadedAt) void domainStore.load()
  await store.loadVersions()

  // 地址栏带了计划版本 ⇒ 先切到那一版（**切版本会清空筛选**，所以要先切、后落筛选）
  const pvFromUrl = numParam(route.query.planVersionId)
  if (pvFromUrl != null && pvFromUrl !== planVersionId.value) {
    await store.setPlanVersion(pvFromUrl)
  } else {
    await store.loadSummary()
  }

  // URL 带来的筛选落进 filter 后统一重取（分配明细 + 供给清单窗口一起）
  applyUrlFilter()
  await store.applyFilter()
})
onBeforeUnmount(() => store.reset())
</script>

<template>
  <div class="pt-page">
    <ElAlert
      v-if="error"
      type="error"
      :closable="false"
      show-icon
      :title="error"
      class="error-alert"
    />
    <ElAlert
      v-if="versionNotice"
      :type="versionNotice.type"
      :closable="false"
      show-icon
      :title="versionNotice.text"
      class="error-alert"
    />

    <!-- ===== 追溯对象 + 事实口径条（2026-12-01：先看清「哪一版、截止到什么时候」）===== -->
    <ElCard class="panel" shadow="never">
      <div class="target-row">
        <div class="target-item">
          <label>计划版本</label>
          <ElSelect
            :model-value="planVersionId ?? undefined"
            :loading="versionsLoading"
            placeholder="选择计划版本"
            style="width: 420px"
            @change="onVersionChange"
          >
            <ElOption v-for="v in versions" :key="v.id" :label="versionLabel(v)" :value="v.id" />
          </ElSelect>
        </div>
        <div class="target-facts">
          <span class="fact">产品域 {{ factDomain }}</span>
          <span class="fact">版本 {{ factVersion }}</span>
          <span class="fact">数据截至 {{ factCutoff }}</span>
          <span class="fact">状态 {{ factStatus }}</span>
          <span
            class="fact"
            :class="{ muted: supplyBatchState !== 'present', warn: supplyBatchState === 'absent' }"
          >
            {{ supplyBatchText }}
          </span>
          <span class="fact">
            共 <strong>{{ totalAllocationsText }}</strong> 笔分配
          </span>
          <span v-if="allocWriteTime" class="fact">分配记录写入于 {{ allocWriteTime }}</span>
          <span class="fact muted">当前计划版本、当前账号可见的笔数，不随下面筛选变化</span>
        </div>
      </div>
    </ElCard>

    <!-- ===== 供给来源（可点分类）===== -->
    <ElCard class="panel" shadow="never">
      <template #header>
        <div class="panel-header">
          <span>供给来源</span>
          <span class="hint-text">点一个来源即筛选，再点取消</span>
        </div>
      </template>

      <div v-if="summaryLoading" class="muted">加载中…</div>
      <div v-else-if="!summary" class="muted">该版本的分配汇总暂不可用（下面仍可查明细）</div>
      <div v-else>
        <div class="source-cards">
          <button
            v-for="s in supplyTypeOptions"
            :key="s.supplyType"
            type="button"
            class="source-card"
            :class="{ active: filter.supplyType === s.supplyType }"
            @click="store.toggleSupplyType(s.supplyType)"
          >
            <span class="source-name">{{ supplyTypeLabel(s.supplyType) }}</span>
            <span class="source-count">{{ num(s.count) }}</span>
            <span class="source-qty">分配数量 {{ num(s.totalAllocatedQty) }}</span>
          </button>
          <span v-if="!supplyTypeOptions.length" class="muted">这一版没有分配记录</span>
        </div>
        <div class="commitment-line">
          <span class="muted">承诺状态：</span>
          <ElTag
            v-for="s in commitmentOptions"
            :key="s.commitmentStatus"
            size="small"
            :type="commitmentTagType(s.commitmentStatus)"
            effect="plain"
            class="commitment-tag"
          >
            {{ commitmentLabel(s.commitmentStatus) }} {{ num(s.count) }} 笔
          </ElTag>
          <span v-if="!commitmentOptions.length" class="muted">无</span>
        </div>
      </div>
    </ElCard>

    <!-- ===== 搜索条 ===== -->
    <!-- 2026-11-14 用户要求：去掉筛选栏上方那行字段名标签（订单号 / 订单 ID / 物料编码 /
         来源单据号 / 承诺状态），只留输入框 —— 字段名改由各自 placeholder 自带说明
         （同人工到货时间页筛选栏的做法：标签与表格列名重复、把筛选条撑成两行）。 -->
    <ElCard class="panel" shadow="never">
      <div class="filter-row">
        <div class="filter-item">
          <ElInput
            v-model="filter.orderNo"
            placeholder="订单号，如 O20714667"
            clearable
            style="width: 220px"
          />
        </div>
        <div class="filter-item">
          <ElInput
            v-model="filter.materialCode"
            placeholder="物料编码"
            clearable
            style="width: 180px"
          />
        </div>
        <div class="filter-item">
          <ElInput
            v-model="filter.supplyDocumentNo"
            placeholder="来源单据号"
            clearable
            style="width: 180px"
          />
        </div>
        <div class="filter-item">
          <ElSelect
            v-model="filter.commitmentStatus"
            placeholder="全部承诺状态"
            clearable
            style="width: 170px"
            @change="applyNow"
          >
            <ElOption
              v-for="s in commitmentOptions"
              :key="s.commitmentStatus"
              :label="`${commitmentLabel(s.commitmentStatus)}（${num(s.count)}）`"
              :value="s.commitmentStatus"
            />
          </ElSelect>
        </div>
        <!-- 工厂码两参：各自一个谓词，同时给 ⇒ 取交集（回执明令不合成「任一命中」） -->
        <div class="filter-item">
          <ElInput
            v-model="filter.demandFactoryCode"
            placeholder="需求工厂码，如 BJ"
            clearable
            style="width: 160px"
          />
        </div>
        <div class="filter-item">
          <ElInput
            v-model="filter.supplyFactoryCode"
            placeholder="供给工厂码，如 BJ"
            clearable
            style="width: 160px"
          />
        </div>
        <div class="filter-item">
          <ElSelect
            v-model="supplyDocumentTypes"
            multiple
            collapse-tags
            collapse-tags-tooltip
            placeholder="全部来源单据类型"
            style="width: 220px"
          >
            <ElOption
              v-for="o in supplyDocumentTypeOptions"
              :key="o.value"
              :label="o.label"
              :value="o.value"
            />
          </ElSelect>
        </div>
        <div class="filter-actions">
          <ElButton @click="store.resetFilter()">重置</ElButton>
        </div>
      </div>
      <!-- 来源单据类型：谓词已落码，但库里这一列还没写值 ⇒ 选了必然空。如实说明，不让用户以为是自己操作错了 -->
      <div class="filter-note">
        说明：需求工厂码 / 供给工厂码各筛一侧、同时填按两边都满足；
        「来源单据类型」后端谓词已上线，但库里这一列目前是空的，选了会没有结果
        （选项按冻结口径给全：库存 / 采购订单 / 在途 / 出荷指示 / 生产指示）；
        查询条件里没有「仓库代码/名称」这一项（传了也不生效），所以筛选条上不摆它
        ——明细抽屉里的仓库取自采购在途档案。
      </div>
    </ElCard>

    <!-- ===== 三个页签（2026-12-01 Supply-first 改版；用户拍板 5 条）===== -->
    <ElTabs v-model="activeTab" class="pt-tabs">
      <!-- ① 供给清单（Supply-first 主表；一行 = 一个来源，展开行看逐笔追溯链） -->
      <ElTabPane label="供给清单" name="supply">
        <ElCard class="panel" shadow="never">
          <template #header>
            <div class="panel-header">
              <span>供给清单</span>
              <span class="hint-text">
                一行 = 一个来源（Supply）；展开这一行看它被谁承接：供给 → 承接 → 需求 → 顶层订单
              </span>
            </div>
          </template>

          <ElTable
            :data="supplyList"
            :loading="loading"
            border
            stripe
            size="small"
            row-key="key"
            class="pt-supply-table"
            @row-expand="onGroupExpand"
          >
            <!-- 展开行：逐笔追溯链 -->
            <ElTableColumn type="expand">
              <template #default="{ row }: { row: PeggingSupplyListRow }">
                <div class="chain">
                  <div class="chain-title">
                    追溯链：供给 → 承接 → 需求 → 顶层订单（这一来源被
                    {{ num(row.allocationCount) }} 笔分配承接）
                  </div>
                  <ElTable :data="row.rows" size="small" border row-key="id" class="chain-table">
                    <ElTableColumn label="供给" min-width="200">
                      <template #default="{ row: r }: { row: PeggingTraceDto }">
                        <ElTag size="small" effect="plain">{{
                          supplyTypeLabel(r.supplyType)
                        }}</ElTag>
                        <div>{{ r.supplyDocumentNo ?? '无来源单据号' }}</div>
                        <div class="sub">
                          仓库：{{
                            warehouseText({
                              poNo: r.supplyDocumentNo,
                              materialCode: r.materialCode,
                              materialId: r.materialId
                            })
                          }}
                        </div>
                      </template>
                    </ElTableColumn>
                    <ElTableColumn label="承接" min-width="170">
                      <template #default="{ row: r }: { row: PeggingTraceDto }">
                        分配 {{ qty(r.allocatedQty) }}
                        <div class="sub">
                          第 {{ r.allocationSequence }} 笔 · 承接工序
                          {{ r.attachStageCode ?? '未提供' }}
                        </div>
                        <ElTag
                          size="small"
                          effect="plain"
                          :type="commitmentTagType(r.commitmentStatus)"
                        >
                          {{ commitmentLabel(r.commitmentStatus) }}
                        </ElTag>
                      </template>
                    </ElTableColumn>
                    <ElTableColumn label="需求" min-width="180">
                      <template #default="{ row: r }: { row: PeggingTraceDto }">
                        {{ r.materialCode }}
                        <div class="sub">
                          需求 {{ qty(r.demandQty) }} · {{ r.demandFactoryCode ?? '未提供' }} · 工序
                          {{ r.demandStageCode ?? '未提供' }}
                        </div>
                      </template>
                    </ElTableColumn>
                    <ElTableColumn label="顶层订单" min-width="200">
                      <template #default="{ row: r }: { row: PeggingTraceDto }">
                        {{ r.rootOrderNo ?? r.rootOrderId ?? '—' }}
                        <ElTag size="small" effect="plain">{{ orderTypeLabel(r.orderType) }}</ElTag>
                        <div class="sub">承接 {{ r.currentOrderNo ?? '—' }}</div>
                        <div v-if="r.rootInstructionNo" class="sub">
                          MTS 指令号 {{ r.rootInstructionNo }}
                        </div>
                        <a
                          v-if="r.rootOrderId"
                          href="javascript:;"
                          @click.stop="
                            openOrderIndependent({
                              orderId: r.rootOrderId,
                              materialCode: r.materialCode,
                              seq: r.allocationSequence
                            })
                          "
                        >
                          独立详情
                        </a>
                        <ElTooltip
                          v-else
                          content="这一版没有回填根订单号，定位不到订单结构"
                          placement="top"
                        >
                          <span class="muted">定位不到</span>
                        </ElTooltip>
                      </template>
                    </ElTableColumn>
                  </ElTable>
                </div>
              </template>
            </ElTableColumn>

            <!-- ① 供给事实 -->
            <ElTableColumn label="供给事实" min-width="200">
              <template #default="{ row }: { row: PeggingSupplyListRow }">
                <ElTag size="small" effect="plain">{{ supplyTypeLabel(row.supplyType) }}</ElTag>
                <!-- 有来源单据号 ⇒ 身份就是这张单据；没有 ⇒ 身份落到「物料 + 工厂」 -->
                <div v-if="row.supplyDocumentNo">{{ row.supplyDocumentNo }}</div>
                <div v-else> {{ row.materialCodes.join('、') }} @ {{ row.supplyFactoryCode }} </div>
                <div v-if="!row.supplyDocumentNo" class="sub">这一类供给没有单据号</div>
                <a
                  v-if="row.supplyDocumentNo"
                  href="javascript:;"
                  class="sub-link"
                  @click.stop="focusSupplySource(row)"
                >
                  只看这个来源
                </a>
              </template>
            </ElTableColumn>
            <!-- ② 覆盖物料 -->
            <ElTableColumn label="覆盖物料" min-width="170">
              <template #default="{ row }: { row: PeggingSupplyListRow }">
                {{ row.materialCodes.length }} 种
                <div class="sub">
                  {{
                    row.materialCodes.slice(0, 2).join('、') +
                    (row.materialCodes.length > 2 ? ' 等' : '')
                  }}
                </div>
              </template>
            </ElTableColumn>
            <!-- ③ 工厂（需求厂 → 供给厂 + 跨厂标） -->
            <ElTableColumn label="需求厂 → 供给厂" min-width="170">
              <template #default="{ row }: { row: PeggingSupplyListRow }">
                {{ row.demandFactoryCodes.join('、') || '—' }}
                <span class="arrow">→</span>
                {{ row.supplyFactoryCode }}
                <ElTag
                  v-if="row.crossFactory"
                  size="small"
                  type="warning"
                  effect="plain"
                  class="cross-tag"
                  title="供给来自其它工厂的跨厂订单"
                >
                  跨厂
                </ElTag>
                <div v-if="row.crossFactoryFactoryCodes.length" class="sub">
                  跨厂单工厂码：{{ row.crossFactoryFactoryCodes.join('、') }}
                </div>
              </template>
            </ElTableColumn>
            <!-- ④ 仓库（供给事实行；展开时才查） -->
            <ElTableColumn label="仓库" width="140">
              <template #default="{ row }: { row: PeggingSupplyListRow }">
                <ElTooltip :content="groupWarehouseHint(row)" placement="top">
                  <span :class="{ muted: !expandedGroupKeys.includes(row.key) }">{{
                    groupWarehouseText(row)
                  }}</span>
                </ElTooltip>
              </template>
            </ElTableColumn>
            <!-- ⑤ 被承接量 -->
            <ElTableColumn label="被承接量" width="120" align="right">
              <template #default="{ row }: { row: PeggingSupplyListRow }">
                <ElTooltip
                  content="各笔分配量之和＝这一来源被承接掉多少；不是该来源的可用量（后端未提供供给侧可用量）"
                  placement="top"
                >
                  <span>{{ qty(row.allocatedQty) }}</span>
                </ElTooltip>
              </template>
            </ElTableColumn>
            <!-- ⑥ 真实供给时间 -->
            <ElTableColumn label="真实供给时间" width="160">
              <template #default="{ row }: { row: PeggingSupplyListRow }">
                {{
                  (row.earliestAvailableTime && formatUtcDateTime(row.earliestAvailableTime)) ||
                  '未提供'
                }}
              </template>
            </ElTableColumn>
            <!-- ⑦ 承诺性 -->
            <ElTableColumn label="承诺性" width="110">
              <template #default="{ row }: { row: PeggingSupplyListRow }">
                <ElTag
                  v-for="c in row.commitmentStatuses"
                  :key="c"
                  size="small"
                  effect="plain"
                  :type="commitmentTagType(c)"
                >
                  {{ commitmentLabel(c) }}
                </ElTag>
                <span v-if="!row.commitmentStatuses.length" class="muted">未提供</span>
              </template>
            </ElTableColumn>
            <!-- ⑧ 承接概览（文字数字，不用行条） -->
            <ElTableColumn label="承接概览" min-width="250">
              <template #default="{ row }: { row: PeggingSupplyListRow }">
                承接 {{ num(row.allocationCount) }} 笔 · 需求 {{ num(row.demandCount) }} 条 · 影响
                {{ num(row.orderCount) }} 张顶层订单
                <div class="sub">
                  客户订单 {{ num(row.customerOrderCount) }} · 生产指示
                  {{ num(row.productionInstructionCount) }}
                </div>
              </template>
            </ElTableColumn>
          </ElTable>

          <ElEmpty
            v-if="!loading && !supplyList.length"
            :description="listEmptyText"
            class="tab-empty"
          />

          <div class="filter-note">
            说明：一行 = 一个来源（Supply）。归组口径：<strong>有来源单据号的</strong>按 「供给类型
            + 工厂 + 单据号」归一行；<strong>没有来源单据号的</strong>按 「供给类型 + 工厂 +
            物料编码」归一行（同一类库存会合并成一行，不丢弃）。 本表取本次筛选下的前
            {{ num(supplyWindowTake) }} 笔分配归组<template v-if="filteredTotal !== null"
              >（本次筛选命中 {{ num(filteredTotal) }} 笔）</template
            >，<template v-if="supplyWindowTruncated"
              >已取满 {{ num(supplyWindowTake) }} 笔，<strong>可能有来源未列全</strong></template
            >。 「被承接量」＝各笔分配量之和，表示这一来源被承接掉多少，
            <strong>不是该来源的可用量</strong>（同一源数量不能重复作为可承接
            Supply；后端未提供供给侧可用量）。
            仓库取自供给事实行（采购在途档案），<strong>展开哪一行才查哪一行</strong>；查不到或命中多个仓库时显「未提供」。
          </div>
        </ElCard>
      </ElTabPane>

      <!-- ② 分配明细 / 订单齐套（原有两张表，原样保留） -->
      <ElTabPane :label="isOrderScope ? '订单齐套' : '分配明细'" name="detail">
        <!-- ===== 结果：按订单 = 齐套视图；不按订单 = 分配明细 ===== -->
        <ElCard class="panel" shadow="never">
          <template #header>
            <div class="panel-header">
              <span>{{ isOrderScope ? '订单齐套' : '分配明细' }}</span>
              <span class="hint-text">
                <template v-if="isOrderScope">
                  <template v-if="filteredTotal !== null">共 {{ num(filteredTotal) }}</template>
                  <template v-else>{{ list.length }}</template>
                  笔分配 → {{ groupRows.length }} 种物料 · 需求量按同一物料多笔取同一值
                </template>
                <template v-else> 第 {{ pageIndex }} 页 · 本页 {{ list.length }} 笔 </template>
              </span>
            </div>
          </template>

          <ElAlert
            v-if="orderScopeTruncated"
            type="warning"
            :closable="false"
            show-icon
            title="这笔订单的分配记录超过 500 条，只取到了前 500 条，下面的「缺口」不显示（算不准）。"
            class="trunc-alert"
          />

          <ElAlert
            v-if="hasIncompleteGapScope"
            type="warning"
            :closable="false"
            show-icon
            title="本次筛选只命中了部分分配关系：「已分配」是筛选范围内的合计，「缺口」算不准，已显示为 —。要看真实缺口，请用根订单号单独查询。"
            class="trunc-alert"
          />

          <!-- 订单齐套 -->
          <ElTable
            v-if="isOrderScope"
            :data="groupRows"
            :loading="loading"
            border
            stripe
            size="small"
            row-key="key"
            class="pt-table"
            @row-click="openGroupDetail"
          >
            <ElTableColumn label="订单号" min-width="130">
              <template #default="{ row }: { row: PeggingGroupRow }">
                {{ row.orderNo }}
              </template>
            </ElTableColumn>
            <!-- 订单类型（稿 §4 P07 第 230 行「受影响顶层 SO/PI」）：中文名取全站词典 -->
            <ElTableColumn label="订单类型" width="110">
              <template #default="{ row }: { row: PeggingGroupRow }">
                <ElTag size="small" effect="plain">{{ orderTypeLabel(row.orderType) }}</ElTag>
              </template>
            </ElTableColumn>
            <ElTableColumn prop="materialCode" label="物料编码" min-width="190" />
            <ElTableColumn label="需求量" width="110" align="right">
              <template #default="{ row }: { row: PeggingGroupRow }">
                {{ qty(row.demandQty) }}
              </template>
            </ElTableColumn>
            <ElTableColumn label="已分配" width="110" align="right">
              <template #default="{ row }: { row: PeggingGroupRow }">
                <ElTooltip
                  v-if="!row.gapReliable"
                  content="筛选范围内合计（不是该订单该物料的全部分配）"
                  placement="top"
                >
                  <span>{{ qty(row.allocatedQty) }}</span>
                </ElTooltip>
                <span v-else>{{ qty(row.allocatedQty) }}</span>
              </template>
            </ElTableColumn>
            <ElTableColumn label="缺口" width="110" align="right">
              <template #default="{ row }: { row: PeggingGroupRow }">
                <ElTooltip
                  v-if="!row.gapReliable"
                  content="本次筛选只命中了该订单的一部分分配，缺口算不准，不显示；要看真实缺口请按根订单号单独查询"
                  placement="top"
                >
                  <span class="muted">—</span>
                </ElTooltip>
                <span v-else-if="row.shortage > 0" class="shortage">{{ qty(row.shortage) }}</span>
                <span v-else class="muted">—</span>
              </template>
            </ElTableColumn>
            <ElTableColumn label="供给来源" width="170">
              <template #default="{ row }: { row: PeggingGroupRow }">
                <ElTag
                  v-for="s in row.supplyTypes"
                  :key="s.supplyType"
                  size="small"
                  effect="plain"
                  class="type-tag"
                >
                  {{ supplyTypeLabel(s.supplyType) }}
                  <template v-if="s.count > 1">×{{ s.count }}</template>
                </ElTag>
              </template>
            </ElTableColumn>
            <ElTableColumn label="来源单据" min-width="150">
              <template #default="{ row }: { row: PeggingGroupRow }">
                {{ row.documentNos.length ? row.documentNos.join('、') : '—' }}
              </template>
            </ElTableColumn>
            <ElTableColumn label="需求工厂 → 供给工厂" min-width="150">
              <template #default="{ row }: { row: PeggingGroupRow }">
                {{ row.demandFactoryCode }}
                <template v-if="row.crossFactory">
                  <span class="arrow">→</span>
                  <template v-if="row.otherSupplyFactoryCodes.length">
                    {{ row.otherSupplyFactoryCodes.join('、') }}
                  </template>
                  <ElTag
                    size="small"
                    type="warning"
                    effect="plain"
                    class="cross-tag"
                    :title="
                      row.otherSupplyFactoryCodes.length
                        ? '供给来自其它工厂的跨厂订单'
                        : '供给来自其它工厂的跨厂订单；对方工厂代码暂未提供'
                    "
                  >
                    {{ row.otherSupplyFactoryCodes.length ? '跨厂' : '跨厂（对方工厂未提供）' }}
                  </ElTag>
                </template>
              </template>
            </ElTableColumn>
            <ElTableColumn label="可用时间" width="160">
              <template #default="{ row }: { row: PeggingGroupRow }">
                {{ (row.knownAvailableTime && formatUtcDateTime(row.knownAvailableTime)) || '—' }}
              </template>
            </ElTableColumn>
            <!-- 跳 P03 订单独立详情（稿 §4 P03：来自 P07 时携带具体 Demand 节点定位） -->
            <ElTableColumn label="订单结构" width="120" align="center" fixed="right">
              <template #default="{ row }: { row: PeggingGroupRow }">
                <a
                  v-if="row.orderId"
                  href="javascript:;"
                  @click.stop="
                    openOrderIndependent({
                      orderId: row.orderId,
                      materialCode: row.materialCode,
                      seq: row.allocations[0]?.allocationSequence
                    })
                  "
                >
                  独立详情
                </a>
                <ElTooltip
                  v-else
                  content="这一版没有回填根订单号，定位不到订单结构"
                  placement="top"
                >
                  <span class="muted">定位不到</span>
                </ElTooltip>
              </template>
            </ElTableColumn>
          </ElTable>

          <!-- 分配明细 -->
          <ElTable
            v-else
            :data="list"
            :loading="loading"
            border
            stripe
            size="small"
            row-key="id"
            show-overflow-tooltip
            class="pt-table"
            @row-click="openDetail"
          >
            <ElTableColumn label="订单号" min-width="140">
              <template #default="{ row }: { row: PeggingTraceDto }">
                {{ row.rootOrderNo ?? row.rootOrderId ?? '—' }}
                <div v-if="row.currentOrderNo" class="sub">承接 {{ row.currentOrderNo }}</div>
              </template>
            </ElTableColumn>
            <!-- 订单类型（稿 §4 P07 第 230 行「受影响顶层 SO/PI」）：中文名取全站词典 -->
            <ElTableColumn label="订单类型" width="110">
              <template #default="{ row }: { row: PeggingTraceDto }">
                <ElTag size="small" effect="plain">{{ orderTypeLabel(row.orderType) }}</ElTag>
              </template>
            </ElTableColumn>
            <ElTableColumn
              prop="materialCode"
              label="物料编码"
              min-width="190"
              show-overflow-tooltip
            />
            <ElTableColumn label="分配数量" width="110" align="right">
              <template #default="{ row }: { row: PeggingTraceDto }">{{
                qty(row.allocatedQty)
              }}</template>
            </ElTableColumn>
            <ElTableColumn label="供给来源" width="120">
              <template #default="{ row }: { row: PeggingTraceDto }">
                <ElTag size="small" effect="plain">{{ supplyTypeLabel(row.supplyType) }}</ElTag>
              </template>
            </ElTableColumn>
            <ElTableColumn label="来源单据" min-width="170">
              <template #default="{ row }: { row: PeggingTraceDto }">
                {{ row.supplyDocumentNo ?? '—' }}
                <!-- 来源单据类型（v0.2 §4 P07「来源单据类型/号码」）：有类型才附带显示，不猜 -->
                <span v-if="row.supplyDocumentType" class="sub">{{
                  supplyDocumentTypeLabel(row.supplyDocumentType)
                }}</span>
              </template>
            </ElTableColumn>
            <ElTableColumn label="承诺状态" width="120">
              <template #default="{ row }: { row: PeggingTraceDto }">
                <!-- 真实承诺性（v0.2 §4 P07「保留真实供给时间和承诺性」）：缺键 = UNKNOWN，不判「已承诺」 -->
                <ElTag :type="commitmentTagType(row.commitmentStatus)" size="small" effect="plain">
                  {{ commitmentLabel(row.commitmentStatus) }}
                </ElTag>
              </template>
            </ElTableColumn>
            <ElTableColumn label="需求工厂 → 供给工厂" min-width="150">
              <template #default="{ row }: { row: PeggingTraceDto }">
                {{ row.demandFactoryCode ?? '—' }}
                <template v-if="isCrossSupply(row) || otherFactoryCode(row)">
                  <span class="arrow">→</span>
                  <span v-if="otherFactoryCode(row)" class="other-factory">{{
                    otherFactoryCode(row)
                  }}</span>
                  <ElTag
                    v-if="isCrossSupply(row)"
                    size="small"
                    type="warning"
                    effect="plain"
                    class="cross-tag"
                    :title="
                      otherFactoryCode(row)
                        ? '供给来自其它工厂的跨厂订单'
                        : '供给来自其它工厂的跨厂订单；对方工厂代码暂未提供'
                    "
                  >
                    {{ otherFactoryCode(row) ? '跨厂' : '跨厂（对方工厂未提供）' }}
                  </ElTag>
                </template>
              </template>
            </ElTableColumn>
            <ElTableColumn label="可用时间" width="160">
              <template #default="{ row }: { row: PeggingTraceDto }">
                {{ (row.knownAvailableTime && formatUtcDateTime(row.knownAvailableTime)) || '—' }}
              </template>
            </ElTableColumn>
            <!-- 跳 P03 订单独立详情：这一行就是**一条需求分配** ⇒ 定位键最准（订单＋物料＋分配序号） -->
            <ElTableColumn label="订单结构" width="120" align="center" fixed="right">
              <template #default="{ row }: { row: PeggingTraceDto }">
                <a
                  v-if="row.rootOrderId"
                  href="javascript:;"
                  @click.stop="
                    openOrderIndependent({
                      orderId: row.rootOrderId,
                      materialCode: row.materialCode,
                      seq: row.allocationSequence
                    })
                  "
                >
                  独立详情
                </a>
                <ElTooltip
                  v-else
                  content="这一版没有回填根订单号，定位不到订单结构"
                  placement="top"
                >
                  <span class="muted">定位不到</span>
                </ElTooltip>
              </template>
            </ElTableColumn>
          </ElTable>

          <!-- 空态：说清「为什么空」（矩阵 A8 三态 + 2026-11-17 供给批次显式位层） -->
          <ElEmpty v-if="!loading && !list.length" :description="listEmptyText" />

          <!-- 分页（只有明细视图有；订单口径一次取全量） -->
          <div v-if="!isOrderScope" class="pager">
            <span class="pager-total">
              <template v-if="filteredTotal !== null">
                服务端命中 {{ num(filteredTotal) }} 笔 · 本页已显示 {{ list.length }} 笔
                <template v-if="totalPages !== null"> · 共 {{ totalPages }} 页</template>
              </template>
              <template v-else>
                本页 {{ list.length }} 笔
                <span class="muted">（总条数暂不可用）</span>
              </template>
            </span>
            <div class="pager-nav">
              <ElSelect :model-value="pageSize" style="width: 110px" @change="onPageSizeChange">
                <ElOption :value="50" label="每页 50 条" />
                <ElOption :value="100" label="每页 100 条" />
                <ElOption :value="200" label="每页 200 条" />
              </ElSelect>
              <ElButton :disabled="pageIndex <= 1 || loading" @click="store.prevPage()"
                >上一页</ElButton
              >
              <span class="pager-info">
                第 {{ pageIndex }} 页
                <span v-if="!hasMore" class="muted">（已到末页）</span>
              </span>
              <ElButton :disabled="!hasMore || loading" @click="store.nextPage()">下一页</ElButton>
            </div>
          </div>
        </ElCard>
      </ElTabPane>

      <!-- ③ 非承诺结果（独立页签；稿 §4 P07 第 235 行：非承诺结果单列，不与正式 Supply 混表） -->
      <ElTabPane label="非承诺结果" name="uncommitted">
        <ElCard class="panel" shadow="never">
          <template #header>
            <div class="panel-header">
              <span>未闭合结果</span>
              <span class="hint-text">
                规划占位 / 跨厂 SH 缺 / 未闭合净量等非承诺事实：单列，不与正式 Supply 混表
              </span>
            </div>
          </template>

          <ElAlert
            v-if="unresolvedError"
            type="error"
            :closable="false"
            show-icon
            :title="unresolvedError"
            class="trunc-alert"
          />

          <ElTable
            :data="unresolvedRows"
            :loading="unresolvedLoading"
            border
            stripe
            size="small"
            row-key="id"
            class="pt-unresolved-table"
          >
            <ElTableColumn label="根订单" min-width="140">
              <template #default="{ row }: { row: UnresolvedSupplyResultDto }">
                {{ row.rootOrderNo ?? row.rootOrderId ?? '—' }}
              </template>
            </ElTableColumn>
            <ElTableColumn label="物料" min-width="170">
              <template #default="{ row }: { row: UnresolvedSupplyResultDto }">
                {{ row.materialCode ?? '—' }}
              </template>
            </ElTableColumn>
            <ElTableColumn label="源厂 → 目标厂" min-width="150">
              <template #default="{ row }: { row: UnresolvedSupplyResultDto }">
                {{ row.sourceFactoryCode ?? '未提供' }}
                <span class="arrow">→</span>
                {{ row.targetFactoryCode ?? '未提供' }}
              </template>
            </ElTableColumn>
            <ElTableColumn label="需求量" width="100" align="right">
              <template #default="{ row }: { row: UnresolvedSupplyResultDto }">
                {{ qty(row.requiredQty) }}
              </template>
            </ElTableColumn>
            <ElTableColumn label="已合法承接" width="110" align="right">
              <template #default="{ row }: { row: UnresolvedSupplyResultDto }">
                {{ qty(row.legallyAllocatedQty) }}
              </template>
            </ElTableColumn>
            <ElTableColumn label="未闭合量" width="110" align="right">
              <template #default="{ row }: { row: UnresolvedSupplyResultDto }">
                <span class="shortage">{{ qty(row.unresolvedQty) }}</span>
              </template>
            </ElTableColumn>
            <ElTableColumn label="分类" width="130">
              <template #default="{ row }: { row: UnresolvedSupplyResultDto }">
                {{ row.unresolvedCategory ?? '未提供' }}
              </template>
            </ElTableColumn>
            <ElTableColumn label="承诺性" width="100">
              <template #default="{ row }: { row: UnresolvedSupplyResultDto }">
                <ElTag size="small" effect="plain" :type="commitmentTagType(row.commitmentStatus)">
                  {{ commitmentLabel(row.commitmentStatus) }}
                </ElTag>
              </template>
            </ElTableColumn>
            <ElTableColumn label="需求时点" width="160">
              <template #default="{ row }: { row: UnresolvedSupplyResultDto }">
                {{ (row.needByTime && formatUtcDateTime(row.needByTime)) || '未提供' }}
              </template>
            </ElTableColumn>
            <ElTableColumn label="说明" min-width="180" show-overflow-tooltip>
              <template #default="{ row }: { row: UnresolvedSupplyResultDto }">
                {{ row.issueRemark ?? '—' }}
                <div v-if="row.evidenceBasisCode" class="sub">
                  证据码 {{ row.evidenceBasisCode }}
                </div>
              </template>
            </ElTableColumn>
          </ElTable>

          <ElEmpty
            v-if="uncommittedLoaded && !unresolvedLoading && !unresolvedRows.length"
            class="tab-empty"
            :description="unresolvedEmptyText"
          />

          <div class="filter-note">
            说明：未闭合结果是<strong>非正式、非承诺</strong>结果（后端独立表
            `APS_UnresolvedCrossFactorySupplyResult`），只作辅助说明，
            <strong>不伪装成正式 Supply / Allocation / PI / SH 单据</strong>
            ⇒ 单列在这个页签，不与上面的供给清单混表。 本次共
            <template v-if="unresolvedTotal !== null">{{ num(unresolvedTotal) }}</template>
            <template v-else-if="uncommittedLoaded">若干</template>
            <template v-else>（打开这个页签时取数）</template>
            条（最多取 100 条；物料筛选跟着上面筛选条走）。
          </div>
        </ElCard>

        <ElCard class="panel" shadow="never">
          <template #header>
            <div class="panel-header">
              <span>非承诺分配</span>
              <span class="hint-text">承诺性为「估算 / 未承诺」的分配行（按承诺状态单独查）</span>
            </div>
          </template>

          <ElAlert
            v-if="nonCommittedError"
            type="error"
            :closable="false"
            show-icon
            :title="nonCommittedError"
            class="trunc-alert"
          />

          <ElTable
            :data="nonCommittedRows"
            :loading="nonCommittedLoading"
            border
            stripe
            size="small"
            row-key="id"
            class="pt-noncommitted-table"
          >
            <ElTableColumn label="订单号" min-width="140">
              <template #default="{ row }: { row: PeggingTraceDto }">
                {{ row.rootOrderNo ?? row.rootOrderId ?? '—' }}
                <div v-if="row.currentOrderNo" class="sub">承接 {{ row.currentOrderNo }}</div>
              </template>
            </ElTableColumn>
            <ElTableColumn label="订单类型" width="110">
              <template #default="{ row }: { row: PeggingTraceDto }">
                <ElTag size="small" effect="plain">{{ orderTypeLabel(row.orderType) }}</ElTag>
              </template>
            </ElTableColumn>
            <ElTableColumn prop="materialCode" label="物料编码" min-width="180" />
            <ElTableColumn label="分配数量" width="110" align="right">
              <template #default="{ row }: { row: PeggingTraceDto }">
                {{ qty(row.allocatedQty) }}
              </template>
            </ElTableColumn>
            <ElTableColumn label="供给来源" width="120">
              <template #default="{ row }: { row: PeggingTraceDto }">
                <ElTag size="small" effect="plain">{{ supplyTypeLabel(row.supplyType) }}</ElTag>
              </template>
            </ElTableColumn>
            <ElTableColumn label="来源单据" min-width="160">
              <template #default="{ row }: { row: PeggingTraceDto }">
                {{ row.supplyDocumentNo ?? '—' }}
              </template>
            </ElTableColumn>
            <ElTableColumn label="承诺状态" width="110">
              <template #default="{ row }: { row: PeggingTraceDto }">
                <ElTag size="small" effect="plain" :type="commitmentTagType(row.commitmentStatus)">
                  {{ commitmentLabel(row.commitmentStatus) }}
                </ElTag>
              </template>
            </ElTableColumn>
            <ElTableColumn label="可用时间" width="160">
              <template #default="{ row }: { row: PeggingTraceDto }">
                {{ (row.knownAvailableTime && formatUtcDateTime(row.knownAvailableTime)) || '—' }}
              </template>
            </ElTableColumn>
          </ElTable>

          <ElEmpty
            v-if="uncommittedLoaded && !nonCommittedLoading && !nonCommittedRows.length"
            class="tab-empty"
            :description="nonCommittedEmptyText"
          />

          <div class="filter-note">
            说明：这里只列<strong>承诺性不是「已承诺 / 已确认」</strong
            >的分配行（后端承诺状态是单值等值谓词， 「估算」和「未承诺」分开取，各最多 100
            笔）；<strong>不带上面筛选条的条件</strong>。
            「未知承诺性」不算非承诺（那是后端把空值归并出来的名字）⇒
            仍留在「供给清单」里显示为「未提供」。
          </div>
        </ElCard>
      </ElTabPane>
    </ElTabs>

    <!-- ===== 明细 Drawer ===== -->
    <ElDrawer v-model="drawerOpen" title="分配明细" size="560px">
      <template v-if="selected">
        <div class="drawer-block-title">需求侧</div>
        <ElDescriptions :column="1" size="small" border>
          <ElDescriptionsItem label="根订单">
            {{ selected.rootOrderNo ?? selected.rootOrderId ?? '-' }}
          </ElDescriptionsItem>
          <ElDescriptionsItem label="当前订单">
            {{ selected.currentOrderNo ?? selected.currentOrderId ?? '-' }}
          </ElDescriptionsItem>
          <ElDescriptionsItem label="订单类型">{{
            orderTypeLabel(selected.orderType, '未提供')
          }}</ElDescriptionsItem>
          <ElDescriptionsItem label="物料">
            {{ selected.materialCode }}（ID {{ selected.materialId }}）
          </ElDescriptionsItem>
          <ElDescriptionsItem label="需求工厂 / 阶段">
            {{ selected.demandFactoryCode ?? '-' }} / {{ selected.demandStageCode ?? '-' }}
          </ElDescriptionsItem>
          <ElDescriptionsItem label="需求量">{{ qty(selected.demandQty) }}</ElDescriptionsItem>
          <ElDescriptionsItem label="分配量">{{ qty(selected.allocatedQty) }}</ElDescriptionsItem>
        </ElDescriptions>

        <div class="drawer-block-title">供给侧</div>
        <ElDescriptions :column="1" size="small" border>
          <ElDescriptionsItem label="供给类型">
            {{ supplyTypeLabel(selected.supplyType) }}
          </ElDescriptionsItem>
          <ElDescriptionsItem label="供给工厂 / 仓库">
            <template v-if="otherFactoryCode(selected)">{{ otherFactoryCode(selected) }}</template>
            <template v-else-if="isCrossSupply(selected)">跨厂（对方工厂未提供）</template>
            <template v-else>{{ selected.supplyFactoryCode ?? '-' }}</template>
            /
            <!-- 仓库（2026-11-20；D1）：改走供给事实行，**不再拿 PSA 的 supplyWarehouseCode**（全 0 填充） -->
            <ElTooltip
              :content="
                warehouseHint({
                  poNo: selected.supplyDocumentNo,
                  materialCode: selected.materialCode,
                  materialId: selected.materialId
                })
              "
              placement="top"
            >
              <span>
                {{
                  warehouseText({
                    poNo: selected.supplyDocumentNo,
                    materialCode: selected.materialCode,
                    materialId: selected.materialId
                  })
                }}
              </span>
            </ElTooltip>
          </ElDescriptionsItem>
          <ElDescriptionsItem label="供给方式">
            {{ selected.supplyMode ?? '-' }}
          </ElDescriptionsItem>
          <ElDescriptionsItem label="供给单据">
            {{ selected.supplyDocumentNo ?? '-' }}
            <span class="muted"
              >（{{ supplyDocumentTypeLabel(selected.supplyDocumentType, '无类型') }}）</span
            >
          </ElDescriptionsItem>
          <ElDescriptionsItem label="ERP 属性">{{
            selected.eRPProperty ?? '-'
          }}</ElDescriptionsItem>
          <ElDescriptionsItem label="承诺状态">
            {{ commitmentLabel(selected.commitmentStatus) }}
          </ElDescriptionsItem>
          <ElDescriptionsItem label="已知可用时间">
            {{ formatUtcDateTime(selected.knownAvailableTime) || '-' }}
          </ElDescriptionsItem>
          <ElDescriptionsItem label="运输提前期">
            {{ selected.transportLeadTimeHours ?? '-' }} 小时
          </ElDescriptionsItem>
        </ElDescriptions>

        <div class="drawer-block-title">工序路径</div>
        <ElDescriptions :column="1" size="small" border>
          <ElDescriptionsItem label="承接工序">
            {{ selected.attachStageCode ?? '-' }}
          </ElDescriptionsItem>
          <ElDescriptionsItem label="已完成工序">
            {{ selected.completedStageCode ?? '-' }}
          </ElDescriptionsItem>
          <ElDescriptionsItem label="下一需求工序">
            {{ selected.nextRequiredStageCode ?? '-' }}
          </ElDescriptionsItem>
        </ElDescriptions>

        <div class="drawer-block-title">内部标识（排查用）</div>
        <ElDescriptions :column="1" size="small" border>
          <ElDescriptionsItem label="分配 ID">{{ selected.id }}</ElDescriptionsItem>
          <ElDescriptionsItem label="分配序号">{{
            selected.allocationSequence
          }}</ElDescriptionsItem>
          <ElDescriptionsItem label="计划版本">{{ selected.planVersionId }}</ElDescriptionsItem>
          <ElDescriptionsItem label="排程运行">{{ selected.scheduleRunId }}</ElDescriptionsItem>
          <ElDescriptionsItem label="跨厂边">{{
            selected.crossFactoryEdgeId ?? '-'
          }}</ElDescriptionsItem>
          <ElDescriptionsItem label="分配时间">
            {{ formatUtcDateTime(selected.createdAt) || '-' }}
          </ElDescriptionsItem>
        </ElDescriptions>
      </template>
      <ElEmpty v-else description="请选择一条分配记录" />
    </ElDrawer>
  </div>
</template>

<style lang="less" scoped>
.pt-page {
  display: flex;
  min-height: calc(100vh - 100px);
  padding: 16px;
  background: #f5f7fa;
  flex-direction: column;
  gap: 12px;
}

.error-alert {
  margin-bottom: 0;
}

.trunc-alert {
  margin-bottom: 8px;
}

.panel {
  border-radius: 8px;
}

.panel-header {
  display: flex;
  justify-content: space-between;
  align-items: center;
  font-size: 14px;
  font-weight: 600;
  color: #1e293b;

  .hint-text {
    font-size: 12px;
    font-weight: 400;
    color: #94a3b8;
  }
}

/* ===== 追溯对象条 ===== */
.target-row {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 12px 24px;
}

.target-item {
  display: flex;
  align-items: center;
  gap: 8px;

  label {
    font-size: 12px;
    color: #64748b;
  }
}

.target-facts {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px 20px;
  font-size: 13px;
  color: #475569;

  .fact strong {
    font-size: 16px;
    color: #1e293b;
  }

  /* 源批缺失＝要提醒的异常态；未判定＝中性（不替后端下结论） */
  .fact.warn {
    color: #b45309;
  }
}

/* ===== 来源卡片 ===== */
.source-cards {
  display: flex;
  flex-wrap: wrap;
  gap: 10px;
}

.source-card {
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  gap: 2px;
  min-width: 132px;
  padding: 8px 14px;
  border: 1px solid #e2e8f0;
  border-radius: 6px;
  background: #fff;
  cursor: pointer;
  font: inherit;
  text-align: left;

  &:hover {
    border-color: #94a3b8;
  }

  &.active {
    border-color: #409eff;
    background: #ecf5ff;
  }

  .source-name {
    font-size: 13px;
    color: #475569;
  }

  .source-count {
    font-size: 20px;
    font-weight: 600;
    color: #1e293b;
  }

  .source-qty {
    font-size: 12px;
    color: #94a3b8;
  }
}

.commitment-line {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px;
  margin-top: 10px;
}

.commitment-tag {
  margin: 0;
}

/* ===== 搜索条 ===== */
.filter-row {
  display: flex;
  flex-wrap: wrap;
  gap: 10px 16px;
  align-items: flex-end;
}

.filter-item {
  display: flex;
  flex-direction: column;
  gap: 4px;
}

.filter-actions {
  display: flex;
  gap: 8px;
  margin-left: auto;
}

/* 筛选条下方的口径常驻说明（筛选控件本身没有字段名标签，说明写在这里） */
.filter-note {
  margin-top: 8px;
  font-size: 12px;
  line-height: 1.6;
  color: var(--el-text-color-secondary);
}

.muted {
  color: #94a3b8;
  font-size: 12px;
}

/* ⚠️ 供给清单 / 非承诺结果 / 非承诺分配 三张小表都用**独立**类名
 *   （.pt-supply-table / .pt-unresolved-table / .pt-noncommitted-table）
 *   ⇒ 探针按 .pt-table 取「结果表」的行/列时不会被它们串味
 *   （.pt-table 恒只命中分配明细 / 订单齐套两张表）。 */
.pt-table {
  :deep(.el-table__row) {
    cursor: pointer;
  }
}

/* 供给清单的行不整行可点（只有展开箭头和「只看这个来源」是入口） */
.pt-supply-table {
  :deep(.el-table__row) {
    cursor: default;
  }
}

/* ===== 页签 ===== */
.pt-tabs {
  :deep(.el-tabs__header) {
    margin-bottom: 10px;
  }
}

.tab-empty {
  padding: 16px 0;
}

/* ===== 展开行：追溯链 ===== */
.chain {
  padding: 8px 12px 12px;
  background: #f8fafc;
}

.chain-title {
  margin-bottom: 8px;
  font-size: 12px;
  font-weight: 600;
  color: #475569;
}

.chain-table {
  :deep(.el-table__row) {
    cursor: default;
  }
}

/* 行内的次级入口（「只看这个来源」） */
.sub-link {
  font-size: 12px;
  color: var(--el-color-primary);
  text-decoration: underline;
  cursor: pointer;
}

.sub {
  font-size: 12px;
  color: #94a3b8;
}

.arrow {
  margin: 0 4px;
  color: #f59e0b;
}

.cross-tag {
  margin-left: 4px;
}

/* 对方工厂码（跨厂供给的发货厂） */
.other-factory {
  font-weight: 600;
  color: var(--el-color-warning-dark-2);
}

.type-tag {
  margin: 0 4px 2px 0;
}

.shortage {
  color: #f56c6c;
  font-weight: 600;
}

.pager {
  display: flex;
  justify-content: space-between;
  align-items: center;
  gap: 12px;
  margin-top: 12px;
}

.pager-nav {
  display: flex;
  align-items: center;
  gap: 12px;
}

.pager-total {
  font-size: 12px;
  color: #475569;
}

.pager-info {
  font-size: 12px;
  color: #475569;
}

.drawer-block-title {
  margin: 14px 0 6px;
  font-size: 13px;
  font-weight: 600;
  color: #1e293b;

  &:first-child {
    margin-top: 0;
  }
}
</style>
