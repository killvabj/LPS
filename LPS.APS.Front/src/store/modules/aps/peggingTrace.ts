/**
 * APS V1 4号位 — Supply/Pegging 追溯 Pinia store
 *
 * 2026-12-04：列表端点给的四个计数**归一「没算」**，并按单来源查补真值
 *   - ⚠️ dev 实测（PV 999692）：列表端点给的是 **0** 而不是约定的 null
 *     （全表 `COUNT(DISTINCT)` 太慢 ⇒ 后端退化成 0）；同一来源走 `?supplySourceKey=`
 *     单来源查给的是真值（需求 953 / 客户订单 550 / 生产指示 403 / 物料 1 种）。
 *     ⇒ 列表端的 0 是**「没算」**不是「真是 0」⇒ 新增 `uncomputedCount()`：
 *       **「有分配却算出 0」不可能** ⇒ 归一成 null（未给）⇒ 页面显「点开查看」，
 *       且 `loadSupplySourceCounts` 会据此去补取。
 *   - 新增 `enrichVisibleCounts()`：列表到手后对**本页可见的行**各补取一次单来源真值
 *     （并发 **3**——本仓有过「24 并发打满后端 ⇒ 页面跳 /500」的教训；失败静默）。
 *     ⇒ 「承接去向」列不用等用户逐行展开就能显示真数字。
 *
 * 2026-12-03：供给清单「承接去向」四个计数改为**可空**（依据 5号位 2026-12-03 回执 §八 R5 方案 b）
 *   - 回执 §八 定因：`/supplies` 慢在 4 个 `COUNT(DISTINCT)`；方案 b＝**列表不带这四个计数**
 *     （响应**键位保留、值为 null**），真值在**来源下钻**时按单个来源算。
 *   - 改法：① `PeggingSupplyGroupRow` 的 `materialCount` / `demandCount` /
 *     `salesOrderCount` / `piOrderCount` 改 `number | null`，`toGroupRow` **不回落成 0
 *     / materials.length**（那会把「没给」说成「是 0」、且前端自算口径）；
 *     ② 新增 `loadSupplySourceCounts(key)`：展开一个来源时按 `supplySourceKey` 走
 *     `/supplies` 通道取该来源的真值（**只装后端给了值的键**），取不到就保持 null；
 *     ③ 列表重载时把已取到的计数回挂到行上；换版本/重置时清空。
 *   - ⚠️ **后端未落 b 时全链路惰性**：列表本来就有真值 ⇒ 不发多余请求。
 *
 * 2026-12-02（本轮八）：按 5号位《P07 承接明细表五项回执》改需求级读面的四个字段
 *   （依据 **R26 / R27 / R28 / R29 / R30**）：
 *   - **R26**：`/demands` 需求级行新增 `uom` / `rootInstructionNo` / `demandDueDate` / `promisedDate`
 *     ⇒ `DemandAgg` 补这四键；`loadDemandScopeAgg`（需求级读面，**权威**）与
 *     `aggregateDemands`（trace 行，**回落**）都填；`buildSupplyDetail` 的 `destRows`
 *     改成**需求级优先、trace 行回落**。
 *   - **R27**：`promisedDate` 字段随行下发但 `[Order].PromisedDate` 全 PV 空（0/119,106）
 *     ⇒ 值空 ⇒ **键被省略** ⇒ 这里是 null ⇒ 页面「未提供」**是事实**，
 *     **不拿客户交期顶替**（原注释「接口根本没返回」已按 R27 更正）。
 *   - **R28**：NeedBy 全库无源（0号位 12-01 明令 A34 `RequiredAvailableTime` 不得改名顶替）
 *     ⇒ `needBy` **维持 null**，不拿 `demandDueDate`/ETA 顶替。
 *   - **R29**：单位随行给（`uom`）。
 *   - **R30**：`INVENTORY` 来源天然无单据号/无可用时间 ⇒ 供给清单两格「未提供」是事实（页面文案注明）。
 *
 * 2026-12-02：读筛选位一律走 **`filterText()`**（修「清空物料后供给清单取不到」）
 *   - 现象：清空 F1 物料下拉 ⇒ 报「Cannot read properties of undefined (reading 'trim')」。
 *   - 根因：**Element Plus 单选下拉点「×」清空时发出的值是 `undefined`**
 *     （`useEmptyValues` 里 `DEFAULT_VALUE_ON_CLEAR = void 0`，**不是 `''`**）
 *     ⇒ `filter.materialCode` 变 `undefined` ⇒ 直接 `.trim()` 抛 ⇒ 整张供给清单取不到。
 *   - 改法：① 新增 `filterText(v)` 兜底（undefined/null ⇒ `''`）；
 *     ② `currentFilterParams` / `isOrderScope` / `isGroupScopeComplete` / `loadList` /
 *     `hasFilter` **全部改走它**；③ 页面三个绑筛选的 clearable 下拉补 `:value-on-clear="''"`。
 *   - 探针：PT51（清空值）/ PT52（读筛选位兜底）。
 *
 * 2026-12-01（本轮七）：按 5号位同日两份回执改供给清单读面
 *   （依据《P07 筛选区 v1.3 与供给清单 v1.4 回执》**R15/R21-③/R21-④/R22** 与
 *    《P07 运行侧两问回执》**§三 Q3 / §四 Q6**）：
 *   ① **来源总数改用 `/supplies` 响应自带的 `total`**（R15 / Q3 定稿 `{planVersionId,total,items[]}`）
 *      ⇒ 新构建下**少发一次** `/supplies/count`；旧构建（裸数组、无 total）才回落 count
 *      （两个端点同一 WHERE ⇒ 口径一致）。
 *   ② **跨来源「已承接 / 缺口」改走需求级读面 `/demands`**（R21-③ ＋ Q6 的**批量 `rootOrderIds`**）：
 *      展开一个来源 ⇒ 取该来源涉及的 rootOrderId 集合 ⇒ **一次**批量取需求级真值
 *      （12 单 **181ms**；对照旧的逐单补齐 2.34s × 12 ≈ **28s**）。
 *      `coverageComplete=true` ⇒ 缺口是**真值**（不再写「口径不完整」）。
 *      ⚠️ 端点未部署（dev 旧构建 404）⇒ **回落**旧的「物料批量 → 逐订单兜底」路径（不空表）。
 *   ③ 归组行补 **品名/单位**（R21-④：单物料来源才有值，多物料**不拼假名**）与
 *      **仓码/仓名**（R22）⇒ 页面不再逐行查主数据（治理端点 5.35s/次）。
 *
 * 2026-12-01（本轮六）：供给事实列简化 ⇒ **下钻筛选位 `filter.supplySourceKey` 整块撤除**
 *   依据：用户 2026-12-01 指示「只看这个来源也去掉…这块儿简洁能让用户能看懂即可」
 *   - 撤三处：筛选初值 / `currentFilterParams` 的传参 / `resetFilterState` 的复位。
 *   - ⚠️ **展开行的来源下钻取数仍在**（`loadSupplyDetail` 里 `supplySourceKey: key`
 *     ＋ `count({ planVersionId, supplySourceKey })`）⇒ 承接明细表仍能翻到最后一页。
 *   - `PeggingSupplyGroupRow.supplySourceKey`（行字段）保留：它仍是**行身份键**。
 *
 * 2026-12-01（本轮四）：展开行「逐笔分配」卡片改**表格**（用户拍板：10 列 + 分页）
 *   ⇒ 数据面三处变化：
 *   ① **下钻改服务端分页**：`skip`/`take` 在 `supplySourceKey` 上生效（dev 实测 10 页 × 100
 *      覆盖全部 953 行、无重复、按 AllocationSequence 单调），`count` 端点**认 `supplySourceKey`**
 *      （实测 total=953，与 supplies 的 allocationCount 一致）⇒ 展开行**能翻到最后一页**，
 *      不再是「一次取满 500 行，可能没列全」（`truncated` 口径随之作废）。
 *   ② 新增 `destRows`：**需求级**表格行（一行 = 一个需求被这一来源承接的情况）。
 *      「需要 / 已承接 / 缺口」本来就是需求级的量 ⇒ 同一需求的第二笔起不重复成行。
 *   ③ 跨来源口径加**快路径**：按 `materialCode` 批量取（500 行约 1.3s，精确匹配已实测）
 *      一次拿回该物料在**所有来源**的分配 ⇒ 归并即得跨来源已承接（与逐订单口径**完全一致**）；
 *      取不全（跨来源 > 4 页 = 2000 行）才回落逐订单取（每单 2.3s ⇒ 上限 12 单）。
 *   ④ **`chainRows` 整块撤除**（含 `PeggingChainRow` 接口）：逐笔链被表格取代 ⇒ 这套
 *      「分配#N / 需求① / 同一需求见上」的编号位**没有任何消费方** ⇒ 留着只会让后来人
 *      以为页面还按笔渲染（`demandNodes` / `segments` 仍保留：它们是 `destRows` 的**中间量**）。
 *   ⑤ 本轮后端缺口已去函 5号位（**v1.6 函 R26～R30**，2026-12-01）：
 *      需求时点 `needBy`（PSA 无该列）、承诺交期 `promisedDate`（**dev 实测下钻行 19 字段里
 *      没有它**，只有 `demandDueDate`）、数量单位 `uom`（PSA 无单位列）、
 *      `/demands` 需求级读面部署、来源单据号 `supplyDocumentNo` ＋ 真实供给时间
 *      `earliestAvailableTime`（**dev 实测 `/supplies` 行 13 字段里两者皆无**）。
 *      （**已被 2026-12-02 回执更正**：② `promisedDate` 字段随行、**值全空**（R27）；
 *        ③ `uom` 已随行（R29）；⑤ 两字段在契约里、**库存来源值本来就空**（R30）；
 *        ① `needBy` 仍**全库无源**（R28）。）
 *
 * 2026-12-01：供给清单读面缺口（需求时点/供给侧可用量/需求级读面/物料品名单位）已去函 5号位
 *   （依据本方 2026-12-01 v1.4 函 P07-R21-①～④；仓名 R22、交期 R23、归组分页 R24、徽标值域 R25、Q/S/U R26）。
 *
 * 2026-12-01（本轮二）：展开行改成「来源摘要 + 逐笔分配」⇒ `chainRows` 增加三个编号位：
 *   - `seq`：本来源内第几笔分配（页面写「分配#N」）；
 *   - `demandSeq`：本来源内第几个需求（页面写「需求①」，按**首次出现**排）；
 *   - `demandFirst`：该笔是不是这个需求的第一次出现（不是 ⇒ 页面写「同一需求，见上」）。
 *   ⚠️ `demand` 改为**每笔都挂**同一个需求节点（不再只有首笔挂），
 *     由 `demandFirst` 决定页面是展开明细还是只写「见上」⇒ 页面不必再回查。
 *
 * 2026-12-01（本轮三）：展开行改**两阶段**（口径不变，只改**出数顺序**）。
 *   - 阶段一：源级下钻（`supplySourceKey`）⇒ 逐笔链条先出来（dev 实测约 1.1s）；
 *   - 阶段二：**订单口径**（跨来源）补齐「已承接 / 缺口」⇒ 后台跑，落库后回填。
 *   ⚠️ 为什么不能挡在前面：后端每个根订单一次列表取数 **dev 实测约 2.3s**
 *     （PSA 无 RootOrderId 索引）⇒ 12 个订单约 **27s**；并发也不快（后端串行，实测 27.9s）
 *     ⇒ 挡在链条前面会把「展开一行」拖成半分钟白屏。
 *   ⚠️ 「需」改为**行内取真值**（同一需求在多笔分配上重复、组内恒定 ⇒ 取组内 max），
 *     订单口径没回来时也**不显示 0**（0 是假数）；「已承接 / 缺口」仍只在订单口径完整时落数字。
 *
 * 数据面（全部来自 5号位 `PeggingTraceController`，无 mock、无前端二次聚合）：
 *  - `versions`  ← GET /api/schedule/versions（计划版本下拉）
 *  - `summary`   ← GET /api/pegging-trace/summary（总分配数 + 供给类型/承诺状态分布）
 *  - `list`      ← GET /api/pegging-trace（服务端分页，ORDER BY AllocationSequence）
 *  - `count`     ← GET /api/pegging-trace/count（筛选后总条数，2026-11-14 落码）
 *
 * ⚠️ 列表端点仍**不返回 total**（bare 数组）⇒ 分页底座仍是 hasMore
 *   （`hasMore = 本页返回条数 === pageSize`）；**总条数**另走 count 端点。
 *
 * ---- 2026-11-14 总条数/总页数口径（换源）----
 *
 * 5号位落了 count 端点（形状 B）并把 summary **收进数据范围**（R2.4 裁定）：
 *  - count 与列表**同一条 WHERE 文本单源**（六个筛选谓词 + 数据范围谓词）
 *    ⇒ ① 筛选后也有真值；② 受限账号读到的是**自己可见**的条数。
 *  - dev 2026-11-14 实测（计划版本 999512）：admin count 73,375 ＝ summary 73,375；
 *    pmc count 17,181 ＝ pmc summary 17,181；pmc count + supplyType=WIP = 4,469。
 *  ⇒ 本模块不再有「翻到末页才确知可见条数」那套口径（`reachableTotal` / `reachablePages`
 *    已撤）：count 给的是真值，翻不翻到末页都一样准。
 *  - count 取不到（端点不可用）⇒ `filteredTotal = null` ⇒ 页面只显示「本页 N 笔」，**不编总数**。
 *
 * ---- 2026-11-13 工厂视角改版 ----
 *
 * 页面改成两种「读法」，由「有没有指定订单」自动切换：
 *  ① **分配明细**（没指定订单）：一行 = 一笔分配（原始事实），分页浏览全量分配。
 *  ② **订单齐套**（指定了订单号 / 订单 ID）：一行 = 一种物料，给出「需求 / 已分配 / 缺口」。
 *
 * ② 为什么能算缺口：同一 (订单, 物料) 的多笔分配，`demandQty` 在组内**恒定**（dev 实测
 *    3000 行、64 个多笔组，组内需求量不一致 0 例）⇒ 需求量取组内值、已分配取组内求和，
 *    缺口 = 需求 − 已分配。（dev 实测缺口真实存在：跨厂订单 30.8%、在制 16.0%、在途 10.4%
 *    的物料组有缺口。）
 *
 * ② 为什么取数是完整的：订单口径（订单号模糊 / 根订单 ID 精确）都走列表端点一次 take=500，
 *    与其它筛选项同一条 WHERE ⇒ 一次请求取全该订单的行，且不分页，组不会被页边界切碎
 *    ⇒ 缺口可信。取到 500 行时（后端上限）页面提示「可能未取全」，不假装完整；
 *    **11-14 起由 count 精确判定**：真总数 > 取回行数 ⇒ 确实被截断（照样提示）；
 *    真总数 ≤ 500 ⇒ 已取全，缺口可信、不再提示。
 *
 * ① 为什么不算缺口：分页取的是**部分**分配行，跨页的订单会被切碎，缺口会算错 ⇒ 不给。
 *
 * ---- 2026-11-26 缺口「跨口径假缺口」止血 ----
 *
 * dev 实看（pmc，计划版本 #999473）发现 P07「缺口」列会算出**假缺口**：
 *   · 按**当前订单号** P17245210 查 ⇒ 物料 ASSY-25A-P36202031A 那组显示「需求量 42 / 已分配 6 / 缺口 36」；
 *   · 按**根订单号** O20673069 查同一物料 ⇒ 「需求量 42 / 已分配 42 / 缺口 —」⇒ **真缺口 = 0**。
 *
 * 根因（后端 `orderNo` LIKE 命中 RootOrderNo **或** CurrentOrderNo）：
 *   `demandQty` 取的是**根订单整条线的需求量**（组内取 max），
 *   而 `allocatedQty` 是**本次筛选命中范围内的分配之和** —— 两个数不是同一个范围，相减必多算。
 *   ⇒ 上面那句「订单口径取数是完整的 ⇒ 缺口才算得对」**只对『按根订单号查』成立**。
 *
 * 前端止血（本次改动）：口径不完整的组**不落缺口数字**（缺口列显示「—」），
 *   「已分配」列注明是「筛选范围内合计」。判定见 `isGroupScopeComplete`。
 *   根治在 5号位：`orderNo` 命中 CurrentOrderNo 时应返回该根订单的**全部分配**，
 *   或 DTO 增「全量已分配」列（**拟出函 5号位，尚未发**）。
 *
 * ---- 2026-11-29 补三个服务端筛选（P07 键面）----
 *
 * 依据 5号位-2026-11-23-复函4号位-九函逐项裁决_下批可落十件 §二 键名逐字清单：
 *   `demandFactoryCode` / `supplyFactoryCode` / `supplyDocumentType`。
 *   - 两个厂码是**两个独立参数**、各自一个谓词 ⇒ 同时给时取**交集**
 *     （回执明令不合成「任一命中」；dev 实测 `demandFactoryCode=BJ` + `supplyFactoryCode=ZZZ`
 *     ⇒ 0 行，单独 `demandFactoryCode=BJ` ⇒ 99,564 行）。
 *   - 三个参数同时进**列表与 count**（`currentFilterParams` 是两者唯一来源 ⇒ 口径天然一致）。
 *   - `supplyDocumentType` 接受参数（含逗号串）但实库存该列**全 NULL** ⇒ 筛出 0 行
 *     （页面需如实说明，不能当成"故障"）。
 *
 * ---- 2026-11-30：按稿 v0.2 §4 P07 补「来源（Supply）承接」读面 ----
 *
 * 依据《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》第 230 行：
 *   「从**真实 Supply 出发**，支持按物料、工厂、仓库代码/名称、来源单据类型/号码、PV 查
 *     **Supply→Allocation→Demand→受影响顶层 SO/PI**；亦可自 P02 节点反向进入，
 *     **支持共享 Supply 的多 Demand 承接核账**。」
 *
 * 我方零后端依赖可落的部分（本次）：
 *  - 齐套行补 `orderType`（顶层 SO/PI）；dev 实测 `orderType` 500/500 有值
 *    （PRODUCTION_INSTRUCTION 453 / SALES_ORDER 47）⇒ 可直接显示，不是恒空列。
 *  - 新增 `supplyGroups`：**按来源单据号（Supply 身份）归组**的承接核账
 *    （一个来源被几笔分配承接、覆盖几种物料、影响几张顶层订单、承接掉多少量）。
 *
 * ⚠️ `supplyGroups` 三条口径（页面必须照此说明，否则就是编数）：
 *  ① **只归组有来源单据号的行**：dev 实测 INVENTORY 409/500 行**没有来源单据号**
 *     ⇒ 归不到具体来源；硬归成一块会造出「一个来源」的假象。
 *  ② 「涉及分配量」＝组内各笔**分配量**之和 ＝ 这一来源**被承接掉**多少；
 *     **不是该来源的可用量**（稿「同一源数量不能重复作为可承接 Supply」，
 *     且后端未提供供给侧可用量 ⇒ 前端不得编）。
 *  ③ 笔数 / 物料数 / 订单数按**当前已加载**的分配行统计（分页浏览时跨页的不在内）
 *     ⇒ 页面须同时给出该筛选命中的**总笔数**（count 端点）说明覆盖范围。
 *
 * ---- 2026-12-01：`supplyGroups` → `supplyList`（**供给清单**主表）----
 *
 * 依据稿 v0.2 §4 P07 第 230 行「从**真实 Supply 出发** …… 支持共享 Supply 的多 Demand 承接核账」
 *   与 5号位 2026-11-30 4号位件 P07-R4/R6/R8 的落码，页面改成 **Supply-first**：
 *  - 一行 = **一个来源（Supply）**；**Source 身份怎么认**：
 *    ① 有来源单据号 ⇒（类型, 工厂, 单据号）—— 一个 PO/PI/订单，可覆盖多种物料、被多笔需求承接；
 *    ② 没有来源单据号 ⇒（类型, 工厂, **物料编码**）—— 库存这类没有单据号，身份只能落到「物料 + 工厂」。
 *    （⚠️ 旧口径「只归组有单据号的行」会把 409/500 的库存行整批剔掉 ⇒ 主表凭空少一大块。）
 *  - 新增字段：`materialCodes` / `demandFactoryCodes` / `crossFactoryFactoryCodes` /
 *    `demandCount`（(顶层订单 × 物料) 去重）/ `rows`（展开行按笔显示追溯链）。
 *  - 新增 **`supplyWindow`**：供给清单另取一个**不分页**的窗口（前 200 笔，同一批筛选条件）
 *    —— 若跟着分页走，来源数会随翻页跳动；取数失败不阻断列表。
 *    `supplyWindowTruncated` ＝ 取满窗口且筛选命中更多 ⇒ 页面须写明「只归组了前 N 笔」。
 *  - 另导出 `supplyWindowTake`（＝200）供页面写明窗口大小，页面不另写死数字。
 *  - 口径三条不变：被承接量≠可用量 / 按窗口行统计 / 跨厂判定只看供给类型。
 *  ⚠️ **本条已被下一条（本轮·服务端归组）取代**：`supplyWindow` / `supplyList` /
 *   `supplyWindowTruncated` / `supplyWindowTake` **全部撤除**（前端重算来源的旧口径）。
 *
 * ---- 2026-12-01（本轮）：供给清单加 **分配带 / 需求节点 / 展开追溯链** ----
 *
 * 依据稿 v0.2 §4 P07（第 228～239 行）＋ 用户 2026-12-01 设计稿截图。
 *   - 新增 `PeggingSupplySegment`（分配带一段＝一笔分配：`qty` / `ratio` / `late` / `needBy`）
 *     与 `PeggingDemandNode`（**需求节点**：需求量 / 已承接合计 / 缺口 / 需求时点）。
 *   - **需求节点按 (顶层订单 × 物料) 归并**：需求量取组内 max、已承接取组内 sum
 *     （与 `OrderTreeDemandDto.GapQty` 口径一致）⇒ **缺口是需求级聚合**，不是逐笔分配相减
 *     （稿 v0.2 §2.3.3 / UI-05）。
 *   - **缺口可靠性**：口径不完整（窗口截断 / 子集筛选 / 订单号不匹配）⇒ `gapQty = null`
 *     ⇒ 页面显「—」，不落假数字（沿用 2026-11-26 「跨口径假缺口」止血口径）。
 *   - **晚到**：`late = AvailableTime > NeedBy`（稿 v0.2 第 222 行 / UI-13）；
 *     ⚠️ **后端 PSA 无「需用日期」列** ⇒ `needBy` 恒 `null`、`late` 恒 `null`（= 判不了）
 *     ⇒ 前端显「晚到未判定」，**不用 ETA 顶替**（去函请 5号位补需求时点）。
 *   - 新增 `chainRows`：展开行的「供给 → 承接 → 需求 → 订单」四段链（同一需求的第二笔起
 *     `demand = null`，模板写「同一需求，见上」）。
 *
 * ---- 2026-12-01（本轮）：供给清单改走**服务端归组**（5号位 2026-12-01 复函 P07-R13 落码）----
 *
 * 依据 5号位 2026-12-01《复函4号位：P07 五项回执》§一 **P07-R13**：
 *   - `GET /api/pegging-trace/supplies` ＋ `/supplies/count`：**一行＝一个供给来源**，
 *     与列表**同一 WHERE 单源**（筛选参数全同）；来源身份 `supplySourceKey` **由后端给**
 *     （有单据号 `DOC:类型|厂|单号`，无单据号 `MAT:类型|厂|物料`）。
 *   - 实测（PV 999692）：来源 **53,429** 个 / 分配 **767,999** 笔 ⇒ **覆盖全部来源**。
 *   ⇒ 本模块**不再**用「前 200 笔窗口」在前端重算来源（旧口径只能看到几百笔、跨页跳动，
 *     且与后端归组表达式可能不一致）⇒ 前端只有**一份**来源口径（后端那份）。
 *   - 列表与 count 认 **`supplySourceKey`**（来源级下钻，服务端把键分解为 类型/厂/(单号或物料)
 *     三参 ⇒ 实测 0.17～0.20s）⇒ 「点这个来源 ⇒ 明细只出这一来源」**对库存类也成立**。
 *   - 展开行改**按来源键下钻取数**（原来是从窗口里凑）⇒ 这一来源的逐笔分配是**全的**。
 *   - 需求级「已承接 / 缺口」：缺口＝需求量 − 已承接，**跨来源才准** ⇒ 展开时对该来源涉及的
 *     订单**按订单口径再取一次**（`orderNo` 下钻，带缓存）⇒ 口径完整时缺口是准的；
 *     取不全（后端 500 行上限 / 命中多个订单 / 叠加了会切走分配的筛选）⇒ **不落数字**。
 *
 * 依据同件 §一 **P07-R12**（需求交期两列落码）：
 *   `demandDueDate`（客户交期）/ `promisedDate`（承诺交期，可空）已进列表行。
 *   ⚠️ 库里约 **4.5% 是 2016～2019 的历史旧交期** ⇒ 直接判晚到会整片标红；
 *     晚到定义（旧值是否剔除、以客户还是承诺交期为准）**待 0号位 裁**
 *     ⇒ 前端**只显示这两列，不自己判晚到**（`late` 恒 null ⇒ 页面显「晚到未判定」）。
 *
 * 依据同件 §一 **P07-R9**（仓库谓词已落码）：
 *   `supplyWarehouseCode` 谓词已上线（列表与 count 同一 WHERE），但 PSA 该列**现值全空**
 *   ⇒ 现在选任何仓码都是 **0 行**（**明确零行，不是查询失败**）⇒ 页面照实写明。
 *
 * 2026-12-04：归组行补**三个数组键**（依据 5号位 2026-12-04 回执 §一 R1/R2-①，r14716～r14718）
 *   - `demandFactoryCodes` / `supplyWarehouseCodes` / `supplyWarehouseNames` 落进
 *     `PeggingSupplyGroupRow`（数组原样透传，**不排序、不截断、不补默认值**）。
 *   - ⚠️ **单值旧键语义收紧**：多仓时 `supplyWarehouseCode` / `supplyWarehouseName` **为 null**
 *     ⇒ 页面读多值**一律读数组**（旧的 MIN 挑一个是假值）。
 *   - dev 实测（PV 999692，`/supplies` 前 200 行）：需求厂数组长度**均 1**；两个仓数组**恒 `[]`**
 *     （PSA 仓码列全空，12-01 之后没有新批）⇒ 空数组＝**无仓**，不是「没算」。
 */

import { defineStore } from 'pinia'
import { computed, ref } from 'vue'
import {
  ApiError,
  peggingTraceApi,
  scheduleApi,
  type PeggingSupplyGroupDto,
  type PeggingTraceDto,
  type PeggingTraceQuery,
  type PeggingTraceSummaryDto,
  type PlanVersionSummaryDto
} from '@/api/aps-v1'
import { pickDefaultVersion } from './order'

/** 单页条数上限：后端 `take > 500` 会静默回落 100 ⇒ 前端自夹 200 作双保险 */
const PAGE_SIZE_CAP = 200
const DEFAULT_PAGE_SIZE = 50
/** 订单口径一次取满的行数（后端 take 上限 500） */
const ORDER_SCOPE_TAKE = 500
/**
 * **供给清单分页**（2026-12-01 服务端归组后）。
 *
 * ⚠️ 归组改由**后端**做（`GET /api/pegging-trace/supplies`）⇒ 一行＝一个来源，
 *   后端自己分页（`skip`/`take`）⇒ 前端不再有「前 N 笔窗口」这回事。
 */
const SUPPLY_GROUP_PAGE_SIZE = 50
/**
 * 展开一个来源时，下钻取这一来源的分配行（**服务端分页**，2026-12-01 用户拍板「表格也分页」）。
 *
 * ⚠️ dev 实测（2026-12-01）：`GET /api/pegging-trace?supplySourceKey=…&skip=&take=`
 *   **支持翻页**（10 页 × 100 覆盖全部 953 行、无重复、按 AllocationSequence 单调），
 *   且 `GET /api/pegging-trace/count?supplySourceKey=…` **返回真总数**（953）
 *   ⇒ 展开行的表格**可以真的翻到最后一页**，不用再受「一次 500 行」限制。
 * ⚠️ 后端 `take` 上限 500 ⇒ 每页不超过 500。
 */
const SUPPLY_SOURCE_TAKE = 500
/** 展开行表格的默认每页条数（需求级行；小页 ⇒ 跨来源口径补得快） */
const SUPPLY_DETAIL_PAGE_SIZE = 10
/**
 * 需求级缺口要**跨来源**才准 ⇒ 展开时对这一来源涉及的订单**按订单口径再取一次**
 * （后端 `take` 上限 500），一次取该根订单的全部分配。
 * ⚠️ 订单太多时不再逐个取（一次展开打十几个请求）⇒ 超出上限的部分**不落缺口数字**。
 */
const ORDER_SCOPE_ORDER_CAP = 12
/**
 * **按物料批量取**（2026-12-01；跨来源口径的快路径）。
 *
 * ⚠️ 为什么要它：逐订单取（`rootOrderId` 无索引）实测**每单 2.3s**
 *   ⇒ 一页 10 条需求 = 23s 才填得出「已承接 / 缺口」；
 *   而按 `materialCode` 取（实测 500 行 1.3s）一次就能把这个物料在**所有来源**的
 *   分配全取回 ⇒ 按 (根订单, 物料) 归并即得跨来源已承接（dev 实测与逐订单口径**完全一致**）。
 * ⚠️ 取不全（该物料跨来源超过 `MATERIAL_SCOPE_MAX_PAGES` 页）⇒ 这一物料**不落**缺口数字，
 *   改走逐订单兜底（`loadOrderScopeAgg`）。
 */
const MATERIAL_SCOPE_TAKE = 500
/** 按物料批量取，最多取几页（4 × 500 = 2000 行）；超出 ⇒ 该物料口径判为不完整 */
const MATERIAL_SCOPE_MAX_PAGES = 4
/**
 * **需求级读面** `/demands` 的取数参数（5号位 2026-12-01 复函 **R21-③** ＋
 * 运行侧回执 §四 **Q6** 批量 `rootOrderIds`）。
 *
 * ⚠️ `take` 上限 **500**（后端约束）；最多取 4 页 ⇒ 取不满 2000 行时判口径不完整。
 */
const DEMAND_SCOPE_TAKE = 500
const DEMAND_SCOPE_MAX_PAGES = 4
/**
 * 跨厂供给的供给类型码（后端 `SupplySourceType.INTER_FACTORY_ORDER`）。
 * ⚠️ 跨厂判定**只能**看供给类型，不能比「需求工厂码 ≠ 供给工厂码」：
 *   后端落库时两列写的是同一个值（`PeggingOrchestrator` 里
 *   `DemandFactoryCode` 与 `SupplyFactoryCode` 都取 `a.FactoryCode`），
 *   而跨厂出荷指示（SH）入池时取的又是**目标厂**（= 需求厂）⇒ 两码恒等，
 *   dev 实测 PV 999512 前 500 行「两码不同」0 例 ⇒ 旧判定是死逻辑。
 */
const CROSS_SUPPLY_TYPE = 'INTER_FACTORY_ORDER'

/** 按 (订单, 物料) 归并后的一行，供「订单齐套」视图用 */
export interface PeggingGroupRow {
  key: string
  /** 根订单号（后端未回填订单号时回落订单 ID） */
  orderNo: string
  orderId: number | null
  /** 顶层订单类型（`SALES_ORDER` 客户订单 / `PRODUCTION_INSTRUCTION` 生产指示；缺键 ⇒ 未标注） */
  orderType: string | null
  materialCode: string
  /** 需求量（组内取最大；组内恒定故等于该物料在本订单的需求量） */
  demandQty: number
  /** 已分配量（组内各笔求和） */
  allocatedQty: number
  /** 缺口 = max(0, 需求量 − 已分配量)；`gapReliable=false` 时该值无意义（恒 0） */
  shortage: number
  /**
   * 缺口是否可信（口径是否完整）。
   * `false` ⇒ 本次筛选只命中了该根订单该物料的**一部分**分配，
   * 「需求量」是根订单全量、「已分配」是筛选子集 ⇒ 相减出的缺口是**假缺口**。
   * 此时缺口列不落数字（显示「—」），「已分配」注明是筛选范围内合计。
   */
  gapReliable: boolean
  /** 供给来源及笔数 */
  supplyTypes: { supplyType: string; count: number }[]
  /** 来源单据号（去重后原样列出） */
  documentNos: string[]
  demandFactoryCode: string
  supplyFactoryCodes: string[]
  /** 供给工厂中**与需求工厂不同**的部分（后端两厂码同源时恒为空） */
  otherSupplyFactoryCodes: string[]
  /** 跨厂：组内有跨厂订单供给，或供给工厂码 ≠ 需求工厂码 */
  crossFactory: boolean
  /** 已知可用时间（在途/在制才有） */
  knownAvailableTime: string | null
  /** 该物料的各笔分配（抽屉里逐笔看） */
  allocations: PeggingTraceDto[]
}

/**
 * **供给清单**的一行（Supply-first 主表，稿 v0.2 §4 P07 第 230 行）。
 *
 * ⚠️ **2026-12-01 改口径**：归组由**后端**做（5号位 2026-12-01 复函 P07-R13：
 * `GET /api/pegging-trace/supplies`）⇒ 一行＝**一个供给来源**，**覆盖全部来源**
 * （实测 PV 999692：来源 53,429 个 / 分配 767,999 笔）。
 *   前端**不再**用「前 200 笔窗口」在前端重算来源（旧口径只能看到几百笔、跨页跳动，
 *   且与后端的归组表达式可能不一致）⇒ 前端只有**一份**来源口径（后端那份）。
 *   来源身份（`supplySourceKey`）**由后端给**，前端**不拼**。
 */
export interface PeggingSupplyGroupRow {
  /** 行 key（＝后端给的来源身份键） */
  key: string
  /** 来源身份键（`DOC:…` / `MAT:…`）——**原样透传**，前端不拼 */
  supplySourceKey: string
  /** 供给类型（后端原值：INVENTORY / WIP / PIPELINE / INTER_FACTORY_ORDER） */
  supplyType: string
  /** 供给工厂码（PIPELINE 行全空 ⇒ 「未提供」） */
  supplyFactoryCode: string
  /** 来源单据号（无单据号的来源 ⇒ null） */
  supplyDocumentNo: string | null
  /** 覆盖的物料编码 */
  materialCodes: string[]
  /**
   * 覆盖的物料种数
   *
   * ⚠️ **可空**（R5=b；5号位 2026-12-03 回执 §八 方案 b）：`/supplies` 列表端点**不再带
   *   4 个 COUNT DISTINCT**（响应**键位保留、值为 null**）⇒ 列表显「点开查看」；
   *   真值走**来源下钻**补取（`/supplies?supplySourceKey=…`，服务端按单个来源算）。
   */
  materialCount: number | null
  /**
   * **物料品名**（5号位 2026-12-01 复函 **R21-④**）
   *
   * ⚠️ **只对「单物料来源」给值**；多物料来源后端**不拼假名** ⇒ 这里恒为 null，
   *   页面只显示「本来源覆盖 N 种物料」。
   */
  materialName: string | null
  /** **计量单位**（同 `materialName`：单物料来源才有值） */
  uom: string | null
  /** **供给仓库码**（5号位 2026-12-01 复函 **R22**；列现值全空 ⇒ 常为 null） */
  supplyWarehouseCode: string | null
  /** **供给仓库名**（同上；与治理端仓库字典同源） */
  supplyWarehouseName: string | null
  /**
   * **供给仓库码数组**（5号位 2026-12-04 回执 §一 R1/R2-① 落码）
   *
   * ⚠️ **权威源**：单值 `supplyWarehouseCode` 只在**唯一仓**时给值（多仓 ⇒ null）
   *   ⇒ 多仓场景一律读本数组（旧的 MIN 挑一个是假值）。
   * ⚠️ 现库内**恒 `[]`**（PSA 仓码列全空，12-01 之后没有新批跑出）⇒ 空数组＝无仓，不是「没算」。
   */
  supplyWarehouseCodes: string[]
  /**
   * **供给仓库名数组**（同上；按 `ext_MES_ProcessCode_View.processname` 解析）
   *
   * ⚠️ 字典未命中的仓码**不入列** ⇒ 长度**可能短于** `supplyWarehouseCodes`（不按位对齐）。
   */
  supplyWarehouseNames: string[]
  /**
   * **需求工厂码数组**（5号位 2026-12-04 回执 §一 R1 落码）
   *
   * ⚠️ 归组行**没有单值需求厂键** ⇒ 本数组是主表上「需求厂」的唯一来源。
   * ⚠️ `[]` ＝ 该组没有需求厂 ⇒ **不用供给厂顶替**。
   */
  demandFactoryCodes: string[]
  /** 被承接的分配笔数 */
  allocationCount: number
  /** 被承接量（各笔分配量之和；**不是该来源的可用量**） */
  allocatedQty: number
  /**
   * 承接的需求条目数
   *
   * ⚠️ **可空**＝列表端点未带这个计数（见 `materialCount` 的 R5=b 说明）⇒ 页面显「点开查看」。
   */
  demandCount: number | null
  /** 受影响的**客户订单**张数（稿的 SO）；可空＝列表端点未带（见 `materialCount`） */
  salesOrderCount: number | null
  /** 受影响的**生产指示**张数（稿的 PI）；可空＝列表端点未带（见 `materialCount`） */
  piOrderCount: number | null
  /** 最早已知可用时间（后端未给 ⇒ null） */
  earliestAvailableTime: string | null
  /** 承诺性（这一来源出现过的取值；空 ⇒ 后端未给） */
  commitmentStatuses: string[]
  /** 跨厂（后端按跨厂边判定：`hasCrossFactoryEdge`） */
  crossFactory: boolean
  /** 展开后才有：这一来源的**下钻明细**（逐笔分配 + 需求聚合） */
  detail: PeggingSupplyDetail | null
  /** 这一来源的下钻取数状态 */
  detailState: 'idle' | 'loading' | 'ready' | 'failed'
}

/**
 * 「承接去向」四个计数的真值（**只含后端给了值的键**）。
 *
 * ⚠️ R5=b（5号位 2026-12-03 回执 §八 方案 b）：列表端点不再带 4 个 COUNT DISTINCT
 *   ⇒ 键位保留、**值为 null** ⇒ 真值在**来源下钻**时按单个来源算。
 * ⇒ 这里只装**非 null** 的键（取不到就一个键都不装 ⇒ 页面保持「点开查看」，不编数）。
 */
type SupplyCounts = Partial<
  Pick<PeggingSupplyGroupRow, 'demandCount' | 'salesOrderCount' | 'piOrderCount' | 'materialCount'>
>

/**
 * 供给清单展开行：**一个来源的下钻明细**。
 *
 * 取数＝按 `supplySourceKey` 下钻（列表端点认这个参数，服务端把键分解为
 * 类型/厂/(单号或物料) 三参）⇒ 这一来源的逐笔分配是**全的**（不是窗口里凑出来的那几笔）。
 */
export interface PeggingSupplyDetail {
  /** 这一来源的**这一页**分配行（服务端分页，不是「一次取满 500」） */
  rows: PeggingTraceDto[]
  /**
   * **分配带**：每笔分配一段（宽度按该笔分配量占本来源可承接量的比例）。
   *
   * 稿 v0.2 §4.3 第 8 列「承接（分配带）」：一段 = 一笔 Allocation 的分配份额。
   * ⚠️ **晚到标在段上，不标在供给行上**（稿 UI-13：同一 PO 行供给晚于需求 A 的 NeedBy
   *   但早于 B 的 NeedBy ⇒ **只 A 晚到**）⇒ 晚到是**每笔分配**的判定，不是来源的判定。
   */
  segments: PeggingSupplySegment[]
  /** 本来源涉及的需求（**按需求聚合**，不是逐笔 Allocation）——展开行「需求」节点用 */
  demandNodes: PeggingDemandNode[]
  /** 「需求厂 → 供给厂」对（去重；同一来源可被多个需求厂承接 ⇒ 一对多） */
  factoryPairs: { demand: string; supply: string }[]
  /**
   * 晚到是否**判得出来**。
   * - `unknown` ⇒ **没有权威需求时点**（晚到定义待 0号位 裁）⇒ 晚到判不了（不是「没有晚到」）
   * - `known`   ⇒ 每段都有需求时点，可逐段判晚到
   */
  lateState: 'known' | 'unknown'
  /** 晚到的分配笔数（`lateState='unknown'` 时恒 0，且**不代表没有晚到**） */
  lateCount: number
  /** 下钻是否被后端 500 行上限截断（截断 ⇒ 逐笔明细可能不全） */
  truncated: boolean
  /** 需求级口径是否完整（不完整 ⇒ 缺口不落数字） */
  demandScopeComplete: boolean
  /**
   * 订单口径（跨来源的「已承接 / 缺口」）**还在补齐**。
   *
   * true ⇒ 逐笔链条先出来了，「已承接 / 缺口」等订单口径的另一次取数（每订单约 2.3s）。
   */
  demandScopePending: boolean
  /**
   * 展开行**表格**的行（**需求级**：一行 = 一个需求被这一来源承接的情况）。
   *
   * ⚠️ 2026-12-01 用户拍板：展开行的「逐笔分配」卡片改成**表格**（10 列）
   *   ⇒ 一行按**需求**（根订单 × 物料）落，不按笔落：
   *   同一需求的第二笔起不重复成行（「需要 / 已承接 / 缺口」本来就是需求级的量）。
   */
  destRows: PeggingDestRow[]
  /** 这一页是第几页（1 起） */
  page: number
  /** 这一页的每页条数 */
  pageSize: number
  /** 这一来源的分配**总条数**（后端 count 真值；null = 没取到） */
  total: number | null
}

/**
 * 供给清单展开行：**表格**的一行（需求级）。
 *
 * ⚠️ 「需要 / 已承接 / 缺口」都是**需求级**的量：
 *   - 需要＝该需求的需求量（同需求各笔恒定，取 max）；
 *   - 已承接＝该需求被**所有来源**承接掉的合计（跨来源口径 ⇒ 取不全就不落数字）；
 *   - 缺口＝需要 − 已承接（口径不完整 ⇒ 不落数字，绝不拿半个来源相减出假缺口）。
 */
export interface PeggingDestRow {
  /** 需求键（根订单 × 物料） */
  key: string
  /** 顶层订单号（真实单号；后端未给 ⇒ null） */
  rootOrderNo: string | null
  /** 顶层订单 Id（「独立详情」跳转用；后端未给 ⇒ null） */
  rootOrderId: number | null
  /**
   * 根订单 **MTS 指令号**（PI 侧定位键；5号位 2026-12-02 **R26** 需求级读面随行下发）
   *
   * 需求级读面为权威，trace 行回落；两处都无 ⇒ null（页面显「未提供」）。
   */
  rootInstructionNo: string | null
  /** 顶层订单类型（`SALES_ORDER` 客户订单 / `PRODUCTION_INSTRUCTION` 生产指示） */
  orderType: string | null
  /** 物料编码 */
  materialCode: string
  /** **物料品名**（5号位 2026-12-01 复函 R21-④：后端投影在行里 ⇒ 前端不逐行查主数据） */
  materialName: string | null
  /** **计量单位**（同上；后端未给 ⇒ null ⇒ 页面只写数量不写单位） */
  uom: string | null
  /** 需要量 */
  demandQty: number
  /** 已承接合计（跨来源）；null ⇒ 没取到全量口径 ⇒ 不落数字 */
  allocatedQty: number | null
  /** 缺口 = 需要 − 已承接；null ⇒ 口径不完整 ⇒ 不落数字 */
  gapQty: number | null
  /** 缺口是否可信（口径完整才可信） */
  gapReliable: boolean
  /** 跨来源口径**还在补齐**（true ⇒ 显示「正在补齐订单口径」，不是「算不准」） */
  scopePending: boolean
  /** 需求时点（后端未提供 ⇒ null） */
  needBy: string | null
  /** 客户交期（后端 `demandDueDate`；未给 ⇒ null） */
  demandDueDate: string | null
  /** 承诺交期（后端 `promisedDate`；**字段随行但值全空** ⇒ 键省略 ⇒ null） */
  promisedDate: string | null
  /** 这一需求的第一笔分配（给「独立详情」用它的分配序号） */
  firstAllocation: PeggingTraceDto | null
}

/** 供给清单：分配带的一段（= 一笔 Allocation） */
export interface PeggingSupplySegment {
  key: string
  /** 需求键（根订单号|物料编码） */
  demandKey: string
  /** 该笔分配量 */
  qty: number
  /** 占本组可承接量的比例（0~1；各段之和 = 1） */
  ratio: number
  /** 顶层订单号 */
  orderNo: string | null
  /** 顶层订单类型（客户订单 / 生产指示） */
  orderType: string | null
  materialCode: string
  /** 供给可用时间（真实供给时间） */
  availableTime: string | null
  /**
   * 需求时点（**后端未提供** ⇒ 恒 null）。
   * ⚠️ `PeggingSupplyAllocation` 表**没有需用日期列**（只有 ETA / KnownAvailableTime），
   *   需求时点要**写侧落值 + 读侧投影** ⇒ 已去函 5号位/2号位（回执 R21-①）。
   */
  needBy: string | null
  /** 晚到：true / false；**null = 判不了**（缺需求时点，不是「没晚到」） */
  late: boolean | null
  commitmentStatus: string | null
  /** 分配序号（后端 `AllocationSequence`） */
  allocationSequence: number
}

/**
 * 供给清单：展开行里的「需求」节点（**按需求聚合**，不是逐笔 Allocation）。
 *
 * 稿 v0.2 §2.3.3 / UI-05 / UI-13：缺口**只在需求节点出现**，且**按需求量聚合**
 * （§2.3.3 硬要求：不是逐笔 Allocation 相加）。
 */
export interface PeggingDemandNode {
  key: string
  /** 根订单号 */
  orderNo: string | null
  /** 顶层订单类型 */
  orderType: string | null
  materialCode: string
  /** 需求量（组内取最大；组内实测恒定） */
  demandQty: number
  /**
   * 已承接合计（**跨来源**：该需求被**所有**来源承接掉的量）
   *
   * ⚠️ `null` ⇒ **没取到订单口径全量**（订单过多 / 请求失败 / 取满 500 行）
   *   ⇒ 「已承接」与「缺口」都**不落数字**（绝不拿半个来源相减出假缺口）。
   */
  allocatedQty: number | null
  /** 缺口 = 需求量 − 已承接合计；口径不完整时为 **null（不落数字）**，不是 0 */
  gapQty: number | null
  /** 缺口是否可信（口径完整才可信） */
  gapReliable: boolean
  /** 需求时点（后端未提供 ⇒ null） */
  needBy: string | null
  /**
   * 订单口径**还在补齐**（true ⇒ 「已承接 / 缺口」暂时显「—（正在补齐订单口径）」）。
   *
   * ⚠️ 不是「口径不完整」：口径不完整是**永远**拿不到真值，这里是**还没取完**。
   */
  scopePending: boolean
}

export const usePeggingTraceStore = defineStore('aps.peggingTrace', () => {
  /* ===== state ===== */
  const versions = ref<PlanVersionSummaryDto[]>([])
  const planVersionId = ref<number | null>(null)
  const versionsLoading = ref(false)

  const summary = ref<PeggingTraceSummaryDto | null>(null)
  const summaryLoading = ref(false)

  const list = ref<PeggingTraceDto[]>([])
  const loading = ref(false)
  const error = ref<string | null>(null)
  /**
   * **供给清单**（Supply-first 主表）的行（2026-12-01 改走**服务端归组**）。
   *
   * ⚠️ 归组由**后端**做（`GET /api/pegging-trace/supplies`，5号位 2026-12-01 复函 P07-R13）
   *   ⇒ 一行＝**一个供给来源**，**覆盖全部来源**（实测 PV 999692：来源 53,429 个 /
   *   分配 767,999 笔），不再是从「前 200 笔窗口」在前端凑出来的子集。
   *   来源身份 `supplySourceKey` **由后端给**，前端**不拼**。
   */
  const supplyGroups = ref<PeggingSupplyGroupRow[]>([])
  /** 供给清单的来源总数（`/supplies/count`，同一 WHERE 单源）；null = 没取到（不是 0） */
  const supplyGroupTotal = ref<number | null>(null)
  /** 供给清单页码（1 起） */
  const supplyGroupPage = ref(1)
  /** 供给清单每页条数 */
  const supplyGroupPageSize = ref(SUPPLY_GROUP_PAGE_SIZE)
  const supplyGroupLoading = ref(false)
  /**
   * 供给清单的取数失败原因（**空表不等于没有来源** ⇒ 失败必须写明）。
   *
   * ⚠️ 2026-12-01 dev 实测：`/supplies` 一次要 26.4s（见 api 层说明）⇒ 曾经整页空表，
   *   用户会读成「这一版没有来源」⇒ 取不到时必须把原因摆出来。
   */
  const supplyGroupError = ref<string | null>(null)
  /** 展开一个来源后取到的下钻明细（按来源键存；不随筛选作废） */
  const supplyDetails = ref<Record<string, PeggingSupplyDetail>>({})
  /** 每个来源的下钻取数状态 */
  const supplyDetailStates = ref<Record<string, 'idle' | 'loading' | 'ready' | 'failed'>>({})
  /**
   * 展开行表格的**页码**（按来源键；服务端分页）。
   *
   * ⚠️ 2026-12-01 用户拍板「这个表格也用分页方式」⇒ 展开行不再是「一次取满 500 行」，
   *   而是**真的能翻到最后一页**（dev 实测 count 端点认 `supplySourceKey` ⇒ 总数是真值）。
   */
  const supplyDetailPages = ref<Record<string, number>>({})
  /** 展开行表格的每页条数（按来源键） */
  const supplyDetailPageSizes = ref<Record<string, number>>({})
  /** 展开行表格的**总条数**（后端 count 真值；null = 没取到，不是 0） */
  const supplyDetailTotals = ref<Record<string, number | null>>({})
  /**
   * 「承接去向」四个计数的真值（按来源键；R5=b 时列表端点给 null ⇒ 展开时按来源补取）。
   *
   * ⚠️ 后端未落 b 时这里一直是空 ⇒ 页面保持「点开查看」（**不编数**）。
   */
  const supplyCounts = ref<Record<string, SupplyCounts>>({})
  /** 正在补取计数的来源键（防同源并发重复发请求） */
  const supplyCountsFetching = new Set<string>()
  /**
   * 当前筛选条件下的总条数（`GET /api/pegging-trace/count`，5号位 2026-11-14 落码）。
   * 与列表**同一条 WHERE 文本**（六个筛选谓词 + 数据范围谓词）⇒ 筛选后也拿得到真值，
   * 且对受限账号也是真的。`null` = 计数没取到（端点不可用/失败）⇒ 页面只显示「本页 N 笔」，不编数。
   */
  const filteredTotal = ref<number | null>(null)
  /** 列表请求序号：并发时只认最后一次请求的结果 */
  let listReqSeq = 0

  const filter = ref({
    /** 订单号（模糊；后端 `orderNo` LIKE 命中 RootOrderNo / CurrentOrderNo） */
    orderNo: '',
    /** 根订单 ID（数字，精确；后端 `RootOrderId = @RootOrderId`） */
    rootOrderId: '',
    /** 物料编码（模糊） */
    materialCode: '',
    /** 来源单据号（模糊） */
    supplyDocumentNo: '',
    /** 供给来源（候选取 summary 的真实分布） */
    supplyType: '',
    /** 承诺状态（候选取 summary 的真实分布） */
    commitmentStatus: '',
    /**
     * 需求工厂码（5号位 2026-11-23 复函 §一.9 P07 键面；后端精确匹配）
     * ⚠️ 与 `supplyFactoryCode` 是**两个独立参数**，各自一个谓词；同时给 ⇒ 取交集
     *   （回执明令**不合成「任一命中」**；dev 实测 BJ+ZZZ ⇒ 0 行）。
     */
    demandFactoryCode: '',
    /** 供给工厂码（同上，独立参数） */
    supplyFactoryCode: '',
    /** 供应单据类型（逗号串；实库存此列全 NULL ⇒ 现值域下筛出 0 行） */
    supplyDocumentType: '',
    /**
     * 仓库码（F3 仓库下拉；字典来自 `GET /api/governance-query/warehouses`，挂 `aps.plan.view`）
     *
     * ✅ **谓词已落码**（5号位 2026-12-01 复函 P07-R9，零 DDL）：列表与 `/count` 同一 `TraceWhereCore`
     *   里新增 `AND (@HasWarehouses = 0 OR p.SupplyWarehouseCode IN @SupplyWarehouseCodes)`。
     * ⚠️ 但 PSA `SupplyWarehouseCode` 列**现值全空**（全库 0/3,290,383、PV 999692 0/767,999）
     *   ⇒ 现在选任何仓码都是 **0 行**（**明确零行，不是查询失败**）；等 2号位 落列当天即生效。
     */
    warehouseCode: ''
  })

  /**
   * 筛选值取字符串（**兜底**：Element Plus 单选下拉点「清空」发出的是 **`undefined`**
   * —— `DEFAULT_VALUE_ON_CLEAR = undefined`，不是 `''`）。
   *
   * ⚠️ 2026-12-01 实测：F1 物料从 `ElInput` 改成 `ElSelect` 后，点「×」清空 ⇒
   *   `filter.materialCode` 变成 `undefined` ⇒ 下面的 `.trim()` 直接抛
   *   「Cannot read properties of undefined (reading 'trim')」⇒ **整张供给清单取不到**。
   * ⇒ 所有读筛选位的地方**必须**走这个函数，不许直接 `.trim()`。
   */
  function filterText(v: unknown): string {
    if (typeof v === 'string') return v
    if (v == null) return ''
    return String(v)
  }

  const pageIndex = ref(1)
  const pageSize = ref(DEFAULT_PAGE_SIZE)
  const hasMore = ref(false)
  /** 订单口径取数是否被后端上限截断（取满 500 行） */
  const orderScopeTruncated = ref(false)

  /* ===== getters ===== */
  const currentVersion = computed(
    () => versions.value.find((v) => v.id === planVersionId.value) ?? null
  )
  /**
   * 是否处于筛选态
   *
   * ⚠️ 2026-12-01：`undefined`（下拉「清空」发出值）**也算没筛选**
   *   —— 直接 `v !== ''` 会把「清空后的 undefined」判成「还在筛」⇒ 页面口径说谎。
   */
  const hasFilter = computed(() => Object.values(filter.value).some((v) => filterText(v) !== ''))
  /** 是否处于「按订单查」模式（该模式一次取全量，不分页） */
  const isOrderScope = computed(
    () => filterText(filter.value.orderNo) !== '' || orderScopeId.value != null
  )
  /** 按订单 ID 查时用的内部 ID（数字） */
  const orderScopeId = computed<number | null>(() => {
    const n = Number(filter.value.rootOrderId)
    return Number.isFinite(n) && n > 0 ? n : null
  })
  /**
   * 分配总笔数（Summary 端点聚合）
   *
   * ⚠️ **null = 未取到**（Summary 失败/未加载），**不是 0**：
   *   §0.2 ②「NULL=未知，不得转 0」——同页下方另有「汇总暂不可用」的提示，
   *   若这里还显「共 0 笔分配」＝ 同时说「取不到」和「确定为零」，口径打架。
   */
  const totalAllocations = computed<number | null>(() => summary.value?.totalAllocations ?? null)

  /**
   * 明细视图的「总页数」——**算得准才显示**。
   *
   * 2026-11-14 起口径变了：5号位落了 `GET /api/pegging-trace/count`（形状 B），
   * 其 WHERE 与列表**同源单源**（`TraceWhereCore` 六个筛选谓词 + `TraceScopePredicate` 数据范围）
   * ⇒ ① 筛选后也能拿到真值；② 受限账号拿到的就是**自己可见**的条数，不再是全厂数。
   * dev 2026-11-14 实测（计划版本 999512）：
   *   admin count 73,375 ＝ summary 73,375；pmc count 17,181 ＝ pmc summary 17,181
   *   （pmc count + supplyType=WIP = 4,469 ＝ pmc 分布里 WIP 计数）。
   *
   * 拿不到计数（端点不可用）⇒ 返回 null ⇒ 页面只说「本页 N 笔」，不编总数。
   */
  const totalPages = computed<number | null>(() => {
    if (isOrderScope.value) return null
    const total = filteredTotal.value
    if (total == null || total <= 0) return null
    return Math.ceil(total / Math.min(pageSize.value, PAGE_SIZE_CAP))
  })
  /** 供给来源候选（来自 summary 的真实分布，带条数） */
  const supplyTypeOptions = computed(() => summary.value?.supplyTypeCounts ?? [])
  /** 承诺状态候选（来自 summary 的真实分布） */
  const commitmentOptions = computed(() => summary.value?.commitmentStatusCounts ?? [])

  /**
   * 供给清单的**总页数**（服务端分页）。
   *
   * ⚠️ 页数在**store** 里算（与 `totalPages` 同规矩）⇒ 页面只渲染，不现算。
   *   拿不到总数（count 端点失败）⇒ null ⇒ 页面不显示总页数（不编数）。
   */
  const supplyGroupMaxPage = computed<number | null>(() => {
    const total = supplyGroupTotal.value
    if (total == null || total <= 0) return null
    return Math.ceil(total / Math.min(supplyGroupPageSize.value, PAGE_SIZE_CAP))
  })

  /**
   * 该组的「已分配」是否覆盖了根订单该物料的**全部分配**。
   * 只有覆盖了，缺口（需求量 − 已分配）才是真的。
   *
   * 不覆盖的四种情形（任一命中 ⇒ 缺口不落数字）：
   *  ① 取数被后端 500 行上限截断；
   *  ② 订单号命中的是**当前订单**（后端 LIKE 命中 RootOrderNo **或** CurrentOrderNo）
   *     ⇒ 取到的是根订单分配的一部分；
   *  ③ 叠加了**来源 / 承诺状态 / 来源单据号**筛选 ⇒ 组内被切走一部分分配；
   *  ④ 订单号是**部分串**（后端 LIKE 模糊）⇒ 命中多个根订单，各组都只取到一部分。
   */
  function isGroupScopeComplete(groupOrderNo: string): boolean {
    if (orderScopeTruncated.value) return false
    const f = filter.value
    if (f.supplyType || f.commitmentStatus || filterText(f.supplyDocumentNo)) return false
    const q = filterText(f.orderNo)
    if (q && groupOrderNo !== q) return false
    return true
  }

  /**
   * 按 (订单, 物料) 归并的齐套行。
   * 只在订单口径下使用 —— 那时取数是完整的，缺口才算得对
   * （**按根订单号查**才完整；按当前订单号查是子集 ⇒ 缺口不可信，见文件头 2026-11-26）。
   */
  const groupRows = computed<PeggingGroupRow[]>(() => {
    const map = new Map<string, PeggingGroupRow>()
    for (const row of list.value) {
      const orderNo = row.rootOrderNo ?? (row.rootOrderId != null ? String(row.rootOrderId) : '—')
      const key = `${orderNo}|${row.materialCode}`
      let g = map.get(key)
      if (!g) {
        g = {
          key,
          orderNo,
          orderId: row.rootOrderId ?? null,
          orderType: row.orderType ?? null,
          materialCode: row.materialCode,
          demandQty: 0,
          allocatedQty: 0,
          shortage: 0,
          gapReliable: true,
          supplyTypes: [],
          documentNos: [],
          demandFactoryCode: row.demandFactoryCode ?? '—',
          supplyFactoryCodes: [],
          otherSupplyFactoryCodes: [],
          crossFactory: false,
          knownAvailableTime: null,
          allocations: []
        }
        map.set(key, g)
      }
      // 组内需求量实测恒定，取最大只会更保守（不低报需求）
      g.demandQty = Math.max(g.demandQty, Number(row.demandQty ?? 0))
      g.allocatedQty += Number(row.allocatedQty ?? 0)
      const t = g.supplyTypes.find((s) => s.supplyType === row.supplyType)
      if (t) t.count += 1
      else g.supplyTypes.push({ supplyType: row.supplyType, count: 1 })
      if (row.supplyDocumentNo && !g.documentNos.includes(row.supplyDocumentNo)) {
        g.documentNos.push(row.supplyDocumentNo)
      }
      if (row.supplyFactoryCode && !g.supplyFactoryCodes.includes(row.supplyFactoryCode)) {
        g.supplyFactoryCodes.push(row.supplyFactoryCode)
      }
      if (row.knownAvailableTime) {
        if (!g.knownAvailableTime || row.knownAvailableTime < g.knownAvailableTime) {
          g.knownAvailableTime = row.knownAvailableTime
        }
      }
      g.allocations.push(row)
    }
    for (const g of map.values()) {
      g.gapReliable = isGroupScopeComplete(g.orderNo)
      // 口径不完整时不落缺口数字（跨口径相减出来的必然是假缺口）
      g.shortage = g.gapReliable
        ? Math.max(0, Number((g.demandQty - g.allocatedQty).toFixed(6)))
        : 0
      // 跨厂判定：供给类型里有跨厂订单 **或** 供给厂码真的不同于需求厂码。
      // （后者留作后端修正后的兼容位；当前两列同源，恒为空。）
      g.otherSupplyFactoryCodes = g.supplyFactoryCodes.filter((f) => f !== g.demandFactoryCode)
      g.crossFactory =
        g.supplyTypes.some((s) => s.supplyType === CROSS_SUPPLY_TYPE) ||
        g.otherSupplyFactoryCodes.length > 0
    }
    return [...map.values()]
  })

  /** 是否存在「口径不完整」的齐套行（该屏的缺口不可信，页面须出提示） */
  const hasIncompleteGapScope = computed(() => groupRows.value.some((g) => !g.gapReliable))

  /**
   * **供给清单**（Supply-first 主表）——**服务端归组**（5号位 2026-12-01 复函 P07-R13）。
   *
   * ⚠️ **归组口径只有一份**：后端的 `GET /api/pegging-trace/supplies`。
   *   前端**不再**从「前 N 笔窗口」重算来源（旧口径只能看到几百笔、跨页跳动，
   *   且与后端的归组表达式可能不一致）。
   *   来源身份（`supplySourceKey`）**由后端给**：有单据号 `DOC:类型|厂|单号`，
   *   无单据号 `MAT:类型|厂|物料` ⇒ 前端**不拼**来源身份。
   *
   * ⚠️ 口径三条（页面必须照此说明，否则用户看不懂）：
   *  ① **被承接量**＝各笔分配量之和（＝ 这一来源被承接掉多少），**不是该来源的可用量**
   *     （稿「同一源数量不能重复作为可承接 Supply」；5号位 P07-R11：供给侧可用量
   *     **待 0号位 裁**（甲案＝物料×厂快照级）⇒ 裁前前端**不得编**可用量）。
   *  ② 跨厂由后端按跨厂边给（`hasCrossFactoryEdge`）⇒ 前端不自己比两个厂码。
   *  ③ 逐笔明细、需求厂→供给厂、分配带都在**展开后**按来源键下钻取（`supplySourceKey`）。
   */
  /**
   * **「没算」与「真是 0」的归一**（2026-12-04）
   *
   * ⚠️ 依据 dev 实测（PV 999692，2026-12-04）：`GET /api/pegging-trace/supplies`（列表端点）
   *   给的这 4 个计数是 **0**，而同一来源走 `?supplySourceKey=`（单来源查）给出的是真值
   *   （`demandCount=953` / `salesOrderCount=550` / `piOrderCount=403` / `materialCount=1`）
   *   ⇒ **列表端的 0 是「没算」（全表 `COUNT(DISTINCT)` 太慢 ⇒ 后端退化成 0），不是「真是 0」**。
   *
   * ⚠️ 判据用**不可能性**而不是猜：「这个来源有分配（allocationCount > 0）却算出 0」不可能
   *   ⇒ 归一成 **null（未给）** ⇒ 页面显「点开查看」，**不把「没算」说成「是 0」**；
   *   并且 `loadSupplySourceCounts` 会按这个 null 去补取单来源真值。
   */
  function uncomputedCount(
    value: number | null | undefined,
    allocationCount: number | null | undefined
  ): number | null {
    if (value == null) return null
    if ((allocationCount ?? 0) > 0 && value <= 0) return null
    return value
  }

  function toGroupRow(dto: PeggingSupplyGroupDto): PeggingSupplyGroupRow {
    const materials = dto.materialCodes ?? []
    return {
      key: dto.supplySourceKey,
      supplySourceKey: dto.supplySourceKey,
      supplyType: dto.supplyType ?? '未标注',
      supplyFactoryCode: dto.supplyFactoryCode ?? '未提供',
      supplyDocumentNo: dto.supplyDocumentNo ?? null,
      materialCodes: materials,
      // ⚠️ R5=b：列表端点这 4 个计数**可为 null**（键位保留、值不落）
      //   ⇒ 这里**不回落成 0 / materials.length**（那会把「没给」说成「是 0」/前端自算口径）
      // ⚠️ 2026-12-04（dev 实测）：后端给的**不是 null 而是 0**
      //   （全表 `COUNT(DISTINCT)` 太慢 ⇒ 列表端点直接退化成 0；
      //    同一来源走 `?supplySourceKey=` 单来源查能给出真值 953/550/403/1）
      //   ⇒ 列表端的 0 是**「没算」**不是「真是 0」⇒ 这里归一成 **null（未给）**
      //     （判据：「有分配却算出 0」不可能）⇒ 页面显「点开查看」，
      //     并且 `loadSupplySourceCounts` 会去补取真值。
      materialCount: uncomputedCount(dto.materialCount, dto.allocationCount),
      // R21-④：单物料来源才给品名/单位（多物料来源后端不拼假名 ⇒ 这里是 null）
      materialName: dto.materialName ?? null,
      uom: dto.uom ?? null,
      // R22：仓码/仓名由后端在归组行里带出（列现值全空 ⇒ 常为 null）
      supplyWarehouseCode: dto.supplyWarehouseCode ?? null,
      supplyWarehouseName: dto.supplyWarehouseName ?? null,
      // 2026-12-04（R1/R2-①）：三个数组键（**多仓时单值键为 null ⇒ 数组才是权威源**）
      supplyWarehouseCodes: dto.supplyWarehouseCodes ?? [],
      supplyWarehouseNames: dto.supplyWarehouseNames ?? [],
      demandFactoryCodes: dto.demandFactoryCodes ?? [],
      allocationCount: dto.allocationCount ?? 0,
      allocatedQty: Number(dto.allocatedQtySum ?? 0),
      demandCount: uncomputedCount(dto.demandCount, dto.allocationCount),
      salesOrderCount: uncomputedCount(dto.salesOrderCount, dto.allocationCount),
      piOrderCount: uncomputedCount(dto.piOrderCount, dto.allocationCount),
      earliestAvailableTime: dto.earliestAvailableTime ?? null,
      commitmentStatuses: dto.commitmentStatuses ?? [],
      crossFactory: dto.hasCrossFactoryEdge === true,
      detail: null,
      detailState: 'idle'
    }
  }

  /**
   * 需求的规范键。
   *
   * ⚠️ 用**根订单 Id**（`rootOrderId` 实测 100% 非空）而不是订单号：
   *   较早版本 `RootOrderNo` 没回填 ⇒ 用订单号当键会让「来源行」与「订单口径行」对不上。
   */
  function demandKeyOf(row: PeggingTraceDto): string {
    const orderKey =
      row.rootOrderId != null ? `id:${row.rootOrderId}` : `no:${row.rootOrderNo ?? '—'}`
    return `${orderKey}|${row.materialCode}`
  }

  /**
   * 需求级聚合的一格（需求量取组内 max、已承接取组内 sum）
   *
   * 稿 v0.2 §2.3.3 / UI-05：缺口**只在需求节点出现**，且**按需求量聚合**
   * （不是逐笔 Allocation 相加）。
   */
  interface DemandAgg {
    orderNo: string | null
    orderType: string | null
    materialCode: string
    demandQty: number
    allocatedQty: number
    /**
     * 单位（5号位 2026-12-02 **R26**：需求级行随行给 `uom`）
     *
     * 需求级读面（`/demands`）为**权威**；trace 行回落时取行内 `uom`。
     */
    uom: string | null
    /** 根订单 MTS 指令号（R26；**需求级读面为权威**） */
    rootInstructionNo: string | null
    /** 客户交期（R26；需求级读面为权威） */
    demandDueDate: string | null
    /**
     * 承诺交期（R26 补字段 / **R27** 证值全空）
     *
     * ⚠️ `[Order].PromisedDate` 全 PV 空 ⇒ 值空时**键被省略** ⇒ 这里是 null，
     *   页面显示「未提供」是事实，**不得拿客户交期顶替**。
     */
    promisedDate: string | null
  }

  /** 按需求聚合一组分配行 */
  function aggregateDemands(rows: PeggingTraceDto[]): Map<string, DemandAgg> {
    const agg = new Map<string, DemandAgg>()
    for (const row of rows) {
      const key = demandKeyOf(row)
      let d = agg.get(key)
      if (!d) {
        d = {
          orderNo: row.rootOrderNo ?? (row.rootOrderId != null ? String(row.rootOrderId) : null),
          orderType: row.orderType ?? null,
          materialCode: row.materialCode,
          demandQty: 0,
          allocatedQty: 0,
          uom: row.uom ?? null,
          rootInstructionNo: row.rootInstructionNo ?? null,
          demandDueDate: row.demandDueDate ?? null,
          promisedDate: row.promisedDate ?? null
        }
        agg.set(key, d)
      }
      // 组内需求量实测恒定，取最大只会更保守（不低报需求）
      d.demandQty = Math.max(d.demandQty, Number(row.demandQty ?? 0))
      d.allocatedQty += Number(row.allocatedQty ?? 0)
    }
    return agg
  }

  /**
   * 一个来源的下钻明细（逐笔分配 + 需求节点 + 追溯链）。
   *
   * ⚠️ 缺口要**跨来源**才准 ⇒ 需求级聚合来自**订单口径**的另一次取数（`orderAgg`），
   *   不是这一来源的几笔相减。`orderAgg` 里**只有**取全了的需求 ⇒
   *   取不全的需求**不落**「已承接 / 缺口」数字（显示「—」），绝不拿半个来源相减出假缺口。
   */
  function buildSupplyDetail(
    rows: PeggingTraceDto[],
    truncated: boolean,
    demandScopeComplete: boolean,
    orderAgg: Map<string, DemandAgg>,
    demandScopePending = false,
    meta: { page: number; pageSize: number; total: number | null } = {
      page: 1,
      pageSize: SUPPLY_DETAIL_PAGE_SIZE,
      total: null
    }
  ): PeggingSupplyDetail {
    const allocatedTotal = rows.reduce((s, r) => s + Number(r.allocatedQty ?? 0), 0)
    // ---- 分配带：一段 = 一笔 Allocation（宽度按分配量占比）----
    const segments: PeggingSupplySegment[] = rows.map((r) => {
      const orderNo = r.rootOrderNo ?? (r.rootOrderId != null ? String(r.rootOrderId) : null)
      const qty = Number(r.allocatedQty ?? 0)
      return {
        key: String(r.id),
        demandKey: demandKeyOf(r),
        qty,
        ratio: allocatedTotal > 0 ? qty / allocatedTotal : 0,
        orderNo,
        orderType: r.orderType ?? null,
        materialCode: r.materialCode,
        availableTime: r.knownAvailableTime ?? null,
        // ⚠️ 需求时点：后端**没有**这一位（PSA 表无该列）⇒ 晚到判不了
        needBy: null,
        late: null,
        commitmentStatus: r.commitmentStatus ?? null,
        allocationSequence: r.allocationSequence
      }
    })
    // ---- 需求节点：按需求聚合（不是逐笔 Allocation 相加）----
    // 「需」**行内就有**（同一需求在多笔分配上重复、组内实测恒定 ⇒ 取组内 max）
    //   ⇒ 订单口径还没回来时也能给真值（**不再显示 0**——0 是假数）。
    const selfAgg = aggregateDemands(rows)
    const demandNodes: PeggingDemandNode[] = []
    const seenDemand = new Set<string>()
    for (const seg of segments) {
      if (seenDemand.has(seg.demandKey)) continue
      seenDemand.add(seg.demandKey)
      const agg = orderAgg.get(seg.demandKey)
      if (!agg) {
        // 这一需求没取到订单口径全量 ⇒ 已承接/缺口都**不落数字**
        demandNodes.push({
          key: seg.demandKey,
          orderNo: seg.orderNo,
          orderType: seg.orderType,
          materialCode: seg.materialCode,
          demandQty: selfAgg.get(seg.demandKey)?.demandQty ?? 0,
          allocatedQty: null,
          gapQty: null,
          gapReliable: false,
          needBy: null,
          scopePending: demandScopePending
        })
        continue
      }
      demandNodes.push({
        key: seg.demandKey,
        orderNo: agg.orderNo,
        orderType: agg.orderType,
        materialCode: agg.materialCode,
        demandQty: agg.demandQty,
        allocatedQty: Number(agg.allocatedQty.toFixed(6)),
        // 口径不完整 ⇒ **不落数字**（跨口径相减出来的是假缺口）
        gapQty: Math.max(0, Number((agg.demandQty - agg.allocatedQty).toFixed(6))),
        gapReliable: true,
        needBy: null,
        scopePending: false
      })
    }
    // 晚到：判不出来就是判不出来（需求时点缺 ⇒ 恒 null）
    const judged = segments.filter((s) => s.late !== null)
    const lateState: 'known' | 'unknown' =
      judged.length === segments.length && segments.length > 0 ? 'known' : 'unknown'
    const lateCount = judged.filter((s) => s.late === true).length
    // 「需求厂 → 供给厂」对（去重；供给厂缺 ⇒ 显「未提供」，不拿需求厂顶替）
    const pairs: { demand: string; supply: string }[] = []
    for (const r of rows) {
      if (!r.demandFactoryCode) continue
      const pair = { demand: r.demandFactoryCode, supply: r.supplyFactoryCode ?? '未提供' }
      if (!pairs.some((p) => p.demand === pair.demand && p.supply === pair.supply)) pairs.push(pair)
    }
    // ---- 表格行（**需求级**：一行 = 一个需求被这一来源承接的情况）----
    // 同一需求的第二笔起不重复成行（「需要 / 已承接 / 缺口」本来就是需求级的量）。
    const firstAllocOf = new Map<string, PeggingTraceDto>()
    for (const r of rows) {
      const k = demandKeyOf(r)
      if (!firstAllocOf.has(k)) firstAllocOf.set(k, r)
    }
    const destRows: PeggingDestRow[] = demandNodes.map((d) => {
      const fa = firstAllocOf.get(d.key) ?? null
      // 需求级读面（`/demands`，R26 十列齐）为**权威**；trace 行回落。
      const oa = orderAgg.get(d.key) ?? null
      return {
        key: d.key,
        // ⚠️ 只取**真实单号**（根订单号 → MTS 指令号）；都没有就不落值
        //   （不拿内部订单 Id 顶给用户看）。
        rootOrderNo: fa?.rootOrderNo ?? fa?.rootInstructionNo ?? null,
        rootOrderId: fa?.rootOrderId ?? null,
        // 根订单 MTS 指令号（PI 侧定位键；需求级优先，trace 行回落）
        rootInstructionNo: oa?.rootInstructionNo ?? fa?.rootInstructionNo ?? null,
        orderType: d.orderType,
        materialCode: d.materialCode,
        materialName: fa?.materialName ?? null,
        uom: oa?.uom ?? fa?.uom ?? null,
        demandQty: d.demandQty,
        allocatedQty: d.allocatedQty,
        gapQty: d.gapQty,
        gapReliable: d.gapReliable,
        scopePending: d.scopePending,
        needBy: d.needBy,
        demandDueDate: oa?.demandDueDate ?? fa?.demandDueDate ?? null,
        // R27：值空 ⇒ 键省略 ⇒ null ⇒ 页面「未提供」（不拿客户交期顶替）
        promisedDate: oa?.promisedDate ?? fa?.promisedDate ?? null,
        firstAllocation: fa
      }
    })
    return {
      rows,
      segments,
      demandNodes,
      factoryPairs: pairs,
      lateState,
      lateCount,
      truncated,
      demandScopeComplete,
      demandScopePending,
      destRows,
      page: meta.page,
      pageSize: meta.pageSize,
      total: meta.total
    }
  }

  /* ===== actions ===== */
  async function loadVersions(): Promise<void> {
    versionsLoading.value = true
    try {
      versions.value = await scheduleApi.getVersions(100)
      // 默认取「域内当前生效版本」（复用订单页同一套挑选规则 = ACTIVE 锚表）：
      // 端点按时间倒序返回，最新一条常是 FAILED 的测试版 → 用户一进页面看到空版本，像系统坏了。
      // take 必须是 100：dev 实测最新 30 个版本里没有一条 ACTIVE（矩阵 §0.1：禁 MAX(PV)/MAX(Run) 选版）。
      planVersionId.value = pickDefaultVersion(versions.value)?.id ?? null
    } catch (err) {
      handleError(err)
    } finally {
      versionsLoading.value = false
    }
  }

  async function loadSummary(): Promise<void> {
    const id = planVersionId.value
    if (id == null) {
      summary.value = null
      return
    }
    summaryLoading.value = true
    try {
      summary.value = await peggingTraceApi.summary(id)
    } catch (err) {
      // 汇总失败不阻断列表：分布条整块给空态，列表照常查
      summary.value = null
      handleError(err)
    } finally {
      summaryLoading.value = false
    }
  }

  /**
   * 当前筛选条件（**不含翻页参数**）——列表端点、计数端点、供给清单端点**共用同一组参数**
   * ⇒ 三个口径天然一致（5号位 2026-12-01 复函 P07-R13：`/supplies` 与列表**同一 WHERE 单源**）。
   */
  function currentFilterParams(id: number): PeggingTraceQuery {
    return {
      planVersionId: id,
      materialCode: filterText(filter.value.materialCode).trim() || undefined,
      supplyType: filterText(filter.value.supplyType) || undefined,
      commitmentStatus: filterText(filter.value.commitmentStatus) || undefined,
      supplyDocumentNo: filterText(filter.value.supplyDocumentNo).trim() || undefined,
      orderNo: filterText(filter.value.orderNo).trim() || undefined,
      rootOrderId: orderScopeId.value ?? undefined,
      demandFactoryCode: filterText(filter.value.demandFactoryCode).trim() || undefined,
      supplyFactoryCode: filterText(filter.value.supplyFactoryCode).trim() || undefined,
      supplyDocumentType: filterText(filter.value.supplyDocumentType) || undefined,
      supplyWarehouseCode: filterText(filter.value.warehouseCode) || undefined
    }
  }

  async function loadList(resetPage = false): Promise<void> {
    const id = planVersionId.value
    if (id == null) {
      listReqSeq += 1
      list.value = []
      hasMore.value = false
      filteredTotal.value = null
      return
    }
    if (resetPage) pageIndex.value = 1
    loading.value = true
    error.value = null
    orderScopeTruncated.value = false
    // 请求序号：**只认最后一次请求的结果**。
    // 否则「刚打开页面还没加载完就点了来源卡片」时，先发的未筛选请求会后到，
    // 把后发的筛选结果盖掉 ⇒ 用户看到的是没筛选的行（2026-11-14 实看实测到）。
    const seq = ++listReqSeq
    try {
      const orderNo = filterText(filter.value.orderNo).trim()
      const orderId = orderScopeId.value
      const base = currentFilterParams(id)
      // 计数（5号位 2026-11-14 落码）：与列表同一条 WHERE ⇒ 筛选后的总条数拿得到真值。
      // 计数失败**不阻断列表**：拿不到就显示「本页 N 笔（总条数暂不可用）」，不编数。
      const countPromise = peggingTraceApi
        .count({ ...base, orderNo: orderNo || undefined, rootOrderId: orderId ?? undefined })
        .catch(() => null)
      // ① 订单口径（订单号模糊 / 根订单 ID 精确）：一次取满（后端上限 500），取满即提示可能未取全
      if (orderNo || orderId != null) {
        const [rows, total] = await Promise.all([
          peggingTraceApi.list({
            ...base,
            orderNo: orderNo || undefined,
            rootOrderId: orderId ?? undefined,
            skip: 0,
            take: ORDER_SCOPE_TAKE
          }),
          countPromise
        ])
        if (seq !== listReqSeq) return
        list.value = rows
        hasMore.value = false
        pageIndex.value = 1
        filteredTotal.value = total
        // 截断判定：有计数时按真值判（真总数 > 取回行数 ⇒ 真被截断）；没计数时退回「取满 500 条」
        orderScopeTruncated.value =
          total != null ? total > rows.length : rows.length >= ORDER_SCOPE_TAKE
        return
      }
      // ② 明细浏览：服务端分页
      const take = Math.min(pageSize.value, PAGE_SIZE_CAP)
      const fetchPage = (skip: number) => peggingTraceApi.list({ ...base, skip, take })
      const [rows, total] = await Promise.all([
        fetchPage((pageIndex.value - 1) * take),
        countPromise
      ])
      // 末页刚好满页时（总条数是每页条数的整数倍），再点「下一页」翻出来的是**空页** ——
      // 空页会被读成「没有符合筛选条件的分配记录」（不实情）⇒ 自动退回上一页，并标记已到末页。
      if (rows.length === 0 && pageIndex.value > 1) {
        pageIndex.value -= 1
        const retry = await fetchPage((pageIndex.value - 1) * take)
        if (seq !== listReqSeq) return
        list.value = retry
        hasMore.value = false
        filteredTotal.value = total
        return
      }
      if (seq !== listReqSeq) return
      list.value = rows
      hasMore.value = rows.length === take
      filteredTotal.value = total
    } catch (err) {
      if (seq !== listReqSeq) return
      list.value = []
      hasMore.value = false
      filteredTotal.value = null
      handleError(err)
    } finally {
      // 过期请求不改 loading：否则旧请求先结束会把 loading 提前清掉，
      // 新请求还在路上时页面已经显示「加载完成」。
      if (seq === listReqSeq) loading.value = false
    }
  }

  /**
   * 取**供给清单**（服务端归组；5号位 2026-12-01 复函 P07-R13）。
   *
   * ⚠️ 与 `loadList` 分开取：分页列表给「分配明细 / 订单齐套」用（服务端分页），
   *   供给清单是 Supply-first 主表（后端按来源归组、自己分页）。
   * ⚠️ 取数失败**不阻断**列表（供给清单取不到就空着，页面显示「未取到」）。
   */
  async function loadSupplyGroups(resetPage = false): Promise<void> {
    const id = planVersionId.value
    if (id == null) {
      supplyGroups.value = []
      supplyGroupTotal.value = null
      return
    }
    if (resetPage) supplyGroupPage.value = 1
    supplyGroupLoading.value = true
    supplyGroupError.value = null
    try {
      const base = currentFilterParams(id)
      const take = Math.min(supplyGroupPageSize.value, PAGE_SIZE_CAP)
      const res = await peggingTraceApi.supplies({
        ...base,
        skip: (supplyGroupPage.value - 1) * take,
        take
      })
      // ⚠️ **来源总数**：新构建的 `/supplies` 响应**自带 `total`**（R15 / Q3 定稿）
      //   ⇒ 不用再发一次 count；旧构建（裸数组、无 total）才回落 `/supplies/count`
      //   （两个端点同一 WHERE ⇒ 口径一致）。
      const total = res.total ?? (await peggingTraceApi.suppliesCount(base).catch(() => null))
      // 末页刚好满页时翻出来的是空页 ⇒ 退回上一页，不把空页读成「没有来源」。
      if (res.items.length === 0 && supplyGroupPage.value > 1) {
        supplyGroupPage.value -= 1
        const retry = await peggingTraceApi.supplies({
          ...base,
          skip: (supplyGroupPage.value - 1) * take,
          take
        })
        supplyGroups.value = retry.items.map((dto) => {
          const row = toGroupRow(dto)
          const detail = supplyDetails.value[row.key]
          const counts = supplyCounts.value[row.key]
          return { ...row, ...(counts ?? {}), ...(detail ? { detail, detailState: 'ready' } : {}) }
        })
        supplyGroupTotal.value = total
        return
      }
      supplyGroups.value = res.items.map((dto) => {
        const row = toGroupRow(dto)
        const detail = supplyDetails.value[row.key]
        const counts = supplyCounts.value[row.key]
        return { ...row, ...(counts ?? {}), ...(detail ? { detail, detailState: 'ready' } : {}) }
      })
      supplyGroupTotal.value = total
    } catch (err) {
      // ⚠️ 空表会被读成「这一版没有来源」⇒ 把原因摆出来（不是编数，是如实说取不到）
      supplyGroups.value = []
      supplyGroupTotal.value = null
      supplyGroupError.value =
        err instanceof ApiError
          ? `[${err.code}] ${err.message}`
          : ((err as Error)?.message ?? '供给清单取不到（端点超时或服务异常）')
    } finally {
      supplyGroupLoading.value = false
    }
    // 列表到手 ⇒ 把这一页可见行的四个计数补成真值（后台跑，不挡表格）
    void enrichVisibleCounts()
  }

  /**
   * **本页可见行的四个计数补真值**（2026-12-04 新增）
   *
   * ⚠️ 为什么要补：列表端点给的是**「没算」的 0**（见 `uncomputedCount`），
   *   真值只在**单来源查**（`/supplies?supplySourceKey=…&take=1`）里给得出来
   *   （dev 实测同一来源：需求 953 / 客户订单 550 / 生产指示 403 / 物料 1 种）。
   *   ⇒ 列表到手后对**本页可见的行**各补取一次 ⇒ 「承接去向」列能显示真数字，
   *     不用等用户逐行展开。
   *
   * ⚠️ **并发必须小（3）**：本仓有过「24 并发打满后端 ⇒ 页面跳 /500」的教训
   *   ⇒ 这里按 3 个一批顺序跑；单次失败静默（取不到就留在「点开查看」，不编数、不报错）。
   */
  async function enrichVisibleCounts(): Promise<void> {
    const keys = supplyGroups.value.filter((g) => g.allocationCount > 0).map((g) => g.key)
    const CONCURRENCY = 3
    for (let i = 0; i < keys.length; i += CONCURRENCY) {
      await Promise.all(keys.slice(i, i + CONCURRENCY).map((k) => loadSupplySourceCounts(k)))
    }
  }

  /**
   * **订单口径**的取数缓存（同版本同订单只取一次）。
   *
   * ⚠️ 缓存键带 `planVersionId` ⇒ 换版本自然失效，不用手动清。
   */
  const orderScopeCache = new Map<string, { rows: PeggingTraceDto[]; truncated: boolean }>()

  /**
   * **物料口径**的取数缓存（同版本同物料只取一次）。
   *
   * ⚠️ 这是跨来源口径的**快路径**：一个物料在所有来源的分配一次取回 ⇒
   *   按 (根订单, 物料) 归并即得「已承接 / 缺口」。
   */
  const materialScopeCache = new Map<string, { rows: PeggingTraceDto[]; truncated: boolean }>()

  /**
   * 按**物料**取回它跨**所有来源**的全部分配（分页取，取满上限 ⇒ 判为不完整）。
   *
   * ⚠️ dev 实测（2026-12-01）：`materialCode` 过滤是**精确匹配**（取回 500 行里 0 行异码），
   *   500 行约 1.3s；按 (根订单, 物料) 归并的结果与「逐订单取」口径**完全一致**。
   */
  async function loadMaterialScopeRows(
    id: number,
    materialCode: string
  ): Promise<{ rows: PeggingTraceDto[]; truncated: boolean }> {
    const cacheKey = `${id}|${materialCode}`
    const cached = materialScopeCache.get(cacheKey)
    if (cached) return cached
    let got: { rows: PeggingTraceDto[]; truncated: boolean }
    try {
      const total = await peggingTraceApi.count({ planVersionId: id, materialCode })
      const pages = Math.min(
        Math.max(1, Math.ceil(total / MATERIAL_SCOPE_TAKE)),
        MATERIAL_SCOPE_MAX_PAGES
      )
      const all: PeggingTraceDto[] = []
      for (let i = 0; i < pages; i += 1) {
        const part = await peggingTraceApi.list({
          planVersionId: id,
          materialCode,
          skip: i * MATERIAL_SCOPE_TAKE,
          take: MATERIAL_SCOPE_TAKE
        })
        all.push(...part)
        if (part.length < MATERIAL_SCOPE_TAKE) break
      }
      // 取不满 count ⇒ 口径不完整（宁可不给数，也不给偏小的假缺口）
      got = { rows: all, truncated: all.length < total }
    } catch {
      got = { rows: [], truncated: true }
    }
    materialScopeCache.set(cacheKey, got)
    return got
  }

  /**
   * 需求级「已承接 / 缺口」要**跨来源**才准 ⇒ 对这一来源涉及的订单
   * **按订单口径再取一次**（根订单 Id 精确优先，兜底根订单号）。
   *
   * ⚠️ 取不全（订单过多 / 请求失败 / 取满 500 行）⇒ 该需求**不落**「已承接 / 缺口」数字。
   */
  async function loadOrderScopeAgg(
    rows: PeggingTraceDto[],
    id: number
  ): Promise<{ agg: Map<string, DemandAgg>; complete: boolean }> {
    const keys = new Map<string, { id: number | null; no: string | null }>()
    for (const r of rows) {
      const k =
        r.rootOrderId != null
          ? `id:${r.rootOrderId}`
          : r.rootOrderNo != null
            ? `no:${r.rootOrderNo}`
            : ''
      if (!k || keys.has(k)) continue
      keys.set(k, { id: r.rootOrderId ?? null, no: r.rootOrderNo ?? null })
    }
    const all = [...keys.entries()]
    // 订单太多 ⇒ 不再逐个取（一次展开打十几个请求）⇒ 超出部分**不落**缺口数字。
    const capped = all.length > ORDER_SCOPE_ORDER_CAP
    const use = capped ? all.slice(0, ORDER_SCOPE_ORDER_CAP) : all
    const agg = new Map<string, DemandAgg>()
    let complete = !capped
    for (const [k, ref] of use) {
      const cacheKey = `${id}|${k}`
      let got = orderScopeCache.get(cacheKey)
      if (!got) {
        try {
          const r = await peggingTraceApi.list({
            planVersionId: id,
            ...(ref.id != null ? { rootOrderId: ref.id } : { orderNo: ref.no ?? undefined }),
            skip: 0,
            take: ORDER_SCOPE_TAKE
          })
          got = { rows: r, truncated: r.length >= ORDER_SCOPE_TAKE }
          orderScopeCache.set(cacheKey, got)
        } catch {
          // 取不到 ⇒ 这一需求不落缺口数字（不编）
          got = { rows: [], truncated: true }
        }
      }
      if (got.truncated) {
        // 这一订单的分配**没取全**（取满 500 行 / 请求失败）⇒ 它的「已承接」会偏小
        //   ⇒ **不落数字**（宁可不显示，不显示偏小的假缺口）。
        complete = false
        continue
      }
      for (const [dk, d] of aggregateDemands(got.rows)) agg.set(dk, d)
    }
    return { agg, complete }
  }

  /**
   * **跨来源口径**（需求级「已承接 / 缺口」）的两步取数。
   *
   * ---- ① 物料批量（快路径，2026-12-01 新增）----
   *   一个物料在**所有来源**的分配一次取回 ⇒ 按 (根订单, 物料) 归并即得跨来源已承接。
   *   dev 实测：按 `materialCode` 取 500 行约 1.3s（`rootOrderId` 无索引，逐订单取每单 2.3s）
   *   ⇒ 一页 10 条需求的补齐时间从 ~23s 降到 ~2～5s。
   * ---- ② 逐订单兜底 ----
   *   物料口径取不全（跨来源超过 4 页 = 2000 行）时，这部分需求改走逐订单取
   *   （上限 `ORDER_SCOPE_ORDER_CAP` 单 ⇒ 取不全就不落数字）。
   */
  async function loadCrossSourceAgg(
    rows: PeggingTraceDto[],
    id: number
  ): Promise<{ agg: Map<string, DemandAgg>; complete: boolean }> {
    const agg = new Map<string, DemandAgg>()
    const covered = new Set<string>()
    const materials = [...new Set(rows.map((r) => r.materialCode).filter(Boolean))]
    for (const mat of materials) {
      const got = await loadMaterialScopeRows(id, mat)
      if (got.truncated) continue // 这一物料口径不完整 ⇒ 交给 ②
      for (const [dk, d] of aggregateDemands(got.rows)) {
        agg.set(dk, d)
        covered.add(dk)
      }
    }
    const rest = rows.filter((r) => !covered.has(demandKeyOf(r)))
    if (!rest.length) return { agg, complete: true }
    const orderAgg = await loadOrderScopeAgg(rest, id)
    for (const [dk, d] of orderAgg.agg) agg.set(dk, d)
    return { agg, complete: orderAgg.complete }
  }

  /**
   * **需求级读面**（5号位 2026-12-01 复函 **R21-③** ＋ 运行侧回执 §四 **Q6**）：
   * 展开一个来源时**一次**批量取回这些根订单的需求级真值。
   *
   * ⚠️ **为什么取代「逐单补齐」**：
   *   逐单取（`rootOrderId` 无索引）实测 **2.34s/单** ⇒ 12 单 ≈ **28s**；
   *   后端把根订单拆成 `IN @RootOrderIds` 一次聚合：**12 单 181ms**（生产库实测）。
   *
   * ⚠️ **口径**：后端按**全 PV 同条件**聚合（不是窗口截断）⇒ `coverageComplete=true`
   *   时「已承接 / 缺口」是**真值**，页面不必再写「口径不完整」。
   * ⚠️ **零承接需求读不出来**（R21-③b）：PSA 只有「已分配」的行 ⇒ 需求全域待 0号位 裁 Demand 实体。
   * ⚠️ **端点没部署时抛错**（dev 旧构建 404）⇒ 调用方**回落**到旧路径，不让页面空表。
   */
  async function loadDemandScopeAgg(
    rows: PeggingTraceDto[],
    id: number
  ): Promise<{ agg: Map<string, DemandAgg>; complete: boolean }> {
    const ids = [...new Set(rows.map((r) => r.rootOrderId).filter((v) => v != null))] as number[]
    const agg = new Map<string, DemandAgg>()
    // ⚠️ 有行的根订单号缺 ⇒ 这一部分需求拿不到真值 ⇒ 口径不完整（不落假缺口）
    let complete = ids.length > 0 && ids.length === new Set(rows.map((r) => r.rootOrderId)).size
    if (!ids.length) return { agg, complete: false }
    let skip = 0
    let fetched = 0
    let total: number | null = null
    for (let page = 0; page < DEMAND_SCOPE_MAX_PAGES; page += 1) {
      const res = await peggingTraceApi.demands({
        planVersionId: id,
        rootOrderIds: ids.join(','),
        skip,
        take: DEMAND_SCOPE_TAKE
      })
      total = res.total ?? total
      for (const d of res.items) {
        if (d.rootOrderId == null) continue
        if (d.coverageComplete === false) complete = false
        agg.set(`id:${d.rootOrderId}|${d.materialCode}`, {
          orderNo: d.rootOrderNo ?? String(d.rootOrderId),
          orderType: d.orderType ?? null,
          materialCode: d.materialCode,
          // 后端算式纪律：demandQty＝MAX（同需求在多笔分配上重复，**不可求和**）
          demandQty: Number(d.demandQty ?? 0),
          // allocatedQtySum＝SUM（跨来源已承接合计）
          allocatedQty: Number(d.allocatedQtySum ?? 0),
          // ---- 需求级四键（R26 随行下发；需求级读面为**权威**）----
          uom: d.uom ?? null,
          rootInstructionNo: d.rootInstructionNo ?? null,
          demandDueDate: d.demandDueDate ?? null,
          // R27：字段随行但 `[Order].PromisedDate` 全 PV 空 ⇒ 值空 ⇒ 键省略 ⇒ null
          promisedDate: d.promisedDate ?? null
        })
      }
      fetched += res.items.length
      skip += res.items.length
      if (!res.items.length) break
      if (total != null && fetched >= total) break
      if (res.items.length < DEMAND_SCOPE_TAKE) break
    }
    // 取不满（页数用尽 / 总数未知）⇒ 口径不完整 ⇒ 该部分不落「已承接 / 缺口」数字
    if (total != null && fetched < total) complete = false
    return { agg, complete }
  }

  /**
   * **按来源补取「承接去向」四个计数**（R5=b；5号位 2026-12-03 回执 §八 方案 b）
   *
   * ⚠️ 方案 b 下 `/supplies` 列表端点**不再带 4 个 COUNT DISTINCT**（响应**键位保留、值为 null**）
   *   ⇒ 列表行显「点开查看」；真值走**来源下钻通道**：同样的 `/supplies` 端点带
   *   `supplySourceKey`（服务端把键分解成 类型/厂/(单号或物料) 三参后**按单个来源**算，
   *   5号位实测 0.17～0.20s）⇒ 列表回到 1.9s、下钻仍是快路径。
   * ⚠️ **后端未落 b 时这条通道返回的仍是 null** ⇒ 这里一个键都不装（页面继续显「点开查看」），
   *   **绝不**拿前端自己数出来的数顶替（前端只有一份来源口径＝后端那份）。
   */
  async function loadSupplySourceCounts(key: string): Promise<void> {
    const id = planVersionId.value
    if (id == null) return
    const row = supplyGroups.value.find((g) => g.key === key)
    if (!row) return
    // 四个数都在 ⇒ 不需要补取（后端还没落 b 时就走这条 ⇒ 不发多余请求）
    if (
      row.demandCount != null &&
      row.salesOrderCount != null &&
      row.piOrderCount != null &&
      row.materialCount != null
    ) {
      return
    }
    if (supplyCountsFetching.has(key)) return
    supplyCountsFetching.add(key)
    try {
      const res = await peggingTraceApi.supplies({
        ...currentFilterParams(id),
        supplySourceKey: key,
        skip: 0,
        take: 1
      })
      const dto = res.items?.[0]
      if (!dto) return
      // 只装**后端给了值**的键（null 一律不装 ⇒ 不覆盖列表里已有的真值）
      const patch: SupplyCounts = {}
      if (dto.demandCount != null) patch.demandCount = dto.demandCount
      if (dto.salesOrderCount != null) patch.salesOrderCount = dto.salesOrderCount
      if (dto.piOrderCount != null) patch.piOrderCount = dto.piOrderCount
      if (dto.materialCount != null) patch.materialCount = dto.materialCount
      if (!Object.keys(patch).length) return
      supplyCounts.value = {
        ...supplyCounts.value,
        [key]: { ...supplyCounts.value[key], ...patch }
      }
      supplyGroups.value = supplyGroups.value.map((g) => (g.key === key ? { ...g, ...patch } : g))
    } catch {
      // 取不到就保持原样（页面显「点开查看」；不编数、不报错）
    } finally {
      supplyCountsFetching.delete(key)
    }
  }

  /**
   * 展开一个来源 ⇒ 按**来源键下钻**取这一来源的**这一页**分配（5号位 P07-R13 落码）。
   *
   * ⚠️ 服务端把键分解为 类型/厂/(单号或物料) 三参再查（索引友好，实测 0.17～0.20s）
   *   ⇒ **对库存类也成立**（库存类没有单据号，但有 `MAT:` 键）。
   *
   * ---- 服务端分页（2026-12-01 用户拍板「这个表格也用分页方式」）----
   *   dev 实测：`skip`/`take` 在来源下钻上**生效**（10 页 × 100 覆盖全部 953 行、无重复、
   *   按 AllocationSequence 单调），`count` 端点**认 `supplySourceKey`** ⇒ 总数是真值
   *   ⇒ 表格能真的翻到最后一页（不再是「一次取满 500 行，可能没列全」）。
   *
   * ---- 两阶段出数（口径不变，只改出数顺序）----
   *   阶段一：下钻列表 ⇒ 需求「需」先出来（dev 实测一页 20 行约 0.1s）；
   *   阶段二：**跨来源口径**补齐「已承接 / 缺口」⇒ 后台跑，拿到就回填。
   *   ⚠️ 2026-12-01（本轮七）：阶段二优先走**需求级读面 `/demands`**（批量 rootOrderIds，
   *     12 单一次 181ms）；端点不可用时回落「物料批量 → 逐订单兜底」。
   */
  async function loadSupplySourceDetail(key: string, page?: number): Promise<void> {
    const id = planVersionId.value
    if (id == null) return
    if (supplyDetailStates.value[key] === 'loading') return
    // R5=b：列表没带四个计数 ⇒ 展开时按来源补取（不阻塞明细本身）
    void loadSupplySourceCounts(key)
    const p = Math.max(1, page ?? supplyDetailPages.value[key] ?? 1)
    const size = supplyDetailPageSizes.value[key] ?? SUPPLY_DETAIL_PAGE_SIZE
    supplyDetailStates.value = { ...supplyDetailStates.value, [key]: 'loading' }
    try {
      const [rows, total] = await Promise.all([
        peggingTraceApi.list({
          planVersionId: id,
          supplySourceKey: key,
          skip: (p - 1) * size,
          take: Math.min(size, SUPPLY_SOURCE_TAKE)
        }),
        // 总数（真值）：count 端点认 `supplySourceKey`（dev 实测 953 与 supplies 的 allocationCount 一致）
        peggingTraceApi.count({ planVersionId: id, supplySourceKey: key }).catch(() => null)
      ])
      supplyDetailPages.value = { ...supplyDetailPages.value, [key]: p }
      supplyDetailPageSizes.value = { ...supplyDetailPageSizes.value, [key]: size }
      supplyDetailTotals.value = { ...supplyDetailTotals.value, [key]: total }
      const meta = { page: p, pageSize: size, total }
      // ---- 阶段一：需求「需」先出来（「已承接 / 缺口」暂显「正在补齐订单口径」）----
      applySupplyDetail(key, buildSupplyDetail(rows, false, false, new Map(), true, meta))
      // ---- 阶段二：跨来源口径后台补齐（拿不到就停在「口径不完整」，不编数）----
      //   ⚠️ 2026-12-01（本轮七）：优先走**需求级读面** `/demands` 的**批量 `rootOrderIds`**
      //     （12 单一次 181ms；对照逐单 2.34s × 12 ≈ 28s）；
      //     端点未部署（dev 旧构建 404）⇒ **回落**旧的「物料批量 → 逐订单兜底」路径。
      void loadDemandScopeAgg(rows, id)
        .then(({ agg, complete }) => {
          applySupplyDetail(key, buildSupplyDetail(rows, false, complete, agg, false, meta))
        })
        .catch(() =>
          loadCrossSourceAgg(rows, id)
            .then(({ agg, complete }) => {
              applySupplyDetail(key, buildSupplyDetail(rows, false, complete, agg, false, meta))
            })
            .catch(() => {
              applySupplyDetail(key, buildSupplyDetail(rows, false, false, new Map(), false, meta))
            })
        )
    } catch {
      supplyDetailStates.value = { ...supplyDetailStates.value, [key]: 'failed' }
    }
  }

  /** 展开行表格翻页（服务端分页） */
  async function setSupplyDetailPage(key: string, page: number): Promise<void> {
    if (!Number.isFinite(page) || page < 1) return
    supplyDetailPages.value = { ...supplyDetailPages.value, [key]: page }
    await loadSupplySourceDetail(key, page)
  }

  /** 展开行表格换每页条数（回第 1 页重取） */
  async function setSupplyDetailPageSize(key: string, size: number): Promise<void> {
    if (!Number.isFinite(size) || size < 1) return
    supplyDetailPageSizes.value = { ...supplyDetailPageSizes.value, [key]: size }
    supplyDetailPages.value = { ...supplyDetailPages.value, [key]: 1 }
    await loadSupplySourceDetail(key, 1)
  }

  /** 把这一来源的明细挂进 store（阶段一 / 阶段二共用） */
  function applySupplyDetail(key: string, detail: PeggingSupplyDetail): void {
    supplyDetails.value = { ...supplyDetails.value, [key]: detail }
    supplyDetailStates.value = { ...supplyDetailStates.value, [key]: 'ready' }
    // 主表那一行同步挂上明细（展开行直接读，不用二次查找）
    supplyGroups.value = supplyGroups.value.map((g) =>
      g.key === key ? { ...g, detail, detailState: 'ready' } : g
    )
  }

  /** 切版本：清筛选、回第 1 页、重取汇总与列表 */
  async function setPlanVersion(id: number): Promise<void> {
    if (!Number.isFinite(id) || id <= 0) return
    planVersionId.value = id
    resetFilterState()
    pageIndex.value = 1
    supplyGroupPage.value = 1
    supplyDetails.value = {}
    supplyDetailStates.value = {}
    supplyDetailPages.value = {}
    supplyDetailPageSizes.value = {}
    supplyDetailTotals.value = {}
    supplyCounts.value = {}
    orderScopeCache.clear()
    materialScopeCache.clear()
    await Promise.all([loadSummary(), loadList(), loadSupplyGroups(true)])
  }

  function resetFilterState(): void {
    filter.value = {
      orderNo: '',
      rootOrderId: '',
      materialCode: '',
      supplyDocumentNo: '',
      supplyType: '',
      commitmentStatus: '',
      demandFactoryCode: '',
      supplyFactoryCode: '',
      supplyDocumentType: '',
      warehouseCode: ''
    }
  }

  /** 筛选生效：回第 1 页重取（分配明细 + 供给清单一起重取） */
  async function applyFilter(): Promise<void> {
    supplyGroupPage.value = 1
    await Promise.all([loadList(true), loadSupplyGroups(true)])
  }

  /** 点供给来源卡片：同一个来源再点一次 = 取消该筛选 */
  async function toggleSupplyType(supplyType: string): Promise<void> {
    filter.value.supplyType = filter.value.supplyType === supplyType ? '' : supplyType
    await loadList(true)
  }

  async function resetFilter(): Promise<void> {
    resetFilterState()
    await Promise.all([loadList(true), loadSupplyGroups(true)])
  }

  /** 供给清单翻页（服务端分页） */
  async function nextSupplyGroupPage(): Promise<void> {
    const total = supplyGroupTotal.value
    if (total != null) {
      const maxPage = Math.ceil(total / Math.min(supplyGroupPageSize.value, PAGE_SIZE_CAP))
      if (supplyGroupPage.value >= maxPage) return
    }
    supplyGroupPage.value += 1
    await loadSupplyGroups()
  }

  async function prevSupplyGroupPage(): Promise<void> {
    if (supplyGroupPage.value <= 1) return
    supplyGroupPage.value -= 1
    await loadSupplyGroups()
  }

  async function setPageSize(size: number): Promise<void> {
    pageSize.value = size
    await loadList(true)
  }

  async function nextPage(): Promise<void> {
    if (!hasMore.value) return
    pageIndex.value += 1
    await loadList()
  }

  async function prevPage(): Promise<void> {
    if (pageIndex.value <= 1) return
    pageIndex.value -= 1
    await loadList()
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
    listReqSeq += 1
    versions.value = []
    planVersionId.value = null
    summary.value = null
    list.value = []
    supplyGroups.value = []
    supplyGroupTotal.value = null
    supplyGroupError.value = null
    supplyGroupPage.value = 1
    supplyDetails.value = {}
    supplyDetailStates.value = {}
    supplyDetailPages.value = {}
    supplyDetailPageSizes.value = {}
    supplyDetailTotals.value = {}
    supplyCounts.value = {}
    orderScopeCache.clear()
    materialScopeCache.clear()
    error.value = null
    pageIndex.value = 1
    hasMore.value = false
    filteredTotal.value = null
    orderScopeTruncated.value = false
  }

  return {
    // state
    versions,
    planVersionId,
    versionsLoading,
    summary,
    summaryLoading,
    list,
    loading,
    error,
    supplyGroups,
    supplyGroupTotal,
    supplyGroupPage,
    supplyGroupPageSize,
    supplyGroupMaxPage,
    supplyGroupLoading,
    supplyGroupError,
    supplyDetails,
    supplyDetailStates,
    supplyDetailPages,
    supplyDetailPageSizes,
    supplyDetailTotals,
    filter,
    pageIndex,
    pageSize,
    hasMore,
    filteredTotal,
    orderScopeTruncated,
    // getters
    currentVersion,
    hasFilter,
    isOrderScope,
    orderScopeId,
    totalAllocations,
    totalPages,
    supplyTypeOptions,
    commitmentOptions,
    groupRows,
    hasIncompleteGapScope,
    // actions
    loadVersions,
    loadSummary,
    loadList,
    loadSupplyGroups,
    loadSupplySourceDetail,
    setSupplyDetailPage,
    setSupplyDetailPageSize,
    setPlanVersion,
    applyFilter,
    toggleSupplyType,
    resetFilter,
    setPageSize,
    nextPage,
    prevPage,
    nextSupplyGroupPage,
    prevSupplyGroupPage,
    reset
  }
})
