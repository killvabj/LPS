<script setup lang="ts">
/**
 * APS V1 4号位 — 订单/需求计划（页面 2）
 *
 * 2026-12-09（**深链「去订单列表」带的 `?orderNo=` 被丢弃**· 用户报「地址栏有订单号，列表却不是这个订单」）：
 *   - **现象**：从「异常与原因解释」页点「去订单列表」过来，地址栏是 `?orderNo=P14959627`，
 *     列表却是该版本的全量（近期订单窗口 74884 条），**那一单根本没被筛出来**。
 *   - **根因**：本页**只读 `route.query.planVersionId`**，从不读 `route.query.orderNo`
 *     ⇒ 解释页那三条链接（`src/store/modules/aps/explanation.ts` 三处「去订单列表」）的参数被整段丢弃。
 *   - **处置**：挂载时（**无快照那一支**）读 `route.query.orderNo` ⇒ **落成可见的订单号筛选**
 *     （订单号框有值、「已选条件」出标签）⇒ 不再是「地址栏有、页面不认」。
 *     口径同 P11 供给追溯页的 `applyUrlFilter()`（本页此前没有这一层）。
 *   - ⚠️ **深链一律不套默认交期窗口**（按「交货日期不限」查）：那一单的交期可能落在窗口外
 *     （P14959627 交期 2025-09-13）⇒ 套了窗口就是 0 条 ⇒ 又是「看不到那一单」。
 *   - 后端零改动；解释页那三条链接补 `planVersionId`（同一版里的那一单 ⇒ 链接自洽）。
 *
 * 2026-12-09（**用户报「我没搜这个订单号，列表却只剩这一单」· 实看复现 ⇒ 修「看不见的暗条件」**）：
 *   - **现象**：订单列表只剩 1 条（用户没在搜它），筛选框却是空的、「已选条件」也是空的
 *     ⇒ 页面看着没筛，后台却还按某个订单号筛着。
 *   - **根因**：本页**组件重新挂载**时（切去别的页再回来、或路由 query 变化触发
 *     `<component :key="route.fullPath">` 重建）⇒ 页面上的**筛选输入框是本地 ref，已重置为空**；
 *     而 `aps.order` 的 `query` 是**应用级**的（切页不重置）⇒ 里面还留着上一轮的
 *     `orderNo` / `productionInstructionNo` ⇒ 变成**看不见的暗条件**。
 *     实看复现（`scripts/check-p02-stale-filter.mjs`）：搜 P14959627 → 切到甘特再回本页
 *     ⇒ 请求里仍带 `orderNo=P14959627`，而订单号框是空的。
 *   - **处置**：**没有「上一个 P02 筛选位置」快照时，挂载先把 store 里残留的筛选清掉**
 *     （`orderStore.clearFilter()`）再落默认交期区间 ⇒ 页面可见状态与后台查询永远一致。
 *     从 P03 回来的那条路径**照旧**按快照还原（筛选框与条件一起回来，本来就一致）。
 *   - 后端零改动。
 *
 * 2026-12-08（**依据 5号位 2026-12-08《执行批数量列三问答毕…》Q1/Q2/Q3**，后端零改动）：
 *   - **Q1 产生条件**（后端代码判据原文 `!demand.IsContinuation && !demand.NoSplitMerge`）：
 *     只有**本轮新排、允许拆合**的需求会拿到执行批身份；**跨版本已在执行的连续份额**
 *     （上版滚存、开工中）按裁决**不拆不合** ⇒ **恒无双键**
 *     ⇒ 那些行**没有「整批」这个概念，不是漏数**。
 *   - ⇒ 本页「生产任务」表的「执行批数量」列：**空值行补悬停**（原先只有列头一句，
 *     读到「未提供」的人无从判断是漏数还是按设计没有）；
 *     **列头 title 换成共用文案**（P05 清单与本页同源，见 `src/constants/apsExecutionBatch.ts`）。
 *   - **Q2 键语义补两个精确点**：① 该值＝**整批需求净产出量**（≠本行这一道工序的数量；
 *     行量含良率放大，良率<100% 时本行**大于**批净量）；② 归组粒度＝**批键 × Stage**
 *     ⇒ **不跨订单、不跨 Stage**（同批同 Stage 的多道工序行共享同键同量）。
 *     ⇒ 页脚说明同步更正。
 *   - **Q3 默认排序**：**不改**（计划开始升序是冻结契约）⇒ 本页无排序项，**零改动**。
 *
 * 2026-12-07（**后端补键 ⇒「晚到」回补显示**，依据 5号位 2026-12-07《复4号位-R1晚到已补键走甲口径
 *   supplyLateCount 与 Undetermined 双键_R2树节点仓码仓名已投影同字典_Q2Q3Q4收讫…》§一 R1，
 *   落码 r14807/r14808；dev 实测 PV 999725：O20427252 ⇒ late=0/undet=2、P16548960 ⇒ 0/0、
 *   无承接行的单**两键都不出**）：
 *   - **「供给问题概要」格回补「晚到」行**：读 `supplyLateCount`（晚到行数）＋
 *     **`supplyLateUndeterminedCount`（待定行数）**，口径＝甲（承接行 `ETA` vs A34 需用日）。
 *   - ⚠️ **两键并读（后端明令）**：`late=0` 且 `undet>0` 时**只显「晚到 0」＝把不可判定说成准时**
 *     ⇒ 待定数必须一起显（「晚到 0（待定 2）」）。
 *   - ⚠️ **两键都不出＝该订单无承接行**（≠ 0）⇒ 显「晚到 未提供」（不拿 0 顶替）。
 *   - ⚠️ **本条推翻了同日早些时候「晚到整行撤除」的处置**：那时的前提是「后端没这个键」，
 *     现在键已落且有值 ⇒ 按真值显示。
 *
 * 2026-12-07（**用户指令「这两列呢」＋「为啥晚到未提供，是否需要显示出来」＋「来源仓库没提供为啥」**）：
 *   - **「生产任务」表的「关键路径」「锁定」两列整块撤除**（用户圈了这两列问「这两列呢」）：
 *     dev 实测（8 个 ACTIVE 版本、5000+ 任务抽样，含按 id 倒序）`isCriticalPath=true` 与
 *     `isLocked=true` **全库 0 条**（两键恒在，是 `false` 不是缺键）；
 *     `isLocked` 写侧**硬编码 `false`**（`PeggingOrchestrator.cs:3344/3593`）⇒ 人工保护/锁定能力
 *     整体后移 V1.1 ⇒ 该列永远「未启用」；关键路径求解器是真的（1号位 `CriticalPathCalculator`）
 *     但当前库里没有真值 ⇒ 该列永远「否」⇒ **决策价值为零** ⇒ 撤列
 *     （同甘特 P05 清单「不渲染该列」的既有裁决；甘特 P06 任务详情仍保留关键路径三态，信息不丢）。
 *     相应地撤掉页脚说明里那两行（原文讲的是这两列的意思）。
 *   - **「供给问题概要」里写死的「晚到 未提供（需用日无源）」整行撤除**：
 *     后端订单列表行级摘要**没有晚到这个键**（`OrderListItemDto` 只有 supplyGapCount/supplyGapQty，
 *     后端自注「晚到无源 ⇒ 不出键」，`OrderQueryRepository.cs:316-317`）⇒ 前端每行摆一条
 *     **永远算不出来**的数（同「最早 NeedBy」整列撤除的先例）⇒ 撤掉；后端补键后再按真值显示。
 *     ⚠️ 后端不出的**前提在新版本已不成立**（实测 PV 999725：承诺状态全 COMMITTED、采购在途行有
 *     ETA/已知可用时间）⇒ 已就此出函请后端复核并补键（2026-12-07 回执 §一）。
 *     ⇒ **已被本文件头上一条取代**：后端 12-07 已补两键 ⇒ 晚到按真值回补显示。
 *   - **「供应承接」表的「来源仓库」改为优先用承接行自带的仓码/仓名**：
 *     ⚠️ 原口径（D1，2026-11-20）的前提「PSA `supplyWarehouseCode` 全 0 填充」**已过期** ——
 *     后端后来把仓码/仓名写进了承接行并投影到 `OrderPeggingDto`（r14589/r14590/r14592），
 *     dev 实测新版本承接行 35/35 行都有真实仓码与仓名（库存类 33 行、在途 2 行）。
 *     而前端自己拼的兜底（供给事实行）**只覆盖「采购在途」一类来源**（库存/在制/跨厂 0 行）
 *     ⇒ 库存类供给**永远**显「未提供」⇒ 不能当主路径。
 *     ⇒ 现在的顺序：① 承接行自带的仓 → ② 供给事实行（兜底，老版本 PV 承接行没带仓码时）→ ③ 未提供。
 *
 * 2026-12-07（**用户指令：订单详情抽屉「供应承接」表四处改**）：
 *   - **标题**「Pegging 供应承接」→「**供应承接**」（Pegging＝后端表名 `PeggingSupplyAllocation`，
 *     不是工厂用户说的话）。
 *   - **「ETA」列撤除**：它**不是**「人工到货时间」——人工到货时间是 `ProcurementManualEtaOverride.ManualEta`
 *     （人工覆盖值；2号位算 Effective ETA ＝ 人工 ?? ERP ?? 放行日＋默认LT）；
 *     PSA 上的 `ETA` ＝**原预计到达时间**（ERP 口径）。
 *     ⚠️ 死列：5号位 2026-12-02 核实 `PeggingSupplyAllocation.ETA` 全表 **0/4,058,382**；
 *     2026-12-07 dev 实测本单 9 行、P07 样本 100 行皆空 ⇒ 渲染出来永远是一格「—」。
 *   - **「供应方式」列撤除**：PSA `SupplyMode` 实测**全 null**；且**值域对不上**
 *     （PSA 实体＝STAGE_HANDOFF／INTER_FACTORY_ORDER／PURCHASE_IN_TRANSIT，
 *      前端 `SUPPLY_MODE_LABELS` 备的是 MAKE／PURCHASE／OUTSOURCE）⇒ 将来后端给值会显英文码。
 *     工厂用户要判断的「从哪来、够不够」已由「来源类型／来源工厂／来源仓库／承接数量」覆盖。
 *   - **「履约承诺」列改显中文**（`commitmentStatusLabel`：COMMITTED→已承诺／CONFIRMED→已确认／
 *     ESTIMATED→估算／NOT_COMMITTED→未承诺／缺键→未提供）。
 *     ⚠️ **缺键 ≠ 未承诺**（后端护栏语义表）⇒ 缺省用「未提供」，不许解释成「未承诺」。
 *   - **「可用时间」列保留**：它**有真值**（`KnownAvailableTime`，本次分配可用时间；
 *     P07 供给追溯样本 100 行里 4 行有值，仅 PIPELINE 在途子集有）⇒ 不是死列，删了会丢信息。
 *
 * 2026-12-07（**用户指令：订单详情抽屉里「生产任务」表两处改**）：
 *   - **「工序」列尾部那段「Seq N」撤除**（原 `Seq {{ row.operationSeq }}`）：
 *     工厂用户看的是「哪道工序」；工序序数对本单判断没有作用 ⇒ 不占位、不显示。
 *     ⚠️ DTO 键 `operationSeq` **仍在**（甘特页仍在用），本处只是不显示。
 *   - **「开始」「结束」两列补年份**：原用 `formatUtcMonthDayHM`（`MM-DD HH:mm`，无年份）
 *     ⇒ 改 `formatUtcDateTime`（`YYYY-MM-DD HH:mm`）。
 *     ⚠️ 原口径的坑：跨年排产时「12-28 → 01-05」看不出是**跨年**。
 *     ⇒ 相应地从 import 里去掉不再使用的 `formatUtcMonthDayHM`（本页其余两处用的是
 *     `formatUtcMonthDay`／`formatUtcDate`，**不受影响**）。
 *
 * 2026-12-03：**计划版本可见性门**（依据 5号位 2026-12-03《P02 只读池化入口已上线，请复验四发并发…
 *   预期 13.6 降至 4.2～4.5…》§五，PV 可见性门 r14678）：
 *   - 后端对**非 ACTIVE/ARCHIVED** 的计划版本，P02 四端点（列表 / summary / delivery-kpi / facets）
 *     返 **409 + 原因**（如「计划版本正在生成（BUILDING），暂不可查看」），**不再返回半截数据**。
 *   - ⇒ 页面上新增 `versionBlockedNotice`：**照后端 message 原文**说明「这一版当前读不了」，
 *     **不做成「加载失败」**、不弹错误 toast、**不自动重试**（重试只是把同一版再拒一次）。
 *   - ⚠️ 原来按状态说的「FAILED/Computing/BUILDING ⇒ 订单都显示成未排产」**已经不成立**
 *     （后端显式拒读，页面读不到订单）⇒ 可见性门生效时让位给新提示。
 *   - 新增「候选版本（CANDIDATE）算完待确认」状态提示（该状态此前无任何页内说明）。
 *   - ⚠️ 后端**只盖 P02 四端点**：`/{id}` 详情、`/{id}/tree`、`/pool`、BOM 结构、Stage 表**未加门**。
 *
 * 2026-12-02：**订单详情「生产任务」表按 5号位 回执补列与改口径**（依据 5号位 2026-12-02
 *   《致4号位——订单详情 tasks 补十二键回执_大工艺物料工序名执行批人工槽_资源列空之根因是人工槽无身份_
 *   关键路径与锁定是 false 而非空值》，后端 r14648/r14649；dev 已重建到位，实测订单 14772064 / PV 999692）：
 *   - **「资源」列改按 `resourceKind` 渲染**（§3.1）：`DEVICE` → 设备名（回落设备码）；
 *     `MANUAL_SLOT` → 「人工槽」＋槽码；`NONE` → 「未提供」。
 *     ⚠️ 定因：人工槽行 `Task.ResourceId IS NULL`（本 PV 56 行里 **20 行**）此前**没有任何身份键可显示**
 *     ⇒ 资源格必然空白；这不是缺数据，是此前 DTO 未投影槽身份。
 *   - **新增三列**：「阶段」（`stageName` 优先，回落冻结字典 `stageLabelOf`）、**「物料」**（任务侧）、
 *     **「执行批数量」**（`stageExecutionBatchQty`＝**整批**数量，与本行「净产出 / 计划加工」是两个数）。
 *   - **「工序」列改「名在前、码在后」**（`operationName`）：⚠️ 该字段为空 = O34 三元唯一未命中（不是「没算」）
 *     ⇒ 显「工序名未提供」，**不拿工序码冒充工序名**。
 *   - **「关键路径」`false` 显「否」**（§3.2）：⚠️ 后端是 **`false` 不是空值**（`WhenWritingNull` 只吞 null）
 *     ⇒ 原先的空白/「—」会被读成「没算」，实际语义是「**已判定、不在关键链**」。
 *   - **「锁定」`false` 显「未启用」**（§3.3）：⚠️ 写侧恒 `false`（人工保护/锁定能力在 V1.1）
 *     ⇒ 「未锁定」会被读成「已判定未锁」，故改「未启用」。
 *   - ⚠️ 本轮**只改读面渲染**，不改任何契约字段、不动 `order`/`pegging` 两段。
 *
 * 2026-12-02：**六项局部改**（依据 用户 2026-12-02 指令「/aps/order 页面中修改」第 1～6 条）：
 *   ① **交货日期手选日期修好**（真缺陷，非改需求）：
 *      Element Plus 的 `DatePicker` 在用户点选/手输时发的是 **`update:modelValue`**，
 *      `change` 事件**只在面板关闭时补发一次**，且带的是 `props.modelValue`；
 *      本页原写法是**单向** `:model-value="dueFrom"`（没接 `update:model-value`）
 *      ⇒ 父组件永远收不到新值 ⇒ **自己选的日期存不住**，框里的字会被弹回快捷区间的值。
 *      （2026-12-02 headless 实测：手输 `2026-12-31`，6 秒后框里又变回 `2026-11-02`，
 *        快捷区间的 chip 仍是「近期订单」，列表没重查。）
 *      ⇒ 两个日期框改 **`v-model`**（接住 `update:modelValue`），`@change` 继续负责触发重查。
 *      ⚠️ 手填与快捷区间**互斥**的老口径不变（`dueSource`）：手填一端 ⇒ 撤掉快捷区间留下的另一端。
 *   ② **列「数量＋单位」→「数量(单位)」**：格内也写成 `数量(单位)`（标题与内容同一写法）。
 *   ③ **列「展开与P03」→「操作」**：只剩「详情 / 独立详情」两个入口。
 *   ④ **行展开整块撤除**（含左侧展开箭头那一列）：
 *      行展开面板与 P03 独立详情是**同一组件 `OrderTreePanel`、同一端点、同一 PV**，
 *      只差宽度与检索框 ⇒ 属重复入口 ⇒ 撤掉行展开与箭头列，`OrderTreePanel` 本页不再引用。
 *      ⚠️ 稿 §4 P02 默认列原文里的「展开与P03」那一项**待 0号位 更新**（稿归 0号位，我方不代改）。
 *   ⑤ **「Stage/未排概要」列改口语化「工艺阶段/未排概要」**：
 *      `Stage` 是内部英文词，工厂用户看不懂 ⇒ 改用冻结文档 07 §1.6 的正式中文词「**工艺阶段**」
 *      （Stage＝BOM↔Routing 对接的**大工艺阶段**，与「工序 Operation」是两个层级，**不可混用**）。
 *      格内文案：「共 N 道工艺｜已排 N」/「未排 N」/「工艺阶段未提供（物料无路由主数据）」。
 *      ⚠️ 5号位 11-29 R2 的硬约束是**缺键不出 0**（null＝未知 ≠ 0＝事实为零），**不是那句具体措辞**
 *      ⇒ 两态纪律不变（37 单「已排 1」与「无路由」并存的实证仍成立）。
 *      同口径的「有未排 Stage」问题徽标一并改「有未排工艺阶段」。
 *   ⑥ **详情抽屉「Pegging 供应承接」表：物料列提到「来源类型」前面**（先看是哪件料，再看它从哪来）。
 *
 * 2026-12-02：**撤除「交期三均值」提示块**（依据 用户 2026-12-02 指令「/aps/order 订单页去掉
 *   交期三均值这块儿。现在也没有值，放在这儿没啥用。先去掉。」）：
 *   - 撤的是 **KPI 区下方那条 `ElAlert` 说明**（标题「交期三均值（平均客户期望交期 / 平均 APS 排产交期 /
 *     平均延期天数）：口径待 0号位 确认…」）——它**从来只显一句「口径待确认」，一个数字都没有**（A7 口径未定）。
 *   - ⚠️ **后端契约不动**：`DeliveryKpiResultDto.avgCustomerExpectDays / avgApsLeadDays / avgDelayDays`
 *     三个键仍保留在 `types/order.ts`（后端已落码，0号位 口径未裁前不消费；
 *     若将来口径定了要重上，按新口径另开一块，**不恢复这条「待确认」提示**）。
 *   - ⚠️ 与稿 §4 P02「既有交期均值放同一 KPI 区的次级展开」那条**不再对应**（稿归 0号位，我方不代改）。
 *
 * 2026-11-30：**「返回上一个 P02 筛选位置」在 keep-alive 重新激活路径上补还原**（稿 §P03）
 *   （依据：《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4 P03「返回上一个 P02 筛选位置」）：
 *   - **问题**：本页被 keep-alive 缓存（路由无 `noCache`）⇒ 从 P03 回来走的是 `onActivated`，
 *     **不会重新 mount** ⇒ 旧实现只在 `onMounted` 读快照 ⇒ 这条路径上快照**没被消费**，
 *     旧快照会一直留在 sessionStorage，之后某次手动进本页会被**过期位置**污染
 *     （违反 `utils/apsOrderPosition.ts` 的「一次性」口径）。
 *   - **改法**：快照读取抽成 `takeP02Snapshot()`（**同步**取、读完即删）；
 *     `onMounted` 同步取一次（首次挂载），`onActivated` 再取一次（重新激活）。
 *     同步取保证首次挂载时「挂载 + 激活」两个钩子只有一处拿到快照，不会重复还原。
 *   - 同时**撤除**已失效的「深链」回调（面板 2026-11-30 已撤 `deep-link` 事件 ⇒ 该绑定是死代码）。
 *
 * 2026-11-29：**「逐列空值排查」回执落地（R1／R2／R3 三处前端改动；C1／C2 口径确认 ⇒ 零改动）**
 *   （依据 5号位-2026-11-29-复函4号位-逐列空值排查回执_R1生产指示源侧本就无客户_R2Stage维持未提供不出0_
 *     带37单实证_R3facets两维已落码_C1C2口径确认-给4号位抄3号位0号位.md）：
 *   - **R1（客户格）**：生产指示单**源侧（ERP）就没有客户**——staging 实测 PI 0/7,601、SO 2,646/2,646
 *     （`Order_Canonical` 镜像逐值一致 ⇒ 不是本链丢数）⇒ 客户格不再显「—」，
 *     改显「**生产指示（无客户）**」（§一 明确认可此措辞：「这比『—』可读」）。
 *     ⚠️ 只对 `orderType=PRODUCTION_INSTRUCTION` 生效；其它订单类型缺客户仍显「—」（不硬套）。
 *   - **R2（Stage 概要格）**：文案由「Stage 未提供」改「**Stage 未提供（物料无路由主数据）**」
 *     （§二 建议措辞）⇒ **仍不出 0**：1,237 单属「物料无生效 RoutingStage 行」，其中 **37 单已排出 1 个阶段**
 *     ⇒ 出 0 会与同屏 `scheduledStageCount=1` 自相矛盾；两态纪律（缺键＝未知 ≠ 0＝事实为零）不变。
 *   - **R3（筛选候选）**：仓库类型下拉候选改吃 `facets.warehouseCategories`（显示串，**一次给全**）、
 *     订单类型下拉候选改吃 `facets.orderTypes`；旧「真实数据累计」方案**降为回落**
 *     （运行侧未重建到 ≥r14535 时 facets 无此两键 ⇒ 回落，不把下拉清空）。
 *     ⚠️ store 取 facets 时**剔除 `orderType` / `warehouseCategory` 自身**：facets 随筛选走 ⇒
 *       带着自己那一维取候选会「选中即塌缩」＝自锁（与产品族同款理由）。
 *   - **C1／C2**：口径确认**有意**（整键省略＝未知 vs 空数组＝事实集为空；`primaryReasonCode`
 *     取 ImpactHours 最大码、且与 `riskLevel` 独立）⇒ **前端零改动**，按原样显示。
 *
 * 2026-11-29：**点 KPI 卡回筛的语义改口径——「卡只设定它代表的那一维，不代表的那一维保留用户当前选择」**
 *   （依据 11-29 dev 实测：交付 KPI 的数字是在**当前筛选**下算出来的
 *   ⇒ 加 `orderType=PRODUCTION_INSTRUCTION` 时总计 7,601；加 `warehouseCategory=现场库` 时总计 7,275）：
 *   - 旧口径「每次回筛都显式带 orderType/warehouseCategory（不传＝清除该维）」是**点卡残留**时代的做法；
 *     现在这两维已经是**用户可自己选的下拉**（可见、标签行可单独 ×）⇒ 点卡若把用户选的那一维冲掉，
 *     会出现「卡上写的数」与「点完列出的数」对不上。
 *   - 新规则：点仓库类型卡 ⇒ 设 `warehouseCategory`（＋风险桶），**保留** `orderType`；
 *     点生产指示/客户订单卡 ⇒ 设 `orderType`（＋风险桶），**保留** `warehouseCategory`；
 *     点「总计」卡 ⇒ 两维都不设（总计＝不限订单类型／仓库类型），只设风险桶；
 *     点交叉行 ⇒ 两维都显式设（那一行同时代表仓库类型与订单类型）。
 *   - 落地：`filterByKpi` 只把**要设的键**写进 `applyFilter` 的补丁（`applyFilter` 是展开覆盖，
 *     没写的键保持原值）⇒ 不再无条件清这两维。
 *
 * 2026-11-29：**筛选区加「订单类型」「仓库类型」两个下拉 ＋「销售订单」统一改「客户订单」**
 *   （用户 11-29 指令：「页面中『销售订单』统一改成『客户订单』；查询条件中添加订单类型
 *   （就是那个 SO/PI，把列表中把这个名称修改成订单类型吧），筛选中放在第一排显示出来，
 *   客户名称放在高级折叠里，添加仓库类型筛选也放在折叠中吧」）：
 *   - **「销售订单」→「客户订单」**：交付 KPI 第三张分区卡的标签（`kpiCards`）；
 *     列表列名「SO/PI」→「**订单类型**」（列 **key 仍留 `soPi`**，改 key 会让已存的
 *     个人列偏好里该 key 变僵尸被丢弃 ⇒ 用户莫名丢一列）。
 *     中文名统一取 `codeLabels.ts` 的 `ORDER_TYPE_LABELS`（`SALES_ORDER`＝客户订单）。
 *   - **筛选区**：①「订单类型」下拉（客户订单 / 生产指示）放**第一排**（基础搜索行）；
 *     ②「客户名称」文本框从第一排**移进高级折叠**；③「仓库类型」下拉**新增**在高级折叠里。
 *   - ⚠️ 两个新下拉**直接绑 store 的 query**（`appliedQuery`）——不另设本地 ref：
 *     ⇒ 点 KPI 卡回筛选进来时，下拉**同步显示**该筛选；「已选条件」标签行也读同一份 query
 *     （三处同一真相源，不会出现「下拉空着但列表被筛了」）。
 *   - ⚠️ **仓库类型候选后端 facets 不提供**（facets 只有 customerNames / factoryCodes /
 *     productFamilyCodes / statuses / delayStatuses / riskLevels）⇒ 候选**从真实数据累计**
 *     （列表行 `warehouseCategory` ＋ 交付 KPI 仓库分区行），累计制同执行部门
 *     ⇒ 筛掉某仓库后**别的仓库仍可选（R3 起主路径改吃 facets，本累计制降为回落）**（不累计就会只剩自己可选）。
 *   - ⚠️ `warehouseCategory` 筛参**只认显示串**、不匹配值走 13～15 s 慢路径
 *     ⇒ 下拉**不做自由输入**（`filterable` 只筛候选、不许手打），杜绝手输错值。
 *
 * 2026-11-29：**点仓库类型卡回筛后，「已选条件」标签行补「仓库类型」「订单类型」两个可单独清除的标签**
 *   （用户反馈「点了现场库之后，怎么再让全部的仓库订单都显示出来」）：
 *   · **问题**：仓库类型 / 订单类型两维**没有本地输入框**（只由点 KPI 卡、点交叉行写进 store 的 query）
 *     ⇒ 点完卡：① 列表被筛成某个仓库，但标签行**什么都不显示**（用户不知道自己正被筛着）；
 *     ② 唯一清除入口是「重置」，而它会把交期区间一并打回「近期订单」⇒ 越点越乱。
 *   · **改法**：标签行读 store 的 `query`（`appliedQuery`）补两条标签，各自 × 掉**只清自己那一维**，
 *     其余筛选与交期区间原样保留 ⇒ 回到「全部仓库」不用碰交期区间。
 *   · ⚠️ 清除走 `applyFilter({ <键>: undefined })`（键值 undefined ⇒ 该维不再下发），
 *     **不用** `clearFilter()`（那会把全部筛选连交期区间一起清掉）。
 *
 * 2026-11-29：**A/B 两阻断已由 5号位修复（r14531）——仓库四键改走订单级仓码链、KPI 分区列加别名**
 *   （依据 5号位-2026-11-29-复函4号位-AB两阻断修复_A改走订单级staging仓码链实测秒内_B分区列别名修复_
 *   分区构成变化须知_详情端点不受影响-给4号位抄0号位3号位.md）：
 *   - **A（列表/汇总超时 500）已修**：不再走 264 万行**跨服务器** `ERP_Master_View` 链，改走**本地**
 *     订单暂存表 `ERP_Order_Staging`（43.5 万行、OrderNo 有索引）＋ 268 行小字典
 *     ⇒ dev 实测（2026-11-29，同 PV 999473）：列表 **200 / 1.0 s**、KPI **200 / 0.6 s**（原 47 s / 500）。
 *   - **B（KPI 仓库分区行缺 `warehouseCategory` 键）已修**：分区列加别名 ⇒ 分区行**带**该键
 *     ⇒ 「按仓库类型分区」块**正常出卡**（此前整块不渲染）。
 *   - ⚠️ **分区构成随源变化（回执 §三）**：分类源从「物料主数据里的仓库属性」改为「**订单自己的仓**」
 *     ⇒ 本 PV 的三张卡＝**现场库 7,275／追加工现场库 326／出口制品库 2,646**（恒等式 10,247）；
 *     原 Master 链的「中间库 1,125／M库 4,409／出口制品库 4,713」**作废**（源定义差异，不是缺陷）。
 *     ⇒ **用户可见文案随之改口径**：说「**订单自己的仓库类型**」，
 *       **不再说**「物料主数据里关联的仓库类型」（那是旧源的说法）；值由后端给，前端**不翻译、不推断**。
 *   - ⚠️ **残留风险（回执 §一）**：staging 是**同步暂存表**（存在清换批可能）⇒ 若某 PV 的 staging 行被清，
 *     该 PV 的仓库四键全为 null ⇒ 页面显「未提供」（**诚实降级、不出错数**）——前端已有此兜底。
 *   - R3：详情端点（`GetOrderDetailAsync` 的 `orderSql` 自带 FROM，不引用类级 FromJoin）**不受影响**
 *     ⇒ 前端零改动。
 *
 * 2026-11-29：**物料大分类维度撤除，改按仓库类型分区**（依据 5号位-2026-11-29-知会4号位-
 *   需求与供给页物料大分类改仓库类型_Owner指令已落码_四键加KPI分区可选维度…md §一
 *   「Owner 11-29 指令：本页物料大分类按仓库类型分类」＋落码 r14512；用户 11-29 拍板
 *   「去掉物料大分类，改成仓库和订单类型方式」）：
 *   - **交付 KPI 的分区维度改按仓库类型**：store 固定发 `partitionBy=warehouse`
 *     ⇒ 行分区键落 `warehouseCategory`（后端**显示串**，如 现场库／追加工现场库／出口制品库），
 *     前端**不翻译、不推断**（禁由品番前缀 / ERP 工序属性 / Routing 猜）。
 *   - KPI 区第二行由「按物料大分类分区（FG/WIP）」改为「**按仓库类型分区**」；
 *     交叉表由「物料大分类 × 订单类型」改为「**仓库类型 × 订单类型**」。
 *   - **列表列「FG/WIP」→「仓库类型」**（列 key `fgWip`→`warehouse`，取数改读行级 `warehouseCategory`，
 *     缺键＝该单在仓码链上取不到仓 ⇒ 显「未提供」）。
 *   - ⚠️ **后端拿不到仓库分区键时**：KPI 响应无 `warehouseCategory` 行
 *     ⇒ 仓库分区块**整块不渲染**（不回落物料大分类、也不出空卡）；列表「仓库类型」列逐行显「未提供」。
 *     （dev 实测 2026-11-29 上午：r14512 已落码但分区行不带 `warehouseCategory` 键 ⇒ 卡片不渲染；
 *      **同日已由 r14531 修复**，见上条。）
 *   - ⚠️ 稿 §4 P02 默认列原文仍写「FG/WIP」⇒ **收口稿那一行待 0号位 更新**（知会 §三，词表归 0号位）。
 *
 * 2026-11-29：**供给/Stage 行级摘要六键定名 + 品名已落码**（依据 5号位-2026-11-29-复函4号位-
 *   P02行级供给与Stage摘要及品名已落码_六键定名_口径逐条明示_supplyLate不出键因ETA全空与需用日无源_
 *   候提交-给4号位抄0号位3号位.md，落码 r14522/r14523）：
 *   - **品名 `materialName` 已落码**（§四：在既有 `LEFT JOIN Material` 上多投影一列，零额外 JOIN）
 *     ⇒ 键缺＝物料主数据未维护品名 ⇒ 显「品名未提供」（**禁由品番反推**）。
 *   - **供给缺口两键**：`supplyGapCount`（缺口行数）＋ **`supplyGapQty`**（缺口量 Σ(需求量−已分配量)，
 *     本批新增键）；按 `RootOrderId` 聚合、行内「需求量>已分配量」计为缺口（§二.1）。
 *     **本 PV 无 PSA 批 ⇒ 两键省略（＝未提供）**；有批但该单无缺口 ⇒ `0`（事实）。
 *     ⚠️ 缺口量**单位后端未给出** ⇒ 前端**不补单位**，只显数值。
 *   - **`supplyLateCount` 后端确认恒不出键**（§二.2 硬证据：PSA.ETA 有值 0/99,564、需求需用日全库无源、
 *     `CommitmentStatus` 全 NULL）⇒ 不可算 ⇒ **前端不读此键**（该键已从 DTO 撤除），
 *     页面固定显「未提供（需用日无源）」（§二.2 后端给定的列文案）。
 *   - **Stage 三键**：`stageCount`（该订单物料在生效 RoutingStage 的 StageCode 去重数；无路由行 ⇒ null）、
 *     `scheduledStageCount`（Task.StageCode 去重数；无 Task ⇒ `0`＝事实）、
 *     `unscheduledStageCount`（两者差集大小；`stageCount` 为 null ⇒ null）（§二.3）。
 *   - ⚠️ **两态纪律（§三）**：缺键＝未提供（显「未提供」）≠ `0`（显「0」）⇒ 页面不拿 0 顶替缺键。
 *   - 问题标记徽标口径（§五 R5）：供给徽标只在 `supplyGapCount > 0` 点亮、`0` 不点亮 —— 现有渲染即成立。
 *
 * 2026-11-29：**订单列表列按稿收口 + 列配置（个人偏好）**
 *   （依据《APS_V1_P01-P13_全页面业务设计统一收口核对稿_v0.2_20261114_四项审核修订版.md》§4 **P02**
 *     「建议默认列」原文＋用户 2026-11-29 拍板「现列里不在稿的降级成可配置列默认隐藏 /
 *     问题标记落在选择框之后、订单号之前 / 添加列配置」）：
 *   - 列表改**动态列**（`<ElTableColumn v-for>`）：列的元数据单一真相源 =
 *     `src/constants/apsOrderColumns.ts`（顺序 / 宽度 / 默认显隐 / 固定位），
 *     本页只按 `visibleColumns` 渲染 ⇒ 增删列不改模板。
 *   - **稿内默认列**（14 列）：问题标记｜根订单号｜排程域｜SO/PI｜**仓库类型**（11-29 由「FG/WIP」改）｜品番/品名｜
 *     客户/类别｜数量＋单位｜要求生产完成日期（入成品仓日期）｜APS 预计生产完成日期｜
 *     交付状态｜预计延期天数｜供给问题概要｜Stage/未排概要｜展开与P03。
 *   - **不在稿内的现有列**（执行部门 / 工厂 / 产品族）降级为
 *     **可配置列、默认隐藏**（能力不删，只是不占默认宽度）。
 *   - **问题标记**落在选择框与展开箭头之后、根订单号之前（多类问题可交叠，不合计）。
 *   - 新增**列设置**（选列 / 拖拽排序 / 隐藏 / 左右固定 + 恢复默认），
 *     偏好**按登录用户分桶**并持久化（store `columnPrefs`，`persist` 只 pick 这一个键）。
 *   - ⚠️ **禁前端自算**：供给问题概要 / Stage 未排概要两列读**后端列表行级摘要字段**
 *     （六键口径见上方 11-29 六键定名条目），键不出现 ⇒ 显「未提供」（**不拿 0 顶替**）。
 *
 * 2026-11-27：**执行部门（生产课）列 + 筛选 + 口径说明**（依据 3号位
 *   《P02订单页业务范围_裁丙行上执行部门列加服务端筛选不裁乙可见性收窄_OR1OR2OR3与边界备位_回执_v1.0_20261124.md》
 *   §二 OR1（裁丙·辅甲）/ OR3；落码：5号位 r14409～r14414，dev 已部署）：
 *   - 列表新增「执行部门」列（行级 `execDepartmentCodes`＝该单各工序执行部门去重集合）；
 *     **可见性不按本维收窄**（丙）⇒ 本列只「告知」，不是权限过滤。
 *   - 过滤栏新增「执行部门」多选 → 服务端入参 `departmentCode`（后端 `ParseCsv` ⇒ 逗号多值）；
 *     dev 实测 2026-11-27：全量 total 10,247，带 `BJ_ASSY_制造5-1课722HL` ⇒ total 1,497。
 *   - 候选源：主数据 `GET /api/production-departments`（296 个生产课）；
 *     车间计划员（`aps.planner`）无 `aps.resource_calendar.view` ⇒ dev 实测 403
 *     ⇒ 退回「本列表已加载到的执行部门」（行上集合累积，**不回落全量**），下拉仍可手打 DeptCode。
 *   - 页面加一句口径说明（辅甲）：「本列表按工厂/域授权（未按生产课收窄），可用「执行部门」列/筛选查看本课相关订单」。
 *
 * 2026-11-26：「已有订单提前」失败提示改大白话（依据 dev 实测 2026-11-26）：
 *   - 候选运行是**同步**执行（dev 单次 ~51s），axios 实例默认超时 30s ⇒ 前端自己掐断请求，
 *     DevTools 显示「已取消」、页面弹出英文 `timeout of 30000ms exceeded`。
 *   - api 层已放宽超时并禁跳 /500（`runApi.triggerReschedule`）；
 *     本页改用 `businessEntryErrorText`：超时提示写明「后台可能仍在创建，
 *     请到『候选版本』页查看，不要重复发起」（候选版本其实已经生成）。
 *     ⚠️ 该口径已于 2026-11-27 作废（见下条）。
 *
 * 2026-11-27：「已有订单提前」超时口径**反转**（依据《3号位致4号位·候选局部插单后端闭环_
 *   请承接V2候选Run复核与V5端到端_复核请求_v1.0_20261127.md》§四 V5 端到端复核实测 + §六 差异回执）：
 *   - dev Run 999564（浏览器发起、客户端断开）errorMessage 全文
 *     「Pegging 失败 1/1：OrderId=12912678:The operation was canceled.」
 *     ⇒ **客户端断连会取消后端这一轮**，不是「后端仍会跑完并产出候选版本」。
 *   - dev Run 999565 单轮 9 分 33 秒 ⇒ api 层超时已放宽到 900s（原来 180s 会**必杀**这一轮）；
 *     `businessEntryErrorText` 超时文案同步改写为「本次多半已被中止 → 到『运行』页核对 → 失败可重发」。
 *   ⇒ 本页代码零改动（文案与超时都在 api 层），此处只留口径留痕。
 *
 * 2026-11-23：依据 5号位《2026-11-23 复函4号位-P02四缺》A5/A6/A7 接线：
 *   - **A5** `orderType`/`materialType` 两筛参已落码 ⇒ 统计卡回筛不再只限「总计」：
 *     PI/SO 分区卡、FG/WIP 分区卡、FG/WIP×SO/PI 交叉行点一下都能**按同一批行精确回筛**（`filterByKpi`）。
 *   - **A6** 列表新增「FG/WIP」列（行级 `materialType`，缺键=未提供，禁品番前缀推断）。
 *   - **A7** 交期三均值字段已到（`avgCustomerExpectDays/avgApsLeadDays/avgDelayDays`），但**候选口径待 0号位 确认**
 *     （公式＋存量离群是否剔除）⇒ 确认前**只显示一句「口径待确认」，不显任何数字**
 *     （⚠️ **该提示块已于 2026-12-02 整块撤除**，见本文件头 2026-12-02 条 ⇒ 三均值在本页**不再占位**）。
 *   - **A8** 可配置目标 `targetPercent` 仍键缺（待 3号位 合同核对）⇒ 目标达成率照旧整块不渲染。
 *
 * 2026-11-23：「产品族」筛选下拉按**当前版本真实族**收窄（后端 `GET /api/order-query/facets`）：
 *   - 旧实现列主数据全量 53 项；实测 30/30 个可见版本的 `facets.productFamilyCodes` **都只有 1 项**
 *     ⇒ 其余 52 项在任一版本下必然查出 0 条（用户点一下就是空列表，像是坏了）。
 *   - 依据：冻结 `01 §2`「V1 允许的 Domain Scope」只有 `FAMILY`（单族）与 `FACTORY_FAMILY`
 *     （厂×单族）两种 ⇒ **域内恒 1 个产品族** ⇒ 版本一定，族就定了。
 *   - ⚠️ facets 取不到 ⇒ 退回主数据全量（不把下拉清空）；facets 为空数组 ⇒ 下拉照实为空。
 *   - ⚠️ 表格「产品族」列的中文名仍查**主数据全量**（`familyLabel`），不因候选收窄而丢名。
 *
 * 冻结依据：
 *  - `06 v1.38 §7.2`：5号位向4号位提供「订单/需求计划」查询
 *  - `13 v1.8 §七`：用户输出展示含「订单计划」；`§十一` 禁止页面内计算排程结果
 *  - Order.Status 值域取「数据流向」口径：`07:3474` 的 `Order_Canonical.Status`
 *    = `OPEN/CLOSED/CANCELLED`，`sp_SyncOrdersToPartitionTable` 原样复制进 `[Order].Status`
 *    （`07:3611` 另有 6 值写法，与复制逻辑冲突，待 0号位 澄清；见 `types/common.ts`）
 *  - `07:2666` DelayStatus 值域 `ON_TIME/FIRST_DELAY/REPEATED_DELAY`
 *    （与 Status 是两个独立维度，禁止混用）
 *
 * 2026-10-17 按 5号位 回执整页重做（此前页面挂在一份自拟 DTO 上）：
 *  - 列表字段按真实 `OrderListItemDto`（`id` / `quantity` / `mtS_InstructionNo` / `priority` …）
 *  - 详情按真实 `{order, pegging, tasks}`（**没有 reasons 键**）
 *  - 硬编码的工厂 / 产品族 / 客户下拉（`F-SUZ-01`、`INJECTION`、`CUST-001` 等）全部删除 ——
 *    dev 实库是 `CN` / `CYL` / 中文客户名，与那份列表**零重合**，按它筛必然空
 *  - 「风险」卡下线（`riskCount` 查的是另一张表，实测恒 0，区分不了「无风险」与「无数据」）
 *
 * 2026-11-02 按 5号位 答复函（r14009 已部署）接入**计划派生交付判定**：
 *  - 交付状态改读后端算好的 `riskLevel`（`DELAYED` 红 / `ON_TRACK` 绿 / **缺键=未排产** 灰）；
 *    `Order.DelayStatus` 是 ERP/ODS 独立维度，冻结 `01 §64` 红线禁止拿它当本版本交付结果
 *  - 「未排」卡重新上线：后端 `unscheduledCount` 已从 `CAST(0 AS INT)` 字面量改为**实值**
 *    （本版本无 Task 行）；旧「未计算」卡（= 总数 − 按期 − 延迟）口径已废，删掉
 *
 * 2026-11-17 按 5号位 复函（**B2**，r14250～r14255 已落码）**交付 KPI 换端点**：
 *  - KPI 从 `GET /api/order-query/summary` 三桶换成 `GET /api/order-query/delivery-kpi`
 *    的**分区行**：总计 / 生产指示 / 客户订单 三张卡
 *  - 判定式与列表 `riskLevel` **逐字同文**（后端类级常量 `RiskCaseExpr`）
 *    ⇒ 卡片与点开的行集逐位一致，不会出现「格子说按期、KPI 说延期」
 *  - 分母**随筛选走**（分母 = 当前筛选命中的订单数，含未判定不剔除）
 *  - 「日期/计划不可判定」**单列显示**，不并进按期或延期任一侧（后端不给它率）
 *  - summary 三桶**不再当 KPI 展示**（两者并排读会自相矛盾）；summary 只留
 *    「整版订单总数」与「整版都还没排产」两个非 KPI 用途
 *  - `targetPercent` 键缺 ⇒ 不出目标达成率；`fgWipDimensionAvailable=false` ⇒ 不出 FG/WIP 卡
 *
 * 2026-11-12 **工厂用户视角改版**（用户：站在工厂用户角度，页面怎么弄比较好用）：
 *
 *  ① 默认计划版本：旧规则取「最新一条」（`GET /api/schedule/versions` 最新优先）
 *     ⇒ dev 最新一条是 `FAILED` 的测试版本，用户一进页面看到的是「延迟 0 / 未排产 100%」的空版本，
 *     像是系统坏了。改由 store 的 `pickDefaultVersion()` 按「已生效(ACTIVE) 优先」挑
 *     （端点没给生效标识，仍是前端兜底 ⇒ 已出函 5号位要 `isDefault`，见函件 R5）。
 *  ② 交期快捷区间：后端本来就有 `dueDateFrom` / `dueDateTo`，页面却只有一个日期区间框，
 *     计划员每天要看的是「本周/近 4 周要交期的、已经逾期的」。现给 5 个一键区间
 *     （工作窗口 / 已逾期 / 近 4 周 / 近 13 周 / 全部交期），默认「工作窗口」。
 *  ③ 工厂 / 产品族：原来是**精确匹配的自由文本**（计划员不认编码，只认「北京工厂」），
 *     现改走主数据下拉（3号位 `GET /api/governance/factories` / `product-families`）：
 *     显示中文名、传编码，仍允许手输编码兜底。
 *  ④ 文本筛选 400ms 防抖：旧实现每敲一个字就打一次后端。
 *  ⑤ 表格瘦身：生产指示号并进订单号下方、延期原因并进「交付状态」列
 *     （原来 14 列，右边「操作」列常被横向滚动裁掉）。
 *  ⑥ KPI 口径标注：2026-11-17 起交付 KPI 走 `delivery-kpi`（**随筛选走**，口径原文回显）；
 *     「该版本共 N 单」仍是整版数量（summary 口径），两者不是同一个数，卡片下方已分别标注。
 *  ⑦ 版本状态大白话提示（失败 / 计算中 / 未发令 / 已被顶替 / 全版本都未排产）。
 *
 * 2026-11-18 **交付 KPI 条工厂视角再改版**（用户：以工厂用户角度优化，不该有的提示去掉）：
 *   - 撤下 `caliber` 原文回显与「口径来源：…（读模型）」角标（内部术语：0号位裁 / MAX(PlannedEndTime)
 *     读模型计算 / 分母=去重根订单含未判定 ⇒ 工厂用户读不懂）；
 *     口径**含义不丢** —— 改由标题「交付预测（按当前筛选）」+ 悬停说明承载（仍是预测，不是实际交付）。
 *   - `plannedCompletionSource` 的**行为保留**（后端切 `formal` 前端不改代码，5号位 B2 要求），
 *     只把文案换成短中文标签「计划完成时间取自排产任务 / 取自正式归集」；未知值原样透出。
 *   - 第三桶「日期/计划不可判定」→「**未判定**」+ 悬停说明（还没排产 / 缺交期 / 缺计划完成时间）。
 *     ⚠️ 不用列表行的「未排产」一词：那一桶还含「有 Task 但缺完成时刻」，说成未排产**不实**。
 *   - 分区卡竖条撤掉绿/红（原 PI 绿 / SO 红，与卡内绿「按期」红「延期」同色 ⇒ 会被读成好/坏），
 *     改中性灰蓝，只有「总计」深一档。
 *   - 排版：标题独占第一行（横线分隔），三张卡**等宽三列**、卡内可折行
 *     （1600 屏实测三卡内容合计 ≈1310px vs 容器内宽 1284px，差十几像素就会把「客户订单」
 *     整张甩到第二行左端 ⇒ 改成等宽列 + 卡内折行，窄屏也不甩卡）；
 *     订单数前的「共」去掉（卡名「总计」已含此义，省宽度）。
 *
 * 2026-11-18（5号位《复函V环境-更新重启归Owner执行…》§四 收讫条件）：
 *   `plannedCompletionSource` 的语义切换（`readmodel_task_max` → `formal`）**用户须可感知** ——
 *   两个已知值的中文标签**必须明显不同**（测算值 vs 正式结果），**禁静默升级**；
 *   未知值仍**原样透出**（不得回落成任一已知标签）。
 *   前端自证：`scripts/selfverify-order-kpi-source-label.mjs`（反向破坏 ⇒ 必须转红）。
 *
 * 写接口：本页查询部分只读；**唯一写入口 = §10A.1「已有订单提前」**
 * （EXISTING_ORDER_ADVANCE → POST /api/governance/run/candidate，Policy aps.plan.run）
 * @see 4号位实施包 v1.4 §十A
 *
 * 2026-11-20 按《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4 **P02** 补默认列：
 *   - 新增 **排程域**（Domain 中文名）与 **订单类型（SO/PI）** —— 两项原 DTO 就有
 *     （`domainKey` / `orderType`），此前没成列；稿 P02 默认列序为
 *     「问题标记｜根订单号｜Domain｜SO/PI｜FG/WIP｜品番/品名｜客户/类别｜数量＋单位｜…」。
 *   - 新增 **要求生产完成日期（入物流仓日期）** 列 —— 后端**尚未投影**该字段
 *     （已出函 5号位 A1）⇒ 显「未提供」，**不用客户交期顶替**（两者是不同口径）。
 *   - **预计延期天数** 从「交付状态」列里**分列**出来（稿：预计延期天数与交付状态分列，
 *     且「不把 ERP 属性 DelayStatus 和 APS 预计延期混作一栏」）。
 *     后端给自然小时差 ⇒ 前端折算成天；口径（自然小时差 / 工作日差）待 5号位确认（致 5号位函 A4）。
 *   - 交付 KPI 区**不动**：三卡按 `delivery-kpi` 分区行（总计 / 生产指示 / 客户订单），
 *     同一分母 + 「未判定」单列，已符合稿「同分母 + 未判定单列」；FG/WIP 维度后端未给
 *     （`fgWipDimensionAvailable=false`）⇒ 该卡不出（已出函 A2）。
 *
 * 2026-11-20：接 5号位 2026-11-20 复函已落码的 **A2** 与 **D1** 两条
 *   （依据 5号位-2026-11-20-复函-P01-P13收口v0.2清单十七项逐条裁决_三条可投影已落码B1F1J1_其余不可原因与后移给足-给4号位抄3号位.md §一）：
 *   · **A2**（r14318）：`fgWipDimensionAvailable` 现为 **true** ⇒ 交付 KPI 区补
 *     **「按物料大分类分区（FG/WIP）」**（每类一张卡）与 **FG/WIP × SO/PI 交叉表**
 *     （判据 = 标准 `Material.MaterialType` 原值，禁由品番前缀推断）。
 *     ⚠️ **定位分区行必须同时看两个键**：FG/WIP 上线后「仅物料大分类」的行 `orderType` 也是 null
 *       ⇒ 只看 `orderType` 会把「组件」的数当成「总计」显示（已修）。
 *     ⚠️ **2026-11-29：该分区维度整体撤除，改按仓库类型**（见文件头 11-29 首条）。
 *   · **D1**：Pegging 承接表的「来源仓库」**不再取 PSA 的 `supplyWarehouseCode`**
 *     （后端实测 99,564/99,564 **全 0 填充** ⇒ 拿它当仓库等于凭空断言），
 *     改走 `composables/useSupplyWarehouse.ts`（按 PO × 物料到供给事实行查仓码/仓名）。
 *     查不到 / 命中多仓 ⇒ 显「未提供」并给出说明，**不猜**。
 *
 * 2026-11-21：「已有订单提前」入口**按场景收窄到 Domain PMC**
 *   （依据《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4.9.1 场景5/6 + §7 UI-20
 *    「车间计划员对 1～6 无权」）：
 *   · 门控由 `canPlanRun`（仅 `aps.plan.run`）改为 `canAdvance`
 *     = `aps.plan.run` **且** `aps.reschedule.local`（局部重排权）；
 *     车间计划员不持 `aps.reschedule.local` ⇒ 进本页也看不到该入口、勾选框同样禁用。
 *   · 其余行为不变：端点仍是 POST /api/governance/run/candidate（Policy `aps.plan.run`）。
 *
 * 2026-11-21：按《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4 **P02** 逐页核对后的四处修正
 *   （本条**取代**上面 2026-11-20 那条「要求生产完成日期显未提供」的旧做法）：
 *   · **要求完成日期列**：5号位 2026-11-20 复函 §一 **A1 已裁决**「入物流仓要求日期」与
 *     `Order.CustomerDueDate` **同一口径**（0号位 Q-c：生产/装配完成并进入目标成品仓的要求日期），
 *     `promisedDate` 是无写方死列 ⇒ **无需新字段**。
 *     ⇒ 撤掉那列恒显「未提供」的占位列，原「客户交期」列改称「**要求完成（入成品仓）日期**」
 *       （值仍是 `customerDueDate`，未换数据源）。
 *   · **交付判定筛选**（新增）：后端列表端点与 `delivery-kpi` 同参支持 `riskLevel`（此前前端没暴露）
 *     ⇒ 筛选栏加「交付判定」（按期 / 延期 / 未判定），对应稿 §4 P02「延期重点」。
 *   · **统计卡点击回筛**：稿「点击即筛选并定位对象」⇒ **总计卡**的按期/延期/未判定三个数可点，
 *     点一下把列表筛到这批订单（`riskLevel` 精确复现同一批行）。
 *     ⚠️ 分区卡（生产指示/客户订单）与 FG/WIP 分区卡的数字是**分区内的桶**，
 *       精确复现还需 `orderType` / `materialType` 筛参（后端列表端点暂无）⇒ **不做假点击**
 *       （点了对不上行集比不可点更糟）；已出函 5号位。
 *       ⚠️ 2026-11-29：这两条筛参**已落码**（A5）⇒ 分区卡与交叉行**现可精确回筛**
 *         （`orderType` / 仓库类型的 `warehouseCategory`）。
 *   · **可配置目标**：稿「已配置目标／本次实际率／是否达到目标」⇒ 在**客户订单**分组加一行。
 *     ⚠️ 后端 `targetPercent` **整键省略**（0号位 Q-c 裁「禁我方自选源，待 3号位 合同核对」）
 *       ⇒ 键缺时**整块不渲染**（不显 0%、不显「未提供」、**不写死 95%**），且**不套到生产指示**。
 *   · **「未排产」改「未判定」**：交付 KPI 第三桶与列表交付状态缺键是**后端同一条 `RiskCaseExpr`**
 *     ⇒ 同一桶两处同名；叫「未排产」对「有排产任务但缺交期」的单子是说假话。
 *
 * 2026-11-21：按《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4 **P02 / P03** 收口
 *   （依据同上 §4 P02「建议默认列：…｜**展开与P03**」「订单行原页展开为一个完整工作区」
 *     与 §4 P03「与P02原页展开使用**同一树、同一数据和同一正式PV**；提供更大独立工作空间、
 *     深层节点检索/分享稳定链接及**返回上一个P02筛选位置**的能力」）：
 *   · **撤掉本页的「订单结构」深链抽屉**（那是 P03 的过渡形态）：稿把 P03 定成**独立页**，
 *     本页只保留**行原页展开**（稿 P02 五项工作区）＋ 一个 **P03** 入口（稿 P02 默认列末位）。
 *     ⇒ 本页不再出现第二个订单结构容器（同一棵树只在一处展开）。
 *   · **「P03」入口 / 行内点「深链」⇒ 跳 `/aps/order-detail`**（同一 `OrderTreePanel`、
 *     同一 `GET /api/order-query/{id}/tree`、同一正式 PV ⇒ **零新端点、不建第二套**）。
 *   · **筛选位置快照**（`utils/apsOrderPosition.ts`）：本页筛选只活在**未持久化**的 store 里，
 *     跳 P03 再回来就丢 ⇒ 离开前存快照，P03 的「返回上一个 P02 筛选位置」据此还原（**一次性**）。
 *
 * 2026-11-29：按《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4 **P02** 改造**筛选区**
 *   （依据同稿 §4 P02「**按日期、客户、订单属性、Stage/物料、版本等服务端检索**。
 *     不把 ERP 属性 `DelayStatus` 和 APS 预计延期混作一栏」＋ §2.2 item 4
 *     「筛选/统计基于**全部服务端授权记录**，不能按当前加载的几百条做全局统计」）：
 *   · **筛选区分「基础搜索 / 高级搜索」两层**（行内展开，非弹窗）：
 *     基础＝快捷区间 + 订单号 / 生产指示号 / 物料编码 / **订单类型** + 交期起止
 *     （⚠️ 2026-11-29 用户拍板：「客户名称」移进高级区、「订单类型」下拉进基础区）；
 *     高级＝工厂 / 产品族 / 执行部门 / 交付判定 / **仓库类型** / 客户名称 / ERP 订单延迟标记。
 *     ⚠️ **版本维度不重复给**：页首「计划版本」选择器就是版本口径的唯一真相源（两份会打架）。
 *   · **ERP 与 APS 两个延期口径改名分家**（稿明文不许混作一栏）：
 *     「ERP 延期标记」→「**ERP 订单延迟标记**」、「交付判定」→「**交付判定（APS 计划派生）**」，
 *     且两者**分到高级区不同行**（不再并排）⇒ 不会再被读成同一件事的两种说法。
 *   · **新增「已选条件」标签行**：每条生效条件一个可单独删除的标签（错筛时一眼看得出）。
 *   · **快捷区间与交期起止改为互斥**：手填日期 ⇒ 先撤掉快捷区间留下的边界
 *     （此前手填「交期起」会**残留**快捷区间的「交期止」，用户以为改的是区间，其实是叠加）；
 *     反向点快捷区间 ⇒ 覆盖手填值。
 *   · **「重置」语义写清**：恢复进入页面时的默认态（清空全部条件 + 回到「近期订单」区间）。
 *   · ⚠️ **本轮零后端改动**：Stage 维度筛选（稿「Stage/物料」的另一半）**后端列表端点尚无筛参**
 *     ⇒ **不放空下拉**（放了就是点了没反应的假控件），已与
 *     `docs/4号位致5号位_函_P02订单列表需行级供给与Stage摘要字段及品名投影_请回执_v1.0_20261129.md`
 *     R1 同批待 5号位 落码。
 *   · ⚠️ 稿 §2.2 item 4 ⇒ 快捷区间**不挂前端算出的数量徽标**（端点无总数，前端只能数当前页 ⇒ 假数）。
 *   · 顺带两处排版：交期两框加常驻的「交货日期 … 至 …」轴（填了值之后 placeholder 就没了）、
 *     「交付判定（APS 计划派生）」下拉加宽（窄了占位符被截成「交付判定（APS 计划…」）。
 *
 * 2026-11-29：**「订单状态」「优先级」两字段整体撤除**（用户 11-29 拍板
 *   「订单状态和优先级这两个字段去掉，列表和筛选区域都去掉」）：
 *   · **列表列**：从列注册表 `apsOrderColumns.ts` **删除**这两个 key（不只是默认隐藏 ——
 *     列设置抽屉里也不再出现它们）；旧个人偏好里残留的 key 由 `normalizeOrderColumnPref` 丢弃。
 *   · **筛选维度**：高级区的「订单状态」下拉撤除 ⇒ 后端 `status` 筛参**不再由本页下发**。
 *     ⚠️ 「返回上一个 P02 筛选位置」的旧快照里可能带 `status` ⇒ `restoreFilterPosition` **剔掉它**
 *       （否则会出现「页面看不见这个条件、后台还在筛」的暗条件）。
 *   · 优先级本来只有列、没有筛选维度 ⇒ 一并从注册表删除。
 *
 * 2026-11-29（同日追加，用户 11-29 二次拍板「展开行里的『订单信息』块（以及 P03 订单独立详情）
 *   都去掉吧」）：撤除范围扩到**详情面**：
 *   · **P02 订单详情抽屉**「基本信息」里的「优先级」「订单状态」两格撤除；
 *     随之 `statusLabel` / `statusTagType` / `ORDER_STATUS_TAG` 三个函数与
 *     `ORDER_STATUS_LABELS` / `normalizeOrderStatus` / `OrderStatusDisplay` 三个 import 一并删除
 *     （**本页已无订单状态渲染位** ⇒ 不留死代码）。
 *   · **P02 行展开 ＋ P03 订单独立详情**（＝ `OrderTreePanel.vue` 同一组件）身份头的「订单状态」一格撤除。
 *   · ⚠️ 撤除的是**展示**：后端 DTO 字段（`OrderListItemDto.status` / `.priority`、
 *     `OrderTreeDto.status`）与后端词表**一律保留**（P09 订单池仍用 `ORDER_STATUS_LABELS`）。
 * 2026-12-03：全站「大工艺」术语统一改「阶段」（依据 用户 2026-12-03 指令）⇒ 本页 UI 文案同步；
 *   ⚠️ **只改中文显示词**：字段（`stageCode` / `stageName`）、接口契约、字典键一律不动。
 */

import { computed, onActivated, onMounted, onUnmounted, ref, watch } from 'vue'
import { storeToRefs } from 'pinia'
import { useRoute, useRouter } from 'vue-router'
import { ElMessage } from 'element-plus'
import { useOrderStore } from '@/store/modules/aps/order'
import { useDomainStore } from '@/store/modules/aps/domain'
import { useApsAuthStore } from '@/store/modules/aps/auth'
import {
  domainApi,
  departmentLookupApi,
  triggerBusinessEntry,
  businessEntryErrorText
} from '@/api/aps-v1'
import { formatUtcDate, formatUtcDateTime, formatUtcMonthDay } from '@/utils/datetime'
import {
  EXECUTION_BATCH_QTY_COLUMN_HINT,
  EXECUTION_BATCH_QTY_MISSING_TITLE
} from '@/constants/apsExecutionBatch'
import type { BusinessEntrySubmission, DeliveryKpiRowDto, OrderListItemDto } from '@/api/aps-v1'
import {
  commitmentStatusLabel,
  customerSegmentLabel,
  ORDER_TYPE_LABELS,
  orderTypeLabel,
  supplyTypeLabel
} from '@/api/aps-v1/codeLabels'
import OrderAdvanceDialog from './components/OrderAdvanceDialog.vue'
// 2026-12-02：行展开整块撤除 ⇒ 本页不再用 OrderTreePanel（它仍活在 P03 独立详情页里）
import OrderColumnSettings from './components/OrderColumnSettings.vue'
import {
  defaultOrderColumnPref,
  resolveOrderColumns,
  type OrderColumnPref
} from '@/constants/apsOrderColumns'
import { useSupplyWarehouse } from './composables/useSupplyWarehouse'
import {
  clearP02FilterPosition,
  readP02FilterPosition,
  saveP02FilterPosition,
  type P02FilterPosition
} from '@/utils/apsOrderPosition'
import {
  ORDER_DELAY_STATUSES,
  ORDER_DELAY_STATUS_LABELS,
  ORDER_RISK_LEVEL_LABELS,
  ORDER_RISK_MISSING_LABEL,
  PLAN_VERSION_STATUS_LABELS,
  planVersionStatusTag,
  reasonLabelOf,
  type DomainKey,
  type OrderDelayStatus,
  type OrderRiskLevel,
  type OrderTaskDto
} from '@/api/aps-v1/types'
import { stageLabelOf } from '@/api/aps-v1/types/stage'

import {
  ElAlert,
  ElButton,
  ElCard,
  ElDatePicker,
  ElDescriptions,
  ElDescriptionsItem,
  ElDrawer,
  ElEmpty,
  ElInput,
  ElOption,
  ElPagination,
  ElSelect,
  ElTable,
  ElTableColumn,
  ElTag,
  ElTooltip
} from 'element-plus'

const orderStore = useOrderStore()
const {
  list,
  listTotal,
  pageIndex,
  pageSize,
  listLoading,
  listError,
  summary,
  deliveryKpi,
  deliveryKpiLoading,
  deliveryKpiError,
  currentDetail,
  detailLoading,
  detailError,
  versions,
  versionsLoading,
  planVersionId,
  facets,
  /** 计划版本可见性门：后端 409 + 原因原文（null ＝ 当前版本可读） */
  versionBlocked,
  /** 已下发给后端的筛选条件（点 KPI 卡回筛写进来的两维也从这儿读） */
  query: appliedQuery
} = storeToRefs(orderStore)

const drawerVisible = ref(false)

// ===== 交付状态配色（计划派生 `riskLevel`；冻结 07 §八.2 三值 + 缺键态）=====
//
// ⚠️ 这里**不再**用 `Order.DelayStatus`（ERP/ODS 独立维度）渲染状态标签：
//   冻结 `01 §64` 红线 —— 不得用 `Order.DelayStatus` 替代当前 PlanVersion 的交付结果；
//   实测 v999333 的 O20630651 就是 `delayStatus=ON_TIME` + 计划超期 15.4 天，
//   两个结论同屏打架。现在交付判定一律读后端算好的 `riskLevel`。
const RISK_COLORS: Record<OrderRiskLevel, string> = {
  ON_TRACK: '#059669',
  AT_RISK: '#d97706',
  DELAYED: '#ef4444'
}
const RISK_TAG_TYPE: Record<OrderRiskLevel, 'success' | 'danger' | 'warning'> = {
  ON_TRACK: 'success',
  AT_RISK: 'warning',
  DELAYED: 'danger'
}
/** 缺键（未排产 / 无交期）的灰 —— 不用红色，避免把「没排」说成「出事」 */
const RISK_MISSING_COLOR = '#94a3b8'

/** 交付状态中文标签：缺键 ⇒「未排产」（**不得**落成「按期」/「未延迟」） */
function riskLabel(raw: string | undefined): string {
  if (!raw) return ORDER_RISK_MISSING_LABEL
  return ORDER_RISK_LEVEL_LABELS[raw as OrderRiskLevel] ?? raw
}
function riskColor(raw: string | undefined): string {
  if (!raw) return RISK_MISSING_COLOR
  return RISK_COLORS[raw as OrderRiskLevel] ?? RISK_MISSING_COLOR
}
function riskTagType(raw: string | undefined): 'success' | 'danger' | 'warning' | 'info' {
  if (!raw) return 'info'
  return RISK_TAG_TYPE[raw as OrderRiskLevel] ?? 'info'
}

/**
 * 主因代码标签 —— 复用冻结 `07 v5.1.13 §八.1` 的 15 码字典，与甘特页 / CTP 页同一口径
 * （不维护第二套自拟码表）。
 *
 * ⚠️ dev 2026-10-19 实测：绝大多数返回值**不在**冻结 15 码内（`BATCH_POLICY_MISSING`、中文散文等），
 * 而冻结 07:4935 明文禁止这两类。故未入字典一律降级成「待核对·<原值>」——
 * 摆出原值是诚实，臆造中文名才是造假（该漂移已出函 5号位，前端不替它兜底成正式码）。
 */
function delayReasonLabel(code: string | undefined): string {
  // 无延期原因 ⇒ '—'（该字段是**可空可选**字段，键不出现即「没有延期原因」）；
  // 有值 ⇒ 走全站唯一口径 `reasonLabelOf`（冻结 15 码 / 未入字典 →「待核对·<原值>」）。
  // 2026-10-31：原为本地查表 `REASON_CODE_LABELS[code as ReasonCode] ?? 待核对·${code}`，
  // 与甘特 / 排程解释 / CTP 页各写各的 ⇒ 收敛到共享函数，避免再次分叉。
  if (!code) return '—'
  return reasonLabelOf(code)
}
/** 延期时长 → 天/小时两态（后端给的是自然小时小数；`!= null` 而非真值判断，0 与「无值」是两态）
 *
 *  口径（5号位 2026-11-02 答复函 §三 Q3 定稿）：**按期不给 `delayHours`**（缺键 = 诚实，
 *  按期/提前无「延期时长」可言）。负值若出现属「提前」，按展示换算显示成「提前 N 天」——
 *  取绝对值会把「提前 20 天」写成「超期 20 天」，方向就反了。
 *  ⚠️ 提前与否的**判定**看 `plannedCompletionTime` 与交期之差，这里只做展示换算，不参与判定。 */
function delayHoursText(hours: number | undefined): string {
  if (hours == null) return ''
  const abs = Math.abs(hours)
  const label = hours < 0 ? '提前' : '超期'
  if (abs < 24) return `${label} ${abs.toFixed(1)} 小时`
  return `${label} ${(abs / 24).toFixed(1)} 天`
}

/**
 * 预计延期天数（列表独立列，稿 §4 P02「预计延期天数与交付状态」分列）。
 *
 * 后端给的是**自然小时差**（`delayHours`，只有延期才有值）⇒ 前端折算成天；
 * ⚠️ 口径（自然小时差 / 工作日差）待 5号位确认（致 5号位函 A4），前端不自行解释。
 * 负值 = 提前（正数提前天数）。
 */
function delayDaysText(hours: number | null | undefined): string {
  if (hours == null) return '—'
  const days = hours / 24
  const label = days > 0 ? '延期' : days < 0 ? '提前' : ''
  return `${label} ${Math.abs(days).toFixed(1)} 天`
}

// ===== Pegging 供应类型标签（冻结 07 的 9 类 SupplyType；未知值原样显示）=====
// 2026-11-18：搬进 codeLabels.ts 共用一份（订单树的数量账也读同一张表，禁各页各造）。
const supplyLabel = (raw: string | undefined): string => supplyTypeLabel(raw, '—')

/** 任务状态：冻结 TASK_STATUSES 5 态（common.ts），未知值原样显示 */
const TASK_STATUS_LABELS: Record<string, string> = {
  PLANNED: '已排产',
  RELEASED: '已释放',
  IN_PROGRESS: '执行中',
  COMPLETED: '已完成',
  CANCELLED: '已取消'
}

const apsAuth = useApsAuthStore()
const domainStore = useDomainStore()

/**
 * Domain 选项：从真实 domainStore 派生（非 mock 时即后端 Domain 列表），U41 按 dataScope 收敛
 *
 * ⚠️ **域字典漂移（5号位 2026-11-18 复函 §五）**：BJ_FAMILY_FRL / TJ_FAMILY_FRL 在域字典里
 *   是**停用态**却各带 ACTIVE 版本在产 ⇒ 若只列「启用域」，会把**有订单的域**从筛选下拉里抹掉。
 *   停用语义未定义（0号位 待裁）⇒ 前端不自行解释停用、也不隐藏 ⇒ 列**全部已知域（含停用）**
 *   并按业务范围收敛；显示名走 domainStore.label（名称表含已停用域，不会退成裸 key）。
 */
const DOMAIN_OPTIONS = computed<Array<{ value: DomainKey | 'ALL'; label: string }>>(() => {
  const list: Array<{ value: DomainKey; label: string }> = []
  for (const k of domainStore.scopedKnownDomainKeys) {
    list.push({ value: k as DomainKey, label: domainStore.label(k as DomainKey) })
  }
  return [{ value: 'ALL' as const, label: '全部' }, ...list]
})

// ===== 交期快捷区间（后端既有参数 dueDateFrom / dueDateTo，页面此前没给入口）=====
//
// 计划员每天要回答的问题是「这周/近 4 周有哪些订单要交、哪些已经逾期」，
// 而不是「按 2016 年的交期顺序翻 200 行」。故给 5 个一键区间。
//
// ⚠️ 日期基准用 **UTC 今天**：后端 `customerDueDate` 是 UTC 无时区字符串，
//    而「剩余 N 天」的显示（fmtDue）也是拿 UTC 零点与当前时刻比 —— 两处必须同基准，
//    否则芯片选中的区间和格子里的天数会对不上。
type RangeKey = 'work' | 'overdue' | 'w4' | 'w13' | 'all' | 'custom'

const RANGE_PRESETS: Array<{ key: RangeKey; label: string; desc: string }> = [
  {
    key: 'work',
    label: '近期订单',
    desc: '这批最该动手：近 28 天内要交货的，加上近 30 天内已经拖期的'
  },
  { key: 'overdue', label: '已逾期', desc: '交货日期已经过了今天的订单' },
  { key: 'w4', label: '4 周内到期', desc: '从今天起 4 周内要交货的订单' },
  { key: 'w13', label: '13 周内到期', desc: '从今天起 13 周内要交货的订单' },
  { key: 'all', label: '全部', desc: '不按交货日期挑单（含很早以前的历史积压单）' }
]

/** 相对今天偏移 n 天的 UTC 日期（YYYY-MM-DD） */
function dayOffset(offset: number): string {
  const d = new Date()
  d.setUTCDate(d.getUTCDate() + offset)
  return d.toISOString().slice(0, 10)
}

/** 区间 → 后端真实参数（dueDateFrom / dueDateTo） */
function rangeBounds(key: RangeKey): { from?: string; to?: string } {
  switch (key) {
    case 'work':
      return { from: dayOffset(-30), to: dayOffset(28) }
    case 'overdue':
      return { to: dayOffset(-1) }
    case 'w4':
      return { from: dayOffset(0), to: dayOffset(28) }
    case 'w13':
      return { from: dayOffset(0), to: dayOffset(91) }
    case 'all':
    case 'custom':
    default:
      return {}
  }
}

const activeRange = ref<RangeKey>('work')
const dueFrom = ref<string | undefined>()
const dueTo = ref<string | undefined>()
/**
 * 交期区间的**来源**：`preset` = 快捷区间给的 / `manual` = 用户手填的。
 *
 * ⚠️ 两者必须**互斥**，否则会出「隐藏叠加」：
 *   此前手填「交期起」只发 `dueDateFrom`，快捷区间留下的 `dueDateTo` **原样还在**
 *   ⇒ 用户以为改的是那个区间，实际是「新区间 ∩ 旧区间」。
 *   ⇒ 手填时先撤掉 preset 的两个边界；点快捷区间时覆盖手填值。
 */
const dueSource = ref<'preset' | 'manual'>('preset')
const rangeDesc = computed(
  () => RANGE_PRESETS.find((r) => r.key === activeRange.value)?.desc ?? '按下面自己填的日期过滤'
)

/** 当前生效的交货日期区间（写成真实日期，比写「4 周内」更好懂） */
const rangeDateText = computed(() => {
  if (activeRange.value === 'all') return '交货日期不限'
  const from = dueFrom.value
  const to = dueTo.value
  if (from && to) return `交货日期 ${from} ~ ${to}`
  if (to) return `交货日期早于 ${to}`
  if (from) return `交货日期 ${from} 之后`
  return '交货日期不限'
})

/** 落区间到后端参数（不重查 —— 供「先设好再统一刷一次」的场景用） */
function setRangeFilter(key: RangeKey): { from?: string; to?: string } {
  activeRange.value = key
  const { from, to } = rangeBounds(key)
  dueFrom.value = from
  dueTo.value = to
  dueSource.value = 'preset'
  orderStore.setFilter({ dueDateFrom: from, dueDateTo: to })
  return { from, to }
}

/** 落区间 + 重查列表与交付 KPI（KPI 分母随筛选走 ⇒ 两块一起刷） */
async function applyRange(key: RangeKey): Promise<void> {
  const { from, to } = setRangeFilter(key)
  await orderStore.applyFilter({ dueDateFrom: from, dueDateTo: to })
}

// ===== 筛选输入（全部对应后端真实 Query 参数）=====
const orderNoInput = ref('')
const piInput = ref('')
const materialInput = ref('')
/** 客户：无 distinct 端点，且后端是 `CustomerName LIKE %x%` ⇒ 自由文本，不造下拉选项 */
const customerNameInput = ref('')
/** 工厂 / 产品族：后端是**精确匹配**（`f.Code =` / `pf.Code =`）⇒ 走主数据下拉（显示中文名、传编码） */
const factoryCodeInput = ref<string | undefined>()
const productFamilyInput = ref<string | undefined>()
const delayStatusInput = ref<OrderDelayStatus | undefined>()
/**
 * ⚠️ **订单状态筛选已撤除**（用户 2026-11-29 拍板「订单状态和优先级这两个字段去掉，列表和筛选区域都去掉」）
 *   ⇒ 后端 `status` 筛参**不再由本页下发**；旧快照里残留的 `status` 由 `restoreFilterPosition` 剔掉
 *   （否则会出现「页面看不见、后台还在筛」的暗条件）。
 *   ⇒ 本页**不再持有** `statusInput`（没有可见控件 ⇒ 没有可回显的状态）。
 */
/**
 * 交付判定筛选（**计划派生**，非 ERP 的 DelayStatus）。
 *
 * 值域 = 后端 `RiskCaseExpr` 三值（`OrderQueryRepository.cs:53`）：
 * `ON_TRACK`（按期）/ `DELAYED`（延期）/ `UNSCHEDULED`（无 Task 行 或 缺交期 或 缺计划完成时刻）。
 *
 * ⚠️ `UNSCHEDULED` 在**响应**里是「缺键省略」、在**筛选**里要传字面值 ⇒ 两个方向不可互换。
 *   页面文案统一「未判定」（与交付 KPI 第三桶同名同桶，见 `common.ts` ORDER_RISK_MISSING_LABEL）。
 */
const riskLevelInput = ref<string | undefined>()

/** 交付判定筛选项（**计划派生**；值域 = 后端 `RiskCaseExpr` 三值，缺键那档叫「未判定」） */
const RISK_FILTER_OPTIONS = [
  { value: 'ON_TRACK', label: '按期' },
  { value: 'DELAYED', label: '延期' },
  { value: 'UNSCHEDULED', label: '未判定' }
] as const

// ===== 订单类型 / 仓库类型筛选（2026-11-29 用户拍板）=====
//
// ⚠️ 两个下拉**直接绑 store 的 query**（`appliedQuery`），**不另设本地 ref**：
//   点 KPI 卡 / 点交叉行会把这两维写进 store 的 query ⇒ 下拉必须显示同一份值，
//   否则会出现「列表被筛成某个仓库、下拉却是空的」。
//   「已选条件」标签行读的也是同一份 query（见 `activeFilterChips`）⇒ 三处同一真相源。
//   清除单维走 `applyFilter({ <键>: undefined })`（键值 undefined ⇒ 该维不再下发）。

/** 订单类型候选的**静态回落值**：后端 `Order.OrderType` 两值（中文名取自 `codeLabels`，不各造一份） */
const ORDER_TYPE_FILTER_OPTIONS_FALLBACK = (['SALES_ORDER', 'PRODUCTION_INSTRUCTION'] as const).map(
  (v) => ({
    value: v,
    label: ORDER_TYPE_LABELS[v]
  })
)

/**
 * 订单类型下拉候选 = **facets 给的当前范围内真实存在的类型**
 *   （后端 `facets.orderTypes`，5号位 2026-11-29 回执 §三 R3，落码 r14533～r14535）。
 *
 * ⚠️ facets **取不到**（运行侧未重建到 ≥r14535 / 接口失败）⇒ 退回静态两值（不把下拉清空）。
 * ⚠️ facets 正常但为空数组 ⇒ 下拉照实为空（该范围真没订单，不拿静态值冒充）。
 * ⚠️ 中文名走 `codeLabels` 的 `ORDER_TYPE_LABELS`（销售订单已统一改称「客户订单」）；
 *   词典未收录的值**原样透出后端码**（不猜、不吞）。
 */
const orderTypeFilterOptions = computed(() => {
  const rows = facets.value?.orderTypes
  if (!rows) return ORDER_TYPE_FILTER_OPTIONS_FALLBACK
  return rows.map((r) => ({ value: r.value, label: orderTypeLabel(r.value) }))
})

/**
 * 仓库类型候选（**回落用**：真实数据累计制，与执行部门 `seenDeptCodes` 同款）
 *
 * ⚠️ 后端 `facets` 原**不提供**仓库类型候选 ⇒ 旧实现只能从**真实数据**里累计：
 *   列表行 `warehouseCategory` ＋ 交付 KPI 的仓库分区行。
 * ⚠️ **必须累计**（不能只用当前响应）：筛掉某个仓库后列表里就只剩那个仓库
 *   ⇒ 不累计的话，下拉会只剩「当前选中的那一个」，用户再也切不回别的仓库。
 *
 * ✅ **11-29 R3 起本累计制降为「回落」**：facets 已给 `warehouseCategories`（显示串，一次给全）
 *   ⇒ 主路径见下方 `warehouseCategoryOptions`；只有 facets 取不到时才用这里累计出来的值。
 */
const seenWarehouseCategories = ref<string[]>([])
function rememberWarehouseCategories(cats: Array<string | null | undefined>): void {
  const add = cats.filter((c): c is string => !!c && !seenWarehouseCategories.value.includes(c))
  if (add.length) seenWarehouseCategories.value = [...seenWarehouseCategories.value, ...add]
}
watch(list, (rows) => rememberWarehouseCategories(rows.map((r) => r.warehouseCategory)), {
  immediate: true
})
watch(deliveryKpi, (kpi) => {
  const rows = kpi?.rows ?? []
  rememberWarehouseCategories(
    rows
      .filter((r) => r.orderType == null && r.warehouseCategory != null)
      .map((r) => r.warehouseCategory)
  )
})

/**
 * 仓库类型下拉候选 = **facets 给的当前范围内真实存在的仓库类型**
 *   （后端 `facets.warehouseCategories`，5号位 2026-11-29 回执 §三 R3，落码 r14533～r14535）。
 *
 * ⚠️ facets 取不到 ⇒ 回落「真实数据累计」值（**不清空下拉**，用户仍能选）。
 * ⚠️ facets 正常但为空数组 ⇒ 下拉照实为空（该范围真没订单）。
 * ⚠️ 值是**显示串**（现场库／追加工现场库／出口制品库），与 `warehouseCategory` 筛参同一命名空间
 *   ⇒ 前端**不翻译、不推断**（禁由仓码或物料属性推）。
 */
const warehouseCategoryOptions = computed<string[]>(() => {
  const rows = facets.value?.warehouseCategories
  if (!rows) return seenWarehouseCategories.value
  return rows.map((r) => r.value).filter((v) => !!v)
})

/**
 * 两个下拉的变更回调（**只改自己那一维**）
 *
 * ⚠️ ElSelect 清空时回传的是**空串**（不一定是 `undefined`）⇒ 统一归一成 `undefined`
 *   （`applyFilter` 展开覆盖，键值 undefined ⇒ 该维不再下发、标签行也同步消失）。
 */
function onOrderTypeChange(v: string | undefined | null): void {
  void orderStore.applyFilter({ orderType: v || undefined })
}
function onWarehouseCategoryChange(v: string | undefined | null): void {
  void orderStore.applyFilter({ warehouseCategory: v || undefined })
}

// 换版本 ⇒ 仓库类型候选作废（不同版本的仓库分类源不同，留着旧值会选出 0 行）
watch(planVersionId, () => {
  seenWarehouseCategories.value = []
})

// ===== 筛选区分层：基础搜索 / 高级搜索 =====
//
// 依据：收口核对稿 v0.2 §4 P02「按日期、客户、订单属性、Stage/物料、版本等服务端检索」。
// ⚠️ 稿**没有**「基础搜索 / 高级搜索」这个措辞（line 172 的「全量服务端搜索」整条在【待核】），
//   分层是 4号位 依五个检索维度做的**前端布局**取舍，不改契约、不新增后端参数。
const advancedFilterOpen = ref(false)

// ===== 主数据下拉（工厂 / 产品族）=====
//
// 来源：3号位 `GET /api/governance/factories` / `GET /api/governance/product-families`
//  （Domain 维护页同一份主数据，非本页自造 ⇒ 与「域定义」里选的工厂/产品族永远对得上）
const factoryOptions = ref<Array<{ code: string; name: string }>>([])
const familyOptions = ref<Array<{ code: string; name: string }>>([])
const dictError = ref<string>('')

/**
 * 工厂下拉按**业务范围**收窄。
 *
 * 后端 `OrderQueryController.QueryOrders` 对入参做范围校验：
 * `factoryCode` 不在授权范围内 ⇒ 直接 403「Factory 范围越界」。
 * ⇒ 下拉若把范围外的工厂摆出来，用户点一下就撞 403（自己找的坑）。
 * 全局范围（isGlobal）⇒ 全部可选；受限范围 ⇒ 只列授权内的。
 */
const visibleFactories = computed(() => {
  const allowed = apsAuth.isGlobalScope ? [] : (apsAuth.dataScope.factoryCodes ?? [])
  if (allowed.length === 0) return factoryOptions.value
  return factoryOptions.value.filter((f) => allowed.includes(f.code))
})

/**
 * 产品族下拉候选 = **当前版本下真实存在的族**（后端 `facets.productFamilyCodes`）。
 *
 * 旧实现列主数据全量 53 项 ⇒ 其中 52 项在任一版本下必然查出 0 条：
 * 一个计划版本只含**一个**产品族（冻结 `01 §2`：Domain 范围只有 `FAMILY`（单族）与
 * `FACTORY_FAMILY`（厂×单族）两种 ⇒ 域内恒 1 族）。dev 实测 30/30 个可见版本的
 * `facets.productFamilyCodes` 都只有 1 项（PV 999473→FRL、PV 999633→CYL、PV 999639→JS…）。
 *
 * ⚠️ facets **取不到**（未加载 / 接口失败）⇒ 退回主数据全量（不把下拉清空，用户仍可手打）。
 * ⚠️ facets 正常但为空数组 ⇒ 下拉为空（该版本真没订单 ⇒ 照实空，不拿全量冒充）。
 * ⚠️ 主数据里没有的族码 ⇒ 名称回落成编码本身（**绝不臆造中文名**）。
 */
const visibleFamilies = computed(() => {
  const all = familyOptions.value
  const codes = facets.value?.productFamilyCodes
  if (!codes) return all
  const nameOf = new Map(all.map((f) => [f.code, f.name]))
  return codes.map((c) => ({ code: c.value, name: nameOf.get(c.value) ?? c.value }))
})

async function loadMasterData(): Promise<void> {
  try {
    const [factories, families] = await Promise.all([
      domainApi.listFactories(),
      domainApi.listProductFamilies()
    ])
    factoryOptions.value = factories.map((f) => ({ code: f.code, name: f.name }))
    familyOptions.value = families.map((f) => ({ code: f.code, name: f.name }))
    dictError.value = ''
  } catch (err) {
    factoryOptions.value = []
    familyOptions.value = []
    dictError.value = (err as Error)?.message ?? '加载工厂/产品族字典失败'
  }
}

/** 编码 → 中文名（字典里没有就原样显示编码，绝不臆造名字） */
function factoryLabel(code?: string | null): string {
  const raw = (code ?? '').trim()
  if (!raw) return '—'
  return factoryOptions.value.find((f) => f.code === raw)?.name ?? raw
}
function familyLabel(code?: string | null): string {
  const raw = (code ?? '').trim()
  if (!raw) return '—'
  return familyOptions.value.find((f) => f.code === raw)?.name ?? raw
}

/**
 * 客户单元格文案（R1，5号位 2026-11-29 回执 §一）
 *
 * 生产指示单**源侧（ERP）就没有客户**：staging 实测 PI 0/7,601、SO 2,646/2,646
 * （`Order_Canonical` 镜像逐值一致 ⇒ 非本链丢数）⇒ 缺客户的生产指示单显
 * 「**生产指示（无客户）**」（5号位认可此措辞），不显「—」。
 *
 * ⚠️ 只对 `orderType=PRODUCTION_INSTRUCTION` 生效；其它订单类型缺客户仍显「—」（不硬套）。
 */
function customerTextOf(order: {
  orderType?: string | null
  customerName?: string | null
}): string {
  if (order.customerName) return order.customerName
  if (order.orderType === 'PRODUCTION_INSTRUCTION') return '生产指示（无客户）'
  return '—'
}

// ===== 执行部门（生产课）筛选 · OR3 丙 =====
//
// 依据：3号位《P02订单页业务范围…回执 v1.0_20261124》§二 OR1（裁丙）/ OR3（可落码零 DDL）；
//       落码：5号位 r14409～r14414（dev 已部署，2026-11-27 实测 total 10,247 → 带课筛 1,497）。
//
// ① 行上集合列 `execDepartmentCodes`（该单各工序执行部门去重）；
// ② 服务端筛参 `departmentCode`（**逗号多值**，后端 `ParseCsv`）。
//
// ⚠️ **可见性不按本维收窄**（丙）：本筛只筛「命中集」，不改谁能看这张表；
//   订单侧默认口径仍是 Factory+Domain（车间计划员看到全厂订单，是既定裁定，不是缺陷）。
//
// 候选源两条，都取真值，**取不到不回落全量**（fail-closed）：
//  ① 主数据 `GET /api/production-departments`（296 个生产课，挂 `aps.resource_calendar.view`）
//     —— 车间计划员（`aps.planner`）无此权限 ⇒ dev 实测 403（2026-11-27）。
//  ② 403/失败 ⇒ 退回「本列表已加载到的执行部门」（行上 `execDepartmentCodes` 累积）
//     ⇒ 只列真出现过的课；下拉仍可手打 DeptCode 补齐。
const execDeptInput = ref<string[]>([])
/** 主数据生产课（取不到 = 空数组） */
const deptMasterOptions = ref<Array<{ code: string; name: string }>>([])
/** 已加载行上出现过的执行部门（累积；主数据取不到时的候选兜底） */
const seenDeptCodes = ref<string[]>([])

const deptOptions = computed<Array<{ code: string; name: string }>>(() => {
  if (deptMasterOptions.value.length) return deptMasterOptions.value
  return seenDeptCodes.value.map((c) => ({ code: c, name: c }))
})

/**
 * 行上执行部门并入候选（**累积**，不随筛选塌缩）
 *
 * ⚠️ 若每次都按当前页重算，用户选中某一课后列表只剩该课 ⇒ 候选塌缩成它自己
 *   ⇒ 再也切不出去（自锁）。故累积保留见过的编码。
 */
watch(list, (rows) => {
  const add = new Set<string>()
  for (const row of rows) {
    for (const code of row.execDepartmentCodes ?? []) {
      if (code) add.add(code)
    }
  }
  if (!add.size) return
  const merged = Array.from(new Set([...seenDeptCodes.value, ...add]))
  if (merged.length !== seenDeptCodes.value.length) seenDeptCodes.value = merged
})

async function loadDeptMasterData(): Promise<void> {
  try {
    // ⚠️ `silent: true`：无 `aps.resource_calendar.view` 的角色会 403，
    //    本页有兜底候选（行上已加载到的执行部门）⇒ 不必弹错误提示打扰用户。
    const rows = await departmentLookupApi.listProductionDepartmentsOrThrow({ silent: true })
    deptMasterOptions.value = rows.map((d) => ({ code: d.deptCode, name: d.deptName }))
  } catch {
    // 无 `aps.resource_calendar.view` ⇒ 403 ⇒ 退回「已加载到的执行部门」（不回落全量）
    deptMasterOptions.value = []
  }
}

/** 执行部门多选 → 逗号多值入参（后端 `ParseCsv`） */
function onExecDeptChange(v: string[] | undefined): void {
  const codes = (v ?? []).map((s) => String(s).trim()).filter(Boolean)
  execDeptInput.value = codes
  void orderStore.applyFilter({ departmentCode: codes.length ? codes.join(',') : undefined })
}

// ===== 文本筛选：400ms 防抖 =====
//
// 旧实现 watch 六个输入框，每敲一个字就 `loadList` 一次（每个键一次后端请求）。
// 现在：文本框 400ms 防抖；下拉/日期即刻生效（选择本身就是一次明确动作）。
const TEXT_FILTER_DEBOUNCE_MS = 400
let textTimer: ReturnType<typeof setTimeout> | null = null
/** 重置时抑制一次 watch（否则重置后 400ms 又补打一次请求） */
const suppressTextWatch = ref(false)

watch([orderNoInput, piInput, materialInput, customerNameInput], () => {
  if (suppressTextWatch.value) {
    suppressTextWatch.value = false
    return
  }
  if (textTimer) clearTimeout(textTimer)
  textTimer = setTimeout(() => {
    void orderStore.applyFilter({
      orderNo: orderNoInput.value || undefined,
      productionInstructionNo: piInput.value || undefined,
      materialCode: materialInput.value || undefined,
      customerName: customerNameInput.value || undefined
    })
  }, TEXT_FILTER_DEBOUNCE_MS)
})

onUnmounted(() => {
  if (textTimer) clearTimeout(textTimer)
})

/**
 * 手填交期起 / 交期止 ⇒ **与快捷区间互斥**（先撤掉 preset 留下的边界，再落手填值）
 *
 * ⚠️ 旧实现只发改动的那一端 ⇒ 快捷区间的另一端**原样残留**（隐藏叠加）。
 */
function onDueFromChange(v: string | null | undefined): void {
  const next = v || undefined
  dueFrom.value = next
  activeRange.value = 'custom'
  const patch: { dueDateFrom?: string; dueDateTo?: string } = { dueDateFrom: next }
  if (dueSource.value === 'preset') {
    dueSource.value = 'manual'
    patch.dueDateTo = undefined
    dueTo.value = undefined
  }
  void orderStore.applyFilter(patch)
}

function onDueToChange(v: string | null | undefined): void {
  const next = v || undefined
  dueTo.value = next
  activeRange.value = 'custom'
  const patch: { dueDateFrom?: string; dueDateTo?: string } = { dueDateTo: next }
  if (dueSource.value === 'preset') {
    dueSource.value = 'manual'
    patch.dueDateFrom = undefined
    dueFrom.value = undefined
  }
  void orderStore.applyFilter(patch)
}

/** 清掉交期条件（已选条件标签的删除动作）⇒ 回到「不限」，快捷区间高亮「全部」 */
function clearDueFilter(): void {
  dueFrom.value = undefined
  dueTo.value = undefined
  dueSource.value = 'preset'
  activeRange.value = 'all'
  void orderStore.applyFilter({ dueDateFrom: undefined, dueDateTo: undefined })
}

function onDelayStatusChange(v: OrderDelayStatus | undefined): void {
  delayStatusInput.value = v
  void orderStore.applyFilter({ delayStatus: v })
}

function onRiskLevelChange(v: string | undefined): void {
  riskLevelInput.value = v
  void orderStore.applyFilter({ riskLevel: v })
}

function onFactoryChange(v: string | undefined): void {
  factoryCodeInput.value = v
  void orderStore.applyFilter({ factoryCode: v })
}

function onFamilyChange(v: string | undefined): void {
  productFamilyInput.value = v
  void orderStore.applyFilter({ productFamilyCode: v })
}

async function onVersionChange(v: number): Promise<void> {
  // store 切版本会清空全部筛选并重查（既有语义）；交期区间跟着版本走 ⇒ 再落一次区间并重查。
  await orderStore.setPlanVersion(v)
  await applyRange(activeRange.value)
}

async function onResetSearch(): Promise<void> {
  suppressTextWatch.value = true
  orderNoInput.value = ''
  piInput.value = ''
  materialInput.value = ''
  customerNameInput.value = ''
  factoryCodeInput.value = undefined
  productFamilyInput.value = undefined
  delayStatusInput.value = undefined
  riskLevelInput.value = undefined
  execDeptInput.value = []
  orderStore.clearFilter()
  await applyRange('work')
  // watch 若这次没被触发（输入框本来就是空的），标记要在这里回收，否则下一次真输入会被吞掉
  suppressTextWatch.value = false
}

// ===== 已选条件（标签行）=====
//
// 为什么要有：最常见的错筛是「忘了快捷区间还开着，又手填了交期」——
// 页面上一堆输入框看不出哪几个真的生效 ⇒ 每条生效条件摆一个可单独删除的标签。
/** 一条生效的筛选条件（标签 + 清除动作） */
interface ActiveFilterChip {
  key: string
  label: string
  clear: () => void
}

/** 高级区里已生效的条件数（折叠时也在按钮上显示，避免「藏起来忘了」） */
const advancedFilterCount = computed(() => {
  let n = 0
  if (factoryCodeInput.value) n++
  if (productFamilyInput.value) n++
  n += execDeptInput.value.length
  if (riskLevelInput.value) n++
  if (delayStatusInput.value) n++
  // 客户名称（2026-11-29 移进高级）与仓库类型（2026-11-29 新增）也算「高级区里已生效的条件」
  if (customerNameInput.value) n++
  if (appliedQuery.value.warehouseCategory) n++
  return n
})

const activeFilterChips = computed<ActiveFilterChip[]>(() => {
  const chips: ActiveFilterChip[] = []
  // 文本类：清掉输入框即可（防抖 watch 会把新值发回后端）
  if (orderNoInput.value) {
    chips.push({
      key: 'orderNo',
      label: `订单号 ${orderNoInput.value}`,
      clear: () => (orderNoInput.value = '')
    })
  }
  if (piInput.value) {
    chips.push({
      key: 'pi',
      label: `生产指示号 ${piInput.value}`,
      clear: () => (piInput.value = '')
    })
  }
  if (materialInput.value) {
    chips.push({
      key: 'material',
      label: `物料编码 ${materialInput.value}`,
      clear: () => (materialInput.value = '')
    })
  }
  if (customerNameInput.value) {
    chips.push({
      key: 'customer',
      label: `客户 ${customerNameInput.value}`,
      clear: () => (customerNameInput.value = '')
    })
  }
  if (dueFrom.value || dueTo.value) {
    const text =
      dueFrom.value && dueTo.value
        ? `交货日期 ${dueFrom.value} ~ ${dueTo.value}`
        : dueFrom.value
          ? `交货日期 ${dueFrom.value} 之后`
          : `交货日期早于 ${dueTo.value}`
    chips.push({ key: 'due', label: text, clear: clearDueFilter })
  }
  // 下拉类：各自的后端参数一一对应
  if (factoryCodeInput.value) {
    chips.push({
      key: 'factory',
      label: `工厂 ${factoryLabel(factoryCodeInput.value)}`,
      clear: () => onFactoryChange(undefined)
    })
  }
  if (productFamilyInput.value) {
    chips.push({
      key: 'family',
      label: `产品族 ${familyLabel(productFamilyInput.value)}`,
      clear: () => onFamilyChange(undefined)
    })
  }
  for (const code of execDeptInput.value) {
    chips.push({
      key: `dept-${code}`,
      label: `执行部门 ${deptOptions.value.find((d) => d.code === code)?.name ?? code}`,
      clear: () => onExecDeptChange(execDeptInput.value.filter((c) => c !== code))
    })
  }
  if (riskLevelInput.value) {
    const opt = RISK_FILTER_OPTIONS.find((o) => o.value === riskLevelInput.value)
    chips.push({
      key: 'risk',
      label: `交付判定 ${opt?.label ?? riskLevelInput.value}`,
      clear: () => onRiskLevelChange(undefined)
    })
  }
  if (delayStatusInput.value) {
    chips.push({
      key: 'delayStatus',
      label: `ERP 订单延迟标记 ${ORDER_DELAY_STATUS_LABELS[delayStatusInput.value]}`,
      clear: () => onDelayStatusChange(undefined)
    })
  }
  // 点 KPI 卡回筛带回来的两维（仓库类型 / 订单类型）：**必须显出来**（2026-11-29 用户反馈）
  //
  // ⚠️ 这两维**没有本地输入框**（只由点卡/点交叉行写进 store 的 query）⇒ 以前点完卡：
  //   ① 列表被筛成某个仓库，但「已选条件」标签行**什么都不显示**（用户不知道自己正被筛着）；
  //   ② 唯一的清除入口是「重置」，而它会把交期区间一并打回「近期订单」⇒ 越点越乱。
  // ⇒ 这里补两个标签，各自可单独 × 掉（只清自己那一维，其余条件与交期区间原样保留）。
  const appliedWarehouse = appliedQuery.value.warehouseCategory
  if (appliedWarehouse) {
    chips.push({
      key: 'warehouse',
      label: `仓库类型 ${appliedWarehouse}`,
      clear: () => void orderStore.applyFilter({ warehouseCategory: undefined })
    })
  }
  const appliedOrderType = appliedQuery.value.orderType
  if (appliedOrderType) {
    chips.push({
      key: 'orderType',
      label: `订单类型 ${orderTypeLabel(appliedOrderType, '未标注')}`,
      clear: () => void orderStore.applyFilter({ orderType: undefined })
    })
  }
  return chips
})

// ===== 版本下拉标签 =====
function versionLabel(id: number): string {
  const v = versions.value.find((x) => x.id === id)
  return v ? `${v.versionCode}（${PLAN_VERSION_STATUS_LABELS[v.status] ?? v.status}）` : String(id)
}

/** 顶部版本摘要（真实版本的时间窗 / 状态），别让用户对着一串裸 id 猜 */
const currentVersionLabel = computed(() => {
  const v = orderStore.currentVersion
  if (!v) return ''
  const s =
    v.planHorizonStart && v.planHorizonEnd
      ? ` ｜ 时间窗 ${formatUtcMonthDay(v.planHorizonStart)} ~ ${formatUtcMonthDay(v.planHorizonEnd)}`
      : ''
  return `${domainStore.label(v.domainKey)} ｜ 版本 #${v.id}${s}`
})

/**
 * **计划版本可见性门**的页内提示（2026-12-03）
 *
 * 依据 5号位 2026-12-03《P02 只读池化入口已上线…》§五（PV 可见性门 r14678）：
 *   P02 四端点对**非 ACTIVE/ARCHIVED** 的计划版本返 **409 + 原因**，
 *   「计划版本正在生成（BUILDING），暂不可查看」这类**后端原话**直接摆出来。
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
 * 版本状态的大白话提示（2026-11-12）
 *
 * 工厂用户看到一版「全是未排产」的订单时，第一反应是「系统坏了」。
 * 其实多数情况是**这一版还没发令 / 算失败 / 已被顶替**——把状态翻译成人话即可。
 *
 * ⚠️ 2026-12-03：后端加了**计划版本可见性门**（r14678）后，FAILED/Computing/BUILDING/CANDIDATE
 *   这几类版本**读不到数据**（后端返 409，不是「读到一批未排产订单」）⇒
 *   下面按状态说的「都显示成未排产」已经不成立 ⇒ **让位给 `versionBlockedNotice`**（照后端原因说）。
 */
const versionNotice = computed<{ type: 'error' | 'warning' | 'info'; text: string } | null>(() => {
  const v = orderStore.currentVersion
  if (!v) return null
  // 已被可见性门挡住 ⇒ 下面按状态的话术不成立（版本已被后端显式拒读）
  if (versionBlocked.value) return null
  switch (v.status) {
    case 'FAILED':
      return {
        type: 'error',
        text: '这一版排产失败，没有排产结果。订单本身还在，但看不到排产任务；换一版看。'
      }
    case 'Computing':
      return { type: 'warning', text: '这一版还在计算中，排产结果可能不完整，过一会儿再看。' }
    case 'BUILDING':
      return {
        type: 'warning',
        text: '这一版还没发令，订单暂时没有排产任务，所以都显示成「未排产」。'
      }
    case 'ARCHIVED':
      return { type: 'info', text: '这一版已经被更新的版本顶替，看到的是当时的排产结果。' }
    case 'CANDIDATE':
      return {
        type: 'info',
        text: '这一版算完待确认，还没有生效为正式版本，确认后才会成为当前生效版本。'
      }
    default:
      return null
  }
})

/** 全版本都未排产时的补充说明（ACTIVE 版也可能没排产任务） */
const allUnscheduledNotice = computed<string | null>(() => {
  const s = summary.value
  if (!s || !s.totalCount) return null
  if (s.unscheduledCount === s.totalCount) {
    return '这一版的订单都还没有排产任务（未排产），所以看不到「APS 预计完成时间」。'
  }
  return null
})

// ===== 交付 KPI（取 /api/order-query/delivery-kpi，5号位 2026-11-17 B2）=====
//
// ⚠️ 口径换源（5号位 11-17 复函 §五）：
//   交付 KPI 唯一口径 = 本端点（判定式与列表 `riskLevel` 逐字同文，且**随筛选走**）；
//   旧 summary 三桶（按期/延迟/未排产）**不再当 KPI 展示** —— 两者并排读会自相矛盾。
//   summary 只留两个非 KPI 用途：整版订单总数、整版「都还没排产」提示。
//
// 三张卡 = 总计 / 生产指示 / 客户订单（后端 GROUPING SETS 单扫出来的分区行）。
// ⚠️ 「日期/计划不可判定」**单列显示**，不并进按期或延期任一侧（未判定不占率）。
// ⚠️ 目标达成率：`targetPercent` 键缺 ⇒ **不渲染**（不显 0、不显「未提供」）。
// ⚠️ 仓库类型分区：KPI 行拿不到 `warehouseCategory` 键 ⇒ **不出该卡**（不是出空卡）。
//   （2026-11-29 上午 dev 实测：后端已回显 partitionBy=warehouse 但分区行未投影该键 ⇒ 卡片不渲染；
//    **同日 5号位 r14531 已加别名修复**，分区行现带该键 ⇒ 正常出卡。）
const totalCount = computed(() => summary.value?.totalCount ?? null)

/**
 * 一行的「分区维度键」—— 定位分区行用。
 *
 * ⚠️ 2026-11-29（仓库类型分区）：分区键随 `partitionBy` 变（仓库模式落 `warehouseCategory`，
 *   旧模式落 `materialType`）⇒ 判「这行是不是分区行」必须两个键都认，否则：
 *   ① 只认 `materialType` ⇒ 仓库模式下**每个**分区行都被误判成「非分区行」；
 *   ② 只认 `warehouseCategory` ⇒ 旧模式（后端未落该批）下分区行被误判成总计行。
 */
function partitionKeyOf(r: DeliveryKpiRowDto): string | null {
  return r.warehouseCategory ?? r.materialType ?? null
}

/** 分区行 → 卡片（总计行 `orderType` 缺键 ⇒ 用 `== null` 认，勿用 `=== ''`）
 *
 * ⚠️ **定位必须同时看两个键**（`orderType` ＋ 分区维度键）：
 *   后端有四组行（总计 / 仅订单类型 / 仅分区维度 / 交叉），
 *   「仅分区维度」那组的 `orderType` **也是 null** ⇒ 只判 `orderType == null`
 *   会把「现场库」那行误当总计 ⇒ 总计行 = 两个键都缺；订单类型行 = 有 orderType 且无分区键。
 */
const kpiCards = computed(() => {
  const rows = deliveryKpi.value?.rows ?? []
  const total = rows.find((r) => r.orderType == null && partitionKeyOf(r) == null)
  const pi = rows.find((r) => r.orderType === 'PRODUCTION_INSTRUCTION' && partitionKeyOf(r) == null)
  const so = rows.find((r) => r.orderType === 'SALES_ORDER' && partitionKeyOf(r) == null)
  /**
   * 竖条颜色 2026-11-18 改中性：原 PI 绿 / SO 红，与卡内绿「按期」红「延期」同色，
   * 工厂用户会把竖条读成「这单类型好/坏」⇒ 只留深浅（总计深一档）区分，不带好坏语义。
   */
  const defs = [
    { key: 'total', label: '总计', color: '#64748b', row: total },
    { key: 'pi', label: '生产指示', color: '#cbd5e1', row: pi },
    { key: 'so', label: '客户订单', color: '#cbd5e1', row: so }
  ]
  return defs.filter((d) => d.row).map((d) => ({ ...d, row: d.row! }))
})

/** 率：后端给的是 %（分母为 0 ⇒ null）。**null 不显 0%**，显「—」。 */
function kpiRateText(v: number | null | undefined): string {
  if (v == null) return '—'
  return `${v}%`
}

/**
 * 可配置目标（客户订单整单按期率目标）—— 稿 §4 P02「可配置目标」
 *
 * ⚠️ 后端 `targetPercent` **整键省略**（0号位 Q-c 裁「可配置目标禁我方自选源，待 3号位 合同核对」）
 *   ⇒ 键缺时**整块不渲染**（不显 0%、不显「未提供」、**绝不写死 95%**）。
 * ⚠️ **只在客户订单分组展示**（稿：「在适用的客户订单分组展示」）
 *   ⇒ 生产指示（PI）不是客户承诺交期，**不得**把客户目标套到 PI 上。
 * ⚠️ 目标是**优化阈值**，不是本次成绩 ⇒ 与实际率分列，不合并成一个数。
 */
const soTarget = computed(() => {
  const target = deliveryKpi.value?.targetPercent
  if (target == null) return null
  const actual = kpiCards.value.find((c) => c.key === 'so')?.row.onTimeRatePct ?? null
  return { target, actual, achieved: actual == null ? null : actual >= target }
})

/**
 * 统计卡点击回筛（稿 §4 P02「点击即筛选并定位对象」）。
 *
 * ✅ 2026-11-23（5号位 复函 **A5** 已落码）：`orderType`/`materialType` 两筛参进列表/KPI 同一 WHERE
 *   ⇒ PI/SO 分区卡、FG/WIP 分区卡、FG/WIP×SO/PI 交叉行都能**精确回筛**（点卡与 KPI 同集合）。
 *
 * ✅ 2026-11-29（5号位 知会 §一，落码 r14512）：分区维度改按**仓库类型** ⇒ 两筛参换成
 *   `orderType` / **`warehouseCategory`**（物料大分类筛参本页不再下发）。
 *
 * ⚠️⚠️ 2026-11-29（用户拍板新增「订单类型 / 仓库类型」两个下拉后，**回筛语义随之改**）：
 *   **KPI 的数字是在「当前筛选」下算出来的**（11-29 dev 实测：加 `orderType=PRODUCTION_INSTRUCTION`
 *   ⇒ 总计 7,601；加 `warehouseCategory=现场库` ⇒ 总计 7,275）⇒ 点卡**只能在本筛选内收窄**，
 *   不能把用户已选的另一维冲掉，否则「卡上写的数」和「点完列出的数」会对不上。
 *   ⇒ 规则：**卡只设定它自己代表的那一维；不代表的那一维保持用户当前选择**
 *     （旧口径「不传=清除该维」只适用于「卡里两维都有」时的显式设定，现已改为「不传=不改」）。
 *   - 点仓库卡 ⇒ 设 `warehouseCategory`（+风险桶），**保留** `orderType`；
 *   - 点生产指示/客户订单卡 ⇒ 设 `orderType`（+风险桶），**保留** `warehouseCategory`；
 *   - 点「总计」卡 ⇒ 两维都不设（总计＝不限订单类型／仓库类型），只设风险桶；
 *   - 点交叉行 ⇒ 两维都显式设（那一行同时代表仓库类型与订单类型）。
 */
async function filterByKpi(opts: {
  orderType?: string
  warehouseCategory?: string
  riskLevel?: string
}): Promise<void> {
  riskLevelInput.value = opts.riskLevel
  // ⚠️ 只写「要设的键」：`applyFilter` 是展开覆盖，**没写的键保持原值** ⇒ 不代表该维的键不传。
  const patch: Partial<typeof appliedQuery.value> = { riskLevel: opts.riskLevel }
  if (opts.orderType !== undefined) patch.orderType = opts.orderType
  if (opts.warehouseCategory !== undefined) patch.warehouseCategory = opts.warehouseCategory
  await orderStore.applyFilter(patch)
}

/** 总计/PI/SO 卡 key → 后端 orderType 筛参（总计＝**不设该维**，保留用户当前选择） */
function orderTypeOfCardKey(key: string): string | undefined {
  if (key === 'pi') return 'PRODUCTION_INSTRUCTION'
  if (key === 'so') return 'SALES_ORDER'
  return undefined
}

/** 总计/生产指示/客户订单 卡的按期/延期/未判定：点一下把列表筛到该卡该桶 */
function onKpiBucketClick(cardKey: string, level: string): void {
  void filterByKpi({ orderType: orderTypeOfCardKey(cardKey), riskLevel: level })
}

/** 仓库类型分区卡的按期/延期/未判定：按仓库类型（+可选风险桶）回筛（**保留订单类型选择**） */
function onWarehouseBucketClick(warehouseCategory: string, level?: string): void {
  void filterByKpi({ warehouseCategory, riskLevel: level })
}

/** 仓库类型 × 订单类型 交叉行：按 orderType + warehouseCategory 回筛（两维都是该行代表的 ⇒ 都显式设） */
function onCrossRowClick(row: { warehouseCategory: string; row: { orderType?: string } }): void {
  void filterByKpi({ orderType: row.row.orderType, warehouseCategory: row.warehouseCategory })
}

/* ===== 仓库类型分区（2026-11-29 改；5号位 知会 §一 落码 r14512）=====
 *
 * ✅ 依据：5号位-2026-11-29-知会4号位《需求与供给页物料大分类改仓库类型…》§一
 *   （Owner 11-29 指令「本页物料大分类按仓库类型分类」）＋用户 11-29 拍板
 *   「去掉物料大分类，改成仓库和订单类型方式」。
 * ✅ 判据＝后端 `warehouseCategory` **显示串**（如 现场库 / 追加工现场库 / 出口制品库；
 *   值随源变——见文件头 11-29 r14531 条：源＝**订单自己的仓**），
 *   前端**不再翻译、不再推断**（禁由品番前缀 / ERP 工序属性 / Routing 猜）。
 * ✅ 各仓库类型**逐行独立成区、不合并不隐藏**（比率各自独立，禁止混算）。
 * ⚠️ 行定位：`orderType == null && warehouseCategory != null` ⇒ **仓库维度行**；
 *   `orderType != null && warehouseCategory != null` ⇒ **交叉行**（仓库类型 × 订单类型）。
 *   （两个键都缺 ⇒ 总计行；只有 orderType ⇒ 仅订单类型行。）
 * ⚠️ **只认 `warehouseCategory`**（不回落 `materialType`）⇒ 后端未落该批时
 *   本块**整块不渲染**（不出空卡、不回落物料大分类）。
 */
const warehouseCards = computed(() => {
  const rows = deliveryKpi.value?.rows ?? []
  return rows
    .filter((r) => r.orderType == null && r.warehouseCategory != null)
    .map((r) => ({
      key: r.warehouseCategory!,
      label: r.warehouseCategory!,
      row: r
    }))
    .sort((a, b) => b.row.totalOrders - a.row.totalOrders)
})

/** 仓库类型 × 订单类型 交叉行（正交分组的叶子层） */
const warehouseCrossRows = computed(() => {
  const rows = deliveryKpi.value?.rows ?? []
  return rows
    .filter((r) => r.orderType != null && r.warehouseCategory != null)
    .map((r) => ({
      warehouseCategory: r.warehouseCategory!,
      warehouseLabel: r.warehouseCategory!,
      orderTypeLabel: orderTypeLabel(r.orderType, '未提供'),
      row: r
    }))
    .sort((a, b) => b.row.totalOrders - a.row.totalOrders)
})

/**
 * 计划完成时间的取数来源角标（后端 `plannedCompletionSource`）。
 *
 * 2026-11-18 用户口径：内部术语不上页面（原文「口径来源：按本版任务的最晚完成时间算（读模型）」），
 * 但 5号位 B2 要求的**行为**（后端切 `formal` 时前端不改代码）要保留 ⇒ 换成一句短中文。
 * ⚠️ 未知值**原样透出**（不臆造中文），与其它词典口径一致。
 *
 * 2026-11-18（5号位 复函V §四 收讫条件）：`readmodel_task_max → formal` 的语义切换
 *   **用户须可感知** ⇒ 两个已知值的中文标签**必须明显不同**（测算值 vs 正式结果），
 *   **禁静默升级**；该条件已进后端护栏语义表第 10 行，我方两头夹
 *   （前端自证：`scripts/selfverify-order-kpi-source-label.mjs`）。
 */
const kpiSourceText = computed(() => {
  const src = deliveryKpi.value?.plannedCompletionSource
  if (!src) return ''
  // ⚠️ 两个已知来源的标签**必须明显不同**（5号位 2026-11-18 复函V §四 条件）：
  //   值一变（读模型测算 → 正式归集结果）标签就换，**禁静默升级**（用户须可感知口径切换）。
  if (src === 'readmodel_task_max') return '计划完成时间取自排产任务（测算值）'
  if (src === 'formal') return '计划完成时间取自正式归集（正式结果）'
  // 未知值：原样透出后端码，**不得**回落成上面任一标签（否则等于假装口径没变）
  return `计划完成时间取自：${src}`
})

/** KPI 区的空态说明（版本不存在 / 越权 / 当前筛选无订单） */
const kpiEmptyText = computed<string | null>(() => {
  const k = deliveryKpi.value
  if (!k) return null
  if (k.versionExists === false) return '这一版不存在或已被清理，没有交付指标'
  if (k.scopeDenied) return '没有这一版的查看权限，看不到交付指标'
  if (!kpiCards.value.length) return '当前筛选下没有订单，没有交付指标'
  return null
})

// ===== 页码 =====
function onPageChange(p: number): void {
  orderStore.setPage({ pageIndex: p })
  void orderStore.loadList()
}
function onSizeChange(s: number): void {
  orderStore.setPage({ pageIndex: 1, pageSize: s })
  void orderStore.loadList()
}

// ===== 行点击：打开抽屉 =====
/**
 * 抽屉里的「交付状态 / 延期时长 / APS 预计完成」取**打开抽屉的那一行列表数据**。
 *
 * ⚠️ 原因（dev 实测 2026-11-02）：详情端点 `GET /api/order-query/{id}` 的 `order` 是**另一条 SQL**，
 *   **不返计划派生字段**（`riskLevel` / `delayHours` / `plannedCompletionTime` 三个键全缺）⇒
 *   若拿详情响应判空，一条「已超期 15.4 天」的订单会被显示成「未排产」。
 *   列表行是同一 PlanVersion 下的同一条数据（只有列表端点带富化字段），用它才是真的。
 */
const detailRow = ref<OrderListItemDto | null>(null)

async function openDetail(row: OrderListItemDto): Promise<void> {
  drawerVisible.value = true
  detailRow.value = row
  await orderStore.loadDetail(row.id)
}
function closeDetail(): void {
  drawerVisible.value = false
}
function onRowClick(row: OrderListItemDto, column?: { type?: string }): void {
  if (column?.type === 'selection') return
  void openDetail(row)
}

// ===== §10A.1 已有订单提前（EXISTING_ORDER_ADVANCE）=====
const router = useRouter()
const route = useRoute()
/**
 * 场景5/6（已有订单提前 = LOCAL_RESCHEDULE + MANUAL_ADJUSTMENT）= **Domain PMC**
 *  - `aps.plan.run`   ：端点 POST /api/governance/run/candidate 的权限码
 *  - `aps.reschedule.local`：局部重排权（LOCAL_RESCHEDULE）⇒ 车间计划员不持此码，
 *    故其进本页也看不到「已有订单提前」入口（v0.2 稿 §4.9.1 场景5/6 + §7 UI-20：
 *    「车间计划员对 1～6 无权」；车间侧的对应能力是场景7～9，在甘特页）。
 */
const canPlanRun = computed(() => apsAuth.has('aps.plan.run'))
const canAdvance = computed(() => canPlanRun.value && apsAuth.has('aps.reschedule.local'))

/**
 * 当前版本是否只读（不可写）
 *
 * §0.2 ⑤「历史 PV 一律只读」：已被顶替 / 排产失败 / 还没发令 / 计算中 的版本，
 * 写入口（「已有订单提前」）一律关掉并说清原因 —— 否则用户会在这类版本上
 * 对着一份不会变的排产结果做推进动作，写进去也没有意义。
 */
const versionReadOnlyReason = computed<string | null>(() => {
  const s = orderStore.currentVersion?.status
  switch (s) {
    case 'ARCHIVED':
      return '这一版已被新版本顶替，是历史版本，只读，不能推进订单，换一版看'
    case 'FAILED':
      return '这一版排产失败，只读，不能推进订单，换一版看'
    case 'BUILDING':
      return '这一版还没发令，只读，不能推进订单，换一版看'
    case 'Computing':
      return '这一版还在计算中，只读，不能推进订单，换一版看'
    default:
      return null
  }
})

const advanceVisible = ref(false)
const advanceSubmitting = ref(false)
const selectedOrders = ref<OrderListItemDto[]>([])
const tableRef = ref<InstanceType<typeof ElTable> | null>(null)

/** Dialog 候选行（仅取所需字段；orderCanonicalId 自动带入由 Dialog watch 处理）
 *  domainKey 一并带出：弹窗按排程域收敛候选集（一次只处理一个域） */
const advanceCandidates = computed(() =>
  list.value.map((o) => ({
    orderId: o.id,
    orderNo: o.orderNo,
    orderCanonicalId: o.orderCanonicalId,
    domainKey: o.domainKey,
    materialCode: o.materialCode,
    customerName: o.customerName,
    customerDueDate: o.customerDueDate
  }))
)

const advanceDomainOptions = computed<DomainKey[]>(() =>
  DOMAIN_OPTIONS.value.filter((o) => o.value !== 'ALL').map((o) => o.value as DomainKey)
)

/** 候选推进弹窗的默认域：取**选中订单自己的域**（一版一域 ⇒ 行内 domainKey 即该版所属域）；
 *  没勾选时退回第一个可选域。此前默认域来自「排程域」筛选（该筛选已撤），语义不变。 */
const advanceDefaultDomain = computed<DomainKey | undefined>(() => {
  const picked = selectedOrders.value.find((o) => o.domainKey)
  if (picked?.domainKey) return picked.domainKey
  return advanceDomainOptions.value[0]
})

function onOrderSelectionChange(rows: OrderListItemDto[]): void {
  selectedOrders.value = rows
}

// ===== 列配置（个人偏好）=====
//
// 依据：《P01-P13 收口核对稿 v0.2》§4 P02「字段全集允许选列、顺序、隐藏、固定列与合法个人配置」。
//
// ⚠️ 偏好**按登录用户分桶**（同机换号不串味）⇒ 存储在 order store 的 `columnPrefs`。
// ⚠️ 列元数据的**单一真相源** = `src/constants/apsOrderColumns.ts`（不在本页另造一份）。
const columnSettingsVisible = ref(false)
const columnPref = ref<OrderColumnPref>(defaultOrderColumnPref())

/** 当前登录用户码（偏好分桶键；取不到 ⇒ 用默认，不落盘） */
const columnPrefUser = computed(() => apsAuth.userInfo?.userCode ?? '')

function loadColumnPref(): void {
  columnPref.value = orderStore.getColumnPref(columnPrefUser.value)
}

function onColumnPrefConfirm(pref: OrderColumnPref): void {
  orderStore.setColumnPref(columnPrefUser.value, pref)
  columnPref.value = orderStore.getColumnPref(columnPrefUser.value)
}

/** 实际渲染的列（顺序 / 显隐 / 固定位都按当前偏好解析） */
const visibleColumns = computed(() => resolveOrderColumns(columnPref.value))

// 登录信息是异步落的（进页时 `userInfo` 可能还没到）⇒ 用户码到了要重取一次偏好
watch(columnPrefUser, () => loadColumnPref())

function openAdvanceDialog(): void {
  if (selectedOrders.value.length === 0) {
    ElMessage.warning('请先在列表中勾选要提前的订单')
    return
  }
  advanceVisible.value = true
}

async function submitOrderAdvance(payload: BusinessEntrySubmission): Promise<void> {
  advanceSubmitting.value = true
  try {
    const result = await triggerBusinessEntry({
      trigger: payload.trigger,
      domainKey: payload.domainKey,
      draft: payload.draft,
      actor: apsAuth.userInfo?.userCode ?? 'unknown'
    })
    ElMessage.success(
      `已发起：排程运行 #${result.newRunId}，候选版本 #${result.candidatePlanVersionId}。跳转对比页…`
    )
    advanceVisible.value = false
    selectedOrders.value = []
    tableRef.value?.clearSelection()
    router.push({
      name: 'ApsCandidate',
      query: {
        candidatePlanVersionId: String(result.candidatePlanVersionId),
        basePlanVersionId: String(result.basePlanVersionId),
        source: 'order-advance'
      }
    })
  } catch (err) {
    ElMessage.error(businessEntryErrorText(err, '发起订单提前'))
  } finally {
    advanceSubmitting.value = false
  }
}

/** 交期显示（后端 DateTime 无时区后缀 → 按 UTC 解析，见 utils/datetime） */
function fmtDue(due: string): string {
  const dueMs = new Date(`${due}Z`).getTime()
  if (Number.isNaN(dueMs)) return due
  const days = Math.round((dueMs - Date.now()) / 86400000)
  // 年月日（原来只显示月日 ⇒ 跨年订单看不出是哪一年，2024-03-14 和 2026-03-14 长得一样）
  const text = formatUtcDate(due)
  return days >= 0 ? `${text}（剩 ${days} 天）` : `${text}（逾期 ${-days} 天）`
}
const isOverdue = (due: string): boolean => new Date(`${due}Z`).getTime() < Date.now()

/**
 * 表头计数：三个口径分列，别混成一个数（§0.2 ③）
 *  - 服务端命中数＝当前筛选下后端返回的 total
 *  - 已加载数＝本页实际渲染的条数
 *  - 该版本总单数＝整版订单总数（另一套口径）
 */
const listCountLabel = computed(() => {
  const total = totalCount.value
  const filtered = listTotal.value
  const filteredText = filtered === null ? '未提供' : String(filtered)
  const base = `服务端命中 ${filteredText} 条 · 已显示 ${list.value.length} 条`
  return total === null ? base : `${base} · 该版本共 ${total} 单`
})

/** 空态文案：区分「这版没订单」「筛选太窄」「没取到」三种 */
const emptyText = computed(() => {
  if (listTotal.value === null) return '订单列表没取到，先看上面的错误提示'
  if (totalCount.value === 0) return '这一版没有订单'
  return '当前筛选条件下没有订单，换个交期区间或放宽条件再看看'
})

const detailOrder = computed(() => currentDetail.value?.order ?? null)
const detailPegging = computed(() => currentDetail.value?.pegging ?? [])
const detailTasks = computed(() => currentDetail.value?.tasks ?? [])

/* ===== 生产任务行的四段文案（2026-12-02；5号位 2026-12-02《订单详情 tasks 补十二键回执》） ===== */

/**
 * 「资源」列（回执 §3.1「渲染建议」）
 *
 *  - `DEVICE` → 设备名（回落设备码）——实测设备行两键都有值；
 *  - `MANUAL_SLOT` → **人工槽**＋槽码（如 `外观检查_SLOT_03`）——这类行**没有设备**
 *    （`Task.ResourceId IS NULL`），此前资源格必然空白（实测 56 行里 20 行）；
 *  - `NONE` → 「未提供」。
 *
 * ⚠️ `resourceKind` 缺键（r14649 之前的 dev 重建）⇒ 回落旧口径「设备名 ?? 设备码 ?? 未提供」。
 */
function taskResourceText(row: OrderTaskDto): string {
  if (row.resourceKind === 'MANUAL_SLOT') {
    const slot = (row.manualSlotName ?? '').trim()
    return slot ? `人工槽 ${slot}` : '人工槽（槽码未提供）'
  }
  if (row.resourceKind === 'NONE') return '未提供'
  return (row.resourceName ?? '').trim() || (row.resourceCode ?? '').trim() || '未提供'
}

/**
 * 「工序」列（回执 §二 `operationName`）
 *
 * ⚠️ `operationName` 为空 = **O34 三元唯一未命中**（不是「没算」）
 *   ⇒ 显「工序名未提供」，**不拿工序码冒充工序名**（工序码另显在括号里）。
 */
function taskOperationName(row: OrderTaskDto): string {
  return (row.operationName ?? '').trim() || '工序名未提供'
}

/**
 * 「阶段」列（回执 §二 `stageCode` / `stageName`）
 *
 * 优先后端直给的 `stageName`，回落**全站唯一**冻结字典 `stageLabelOf`（未收录码原样透出），
 * 两者皆无 ⇒ 「未提供」。
 */
function taskStageText(row: OrderTaskDto): string {
  return (row.stageName ?? '').trim() || stageLabelOf(row.stageCode) || '未提供'
}

/**
 * 「物料」列（回执 §二 `materialCode` / `materialName`）
 *
 * ⚠️ 这是**任务侧物料**；未命中即键缺 ⇒ 「未提供」，**禁**拿订单侧物料顶替。
 */
function taskMaterialText(row: OrderTaskDto): string {
  const name = (row.materialName ?? '').trim()
  const code = (row.materialCode ?? '').trim()
  if (name && code) return `${name}（${code}）`
  return name || code || '未提供'
}

/**
 * 供给侧仓库解析（2026-11-20；D1；2026-12-07 修正）。
 *
 * ⚠️ **D1 的前提已过期**：2026-11-20 复函实测 PSA `supplyWarehouseCode` 全 0 填充（99,564/99,564 为空），
 *   当时才改走**供给事实行**（采购在途档案）解析。
 *   但后端随后把仓码/仓名**写进了承接行并投影到 `OrderPeggingDto`**
 *   （5号位 2026-12-01 短知会 §二，r14589/r14590/r14592；仓名取 `ext_MES_ProcessCode_View` 字典），
 *   且 dev 实测新版本（PV 999725）**承接行 35/35 行都有真实仓码与仓名**
 *   （库存类供给 33 行、采购在途 2 行，全部有值）。
 *   ⇒ 现在**优先用承接行自带的仓码/仓名**；供给事实行只作**兜底**（老版本承接行没带仓码时）。
 *
 * ⚠️ 供给事实行只覆盖「采购在途」一类来源（dev 实测 2026-12-04：`sourceType` 只有 `SUPPLY_PIPELINE`，
 *   `SUPPLY_INVENTORY` / `SUPPLY_WIP` / `SUPPLY_INTER_FACTORY` 都是 0 行）⇒ 库存类供给**永远查不到**，
 *   所以它不能当主路径用（这正是 D1 口径在库存类行上永远显示「未提供」的原因）。
 */
const { resolve: resolveWarehouses, warehouseText, warehouseHint } = useSupplyWarehouse()
watch(
  detailPegging,
  (rows) => {
    if (!rows.length) return
    void resolveWarehouses(
      rows.map((r) => ({ poNo: r.supplyDocumentNo, materialCode: r.materialCode }))
    )
  },
  { immediate: true }
)

/** 承接行自带的仓码/仓名（后端写侧已有值时优先；两个都没有 ⇒ 空串） */
function pegWarehouseSelf(row: {
  supplyWarehouseCode?: string | null
  supplyWarehouseName?: string | null
}): { code: string; name: string } {
  const code = (row.supplyWarehouseCode ?? '').trim()
  const name = (row.supplyWarehouseName ?? '').trim()
  return { code, name }
}

/**
 * 承接表「来源仓库」的显示文字
 *
 * 优先级：① 承接行自带的仓名/仓码（后端已写）→ ② 供给事实行解析（兜底）→ ③ 「未提供」。
 */
function pegWarehouseText(row: {
  materialCode?: string | null
  supplyDocumentNo?: string | null
  supplyWarehouseCode?: string | null
  supplyWarehouseName?: string | null
}): string {
  const self = pegWarehouseSelf(row)
  if (self.name) return self.code ? `${self.name}（${self.code}）` : self.name
  if (self.code) return self.code
  return warehouseText({ poNo: row.supplyDocumentNo, materialCode: row.materialCode })
}

/** 承接表「来源仓库」的悬停说明（说清这格的仓是从哪儿来的） */
function pegWarehouseTip(row: {
  materialCode?: string | null
  supplyDocumentNo?: string | null
  supplyWarehouseCode?: string | null
  supplyWarehouseName?: string | null
}): string {
  const self = pegWarehouseSelf(row)
  if (self.name || self.code) return '来源：本单承接行记录的来源仓库（仓名取仓库字典）。'
  return warehouseHint({ poNo: row.supplyDocumentNo, materialCode: row.materialCode })
}

// ===== P02 行展开 → P03 独立详情（同一端点、同一组件、同一正式 PV）=====
/**
 * 地址栏参数 → 数字（非法/缺省 ⇒ null，不当 0） */
function numParam(v: unknown): number | null {
  const raw = Array.isArray(v) ? v[0] : v
  const n = Number(raw)
  return Number.isFinite(n) && n > 0 ? n : null
}

/**
 * URL 文本参数（取第一个；空串当没有）
 *
 * ⚠️ 2026-12-09：解释页「去订单列表」带的 `?orderNo=` 此前被整段丢弃 ⇒ 本页开始认它。
 */
function textParam(v: unknown): string {
  const raw = Array.isArray(v) ? v[0] : v
  return typeof raw === 'string' ? raw.trim() : ''
}

/**
 * 离开本页前存一份「筛选位置」快照（供 P03 的「返回上一个 P02 筛选位置」还原）
 *
 * ⚠️ 本页筛选只活在**未持久化**的 Pinia store 里（`aps.order` 的 `query`）
 *   ⇒ 跳去 P03 再回来，筛选会退回默认区间 ⇒ 必须自己记一份。
 * ⚠️ 存的是**后端真实 Query 参数**（键与 `OrderQuery` 同名同义），不是前端自造状态。
 */
function saveCurrentFilterPosition(): void {
  saveP02FilterPosition({
    planVersionId: planVersionId.value,
    query: { ...orderStore.query },
    pageIndex: orderStore.pageIndex,
    pageSize: orderStore.pageSize,
    savedAt: Date.now()
  })
}

/** 操作列「P03」⇒ 打开这一单的独立详情（不带节点定位） */
function openOrderIndependent(row: OrderListItemDto): void {
  const pv = planVersionId.value
  if (!pv) {
    ElMessage.warning('先选择计划版本，才能打开订单独立详情')
    return
  }
  saveCurrentFilterPosition()
  void router.push({
    path: '/aps/order-detail',
    query: { planVersionId: String(pv), orderId: String(row.id), from: 'order' }
  })
}

/**
 * 还原「上一个 P02 筛选位置」（**一次性**：读完即删）
 *
 * ⚠️ 顺序要紧：store 的 `setPlanVersion` 会**清空筛选**并回到第 1 页
 *   ⇒ 必须先切版本、再落筛选、最后落页码（`applyFilter` 也会把页码重置成 1，故用 setFilter+setPage）。
 */
function restoreFilterPosition(snap: P02FilterPosition): void {
  const q = snap.query as Record<string, unknown>
  const text = (v: unknown): string => (typeof v === 'string' ? v : '')

  const nextOrderNo = text(q.orderNo)
  const nextPi = text(q.productionInstructionNo)
  const nextMaterial = text(q.materialCode)
  const nextCustomer = text(q.customerName)
  // 文本框被改了值 ⇒ 抑制一次防抖 watch（否则它会再打一次请求、还把页码重置成 1）
  if (
    orderNoInput.value !== nextOrderNo ||
    piInput.value !== nextPi ||
    materialInput.value !== nextMaterial ||
    customerNameInput.value !== nextCustomer
  ) {
    suppressTextWatch.value = true
  }
  orderNoInput.value = nextOrderNo
  piInput.value = nextPi
  materialInput.value = nextMaterial
  customerNameInput.value = nextCustomer
  factoryCodeInput.value = text(q.factoryCode) || undefined
  productFamilyInput.value = text(q.productFamilyCode) || undefined
  delayStatusInput.value = (text(q.delayStatus) || undefined) as OrderDelayStatus | undefined
  riskLevelInput.value = text(q.riskLevel) || undefined
  // 执行部门（OR3 丙）：入参是逗号多值 ⇒ 还原成多选
  execDeptInput.value = text(q.departmentCode)
    ? text(q.departmentCode)
        .split(',')
        .map((s) => s.trim())
        .filter(Boolean)
    : []

  const from = text(q.dueDateFrom) || undefined
  const to = text(q.dueDateTo) || undefined
  dueFrom.value = from
  dueTo.value = to
  activeRange.value = from || to ? 'custom' : 'all'
  // 还原回来的区间按**手填**对待（此后改一端保留另一端；点快捷区间则整段覆盖）
  dueSource.value = from || to ? 'manual' : 'preset'

  // ⚠️ **订单状态筛选已撤除**（2026-11-29）⇒ 旧快照里可能还带着 `status`
  //   ⇒ 还原时**必须剔掉**，否则会出现「页面看不见这个条件、后台还在筛」的暗条件。
  const restoredQuery = { ...(snap.query as Record<string, unknown>) }
  delete restoredQuery.status
  orderStore.setFilter(restoredQuery as Partial<typeof orderStore.query>)
  orderStore.setPage({ pageIndex: snap.pageIndex, pageSize: snap.pageSize })
}

// ===== 加载入口 =====
/**
 * 取「上一个 P02 筛选位置」快照（**一次性**：读到即删）
 *
 * ⚠️ 本页被 keep-alive 缓存 ⇒ 从 P03 回来走 `onActivated`（**不重新 mount**）
 *   ⇒ 快照必须在 `onActivated` 也能取到，否则旧快照留在 sessionStorage，
 *     之后某次手动进本页会被**过期位置**污染（违反 `apsOrderPosition.ts` 的「一次性」口径）。
 * ⚠️ **同步**读：首次挂载时 `onMounted` 与 `onActivated` 连着跑，同步取保证只有一处拿到快照。
 */
function takeP02Snapshot(): P02FilterPosition | null {
  const snap = readP02FilterPosition()
  if (!snap) return null
  clearP02FilterPosition()
  return snap
}

/**
 * 把快照落到本页（切版本 → 落筛选 → 落页码 → 刷列表）
 *
 * ⚠️ 地址栏带了计划版本时**以地址栏为准**（分享链接指向的那一版），否则用快照里的版本。
 */
async function applyP02Snapshot(snap: P02FilterPosition, pvFromUrl: number | null): Promise<void> {
  const targetPv = pvFromUrl ?? snap.planVersionId ?? null
  if (targetPv && targetPv !== planVersionId.value) {
    await orderStore.setPlanVersion(targetPv)
  }
  restoreFilterPosition(snap)
  await orderStore.refresh(false)
  // watch 若这次没被触发（输入框本来就是空的），标记要在这里回收
  suppressTextWatch.value = false
}

onMounted(async () => {
  // 快照**同步**取（首次挂载这一路；读完即删）
  const snap = takeP02Snapshot()

  // 排程域字典：**「已有订单提前」候选弹窗**要用域下拉，而全项目只有异常解释页加载过
  // ⇒ 直接进本页时下拉是空的。这里补一次加载（store 内有并发守卫）。
  if (!domainStore.loadedAt) void domainStore.load()
  void loadMasterData()
  void loadDeptMasterData()
  // 列配置（个人偏好）：按当前登录用户取（换号 ⇒ 另一套偏好）
  loadColumnPref()
  await orderStore.loadVersions()

  // 地址栏带了计划版本 ⇒ 先切到那一版（订单树按 PV 隔离，换版必须重取）
  const pvFromUrl = numParam(route.query.planVersionId)

  if (snap) {
    // 从 P03 回来 ⇒ 回到离开时的筛选与页码（切版本已清空筛选，这里再落回来）
    await applyP02Snapshot(snap, pvFromUrl)
  } else {
    // ⚠️ 2026-12-09（用户报「没搜订单号，列表却只剩那一单」· 实看复现）：
    //   **没有快照 ⇒ 页面上的筛选框全是空的**（组件被重新挂载过，本地 ref 已重置），
    //   而 `aps.order` 的 `query` 是**应用级**的（切页不重置）⇒ 里面可能还留着上一轮的
    //   `orderNo` / `productionInstructionNo` 等条件 ⇒ 那些条件变成**看不见的暗条件**
    //   （页面看着没筛，后台还按它筛；用户点「全部」把交期清掉后就只剩那一单）。
    // ⇒ 没有快照时**必须先把 store 里残留的筛选清掉**，再落默认交期区间。
    orderStore.clearFilter()
    // ⚠️ 切版本会**清空筛选**（store 语义）⇒ 必须先切版本、再落筛选。
    if (pvFromUrl && pvFromUrl !== planVersionId.value) {
      await orderStore.setPlanVersion(pvFromUrl)
    }
    // ⚠️ 2026-12-09（**深链**「去订单列表」带 `?orderNo=`：解释页那三条链接）：
    //   地址栏带了订单号 ⇒ **落成可见的订单号筛选**（订单号框有值、「已选条件」出标签）
    //   ⇒ 不再是「地址栏有、页面不认」。
    // ⚠️ **深链不套默认交期窗口**（按「交货日期不限」查）：那一单的交期可能落在窗口外
    //   （P14959627 交期 2025-09-13）⇒ 套了窗口就是 0 条 ⇒ 又是「看不到那一单」。
    const orderNoFromUrl = textParam(route.query.orderNo)
    if (orderNoFromUrl) {
      setRangeFilter('all')
      // 文本框被改了值 ⇒ 抑制一次防抖 watch（否则它会再打一次请求、还把页码重置成 1）
      if (orderNoInput.value !== orderNoFromUrl) {
        suppressTextWatch.value = true
        orderNoInput.value = orderNoFromUrl
      }
      await orderStore.applyFilter({ orderNo: orderNoFromUrl })
    } else if (pvFromUrl) {
      await applyRange(activeRange.value)
    } else {
      // 默认交期区间随版本一起落上（否则第一屏是 2016 年的历史订单）；
      // 区间先落进 store，再统一刷列表 + KPI，避免连打两次列表。
      setRangeFilter(activeRange.value)
      await orderStore.refresh(true)
    }
  }
})

/**
 * keep-alive 重新激活（**从 P03 回来走这条路，不会重新 mount**）⇒ 还原筛选位置
 *
 * ⚠️ 快照一次性 ⇒ 首次挂载后这里读不到，不会重复还原。
 */
onActivated(() => {
  const snap = takeP02Snapshot()
  if (!snap) return
  void applyP02Snapshot(snap, numParam(route.query.planVersionId))
})
</script>

<template>
  <div class="aps-order">
    <!-- ===== 版本选择 + 写入口 ===== -->
    <div class="toolbar">
      <ElSelect
        :model-value="planVersionId ?? undefined"
        placeholder="选择计划版本"
        class="version-select"
        filterable
        :loading="versionsLoading"
        @change="onVersionChange"
      >
        <ElOption v-for="v in versions" :key="v.id" :label="versionLabel(v.id)" :value="v.id">
          <div class="version-option">
            <span class="version-code">{{ v.versionCode }}</span>
            <ElTag size="small" :type="planVersionStatusTag(v.status)">
              {{ PLAN_VERSION_STATUS_LABELS[v.status] ?? v.status }}
            </ElTag>
            <span class="muted version-meta">
              {{ domainStore.label(v.domainKey) }} · {{ formatUtcMonthDay(v.planHorizonStart) }} ~
              {{ formatUtcMonthDay(v.planHorizonEnd) }}
            </span>
          </div>
        </ElOption>
      </ElSelect>
      <div class="toolbar-meta">
        <span v-if="currentVersionLabel" class="muted">{{ currentVersionLabel }}</span>
      </div>
      <!-- §10A.1 已有订单提前：5 个独立中文业务入口中的本页唯一入口
           2026-11-21：门控由 canPlanRun 收紧为 canAdvance（再加 aps.reschedule.local）
           ⇒ 场景5/6 只归 Domain PMC，车间计划员在本页看不到该入口（v0.2 稿 §7 UI-20） -->
      <ElButton
        type="warning"
        plain
        :disabled="!canAdvance || !!versionReadOnlyReason || selectedOrders.length === 0"
        :title="
          versionReadOnlyReason
            ? versionReadOnlyReason
            : canAdvance
              ? '已有订单提前 — 先在列表勾选订单'
              : '当前账号无排程执行权限'
        "
        @click="openAdvanceDialog"
      >
        <Icon icon="vi-mdi:calendar-arrow-right" />
        已有订单提前（{{ selectedOrders.length }}）
      </ElButton>
    </div>

    <!-- ===== 错误条 ===== -->
    <ElAlert
      v-if="listError"
      type="error"
      :closable="false"
      show-icon
      :title="`加载失败：${listError}`"
    />

    <!-- ===== 版本状态大白话提示（失败 / 计算中 / 未发令 / 已被顶替）===== -->
    <!-- 2026-12-03：计划版本可见性门（后端 r14678）的提示排在状态提示之前 ——
         两者会同时成立时（版本不可读）由这条说话，状态那条让位（见 versionNotice）。 -->
    <ElAlert
      v-if="versionBlockedNotice"
      :type="versionBlockedNotice.type"
      :closable="false"
      show-icon
      :title="versionBlockedNotice.text"
    />
    <ElAlert
      v-if="versionNotice"
      :type="versionNotice.type"
      :closable="false"
      show-icon
      :title="versionNotice.text"
    />
    <ElAlert
      v-if="allUnscheduledNotice"
      type="info"
      :closable="false"
      show-icon
      :title="allUnscheduledNotice"
    />

    <!-- ===== 交付 KPI（取 /api/order-query/delivery-kpi；5号位 2026-11-17 B2）===== -->
    <!-- 2026-11-12 用户反馈：原先四张大卡片占掉大半屏首屏 ⇒ 保持一行紧凑指标条。
         2026-11-17：四卡（总数/按期/延迟/未排产）换成三张**分区卡**（总计/生产指示/客户订单），
         每个分区里「不可判定」单列，率由后端给，前端不自算。
         2026-11-18 用户反馈（工厂视角）：撤下内部术语（`caliber` 原文 + 「口径来源…（读模型）」），
         口径含义改由标题 + 悬停承载；第三桶文案改「未判定」；竖条改中性色。 -->
    <div v-if="kpiCards.length" class="kpi-row">
      <span class="kpi-title">
        交付预测（按当前筛选）
        <span v-if="kpiSourceText" class="kpi-source">{{ kpiSourceText }}</span>
        <ElTooltip
          content="按 APS 排产计划算的预计按期情况：拿计划完成时间和交期比一比。这里是预测，不是已经发生的实际交付结果。"
          placement="top"
        >
          <Icon class="kpi-title-q" icon="vi-ep:question-filled" />
        </ElTooltip>
      </span>
      <div v-for="c in kpiCards" :key="c.key" class="kpi-card">
        <span class="kpi-bar" :style="{ background: c.color }"></span>
        <span class="kpi-label">{{ c.label }}</span>
        <span class="kpi-total">{{ c.row.totalOrders }} 单</span>
        <!-- 2026-11-21：总计卡的三个数**可点**（稿 §4 P02「点击即筛选并定位对象」）
             ⇒ 点一下把列表筛到这批订单。分区卡（生产指示/客户订单）的数字是分区内的桶，
             要精确复现还需 orderType 筛参（后端列表端点暂无）⇒ 分区卡不做假点击。 -->
        <span
          class="kpi-metric"
          :class="{ 'is-clickable': true }"
          :style="{ color: RISK_COLORS.ON_TRACK }"
          title="点这里只看该卡的按期订单"
          @click="onKpiBucketClick(c.key, 'ON_TRACK')"
        >
          按期 {{ c.row.onTimeOrders }}<em>（{{ kpiRateText(c.row.onTimeRatePct) }}）</em>
        </span>
        <span
          class="kpi-metric"
          :class="{ 'is-clickable': true }"
          :style="{ color: RISK_COLORS.DELAYED }"
          title="点这里只看该卡的延期订单"
          @click="onKpiBucketClick(c.key, 'DELAYED')"
        >
          延期 {{ c.row.lateOrders }}<em>（{{ kpiRateText(c.row.lateRatePct) }}）</em>
        </span>
        <ElTooltip
          content="还没排产，或缺交期/计划完成时间 ⇒ 算不出按期还是延期。点这里只看该卡的未判定订单。"
          placement="top"
        >
          <span
            class="kpi-metric"
            :class="{ 'is-clickable': true }"
            :style="{ color: RISK_MISSING_COLOR }"
            @click="onKpiBucketClick(c.key, 'UNSCHEDULED')"
          >
            未判定 {{ c.row.undeterminedOrders }}
          </span>
        </ElTooltip>
        <!-- 可配置目标（稿 §4 P02）：只在客户订单分组出；目标键缺 ⇒ 整块不出现 -->
        <span v-if="c.key === 'so' && soTarget" class="kpi-target">
          已配置目标 {{ soTarget.target }}% ｜ 本次实际 {{ kpiRateText(soTarget.actual) }} ｜
          {{
            soTarget.achieved == null ? '暂不判定' : soTarget.achieved ? '达到目标' : '未达到目标'
          }}
        </span>
      </div>
    </div>

    <!-- 仓库类型分区（2026-11-29 改；5号位 知会 §一 落码 r14512，A/B 修复 r14531）
         ⇒ 物料大分类维度**整体撤除**（Owner 指令「本页物料大分类按仓库类型分类」），
            改按**订单自己的仓库类型**分区；各仓库的订单数和比率各自独立、禁止混算。
         ⚠️ 分类源＝订单自己的仓（后端订单暂存表的仓码链）⇒ 类别与数量随源变化
            （本 PV＝现场库／追加工现场库／出口制品库）；前端只显示后端给的显示串，不翻译、不推断。
         ⚠️ KPI 行拿不到 `warehouseCategory` 键 ⇒ 无仓库分区行
            ⇒ **整块不渲染**（不出空卡、不回落物料大分类）。 -->
    <div v-if="warehouseCards.length" class="kpi-row kpi-row-warehouse">
      <span class="kpi-title">
        按仓库类型分区
        <ElTooltip
          content="按每张订单自己所属的仓库类型分开统计（如 现场库／追加工现场库／出口制品库）。各仓库类型的订单数和比率各自独立，不能相加或互相代替。"
          placement="top"
        >
          <Icon class="kpi-title-q" icon="vi-ep:question-filled" />
        </ElTooltip>
      </span>
      <div v-for="c in warehouseCards" :key="c.key" class="kpi-card">
        <span class="kpi-bar" style="background: #cbd5e1"></span>
        <span class="kpi-label">{{ c.label }}</span>
        <span class="kpi-total">{{ c.row.totalOrders }} 单</span>
        <span
          class="kpi-metric is-clickable"
          :style="{ color: RISK_COLORS.ON_TRACK }"
          title="点这里只看该仓库类型的按期订单"
          @click="onWarehouseBucketClick(c.key, 'ON_TRACK')"
        >
          按期 {{ c.row.onTimeOrders }}<em>（{{ kpiRateText(c.row.onTimeRatePct) }}）</em>
        </span>
        <span
          class="kpi-metric is-clickable"
          :style="{ color: RISK_COLORS.DELAYED }"
          title="点这里只看该仓库类型的延期订单"
          @click="onWarehouseBucketClick(c.key, 'DELAYED')"
        >
          延期 {{ c.row.lateOrders }}<em>（{{ kpiRateText(c.row.lateRatePct) }}）</em>
        </span>
        <ElTooltip
          content="还没排产，或缺交期/计划完成时间 ⇒ 算不出按期还是延期。点这里只看该仓库类型的未判定订单。"
          placement="top"
        >
          <span
            class="kpi-metric is-clickable"
            :style="{ color: RISK_MISSING_COLOR }"
            @click="onWarehouseBucketClick(c.key, 'UNSCHEDULED')"
          >
            未判定 {{ c.row.undeterminedOrders }}
          </span>
        </ElTooltip>
      </div>
    </div>

    <!-- 仓库类型 × 订单类型 交叉分区（分组层级 Domain→仓库类型→订单类型 的叶子层） -->
    <ElTable
      v-if="warehouseCrossRows.length"
      :data="warehouseCrossRows"
      size="small"
      border
      class="warehouse-cross-table"
      title="点一行按「仓库类型 × 订单类型」回筛列表（orderType + warehouseCategory 两筛参）"
      @row-click="onCrossRowClick"
    >
      <ElTableColumn label="仓库类型" min-width="110" prop="warehouseLabel" />
      <ElTableColumn label="订单类型" min-width="110" prop="orderTypeLabel" />
      <ElTableColumn label="订单数" width="100" align="right">
        <template #default="{ row }">{{ row.row.totalOrders }}</template>
      </ElTableColumn>
      <ElTableColumn label="按期" width="110" align="right">
        <template #default="{ row }">
          {{ row.row.onTimeOrders }}（{{ kpiRateText(row.row.onTimeRatePct) }}）
        </template>
      </ElTableColumn>
      <ElTableColumn label="延期" width="110" align="right">
        <template #default="{ row }">
          {{ row.row.lateOrders }}（{{ kpiRateText(row.row.lateRatePct) }}）
        </template>
      </ElTableColumn>
      <ElTableColumn label="未判定" width="100" align="right">
        <template #default="{ row }">{{ row.row.undeterminedOrders }}</template>
      </ElTableColumn>
    </ElTable>
    <ElAlert
      v-else-if="deliveryKpiError"
      type="error"
      :closable="false"
      show-icon
      :title="`交付指标加载失败：${deliveryKpiError}`"
    />
    <div v-else-if="deliveryKpiLoading" class="kpi-loading">交付指标加载中…</div>
    <ElAlert
      v-else-if="kpiEmptyText"
      type="info"
      :closable="false"
      show-icon
      :title="kpiEmptyText"
    />

    <!-- ===== 过滤栏 ===== -->
    <ElCard class="filter-bar">
      <!-- 交货日期快捷区间：计划员每天最常用的一刀 -->
      <div class="range-row">
        <span class="range-label">按交货日期挑单</span>
        <ElTooltip v-for="r in RANGE_PRESETS" :key="r.key" :content="r.desc" placement="top">
          <ElButton
            size="small"
            :type="activeRange === r.key ? 'primary' : 'default'"
            :plain="activeRange !== r.key"
            @click="applyRange(r.key)"
          >
            {{ r.label }}
          </ElButton>
        </ElTooltip>
        <span class="range-desc">{{ rangeDateText }} · {{ rangeDesc }}</span>
      </div>

      <!-- 基础搜索：订单 / 物料编号 ＋ 订单类型 ＋ 交货日期（计划员最常用的一批）
           ⚠️ 2026-11-29 用户拍板：「客户名称」移进高级折叠；「订单类型」下拉放这一排。 -->
      <div class="filter-row">
        <ElInput v-model="orderNoInput" placeholder="订单号" clearable class="filter-sm" />
        <ElInput v-model="piInput" placeholder="生产指示号" clearable class="filter-sm" />
        <ElInput v-model="materialInput" placeholder="物料编码" clearable class="filter-sm" />
        <!-- 订单类型（客户订单 / 生产指示）：直接绑 store 的 query ⇒ 点 KPI 卡回筛时下拉同步显示 -->
        <ElSelect
          :model-value="appliedQuery.orderType"
          placeholder="订单类型"
          clearable
          filterable
          class="filter-select-md filter-order-type"
          @change="onOrderTypeChange"
        >
          <ElOption
            v-for="o in orderTypeFilterOptions"
            :key="o.value"
            :label="o.label"
            :value="o.value"
          />
        </ElSelect>
        <span class="filter-label-sm">交货日期</span>
        <!-- ⚠️ 2026-12-02：这两个日期框改 **v-model**（原来只写 `:model-value`）。
             Element Plus 的 DatePicker 在**用户点选/手输**时发的是 `update:modelValue`，
             `change` 事件只在**面板关闭**时补发一次（且带的是 `props.modelValue`）
             ⇒ 只写 `:model-value`（单向）＝父组件永远收不到新值 ⇒ 自己选的日期**存不住**、
             框里的字会被弹回快捷区间的值（2026-12-02 headless 实测：手输 2026-12-31 被弹回 2026-11-02）。
             ⇒ 必须 v-model（接住 `update:modelValue`），`@change` 继续用来触发真正重查。 -->
        <ElDatePicker
          v-model="dueFrom"
          type="date"
          placeholder="交期起"
          value-format="YYYY-MM-DD"
          class="filter-date"
          @change="onDueFromChange"
        />
        <span class="filter-label-sm">至</span>
        <ElDatePicker
          v-model="dueTo"
          type="date"
          placeholder="交期止"
          value-format="YYYY-MM-DD"
          class="filter-date"
          @change="onDueToChange"
        />
        <ElButton text class="advanced-toggle" @click="advancedFilterOpen = !advancedFilterOpen">
          <Icon :icon="advancedFilterOpen ? 'vi-ep:arrow-up' : 'vi-ep:arrow-down'" />
          高级筛选
          <template v-if="advancedFilterCount">（{{ advancedFilterCount }}）</template>
        </ElButton>
        <ElTooltip content="清空全部筛选条件，恢复进入页面时的默认状态（近期订单区间）">
          <ElButton @click="onResetSearch">重置</ElButton>
        </ElTooltip>
      </div>

      <!-- 高级搜索：订单属性（工厂 / 产品族 / 执行部门 / 交付判定 / 仓库类型 ＋ 客户名称 / 两个延期口径）
           ⚠️ 2026-11-29 用户拍板：「客户名称」从第一排移进来；「仓库类型」下拉新增在这里。 -->
      <div v-show="advancedFilterOpen" class="advanced-panel">
        <div class="filter-row">
          <ElSelect
            :model-value="factoryCodeInput"
            placeholder="工厂"
            clearable
            filterable
            allow-create
            default-first-option
            class="filter-select-md filter-factory"
            @change="onFactoryChange"
          >
            <ElOption
              v-for="f in visibleFactories"
              :key="f.code"
              :label="`${f.name}（${f.code}）`"
              :value="f.code"
            />
          </ElSelect>
          <ElSelect
            :model-value="productFamilyInput"
            placeholder="产品族"
            clearable
            filterable
            allow-create
            default-first-option
            class="filter-select-md filter-family"
            @change="onFamilyChange"
          >
            <ElOption
              v-for="f in visibleFamilies"
              :key="f.code"
              :label="`${f.name}（${f.code}）`"
              :value="f.code"
            />
          </ElSelect>
          <!-- 执行部门（生产课）筛选 · OR3 丙：服务端 `departmentCode` 入参（逗号多值）。
               ⚠️ 只筛命中集，**不收窄可见性**（默认口径仍是工厂/域授权）。 -->
          <ElSelect
            :model-value="execDeptInput"
            placeholder="执行部门"
            multiple
            collapse-tags
            collapse-tags-tooltip
            clearable
            filterable
            allow-create
            default-first-option
            class="filter-select-md filter-exec-dept"
            @change="onExecDeptChange"
          >
            <ElOption
              v-for="d in deptOptions"
              :key="d.code"
              :label="d.code === d.name ? d.name : `${d.name}（${d.code}）`"
              :value="d.code"
            />
          </ElSelect>
          <!-- 交付判定（**APS 计划派生**）：后端列表端点与 delivery-kpi 同参支持 -->
          <ElSelect
            :model-value="riskLevelInput"
            placeholder="交付判定（APS 计划派生）"
            clearable
            class="filter-select-md filter-risk"
            @change="onRiskLevelChange"
          >
            <ElOption
              v-for="o in RISK_FILTER_OPTIONS"
              :key="o.value"
              :label="o.label"
              :value="o.value"
            />
          </ElSelect>
          <!-- 仓库类型（2026-11-29 用户拍板：放高级折叠里）
               ✅ 候选主路径吃后端 `facets.warehouseCategories`（显示串，一次给全；R3 落码 r14533～r14535）；
                  facets 取不到（运行侧未重建）⇒ 回落「真实数据累计」值（列表行 + 交付 KPI 仓库分区行）。
               ⚠️ **不许自由输入**（无 allow-create）：`warehouseCategory` 筛参只认显示串，
                  手输错值会 0 行且走 13～15 s 慢路径 ⇒ 只给候选、禁手打。 -->
          <ElSelect
            :model-value="appliedQuery.warehouseCategory"
            placeholder="仓库类型"
            clearable
            filterable
            class="filter-select-md filter-warehouse"
            @change="onWarehouseCategoryChange"
          >
            <ElOption v-for="c in warehouseCategoryOptions" :key="c" :label="c" :value="c" />
          </ElSelect>
        </div>

        <!-- ERP 侧延迟属性：与上面的「交付判定（APS 计划派生）」**不是一回事**，
             稿 §4 P02 明文「不把 ERP 属性 DelayStatus 和 APS 预计延期混作一栏」
             ⇒ 两个口径分到**不同行**，且各自带来源名。 -->
        <div class="filter-row">
          <!-- 客户名称（2026-11-29 用户拍板：从第一排移进高级折叠）
               ⚠️ 仍是**自由文本**：后端是 `CustomerName LIKE %x%`；facets 虽有 customerNames，
                但那是全量去重清单（78 项），不是「当前版本可选值」⇒ 不做下拉。 -->
          <ElInput
            v-model="customerNameInput"
            placeholder="客户名称（模糊）"
            clearable
            class="filter-sm"
          />
          <ElSelect
            :model-value="delayStatusInput"
            placeholder="ERP 订单延迟标记"
            clearable
            class="filter-select-md"
            @change="onDelayStatusChange"
          >
            <ElOption
              v-for="d in ORDER_DELAY_STATUSES"
              :key="d"
              :label="ORDER_DELAY_STATUS_LABELS[d]"
              :value="d"
            />
          </ElSelect>
          <span class="caliber-note">
            两个「延期」口径来源不同：「交付判定（APS 计划派生）」＝按本版本排产结果算； 「ERP
            订单延迟标记」＝ERP 侧自带的订单延迟属性，与排产无关。
          </span>
        </div>
      </div>

      <!-- 已选条件：每条生效条件一个可单独删除的标签（错筛时一眼看得出） -->
      <div v-if="activeFilterChips.length" class="filter-chips">
        <span class="chips-label">已选条件</span>
        <ElTag
          v-for="chip in activeFilterChips"
          :key="chip.key"
          closable
          size="small"
          type="info"
          effect="plain"
          @close="chip.clear()"
        >
          {{ chip.label }}
        </ElTag>
      </div>

      <!-- 口径说明（3号位 2026-11-24 回执 §二 OR1 辅甲）：页面一句，说明这张表的授权口径与怎么找本课的活儿 -->
      <div class="scope-note">
        本列表按工厂/域授权（未按生产课收窄），可用「执行部门」列/筛选查看本课相关订单
      </div>
      <div v-if="dictError" class="filter-error">
        工厂 / 产品族字典加载失败，暂时只能按编码手输：{{ dictError }}
      </div>
    </ElCard>

    <!-- ===== 订单表 ===== -->
    <ElCard class="table-card">
      <template #header>
        <div class="panel-header">
          <span>订单列表</span>
          <div class="panel-header-right">
            <span class="header-total">{{ listCountLabel }}</span>
            <ElButton size="small" text @click="columnSettingsVisible = true">
              <Icon icon="vi-ep:setting" />
              列设置
            </ElButton>
          </div>
        </div>
      </template>
      <ElTable
        ref="tableRef"
        v-loading="listLoading"
        :data="list"
        stripe
        size="small"
        row-key="id"
        empty-text="暂无订单"
        @row-click="onRowClick"
        @selection-change="onOrderSelectionChange"
      >
        <ElTableColumn
          type="selection"
          width="44"
          :selectable="() => canAdvance && !versionReadOnlyReason"
        />
        <!-- ===== P02 稿内默认列（动态渲染）=====
             列元数据单一真相源 = `src/constants/apsOrderColumns.ts`（含降级列与默认显隐）。
             渲染按个人偏好解析出的 `visibleColumns`（顺序 / 显隐 / 固定位）⇒ 改列不用改模板。
             ⚠️ 单元格一律读 `OrderListItemDto` 的**真实键**：后端未投影的键显「未提供」，
                **禁前端自造/反推**（§0.2 ②「NULL=未知，不得转 0」）。 -->
        <ElTableColumn
          v-for="col in visibleColumns"
          :key="col.key"
          :label="col.label"
          :width="col.width"
          :align="col.align ?? 'left'"
          :fixed="col.fixed"
          :show-overflow-tooltip="col.tooltip === true"
        >
          <template #default="{ row }">
            <!-- 问题标记：交付判定 + 供给/排产提示；多类问题可交叠，不合计 -->
            <div v-if="col.key === 'issueFlags'" class="issue-flags">
              <ElTag v-if="row.riskLevel === 'DELAYED'" size="small" type="danger" effect="dark">
                延期
              </ElTag>
              <ElTag
                v-else-if="row.riskLevel === 'AT_RISK'"
                size="small"
                type="warning"
                effect="dark"
              >
                有风险
              </ElTag>
              <ElTag
                v-else-if="row.riskLevel === 'ON_TRACK'"
                size="small"
                type="success"
                effect="dark"
              >
                按期
              </ElTag>
              <ElTag
                v-else
                size="small"
                type="info"
                effect="plain"
                title="本版本无排产任务或缺交期，交付结果不可判定"
              >
                未判定
              </ElTag>
              <ElTag v-if="row.supplyGapCount" size="small" type="warning" effect="plain">
                供给缺口
              </ElTag>
              <ElTag v-if="row.unscheduledStageCount" size="small" type="info" effect="plain">
                有未排工艺阶段
              </ElTag>
            </div>

            <!-- 根订单号 + 生产指示号（指示号并进订单号下方，省一列） -->
            <div v-else-if="col.key === 'orderNo'">
              <div class="cell-order-no">{{ row.orderNo }}</div>
              <div v-if="row.mtS_InstructionNo" class="muted cell-sub">
                指示号 {{ row.mtS_InstructionNo }}
              </div>
            </div>

            <!-- 排程域（Domain） -->
            <span v-else-if="col.key === 'domain'">
              <span v-if="row.domainKey">{{ domainStore.label(row.domainKey) }}</span>
              <span v-else class="muted">—</span>
            </span>

            <!-- 订单类型（客户订单 SALES_ORDER / 生产指示 PRODUCTION_INSTRUCTION；
                 2026-11-29 用户拍板：列表列名由「SO/PI」改「订单类型」，「销售订单」统一改「客户订单」） -->
            <span v-else-if="col.key === 'soPi'">{{ orderTypeLabel(row.orderType) }}</span>

            <!-- 仓库类型：**订单自己的仓库类型**（后端 `warehouseCategory` 显示串，源＝订单仓码链；
                 2026-11-29 改：物料大分类维度撤除 ⇒ 改按仓库类型；缺键＝该单在仓码链上取不到仓＝未提供） -->
            <span v-else-if="col.key === 'warehouse'">
              <span v-if="row.warehouseCategory">{{ row.warehouseCategory }}</span>
              <span v-else class="muted">未提供</span>
            </span>

            <!-- 品番/品名：品番为主、品名为辅（品名键缺＝物料主数据未维护品名 ⇒ 显「品名未提供」，禁由品番反推） -->
            <div v-else-if="col.key === 'material'">
              <div>{{ row.materialCode }}</div>
              <div v-if="row.materialName" class="muted cell-sub">{{ row.materialName }}</div>
              <div
                v-else
                class="muted cell-sub"
                title="物料主数据未维护品名时，此处显示「品名未提供」"
              >
                品名未提供
              </div>
            </div>

            <!-- 客户/类别：客户名称 + 客户区分
                 R1（5号位 11-29 回执 §一）：生产指示单**源侧（ERP）就没有客户**
                 （staging PI 0/7,601 vs SO 2,646/2,646）⇒ 缺客户的生产指示单显
                 「**生产指示（无客户）**」，不显「—」（5号位认可此措辞）。 -->
            <div v-else-if="col.key === 'customer'">
              <div>
                <span v-if="row.customerName">{{ row.customerName }}</span>
                <span v-else-if="row.orderType === 'PRODUCTION_INSTRUCTION'" class="muted">
                  生产指示（无客户）
                </span>
                <span v-else class="muted">—</span>
              </div>
              <div v-if="row.customerSegment" class="muted cell-sub">
                {{ customerSegmentLabel(row.customerSegment) }}
              </div>
            </div>

            <!-- 数量(单位)：标题与格内同一写法（用户 12-02 指令第 2 条） -->
            <span v-else-if="col.key === 'quantity'">
              <span>{{ row.quantity }}</span>
              <span class="muted"> ({{ row.uom }})</span>
            </span>

            <!-- 要求生产完成日期（入物流仓日期）：与 `Order.CustomerDueDate` 同一口径 -->
            <span
              v-else-if="col.key === 'dueDate'"
              :class="{ overdue: isOverdue(row.customerDueDate) }"
              title="客户要求的「生产/装配完成并入成品仓」的日期，也就是交付判定用的那个交期"
            >
              {{ fmtDue(row.customerDueDate) }}
            </span>

            <!-- APS 预计生产完成日期：后端算（该单全部 Task 的 MAX(PlannedEndTime)），前端不自算 -->
            <span v-else-if="col.key === 'plannedCompletion'">
              <span v-if="row.plannedCompletionTime">
                {{ formatUtcDateTime(row.plannedCompletionTime) }}
              </span>
              <span v-else class="muted" title="该订单在当前版本没有排产任务">未排产</span>
            </span>

            <!-- 交付状态：计划派生判定 + 主因（缺键＝未判定，不得落成「按期」） -->
            <div v-else-if="col.key === 'deliveryStatus'">
              <ElTag
                size="small"
                effect="light"
                :type="riskTagType(row.riskLevel)"
                :style="{
                  background: riskColor(row.riskLevel),
                  color: '#fff',
                  borderColor: riskColor(row.riskLevel)
                }"
              >
                {{ riskLabel(row.riskLevel) }}
              </ElTag>
              <div
                v-if="row.primaryReasonCode"
                class="reason-unchecked"
                :title="row.primaryReasonCode"
              >
                {{ delayReasonLabel(row.primaryReasonCode) }}
              </div>
            </div>

            <!-- 预计延期天数：后端给自然小时差 ⇒ 前端折算成天（口径待 5号位裁） -->
            <span v-else-if="col.key === 'delayDays'">
              <span v-if="row.delayHours != null">{{ delayDaysText(row.delayHours) }}</span>
              <span v-else class="muted">—</span>
            </span>

            <!-- 供给问题概要：后端行级摘要（缺口行数 / 缺口量 / 晚到行数 + 判不出行数）；
                 缺键＝未提供（不拿 0 顶替）。
                 ⚠️ 2026-12-07（**后端补键后回补**：依据 5号位 2026-12-07《复4号位-R1晚到已补键走甲口径
                   supplyLateCount 与 Undetermined 双键…》§一 R1，落码 r14807/r14808）：
                   · 晚到＝**两键并读**：`supplyLateCount`（晚到行数）＋ `supplyLateUndeterminedCount`（判不出行数）。
                   · ⚠️ **`late=0` 且 `undet>0` 时只显「晚到 0」＝把不可判定说成准时**（后端明令的错误渲染）
                     ⇒ 判不出的行数必须跟着显出来。
                   · ⚠️ **两键都不出＝该订单无承接行**（≠ 0）⇒ 显「晚到 未提供」。
                   · 判不出口径＝（有 ETA 无需用日）∪（有需用日无 ETA）的行数；
                     两侧皆缺的行不入分母、不算判不出（后端 §一）。
                 ⚠️ 2026-12-08（用户「量和待定啥意思」⇒ **改大白话措辞**，用户拍板「带行 + 判不出」）：
                   · 「缺口 N（量 M）」→「缺口 N 行（差 M）」——括号里那个数＝**差多少量**
                     （后端未随键给单位 ⇒ 前端**不补单位**，与「数量(单位)」列不混用）。
                   · 「晚到 N（待定 M）」→「晚到 N 行（判不出 M 行）」——「待定」是内部词，
                     工厂用户看不懂 ⇒ 改成「判不出」（到货时间或要用的时间缺一侧、说不准会不会晚）。
                   · ⚠️ **只改措辞、不改并读形态**：两键仍必须一起显（后端明令）。 -->
            <div v-else-if="col.key === 'supplyIssue'">
              <div v-if="row.supplyGapCount != null">
                缺口 {{ row.supplyGapCount }} 行
                <span v-if="row.supplyGapQty != null" class="muted">
                  （差 {{ row.supplyGapQty }}）
                </span>
              </div>
              <div v-else class="muted">缺口 未提供</div>
              <div v-if="row.supplyLateCount != null">
                晚到 {{ row.supplyLateCount }} 行
                <span v-if="row.supplyLateUndeterminedCount != null" class="muted">
                  （判不出 {{ row.supplyLateUndeterminedCount }} 行）
                </span>
              </div>
              <div v-else class="muted">晚到 未提供</div>
            </div>

            <!-- 工艺阶段/未排概要：后端行级摘要（工艺阶段数 / 已排阶段数 / 未排阶段数）；
                 缺键＝未提供（不拿 0 顶替）。
                 R2（5号位 11-29 回执 §二）：**仍不出 0**——1,237 单无生效 RoutingStage 行，
                 其中 37 单已排出 1 个阶段 ⇒ 出 0 会与同屏「已排 1」自相矛盾。
                 2026-12-02：措辞由「Stage …」改口语化的「工艺阶段 …」（用户指令第 5 条：
                 Stage 用通俗名称）⇒ R2 的硬约束是**不出 0**，措辞不在其列，两态纪律不变。 -->
            <div v-else-if="col.key === 'stageSummary'">
              <template v-if="row.stageCount != null">
                <div>
                  共 {{ row.stageCount }} 道工艺
                  <span v-if="row.scheduledStageCount != null" class="muted">
                    ｜已排 {{ row.scheduledStageCount }}
                  </span>
                </div>
                <div v-if="row.unscheduledStageCount != null" class="muted cell-sub">
                  未排 {{ row.unscheduledStageCount }}
                </div>
              </template>
              <template v-else>
                <div class="muted">工艺阶段未提供（物料无路由主数据）</div>
                <div v-if="row.scheduledStageCount != null" class="muted cell-sub">
                  已排 {{ row.scheduledStageCount }}
                </div>
              </template>
            </div>

            <!-- 操作：订单详情抽屉 / 订单独立详情（P03）
                 2026-12-02：原「展开」入口与左侧展开箭头**整块撤除**（用户指令第 4 条）——
                 行展开面板与 P03 是**同一组件、同一端点、同一 PV**（只差宽度与检索框）⇒ 不重复留。 -->
            <span v-else-if="col.key === 'expandP03'">
              <a href="javascript:;" @click.stop="openDetail(row)">详情</a>
              <span class="op-sep">｜</span>
              <ElTooltip
                content="打开订单独立详情：更大的工作空间，可检索深层节点、可分享链接"
                placement="top"
              >
                <a href="javascript:;" @click.stop="openOrderIndependent(row)">独立详情</a>
              </ElTooltip>
            </span>

            <!-- 执行部门（降级列，默认隐藏）：该单各工序的执行生产课 -->
            <span v-else-if="col.key === 'execDept'">
              <span v-if="row.execDepartmentCodes?.length">
                {{ row.execDepartmentCodes.join('、') }}
              </span>
              <span v-else class="muted">—</span>
            </span>

            <!-- 工厂（降级列，默认隐藏） -->
            <span v-else-if="col.key === 'factory'">{{ factoryLabel(row.factoryCode) }}</span>

            <!-- 产品族（降级列，默认隐藏） -->
            <span v-else-if="col.key === 'productFamily'">{{
              familyLabel(row.productFamilyCode)
            }}</span>
          </template>
        </ElTableColumn>
        <template #empty>
          <ElEmpty :description="emptyText" />
        </template>
      </ElTable>
      <div class="pager-row">
        <ElPagination
          v-model:current-page="pageIndex"
          v-model:page-size="pageSize"
          :total="listTotal ?? 0"
          :page-sizes="[20, 50, 100, 200]"
          layout="sizes, prev, pager, next, jumper"
          background
          @current-change="onPageChange"
          @size-change="onSizeChange"
        />
      </div>
    </ElCard>

    <!-- ===== 列设置抽屉（选列 / 排序 / 隐藏 / 固定 + 恢复默认）===== -->
    <OrderColumnSettings
      v-model="columnSettingsVisible"
      :pref="columnPref"
      @confirm="onColumnPrefConfirm"
    />

    <!-- ===== 详情 Drawer ===== -->
    <ElDrawer v-model="drawerVisible" size="620px" direction="rtl" @close="closeDetail">
      <template #header>
        <div class="drawer-head">
          <span class="drawer-title">订单详情</span>
          <span v-if="detailOrder" class="drawer-sub">{{ detailOrder.orderNo }}</span>
        </div>
      </template>

      <div v-if="detailLoading" class="drawer-loading"></div>

      <template v-else-if="detailOrder">
        <!-- ===== 订单基本信息 ===== -->
        <div class="detail-section">
          <h4 class="section-title">基本信息</h4>
          <ElDescriptions :column="2" size="small" border>
            <ElDescriptionsItem label="订单号">{{ detailOrder.orderNo }}</ElDescriptionsItem>
            <ElDescriptionsItem label="生产指示号">
              {{ detailOrder.mtS_InstructionNo ?? '—' }}
            </ElDescriptionsItem>
            <ElDescriptionsItem label="物料编码">
              {{ detailOrder.materialCode }}
            </ElDescriptionsItem>
            <ElDescriptionsItem label="客户">
              {{ customerTextOf(detailOrder) }}
            </ElDescriptionsItem>
            <ElDescriptionsItem label="客户类别">
              {{ customerSegmentLabel(detailOrder.customerSegment) }}
            </ElDescriptionsItem>
            <ElDescriptionsItem label="工厂">
              {{ factoryLabel(detailOrder.factoryCode) }}
            </ElDescriptionsItem>
            <ElDescriptionsItem label="产品族">
              {{ familyLabel(detailOrder.productFamilyCode) }}
            </ElDescriptionsItem>
            <ElDescriptionsItem label="排程域">
              {{ domainStore.label(detailOrder.domainKey) }}
            </ElDescriptionsItem>
            <ElDescriptionsItem label="订单数量">
              {{ detailOrder.quantity }} {{ detailOrder.uom }}
            </ElDescriptionsItem>
            <ElDescriptionsItem label="要求完成（入成品仓）日期">
              {{ formatUtcDateTime(detailOrder.customerDueDate) }}
            </ElDescriptionsItem>
            <!-- 「承诺交期」`promisedDate` 撤除：冻结 07:3608 有定义但**全史无写方**（死列，恒空）
                 ⇒ 渲染出来永远是一格空白。DTO 注释同口径（types/order.ts：`promisedDate` 前端不渲染）。 -->
            <!-- 「优先级」「订单状态」两格 2026-11-29 撤除（用户拍板：这两个字段列表/筛选/详情都不要）。 -->
            <ElDescriptionsItem label="交付状态">
              <ElTag v-if="detailRow" size="small" :type="riskTagType(detailRow.riskLevel)">
                {{ riskLabel(detailRow.riskLevel) }}
              </ElTag>
              <span v-else>—</span>
            </ElDescriptionsItem>
            <ElDescriptionsItem label="APS 预计完成">
              {{ formatUtcDateTime(detailRow?.plannedCompletionTime) }}
            </ElDescriptionsItem>
            <ElDescriptionsItem label="延期时长">
              {{ delayHoursText(detailRow?.delayHours) || '—' }}
            </ElDescriptionsItem>
            <ElDescriptionsItem label="延期原因" :span="2">
              <span
                :class="{
                  'reason-unchecked': !!(
                    detailRow?.primaryReasonCode ?? detailOrder.primaryReasonCode
                  )
                }"
                >{{
                  delayReasonLabel(detailRow?.primaryReasonCode ?? detailOrder.primaryReasonCode)
                }}</span
              >
            </ElDescriptionsItem>
            <ElDescriptionsItem label="订单类型">
              {{ orderTypeLabel(detailOrder.orderType) }}
            </ElDescriptionsItem>
            <ElDescriptionsItem label="BOM 版本">
              {{ detailOrder.bomno ?? '—' }}
            </ElDescriptionsItem>
          </ElDescriptions>
        </div>

        <!-- ===== 供应承接 ===== -->
        <!-- ⚠️ 2026-12-07（用户指令）：标题由「Pegging 供应承接」改为「供应承接」
             —— Pegging 是后端表名（`PeggingSupplyAllocation`），不是工厂用户说的话。 -->
        <div class="detail-section">
          <h4 class="section-title">供应承接</h4>
          <ElTable :data="detailPegging" size="small" border>
            <ElTableColumn prop="allocationSequence" label="序号" width="60" align="right" />
            <!-- 2026-12-02：物料列提到「来源类型」前面（用户指令第 6 条：先看是哪件料，再看它从哪来） -->
            <ElTableColumn prop="materialCode" label="物料" min-width="140" show-overflow-tooltip />
            <ElTableColumn label="来源类型" min-width="110">
              <template #default="{ row }">{{ supplyLabel(row.supplyType) }}</template>
            </ElTableColumn>
            <ElTableColumn prop="allocatedQty" label="承接数量" width="90" align="right" />
            <ElTableColumn prop="supplyFactoryCode" label="来源工厂" width="90" />
            <!-- 来源仓库（2026-11-20 起走供给事实行；2026-12-07 改为**优先用承接行自带的仓码/仓名**）：
                 后端已把仓码/仓名写进承接行并投影到本 DTO（r14589/r14590/r14592），
                 而供给事实行只覆盖「采购在途」一类来源 ⇒ 库存类供给永远查不到 ⇒ 不能当主路径。
                 承接行没有仓码时（老版本 PV）才回落到供给事实行；都查不到显「未提供」。 -->
            <ElTableColumn label="来源仓库" min-width="150" show-overflow-tooltip>
              <template #default="{ row }">
                <ElTooltip :content="pegWarehouseTip(row)" placement="top">
                  <span>{{ pegWarehouseText(row) }}</span>
                </ElTooltip>
              </template>
            </ElTableColumn>
            <ElTableColumn label="单据" min-width="120" show-overflow-tooltip>
              <template #default="{ row }">
                <span v-if="row.supplyDocumentNo">
                  {{ row.supplyDocumentNo }}
                  <span v-if="row.supplyDocumentType" class="muted">
                    / {{ row.supplyDocumentType }}</span
                  >
                </span>
                <span v-else class="muted">—</span>
              </template>
            </ElTableColumn>
            <!-- ⚠️ 2026-12-07（用户指令）：**「ETA」列撤除**
                 · 它**不是**「人工到货时间」：人工到货时间是另一条线
                   （`ProcurementManualEtaOverride.ManualEta`＝人工覆盖值，2号位算
                   Effective ETA ＝ 人工 ?? ERP ?? 放行日＋默认LT）；
                   PSA 上的 `ETA` ＝**原预计到达时间**（ERP 口径）。
                 · 死列：5号位 2026-12-02 核实 `PeggingSupplyAllocation.ETA` **全表 0/4,058,382**；
                   2026-12-07 dev 实测本单 9 行 ETA 全空、P07 供给追溯样本 100 行也全空
                   ⇒ 渲染出来永远是一格「—」⇒ 整列撤除（不是「缺值」，是没数据）。
                 · ⚠️ 后端键 `eta` 仍在 DTO 里（P07 追溯页同键），本处只是不显示。 -->
            <ElTableColumn label="可用时间" width="130">
              <template #default="{ row }">
                {{ formatUtcDateTime(row.knownAvailableTime) }}
              </template>
            </ElTableColumn>
            <!-- 履约承诺（2026-12-07 用户指令）：改显中文，别把后端码 COMMITTED 直接甩给用户
                 · 词典 `COMMITMENT_STATUS_LABELS`（已承诺／已确认／估算／未承诺／未提供）。
                 · ⚠️ **缺键 ≠ 未承诺**（后端护栏语义表）：缺键显「未提供」，
                   **不得**解释成「未承诺」⇒ 用 `commitmentStatusLabel(v, '未提供')` 的缺省。 -->
            <ElTableColumn label="履约承诺" width="90">
              <template #default="{ row }">
                {{ commitmentStatusLabel(row.commitmentStatus) }}
              </template>
            </ElTableColumn>
            <!-- ⚠️ 2026-12-07（用户指令）：**「供应方式」列撤除**
                 · 死列：PSA `SupplyMode` 实测全 null（本单 9 行、P07 样本 100 行皆空）。
                 · 且**值域对不上**：PSA 实体上是 STAGE_HANDOFF／INTER_FACTORY_ORDER／
                   PURCHASE_IN_TRANSIT，而前端 `SUPPLY_MODE_LABELS` 备的是 MAKE／PURCHASE／OUTSOURCE
                   ⇒ 将来后端真给值，这里会显英文码 ⇒ 撤掉更干净。
                 · 工厂用户要判断的「这批料从哪来、够不够」，已由「来源类型／来源工厂／来源仓库／承接数量」覆盖。 -->
            <template #empty>
              <ElEmpty description="该订单暂无 Pegging 承接记录" :image-size="60" />
            </template>
          </ElTable>
        </div>

        <!-- ===== 生产任务 ===== -->
        <div class="detail-section">
          <h4 class="section-title">生产任务</h4>
          <ElTable :data="detailTasks" size="small" border>
            <ElTableColumn prop="taskNo" label="任务号" width="110" show-overflow-tooltip />
            <!-- 工序：名在前、码在后（2026-12-02 补 `operationName`；回执 §二）
                 ⚠️ 2026-12-07（用户指令）：原尾部还有一段「Seq N」（工序序数）⇒ 撤除
                    —— 工厂用户看的是「哪道工序」，序数对本单判断没有作用 -->
            <ElTableColumn label="工序" width="180" show-overflow-tooltip>
              <template #default="{ row }">
                <span>{{ taskOperationName(row) }}</span>
                <span class="muted">（{{ row.operationCode ?? '工序码未提供' }}）</span>
              </template>
            </ElTableColumn>
            <!-- 阶段（2026-12-02 补 `stageCode`/`stageName`；回执 §二） -->
            <ElTableColumn label="阶段" width="110" show-overflow-tooltip>
              <template #default="{ row }">
                {{ taskStageText(row) }}
              </template>
            </ElTableColumn>
            <!-- 物料（2026-12-02 补 `materialCode`/`materialName`；回执 §二）
                 ⚠️ 任务侧物料，未命中即「未提供」，不拿订单侧物料顶替 -->
            <ElTableColumn label="物料" width="170" show-overflow-tooltip>
              <template #default="{ row }">
                {{ taskMaterialText(row) }}
              </template>
            </ElTableColumn>
            <!-- 资源（2026-12-02 改按 `resourceKind` 渲染；回执 §3.1）
                 ⚠️ 人工槽行没有设备（`ResourceId IS NULL`）⇒ 显槽码，不是空白 -->
            <ElTableColumn label="资源" min-width="150" show-overflow-tooltip>
              <template #default="{ row }">
                {{ taskResourceText(row) }}
              </template>
            </ElTableColumn>
            <ElTableColumn prop="quantity" label="净产出" width="80" align="right" />
            <ElTableColumn label="计划加工" width="90" align="right">
              <template #default="{ row }">
                <span :class="{ 'hl-warn': row.plannedProcessQty !== row.quantity }">
                  {{ row.plannedProcessQty ?? '—' }}
                </span>
              </template>
            </ElTableColumn>
            <!-- 执行批数量（2026-12-02 补 `stageExecutionBatchQty`；回执 §二）
                 ⚠️ 这是**整批**的数量，与上面「净产出 / 计划加工」（本行这一道工序的数量）是两个数
                 2026-12-08（同日，据 5号位 12-08 执行批数量三问答毕 Q1/Q2）：
                   列头 title 换成共用文案（整批需求净产出量 ＋ 归组粒度＝批键×Stage）；
                   空值行补**同一句**悬停（连续份额按设计不拆不合 ⇒ 没有「整批」概念，不是漏数）。 -->
            <ElTableColumn
              label="执行批数量"
              width="100"
              align="right"
              :title="EXECUTION_BATCH_QTY_COLUMN_HINT"
            >
              <template #default="{ row }">
                <span
                  v-if="row.stageExecutionBatchQty != null"
                  :title="EXECUTION_BATCH_QTY_COLUMN_HINT"
                >
                  {{ row.stageExecutionBatchQty }}
                </span>
                <span v-else class="muted" :title="EXECUTION_BATCH_QTY_MISSING_TITLE">
                  未提供
                </span>
              </template>
            </ElTableColumn>
            <!-- 开始/结束：⚠️ 2026-12-07（用户指令）：原用 `formatUtcMonthDayHM`（MM-DD HH:mm，无年份）
                 ⇒ 改为 `formatUtcDateTime`（YYYY-MM-DD HH:mm，带年份）—— 跨年排产时「12-28 → 01-05」
                 看不出是跨年 -->
            <ElTableColumn label="开始" width="125">
              <template #default="{ row }">
                {{ formatUtcDateTime(row.plannedStartTime) }}
              </template>
            </ElTableColumn>
            <ElTableColumn label="结束" width="125">
              <template #default="{ row }">
                {{ formatUtcDateTime(row.plannedEndTime) }}
              </template>
            </ElTableColumn>
            <ElTableColumn label="状态" width="90">
              <template #default="{ row }">
                <ElTag size="small">{{ TASK_STATUS_LABELS[row.status] ?? row.status }}</ElTag>
              </template>
            </ElTableColumn>
            <!-- ⚠️ 2026-12-07（用户指令「这两列呢」）：**「关键路径」「锁定」两列整块撤除**。
                 · 实测（dev，8 个 ACTIVE 版本、5000+ 任务抽样，含按 id 倒序）：
                   `isCriticalPath=true` 与 `isLocked=true` **全库 0 条**；两键恒在（不是缺键，是 `false`）。
                 · `isLocked` 写侧**硬编码 `false`**（`PeggingOrchestrator.cs:3344/3593`）⇒ 人工保护/锁定
                   能力整体后移 V1.1 ⇒ 这一列永远「未启用」。
                 · 关键路径的求解器是真的（1号位 `CriticalPathCalculator` 从项目终点 Task 回溯绑定链），
                   但当前库里没有算出来的真值 ⇒ 这一列永远「否」。
                 · 决策价值为零 ⇒ 撤列（同甘特 P05 清单「不渲染该列」的既有裁决）；
                   甘特页 P06 任务详情仍保留关键路径三态，信息不丢。 -->
            <template #empty>
              <ElEmpty description="该订单暂无生产任务" :image-size="60" />
            </template>
          </ElTable>
          <p class="u05-hint">
            净产出与计划加工是两个不同口径：计划加工含良率损耗，净产出为最终交付数量。<br />
            「执行批数量」是该执行批整批的需求净产出量（不是本行这道工序的数量），按批键与阶段归组，
            不跨订单也不跨阶段。
          </p>
        </div>
      </template>

      <ElEmpty v-else :description="detailError || '请选择订单查看详情'" />
    </ElDrawer>

    <!-- ===== §10A.1 已有订单提前 Dialog（EXISTING_ORDER_ADVANCE）===== -->
    <OrderAdvanceDialog
      :visible="advanceVisible"
      :submitting="advanceSubmitting"
      :domain-options="advanceDomainOptions"
      :orders="advanceCandidates"
      :preselected-order-ids="selectedOrders.map((o) => o.id)"
      :default-domain-key="advanceDefaultDomain"
      @update:visible="(v) => (advanceVisible = v)"
      @submit="submitOrderAdvance"
    />
  </div>
</template>

<style lang="less" scoped>
.aps-order {
  display: flex;
  min-height: calc(100vh - 100px);
  padding: 16px;
  background: #f5f7fa;
  flex-direction: column;
  gap: 16px;
}

.toolbar {
  display: flex;
  gap: 12px;
  align-items: center;

  .version-select {
    width: 380px;
  }

  .toolbar-meta {
    flex: 1;
    font-size: 12px;
  }
}

.version-option {
  display: flex;
  gap: 8px;
  align-items: center;

  .version-code {
    font-weight: 500;
    color: #1e293b;
  }

  .version-meta {
    font-size: 12px;
  }
}

.muted {
  color: #94a3b8;
}

.cell-order-no {
  font-weight: 500;
  color: #1e293b;
}

/* 问题标记：多类问题可交叠，不合计（稿 §4 P02「问题标记」） */
.issue-flags {
  display: flex;
  flex-wrap: wrap;
  gap: 4px;
}

.cell-sub {
  font-size: 11px;
  line-height: 1.3;
}

/* 操作列两个入口之间的分隔（不用竖线组件，省一次渲染） */
.op-sep {
  margin: 0 2px;
  color: #cbd5e1;
}

.delay-hours {
  font-size: 12px;
  line-height: 1.4;
}

/* 未入冻结 15 码字典的主因码：中性灰，不与正式码同色，避免被当成已确认原因 */
.reason-unchecked {
  font-size: 12px;
  font-style: italic;
  line-height: 1.4;
  color: #94a3b8;
}

/* KPI：一行紧凑指标条（四项 + 口径说明同一行），不占首屏高度 */
.kpi-row {
  display: flex;
  flex-wrap: wrap;
  align-items: stretch;
  padding: 6px 14px;
  background: #f8fafc;
  border: 1px solid #e2e8f0;
  border-radius: 8px;
}

/* 仓库类型分区行（2026-11-29 改；5号位 知会 §一）：与上面一行同款，只是分区维度换成仓库类型 */
.kpi-row-warehouse {
  margin-top: 6px;
}

/* 仓库类型 × 订单类型 交叉分区表（2026-11-29 改）：分组层级最里层 */
.warehouse-cross-table {
  width: 100%;
  margin-top: 6px;
}

/* 交付 KPI 分区卡（2026-11-17 B2）：三张卡并排，每张卡一行读完
   —— 2026-11-18：三卡内容宽度合计 ~1300px，容器（1600 屏）内宽 ~1284px，
      差十几像素就会把「客户订单」整张甩到第二行左端（看着像断了）。
      ⇒ 改成**等宽三列**（flex: 1 1 0）+ 卡内可换行：窄了就卡内折行，绝不甩卡。 */
.kpi-card {
  display: flex;
  flex: 1 1 0;
  flex-wrap: wrap;
  align-content: center;
  align-items: center;
  gap: 2px 6px;
  min-width: 0;
  padding: 0 10px;
  border-right: 1px solid #e2e8f0;

  /* 卡内每个数不许自己折行（只允许在数与数之间折） */
  > span {
    white-space: nowrap;
  }

  &:last-of-type {
    border-right: none;
  }
}

/* 标题（2026-11-18 工厂视角）：一句话说清「这是预测、按当前筛选」
   —— 独占第一行（flex 1 1 100%）：三张分区卡的内容宽度接近容器宽，
   标题若与卡并排会把「客户订单」挤到第二行左端，看着像断了 ⇒ 标题单独一行更整齐。 */
.kpi-title {
  display: flex;
  align-items: center;
  gap: 6px;
  flex: 1 1 100%;
  padding-bottom: 4px;
  margin-bottom: 4px;
  font-size: 12px;
  font-weight: 600;
  color: #334155;
  white-space: nowrap;
  border-bottom: 1px solid #e2e8f0;
}

.kpi-source {
  font-size: 11px;
  font-weight: 400;
  color: #94a3b8;
}

.kpi-title-q {
  font-size: 13px;
  color: #94a3b8;
  cursor: help;
}

.kpi-total {
  font-size: 13px;
  font-weight: 600;
  color: #334155;
}

.kpi-metric {
  font-size: 12px;
  color: #475569;

  em {
    font-size: 11px;
    font-style: normal;
    opacity: 0.75;
  }
}

/* 可点的统计卡数字（2026-11-21）：点一下 = 按该桶回筛列表 */
.kpi-metric.is-clickable {
  text-decoration: underline dotted;
  cursor: pointer;
  text-underline-offset: 2px;

  &:hover {
    text-decoration-style: solid;
  }
}

/* 可配置目标行（2026-11-21）：只在客户订单分组出；与实际率分列，不合并成一个数 */
.kpi-target {
  flex: 1 1 100%;
  font-size: 11px;
  color: #64748b;
  white-space: normal;
}

.kpi-bar {
  width: 3px;
  height: 12px;
  border-radius: 2px;
}

.kpi-label {
  font-size: 12px;
  color: #64748b;
}

/* 交付 KPI 加载中 */
.kpi-loading {
  padding: 6px 14px;
  font-size: 12px;
  color: #94a3b8;
}

.filter-bar {
  border-radius: 8px;
}

.range-row {
  display: flex;
  gap: 8px;
  align-items: center;
  flex-wrap: wrap;
  padding-bottom: 12px;
  margin-bottom: 12px;
  border-bottom: 1px dashed #e2e8f0;

  .range-label {
    font-size: 13px;
    color: #475569;
  }

  .range-desc {
    /* 说明整句另起一行（挤在按钮后面会被右边缘截断，看不全） */
    flex: 1 1 100%;
    font-size: 12px;
    color: #94a3b8;
  }
}

.filter-row {
  display: flex;
  gap: 12px;
  align-items: center;
  flex-wrap: wrap;

  & + .filter-row {
    margin-top: 12px;
  }
}

.filter-sm {
  width: 175px;
}

.filter-select-sm {
  width: 145px;
}

.filter-select-md {
  width: 190px;
}

.filter-date {
  width: 140px;
}

/* 「交货日期 … 至 …」两段文字（日期框填了值之后 placeholder 就没了 ⇒ 得有个常驻的轴） */
.filter-label-sm {
  font-size: 13px;
  color: var(--el-text-color-regular);
  white-space: nowrap;
}

/* 交付判定（APS 计划派生）：占位符较长，窄了会被截成「交付判定（APS 计划…」 */
.filter-risk {
  width: 220px;
}

/* 高级搜索区（折叠展开）：与基础区之间用一条虚线分开，两层一眼能分 */
.advanced-panel {
  padding-top: 12px;
  margin-top: 12px;
  border-top: 1px dashed #e2e8f0;
}

.advanced-toggle {
  padding-left: 4px;
}

/* 口径说明（两个「延期」来源不同） */
.caliber-note {
  font-size: 12px;
  line-height: 1.6;
  color: var(--el-text-color-secondary);
}

/* 已选条件标签行 */
.filter-chips {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
  align-items: center;
  padding-top: 10px;
  margin-top: 12px;
  border-top: 1px dashed #e2e8f0;
}

.chips-label {
  font-size: 12px;
  color: var(--el-text-color-secondary);
}

.filter-error {
  margin-top: 10px;
  font-size: 12px;
  color: #d97706;
}

/* 口径说明（OR3 丙 · OR1 辅甲）：一句话讲清授权口径，不抢主视图 */
.scope-note {
  margin-top: 8px;
  font-size: 12px;
  color: var(--el-text-color-secondary);
}

.table-card {
  border-radius: 8px;
}

.panel-header {
  display: flex;
  justify-content: space-between;
  align-items: center;
  font-size: 14px;
  font-weight: 600;
  color: #1e293b;
}

.panel-header-right {
  display: flex;
  align-items: center;
  gap: 10px;
}

.header-total {
  font-size: 12px;
  font-weight: 400;
  color: #94a3b8;
}

.pager-row {
  display: flex;
  margin-top: 12px;
  justify-content: flex-end;
}

.overdue {
  font-weight: 600;
  color: #ef4444;
}

.hl-warn {
  font-weight: 600;
  color: #f59e0b;
}

.u05-hint {
  padding: 8px 10px;
  margin: 8px 0 0;
  font-size: 12px;
  line-height: 1.6;
  color: #64748b;
  background: #f8fafc;
  border-left: 3px solid #3b82f6;
  border-radius: 4px;
}

.drawer-head {
  display: flex;
  gap: 12px;
  align-items: baseline;

  .drawer-title {
    font-size: 16px;
    font-weight: 600;
    color: #1e293b;
  }

  .drawer-sub {
    font-size: 12px;
    color: #94a3b8;
  }
}

.detail-section {
  margin-bottom: 18px;

  .section-title {
    display: flex;
    margin: 0 0 8px;
    font-size: 13px;
    font-weight: 600;
    color: #475569;
    align-items: center;
    gap: 8px;
  }
}

.drawer-loading {
  height: 200px;
}
</style>
