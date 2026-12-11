<script setup lang="ts">
/**
 * APS V1 4号位 — 供需追溯（Supply/Pegging 追溯）
 *
 * 2026-12-08（**与 P03 同口径**：用户圈图「若是库存……最早已知可用时间就是不应该提供时间的吧，
 *   别让用户觉得应该提供，其实是就不应该提供的」）：
 *   - **「真实供给时间」格按来源类型分词**（展开行摘要的「供给时间」＋主表「真实供给时间」列
 *     **两处同源**）：库存（`INVENTORY`）无值 ⇒ 「**在库即用**」（**库存没有可用时间这个概念**）；
 *     其它来源无值 ⇒ 仍「**未提供**」（那才是真缺值）；有值 ⇒ 显真值（走 `formatUtcDateTime`）。
 *   - ⚠️ **来源单据号那边本就分词过**（R30：库存 ⇒「无（自有库存）」）⇒ 本轮**零改动**。
 *   - ⚠️ **零口径变化**：只改这一格的**措辞**；承接量/承诺性/仓库/时点判定全部原样。
 *
 * 2026-12-04（第三轮）：供给清单补「**需求厂**」列 + 仓库列改读**仓码数组**
 *   （依据 5号位 2026-12-04《复4号位·R1/R2 已落码…》§一 R1/R2-①，后端 r14716～r14718；dev 实测已下发）
 *   - ✅ **归组行新带三个数组键**：`demandFactoryCodes` / `supplyWarehouseCodes` / `supplyWarehouseNames`
 *     ⇒ ① 主表新加「**需求厂**」列（**归组行本来没有需求厂**，原来只能到「分配明细」页签看逐笔对照）。
 *   - ✅ **仓库列改读数组**（**权威源**）：单值 `supplyWarehouseCode` / `supplyWarehouseName`
 *     **只在唯一仓时给值**，多仓 ⇒ null ⇒ 多仓场景一律读数组（不再「挑一个」冒充）。
 *   - ⚠️ **旧「在途兜底旁路」保留**：仓码数组**现恒 `[]`**（PSA 仓码列全空，12-01 之后没有新批跑出）
 *     ⇒ 采购在途来源仍走 `supply-fact-trace` 反查（回执 §二.4：新批落值当天可撤，撤不撤我方定）。
 *   - dev 实测（PV 999692，`/supplies` 前 200 行）：需求厂数组长度**均 1**（CN 183 / BJ 10 / TJ 7）；
 *     两个仓数组**恒 `[]`**；单值键 `supplyWarehouseCode` / `supplyWarehouseName` **全部缺键**。
 *
 * 2026-12-04（第二轮）：供给清单「仓库」列改成**列表级**显示（用户：列表上拿不到吗？拿不到怎么办？
 *   工厂用户需要看这个仓库吗？）
 *   - ⚠️ **列表端点拿不到**（dev 实测 PV 999692）：`/api/pegging-trace/supplies` 的归组行
 *     **四类来源全都没有仓码/仓名**（R22 的 `supplyWarehouseCode` 现值全空 ⇒ 键被省掉）。
 *   - ⚠️ **库存／在制／跨厂三类来源后端根本不记库位**（dev 实测供给事实档案里
 *     `SUPPLY_INVENTORY` / `SUPPLY_WIP` / `SUPPLY_INTER_FACTORY` 都是 **0 行**）
 *     ⇒ 「展开后显示」是**空头承诺**（展开库存行拿到的仍是「未提供」）⇒ **整句撤除**。
 *   - ✅ **采购在途来源拿得到**：按「PO × 物料」到采购在途档案（供给事实行）查存储地点
 *     （dev 实测 **50/50 个在途组命中唯一仓库**：BE12453→990102 BJ_5课_保税材料库；
 *      POC-26092356→980105 CN_3课_原材料库(课税)）⇒ **列表级**直接显示仓码＋仓名。
 *   - ✅ 权威端点换成 **`supply-fact-trace`**（挂 `aps.plan.view`＝**本页自己的权限**）：
 *     原用的 `supply-combos` 挂 `aps.manual_eta.view` ⇒ **无权账号 403**（dev 实测 rule_admin 403）
 *     ⇒ 换个账号又变「未提供」；换端点后**进得了本页就一定读得到仓库**。
 *     仓名取仓库字典 `governance-query/warehouses`（同挂 `aps.plan.view`）。
 *   - ✅ 其余类型显「—」＋悬停说明（货已在本厂，不区分库位）；查不到显「未提供」。
 *   - 配套：`useSupplyWarehouse` 加**组级解析**（`resolveGroups`，一个 PO 一次请求、**并发限 3**）。
 *   - ⚠️ **实看抓到的真缺陷（Element Plus 的 `OnlyChild`）**：`ElTooltip` 的默认插槽**只支持一个根节点**，
 *     两个平级节点时它只渲染**第一个** ⇒ 仓库格的**仓名那一行被悄悄吞掉**（解析结果里有仓名、DOM 里没有）
 *     ⇒ 仓码 div 与仓名 div 必须包在**同一个** div 里（已修；静态断言 PT60 锁死）。
 *
 * 2026-12-04：供给清单两列改成**「只显示拿得到的真值」**（用户：这两列对工厂用户要显示什么、
 *   且我们能拿到值）
 *   - **「需求厂 → 供给厂」列改单列「供给厂」**：
 *     ⚠️ 需求厂**不在归组行里**（dev 实测 `/supplies` 的 12 个键里没有 `demandFactoryCode`）
 *       ⇒ 主表显示不出来（原来写「需求厂：展开后显示」⇒ 现在撤掉那一行）。
 *       要看「需求厂 → 供给厂」逐笔对照，去「分配明细」页签（那里有这两列）。
 *     ✅ 供给厂＝**供给方（发货厂）**（3号位 2026-11-16 R1.1 裁定；冻结 07 v5.1.16 :4171）
 *       ⇒ 库存／在制＝本厂自己的货；跨厂＝对方厂（打「跨厂」标签）；采购在途来源库里没落厂 ⇒ 「未提供」。
 *   - **「承接去向」列改用列表级真值**：
 *     ⚠️ 列表端点给的四个计数是**「没算」的 0**（dev 实测：`demandCount/salesOrderCount/
 *       piOrderCount/materialCount` 全 0；同一来源走 `?supplySourceKey=` 单来源查是真值
 *       953/550/403/1 ⇒ 全表 COUNT DISTINCT 太慢 ⇒ 后端退化成 0）
 *       ⇒ store 侧把「有分配却算出 0」归一成 null（未给）⇒ 页面不再把「没算」说成「是 0」。
 *     ✅ 真值由 store 的 `enrichVisibleCounts()` 按**单来源查**逐行补（并发 3，补到即显示真数）；
 *       补到前写「点开查看」，**「未关联顶层订单」整句撤除**。
 *     ✅ 第二行改用列表级真值：`allocationCount`（承接笔数）＋ `materialCodes.length`（物料种数）。
 *     ✅ 「物料」列的「本来源覆盖 N 种物料」改按 `materialCodes.length`（后端 `materialCount` 是「没算」的 0）。
 *
 * 2026-12-03：供给清单「承接去向」四个计数的显示改为**认 null**（依据 5号位 2026-12-03 回执 §八 R5 方案 b）
 *   - 回执 §八 方案 b：`/supplies` 列表端点去掉 4 个 `COUNT(DISTINCT)` ⇒ 这四个数**为 null**
 *     （键位保留、值不落）⇒ 页面**不显 0**（那会把「没给」说成「是 0」），显「**点开查看**」。
 *   - 改法三处：① `destHeadText`（客户订单/生产指示张数）；② `destSubText`（承接需求/物料种数）；
 *     ③ 「物料」列的「本来源覆盖 N 种物料」小字按 `!= null` 才渲染；
 *     ④ 「承接去向」的置灰样式只在**两个数都有值**时才判（缺一个就不说「未关联顶层订单」）。
 *   - 真值来源：展开该来源时 store 侧按 `supplySourceKey` 走 `/supplies` 通道取回
 *     （**后端未落 b 时不取**，页面保持「点开查看」）。
 *
 * 2026-12-02（本轮九）：按 5号位《P07 承接明细表五项回执》改需求级列的取值与文案
 *   （依据 **R26 / R27 / R28 / R29 / R30**）：
 *   - **R26**：需求级读面 `/demands` 随行下发 `uom` / `rootInstructionNo` / `demandDueDate` /
 *     `promisedDate` ⇒ 承接明细表的**单位 / 客户交期 / 承诺交期 / PI 位置总量**改读**需求级真值**
 *     （`destRows` 上已带这四键，见 store）；「PI 位置总量」列改按需求行的指令号取。
 *   - **R27**：`promisedDate` 字段随行但**订单里全是空值** ⇒ 显「未提供」是事实
 *     ⇒ 原说明「承诺交期后端接口未返回该字段」**已更正**（字段在，是值空）。
 *   - **R28**：NeedBy **全库无源** ⇒ 恒「未提供」，不拿客户交期/ETA 顶替。
 *   - **R29**：单位随行给（`uom`）。
 *   - **R30**：`INVENTORY` 来源天然无单据号/无可用时间 ⇒ 供给清单「供给事实」「真实供给时间」
 *     两格加**悬停说明**（库存来源为什么是「未提供」），并在说明块里写清。
 *
 * 2026-12-02：**筛选区说明块撤除**（用户口述「这些说明去掉」）
 *   - 撤除筛选卡下方那段静态说明：「工厂」按需求工厂筛 / 「来源单据类型」列现值为空 /
 *     「物料」输入 ≥2 字符检索候选（回执 R18）等三段说明。
 *   - ⚠️ 只撤**静态说明块**；三条**条件提示**（`.filter-note.hint-line`：仓库筛选口径 /
 *     F5 来源单据号联动提示 / 工厂候选取不到）**保留** —— 那是选中某条件后才出现的提示。
 *
 * 2026-12-02：版本条**瘦身**（用户圈掉右侧四段 ＋ 底部一行说明）
 *   - 撤除：「状态 已生效」/「供给批次 PIPELINE_…」/「共 N 笔分配」/「分配记录写入于 …」
 *     与「当前计划版本、当前账号可见的笔数，不随下面筛选变化」这一行说明。
 *   - 版本条现在只剩三段：**产品域 / 版本 / 数据截至**。
 *   - 随之撤除的脚本符号：`factStatus` / `supplyBatchText` / `supplyBatchNo` /
 *     `totalAllocationsText` / `allocWriteTime`。
 *   - ⚠️ 版本状态仍有其它去处（版本下拉文案 ＋ 空页面提示条），供给批次三态判据仍在
 *     `versionNotice` 里 ⇒ 口径没丢，只是版本条上不再重复展示。
 *   - 探针跟着改：`scripts/check-pegging-1113.mjs` 的就绪信号原看「共 N 笔分配」
 *     （该位撤了会**永远等不到** ⇒ 探针假红）⇒ 改看「数据截至」；
 *     `scripts/check-caliber-0-2-1117.mjs` 的 ⑥ 从「不许显 0」改成「该汇总位已撤除」。
 *
 * 2026-12-02：修「**清空物料后供给清单取不到**」（用户实看报障）
 *   - 现象：供给清单页签报「供给清单取不到: Cannot read properties of undefined (reading 'trim')」。
 *   - 根因：**Element Plus 单选下拉点「×」清空时发出的值是 `undefined`**
 *     （`useEmptyValues` 里 `DEFAULT_VALUE_ON_CLEAR = void 0`，**不是 `''`**）
 *     ⇒ 本轮七把 F1 物料从 `ElInput` 改成 `ElSelect` 后，清空 ⇒ `filter.materialCode` 变 `undefined`
 *     ⇒ store 里 `filter.value.materialCode.trim()` 抛 ⇒ **整张供给清单取不到**。
 *     （F2 工厂那个 clearable 下拉本就有同样的老毛病。）
 *   - 改法：① 绑筛选条件的 clearable 下拉一律显式 `:value-on-clear="''"`（物料/工厂/仓库三个）；
 *     ② store 新增 `filterText()` 兜底，读筛选位**一律走它**（不再直接 `.trim()`）。
 *   - 探针：PT51（清空值）/ PT52（读筛选位兜底）。
 *
 * 2026-12-01（本轮七）：按 5号位 2026-12-01 两份回执改四处读面/说明
 *   （依据《P07 筛选区 v1.3 与供给清单 v1.4 回执》**R15/R18/R21-③/R21-④/R22/R26** 与
 *    《P07 运行侧两问回执》**§三 Q3 / §四 Q6**）：
 *   - **F1 物料改远程检索**（R18）：`GET /api/pegging-trace/materials`（类级 `aps.plan.view`），
 *     **输入 ≥2 字符**才发请求、**停手 300ms** 才发（`Material` LIKE 全扫约 1.0s/次 ⇒ 明令防抖）；
 *     仍保留 `allow-create` ⇒ **手输完整编码照旧生效**；取不到候选就清空（不摆假候选）。
 *   - **品名/单位/仓名上屏**（R21-④ / R22）：直接读后端投影的行内字段，
 *     **前端一行也不查主数据**（治理端点 5.35s/次、24 并发打满后端）。
 *   - **缺口口径**（R21-③ / Q6）：展开行的「已承接/缺口」改走 `/demands`
 *     **批量 `rootOrderIds`**（12 单一次 181ms，对照逐单 2.34s×12≈28s）；
 *     `coverageComplete` 为真才算缺口真值 ⇒ 端点 404（dev 旧构建）时回落旧路径。
 *   - **供给清单 total**（R15 / Q3）：`/supplies` 响应带 `total`（来源数）⇒ 取不到时用
 *     `/supplies/count` 补（两者同一 WHERE）。
 *   - **说明文案**：R26 ⇒ 页面写明「内制 Q/S/U 见 P03 制造净量账」（本页不承担内制口径）。
 *
 * 2026-12-01（本轮六，用户拍板）：**供给事实列**改成**一行紧凑写法**「类型[工厂] 单据号」。
 *   依据：用户 2026-12-01 指示「供给事实列，你看这样修改是否可行：直接写 库存[类型、工厂]；
 *   若有单据号的，后面再跟上单据号即可。只看这个来源也去掉。这块儿简洁能让用户能看懂即可。」
 *   ＋ 用户选定形态：**类型中文名 ＋ 方括号里只放供给工厂码**（例：`库存[CN]`），单据号跟在后面。
 *   - 这一格原来四段：类型**徽标** ＋「无（自有库存）」**归组长文** ＋「只看这个来源」**下钻链接**
 *     ⇒ 四段全撤，只留一行「类型[工厂] 单据号」。
 *   - **供给工厂码缺时不出空方括号**（PIPELINE 行 `supplyFactoryCode` 恒空）⇒ 只留类型名。
 *   - ⚠️ `supplyDocumentNo` 后端 **`/supplies` 行里根本没有**（dev 实测 13 字段里无此项）
 *     ⇒ 单据号位现在**恒不出现**（等 v1.6 函 R30 补齐后自动有值）。
 *     （**已被 2026-12-02 回执 R30 更正**：字段在 `/supplies` 行里早有，只是**库存来源那两格
 *       值本来就空**（706,159 行非空 0）⇒ 空值时**键被省略**，不是没落码。）
 *   - 「只看这个来源」入口撤 ⇒ store 的**下钻筛选位**一并撤掉（留着会让人以为还能按来源筛）；
 *     但**展开行的来源下钻取数**仍在（承接明细表要按来源键取全量 953 行）。
 *
 * 2026-12-01（本轮五，用户拍板）：展开行的「逐笔分配」卡片改成 **承接明细表（表格 + 分页）**。
 *   依据：用户 2026-12-01 指示「分配承接信息用表格显示，显示字段为：顶层订单 / 订单类型 / 物料 /
 *   需要(单位) / 已承接 / 缺口 / NeedBy / 客户交期 / 承诺交期 / 独立详情链接。这个表格也用分页方式。」
 *   - **一行 = 一个需求**（不是一笔分配）：「需要 / 已承接 / 缺口」本来就是需求级的量
 *     ⇒ 同一需求的第二笔起不重复成行。
 *   - **服务端分页**：下钻走 `skip`/`take`（dev 实测 10 页 × 100 覆盖全部 953 行、无重复），
 *     总数走 `count?supplySourceKey=`（实测 953 ＝ 后端 `allocationCount`）⇒ **能翻到最后一页**。
 *   - ⚠️ **后端仍缺三样**（已去函 5号位，见 **v1.6 函**：① 需求时点 `needBy`（PSA 无该列 ⇒ 恒「未提供」）；
 *     ② 承诺交期 `promisedDate`（**接口根本没返回这个字段** ⇒ 恒「未提供」）；③ 数量单位
 *     （PSA 投影无单位列 ⇒ 「需要 / 已承接 / 缺口」只给数不写单位）。
 *     （②③ 已被 2026-12-02 回执更正：`promisedDate` **字段随行下发**、只是**订单里值全空**
 *       （R27）；`uom` **已随行**（R29）。① `needBy` 仍**全库无源**（R28）⇒ 恒「未提供」。）
 *     （v1.6 另请贵方补两项：④ `/demands` 需求级读面部署 ＋ ⑤ `/supplies` 行补
 *     `supplyDocumentNo` / `earliestAvailableTime` ⇒ 来源摘要的「来源单据号」「供给时间」现写「未提供」。）
 *   - 逐笔的「分配量 / 晚到 / 承接工序」按用户给的字段清单**未上屏**；「承诺性」仍在来源摘要里，
 *     「晚到」因判不出来（无需求时点）本就无信息 ⇒ 一并撤。
 *   - 「PI 位置总量」（5号位 2026-12-01 复函 §二 已落的读面）保留成**第 11 列**（PI 行才有值）。
 *
 * 2026-12-01（用户拍板甲案）：供给清单第 ⑧ 列「承接（分配带）」改成 **「承接去向」纯文字数字**。
 *   依据：用户 2026-12-01 指示「这个承接(分配带)这列，展示方式我感觉意义不大，作为工厂使用的人
 *   来说，看啥这块儿有意义呢？」＋ 同日拍板甲案（撤条形图，改文字数字）。
 *   - 整列改写：**客户订单 N 张 · 生产指示 M 张** ／ **承接需求 X 条 · 涉及物料 Y 种**
 *     ⇒ 四个数**全部取后端行内真值**（`salesOrderCount` / `piOrderCount` /
 *     `demandCount` / `materialCount`，`/supplies` 归组 DTO 自带）⇒ **零后端改动**。
 *   - **撤掉分配带条形图**：唯一能上色的维度「晚到」永远判不出来（后端无需求时点、0号位
 *     晚到定义未裁）⇒ 953 段全同色；段宽按分配量占比又被 `min-width` 吃光 ⇒ 纯装饰。
 *   - **撤掉旧行头「500 个需求」**：它取的是展开下钻的行数，而下钻被后端 **500 行上限**截断
 *     ⇒ 屏幕上是上限不是真值（本例真值 953）⇒ 与真值并列会误导。
 *   - 展开行里的**逐笔**明细（分配#N / 需求 / 顶层订单 / 交期）**原样保留** ——
 *     要看「哪一笔给了谁」仍然展开这一行。
 *   - ⚠️ 本次只改**主表这一列**；展开行逐笔的「晚到 未判定（晚到定义待裁定）」字样未动
 *     （**本轮五 改表格时已随逐笔卡片一并撤除** ⇒ 「晚到」现在整页都不出现）。
 *
 * 2026-12-01（本轮）：按 5号位 2026-12-01《复函4号位：P07 五项回执》改供给清单：
 *   - **P07-R13 服务端归组**：主表改走 `GET /api/pegging-trace/supplies`（一行＝一个来源，
 *     覆盖全部来源，不再是「前 200 笔窗口」在前端重算的子集）；
 *     「只看这个来源」改按**来源键**下钻（`supplySourceKey`）⇒ **对库存类也成立**。
 *   - **P07-R12 需求交期两列**：展开行给「客户交期 / 承诺交期」；
 *     ⚠️ 库里约 4.5% 是历史旧交期 ⇒ **只显示、不判晚到**（晚到定义待 0号位 裁）。
 *   - **P07-R9 仓库谓词**：筛选说明从「暂未生效」改成「谓词已上线、库里该列为空 ⇒ 明确零行」。
 *   - **§二 单 PI 位置总量**：展开行里 PI 类型的需求给「PI 位置总量」（位置快照口径，不是供给量）。
 *   - 展开行改**按来源键下钻取数**（这一来源的逐笔分配是全的）；
 *     需求级「已承接 / 缺口」按**订单口径**另取一次（跨来源才准），取不全就不落数字。
 *   - 展开行**两阶段出数**（口径不变，只改出数顺序）：逐笔链条先出来（源级下钻约 1.1s），
 *     「已承接 / 缺口」在后台按订单口径补齐（每个订单约 2.3s）⇒ 期间显「正在补齐订单口径」；
 *     ⚠️ 后端每个根订单一次取数、无索引 ⇒ 12 单约 27s，挡在前面会把展开拖成半分钟白屏。
 *     「需」改为**行内取真值**（组内 max）⇒ 订单口径没回来也不显示 0（0 是假数）。
 *   - **修一个真缺陷**：展开行的事件名写成了 `@row-expand`，而 Element Plus 2.9 的表
 *     **没有这个事件**（只有 `expand-change`）⇒ 点了展开箭头不取数，页面永远停在
 *     「展开后显示这一来源的逐笔分配。」⇒ 改 `@expand-change`（按本行是否在展开列表里判断）。
 *
 * 2026-12-01：**供给清单**按稿 v0.2 §4 P07 改成 8 列 ＋ 展开行四段追溯链（供给 → 承接 → 需求 → 顶层订单）；
 *   5 列真值缺口已去函 5号位（依据本方 2026-12-01 v1.4 函 P07-R21～R26）。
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
 *
 * ---- 2026-12-01（用户拍板版）：筛选区**只留 F1～F5 五项**，并撤掉「供给来源」卡片块 ----
 *
 * 依据：用户 2026-12-01 指示 ——「/aps/pegging-trace 筛选区只要这几项：物料-可输入下拉（编码/品名）；
 *   工厂-下拉；仓库-下拉；来源单据类型-下拉；来源单据号码输入与来源单据类型联动」；
 *   并去函 5号位（**以 2026-12-01 v1.3 件为准**）。
 *  - **撤除**：筛选条里的「订单号」输入框、「承诺状态」下拉、**第二个工厂下拉（供给工厂）**；
 *    以及页面上整块「供给来源」卡片区（库存/在制/在途/跨厂订单 四张卡 ＋ 承诺状态标签）。
 *    ⚠️ 代价（入口没了，能力仍在后端）：订单号筛选与「订单齐套」视图只能靠带 `?orderNo=` 的深链进入；
 *      承诺状态不再有筛选控件；供给工厂（`supplyFactoryCode`）不再有筛选控件。
 *  - **F1 物料**：改**可输入下拉**（`allow-create`）⇒ 候选端点没有（两处物料端点分别挂
 *    `aps.setup.view` / `aps.manual_eta.view`，本页账号读不到）⇒ 候选清单暂空，**手输编码即生效**
 *    （后端 `materialCode` LIKE 谓词已在）。候选开放后灌进 `materialOptions` 即可，控件不变。
 *  - **F2 工厂**：**一个**下拉（代码＋名称），绑定**需求工厂**（`demandFactoryCode`）⇒
 *    供给工厂口径的筛选入口随之撤除（已去函请 5号位 R19 确认口径，前端一处改动可切回）。
 *  - **F3 仓库**：下拉按「代码 名称」同时显示（候选源 `GET /api/governance-query/warehouses`，
 *    **类级**挂 `aps.plan.view`，dev 实测 258 条 ⇒ 本页账号读得到）。
 *    ⚠️ **后端谓词未上线**（`/api/pegging-trace` 参数表无 `supplyWarehouseCode`）⇒ **选了暂不生效**
 *    ⇒ 页面在选中时写明「暂未生效」，不假称筛过；已去函请 5号位加谓词（零 DDL）。
 *  - **F4 来源单据类型**：下拉沿用**冻结五值**（STOCK / SHIPPING_INSTRUCTION / PURCHASE_ORDER /
 *    PRODUCTION_INSTRUCTION / PIPELINE）——写侧未落值 ⇒ 选了仍空，页面写明；值域二选一待 0 号位裁（去函 R17）。
 *  - **F5 来源单据号**：输入框 + 与 F4 联动提示（选采购订单/在途 ⇒ 提示填 PO 号）。
 *
 * ---- 2026-12-01（上一轮）：按「筛选要求 F1～F5」补 **F2 工厂下拉** ＋ **F5 来源单据号联动提示** ----
 *
 * 依据：用户 2026-12-01 给的筛选要求表（F1 物料可输入下拉 / F2 工厂下拉 / F3 仓库下拉（代码＋名称）/
 *   F4 来源单据类型下拉 / F5 来源单据号码输入，与 F4 联动）。
 * 本轮**零后端依赖**能落的两条：
 *  - **F2 工厂下拉**：候选源 `GET /api/governance/factories`（挂 `aps.plan.view` ⇒ 本页账号读得到；
 *    dev 实测 49 条：BJ 北京工厂 / CN 中国工厂 / CN6课 / SH 中国特注品上海 / TJ 天津工厂 + 44 条 TF_* 测试厂），
 *    显示**代码＋名称**（`BJ（北京工厂）`）；码与 PSA 的 `DemandFactoryCode`/`SupplyFactoryCode` 同一空间。
 *    ⚠️ **仍是两个独立下拉**（需求工厂 / 供给工厂）：后端两参各自一个谓词、同时给取**交集**
 *      （5号位 11-23 复函 §一.9 明令不合成「任一命中」）⇒ 合并成一个下拉会让口径变味。
 *    ⚠️ 候选取不到（403 / 网络）⇒ **回落成手填框** + 页内说明 ⇒ 不摆空下拉（空下拉＝假筛选）。
 *  - **F5 联动提示**：选了采购类来源单据类型（采购订单 / 在途）⇒ 提示「来源单据号请填采购单号（PO 号）」。
 * 本轮**做不了**的三条（后端读面缺 ⇒ 不编假控件）：
 *  - **F1 物料下拉（编码/品名）**：候选端点现有两处都**不挂 `aps.plan.view`**
 *    （`/api/governance/lookups/materials`＝`aps.setup.view`；`/api/procurement-manual-eta/materials`＝`aps.manual_eta.view`）
 *    ⇒ 本页多数账号读不到 ⇒ 仍保留编码输入框；已去函请后端在 plan.view 下给物料下拉端点。
 *  - **F3 仓库下拉**：`GET /api/governance-query/warehouses`（plan.view，Code+Name）**数据已在**
 *    （dev 实测 `970108` → `SH_原材料库(课税)`），但 `/api/pegging-trace` **没有仓库谓词**
 *    ⇒ 摆下拉就是点了没反应的控件（PT27 锁住）⇒ 等谓词上线即接（前端零改动）。
 *  - **F4 值域**：设计稿列 8 值（库存/已到厂未入库/PO/VMI/在途/未结/PI/SH）＝「供应类型」那一套，
 *    与冻结 07 第 4221 行的 5 值**不是同一个域** ⇒ 已去函请后端裁定写侧落哪套（我方下拉按冻结五值）。
 *
 * ---- 2026-12-01（本轮）：**供给清单**改成稿 v0.2 §4 P07 的 8 列 ＋ 展开追溯链 ----
 *
 * 依据：用户 2026-12-01 给的设计稿截图 ＋ 稿 v0.2 §4 P07（第 228～239 行）。
 *   - **主表 8 列**：供给事实 / 物料 / 需求厂 → 供给厂 / 仓库 / 可承接量 / 真实供给时间 / 承诺性 /
 *     承接（分配带）。「可承接量」＝**本来源被分配出去的合计**，
 *     **不是**该来源的可用量（可用量后端未给 ⇒ 去函 R21-②）；页面说明行写明这个区别。
 *   - **承接列＝分配带**（mini-chart）：一段＝一笔分配，段宽按分配量比例；展开行是
 *     「供给 → 承接 → 需求 → 订单」四段链（`PeggingChainRow[]`）。
 *     ⚠️ **2026-12-01（用户拍板甲案）作废**：这一列已改成纯文字「承接去向」，分配带**已撤**。
 *   - **晚到**：晚到＝`Supply.AvailableTime > Demand.NeedBy`（稿 v0.2 第 222 行 / UI-13），
 *     但 **`PeggingSupplyAllocation` 无「需用日期」列**、`OrderTreeDemandDto` 注明「NeedBy 列当前不存在」
 *     ⇒ **后端给不出需求时点 ⇒ 晚到判不了** ⇒ 页面写「晚到未判定（后端未给需求时点）」，
 *     **不用 ETA 顶替**（去函 R21-①）。
 *   - **缺口**：按**需求节点聚合**（需求量 − 已承接合计），不是逐笔分配相减（稿 v0.2 §2.3.3 / UI-05）；
 *     口径不完整（子集/截断）⇒ 显「—（本次口径不完整，算不准）」，不落假数字。
 *   - **物料品名/单位**：**不在页面逐行查主数据**（dev 实测 `/api/governance/lookups/materials`
 *     单次 **5.35 秒**，24 个编码并发 ⇒ 后端连接被占满 ⇒ 页面其它请求超时 ⇒ 全局跳 /500）
 *     ⇒ 改为**后端在 PSA 投影里带出品名/单位**（去函 R21-④）；在此之前「物料」列只显示编码。
 *   - **仓库**：行内 `supplyWarehouseCode` 实测缺键 ⇒ 展开后按「代码/名称」两行显示；取不到写「未提供」。
 *
 * ---- 2026-12-01（本轮二）：**展开行**按用户示例改成「来源摘要 + 逐笔分配」----
 *
 * 依据：用户 2026-12-01 给的展开行示例（来源摘要行 + 分配#N / 需求A / NeedBy / 顶层订单 / 交期）
 *   ＋ 稿 v0.2 §4 P07（第 228～239 行）、§2.3.3（第 166 行）、UI-05（第 461 行）、UI-13（第 469 行）。
 *   - 展开行**不再是四列小表**，改为两块：**① 来源摘要**（类型徽标 + 单据号 + 可承接量 +
 *     供给时间 + 承诺性）／**② 逐笔分配**（分配#N ｜ 分配量 ｜ 晚到 ｜ 承接工序 ＋
 *     需求①（需 / 已承接 / 缺口）｜ NeedBy ｜ 顶层订单（类型 + 独立详情）｜ 交期）。
 *   - 编号：`分配#N`（本来源内第几笔）与 `需求①`（本来源内第几个需求）由 store 出
 *     （`chainRows[].seq` / `.demandSeq` / `.demandFirst`），页面不另算。
 *   - 顶层订单显示**真实单号**（根订单号 → MTS 指令号），**不落内部订单 ID**。
 *   - 后端给不出的位照旧写「未提供」并说明原因：晚到＝「未判定（后端未给需求时点）」、
 *     NeedBy＝「未提供（后端未给需求时点）」、交期＝「未提供（后端未给订单交期）」、
 *     「未承接的需求（分配量 0）」＝「未提供（后端未给需求级数据）」⇒ 已并入 v1.4 函 R21-③。
 *
 * 2026-12-01（本轮三）：两处收口——
 *   ① 「未承接的需求（分配量 0）」那条占位**摘掉 `.chain-alloc` 类名**（它不是一笔分配，
 *      挂着会让按 `.chain-alloc` 数笔数的读法把它算进去）；改成虚线框独立样式。
 *   ② 逐笔分配的表头**补「承诺性」**（取这一笔自己的 `commitmentStatus`）——来源摘要里的
 *      承诺性是**整组**的，同一来源内逐笔可能不同，用户要能一笔一笔看清。
 */

import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { storeToRefs } from 'pinia'
import { useRoute, useRouter } from 'vue-router'
import {
  usePeggingTraceStore,
  type PeggingDestRow,
  type PeggingGroupRow,
  type PeggingSupplyDetail,
  type PeggingSupplyGroupRow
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
import {
  domainApi,
  peggingTraceApi,
  piApi,
  warehouseDictionaryApi,
  type PeggingTraceDto,
  type PiPositionTotalDto,
  type UnresolvedSupplyResultDto
} from '@/api/aps-v1'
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
  ElPagination,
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
  commitmentOptions,
  groupRows,
  hasIncompleteGapScope,
  supplyGroups,
  supplyGroupTotal,
  supplyGroupPage,
  supplyGroupMaxPage,
  supplyGroupLoading,
  supplyGroupError,
  supplyDetails,
  supplyDetailStates,
  supplyDetailPages,
  supplyDetailPageSizes,
  supplyDetailTotals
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

/** 数量（可能带小数，去掉无意义的尾零） */
const qty = (v: number | null | undefined): string =>
  v == null ? '-' : Number(v).toLocaleString('zh-CN', { maximumFractionDigits: 6 })

/* ===== 物料主数据（品名 + 单位）=====
 * 稿 v0.2 §4.3 第 2 列「物料」＝编码（等宽）＋**品名小字**＋**单位**。
 *
 * ⚠️ **2026-12-01 撤回逐行查主数据的做法**（实测把后端打挂）：
 *   - 原做法：页面按每个物料编码调一次 `/api/governance/lookups/materials?search=…`。
 *   - 实测（dev 2026-12-01）：**单次请求 5.35 秒**（LIKE '%x%' 全表扫），
 *     24 个编码并发 ⇒ 2 分 08 秒 ⇒ 后端连接被占满 ⇒ 页面其它请求
 *     `ERR_CONNECTION_TIMED_OUT` ⇒ 全局兜底把页面跳到 /500。
 *   ⇒ 页面**不再逐行查主数据**（不是"取不到就静默"，是**根本不该这么查**）。
 *   ⇒ 品名/单位改为**后端在 PSA 投影里带出来**（已去函 5号位 ⇒ 回执 R21-④）。
 *   ⇒ 在后端补上之前，「物料」列**只显示编码**（真实数据），不猜品名、不写假单位。
 */

/* ===== 承接去向（第 ⑧ 列，2026-12-01 用户拍板甲案）=====
 * 工厂用户在这一列只问一件事：「**这批料被谁拿走了、抢了谁的交期**」⇒
 *   客户订单张数（客户的钱，工厂要盯交期）／ 生产指示张数（自己排产）／
 *   承接需求条数 ／ 涉及物料种数。
 * ⚠️ 四个数**全部取后端行内真值**（`/supplies` 归组 DTO 自带）
 *   ⇒ 不用展开下钻 ⇒ 也就不会把「下钻 500 行上限」当成需求条数显示。
 *
 * ⚠️ **可空**（R5=b；5号位 2026-12-03 回执 §八 方案 b）：列表端点去掉 4 个 COUNT DISTINCT
 *   ⇒ 这四个数**为 null**（键位保留、值不落）⇒ **不显 0**（那会把「没给」说成「是 0」），
 *   显「点开查看」；真值在**展开这一来源**时按来源取回（store 侧 `loadSupplySourceCounts`）。
 */
/**
 * 「承接去向」第一行：顶层订单张数（客户订单 / 生产指示）。
 *
 * ⚠️ 2026-12-04：列表端点给的张数是**「没算」的 0**（store 侧已归一成 null）⇒
 *   **补到真值前不写数字**（写「未关联顶层订单」＝把「没算」说成「没有」⇒ 已撤）；
 *   真值由 store 的 `enrichVisibleCounts()` 按单来源查补齐（展开该来源时也会补）。
 */
function destHeadText(row: PeggingSupplyGroupRow): string {
  if (row.allocationCount <= 0) return '未承接（这一来源没有分配记录）'
  const so = row.salesOrderCount
  const pi = row.piOrderCount
  if (so == null && pi == null) return '顶层订单张数点开查看'
  if (so == null) return `客户订单 点开查看 · 生产指示 ${num(pi)} 张`
  if (pi == null) return `客户订单 ${num(so)} 张 · 生产指示 点开查看`
  return `客户订单 ${num(so)} 张 · 生产指示 ${num(pi)} 张`
}

/**
 * 「承接去向」第二行：承接了多少 ＋ 涉及几种物料。
 *
 * ⚠️ 2026-12-04：这一行改用**列表级真值**（列表端点的 `materialCount` 是「没算」的 0 ⇒ 不用）：
 *   · 承接笔数 ＝ `allocationCount`（列表端点给的是真值）；
 *   · 物料种数 ＝ `materialCodes.length`。
 *   ⇒ 补到需求条数后，第一段换成「承接需求 N 条」。
 */
function destSubText(row: PeggingSupplyGroupRow): string {
  const kinds = materialKindsOf(row)
  const d = row.demandCount
  const head = d != null ? `承接需求 ${num(d)} 条` : `已承接 ${num(row.allocationCount)} 笔`
  return `${head} · 涉及物料 ${num(kinds)} 种`
}

/** 这一来源覆盖的物料种数（列表级真值：取 `materialCodes` 的长度） */
function materialKindsOf(row: PeggingSupplyGroupRow): number {
  const codes = row.materialCodes?.length ?? 0
  if (codes > 0) return codes
  return row.materialCount ?? 0
}

/**
 * 这一来源的下钻明细（展开后才有）。
 *
 * ⚠️ 从 `supplyDetails` 按来源键取（不直接读行上的 `detail`）⇒
 *   展开过程中主表行被替换也不影响明细显示。
 */
function detailOf(row: PeggingSupplyGroupRow): PeggingSupplyDetail | null {
  return supplyDetails.value[row.key] ?? row.detail ?? null
}

/** 这一来源的下钻取数状态 */
function detailStateOf(row: PeggingSupplyGroupRow): 'idle' | 'loading' | 'ready' | 'failed' {
  return supplyDetailStates.value[row.key] ?? row.detailState ?? 'idle'
}

/**
 * 「供给厂」这一格为什么是这么个说法（悬停说明）。
 *
 * ⚠️ 口径：`supplyFactoryCode` ＝ **供给方（发货厂）**（3号位 2026-11-16 R1.1 裁定）。
 *   · 库存／在制 ＝ 本厂自己的货（供给厂＝需求厂，同厂）；
 *   · 跨厂 ＝ 对方厂（另打「跨厂」标签；**收货厂**后端还没投影 ⇒ 这里只说供给方）；
 *   · 采购在途 ＝ 库里没落厂 ⇒ 「未提供」（不是没有厂，是这一来源没给）。
 */
function supplyFactoryHint(row: PeggingSupplyGroupRow): string {
  if (row.supplyFactoryCode === '未提供') {
    return '这个来源后端没给供给厂（采购在途来源库里没落厂码）⇒ 显「未提供」，不拿别的厂顶替。'
  }
  if (row.crossFactory) {
    return '这一来源涉及跨厂：这里显示的是**供给方（发货厂）**；收货厂后端还没投影到归组行。'
  }
  return '这一来源挂在该厂名下（库存／在制都是本厂自己的货）。'
}

/**
 * 需求厂格的悬停说明（2026-12-04 R1：主表新带 `demandFactoryCodes` 数组）。
 *
 * ⚠️ 空数组＝**该组没有需求厂** ⇒ 显「未提供」，**不拿供给厂顶替**。
 */
function demandFactoryHint(row: PeggingSupplyGroupRow): string {
  if (!row.demandFactoryCodes.length) {
    return '这个来源没有需求厂（后端给的「需求厂数组」是空的）⇒ 显「未提供」，不拿供给厂顶替。'
  }
  if (row.demandFactoryCodes.length > 1) {
    return '这一来源承接了多个需求厂的需求：这里列出全部需求厂（后端给的数组，已去重并升序）。'
  }
  return '这一来源承接的需求厂（后端在归组行里给的「需求厂数组」）。'
}

/* ===== 展开行「承接明细表」（2026-12-01 用户拍板：10 列 + 分页）=====
 *
 * ⚠️ 一行 = 一个**需求**（不是一笔分配）：「需要 / 已承接 / 缺口」本来就是需求级的量，
 *   同一需求的第二笔起不重复成行。
 * ⚠️ 表格**服务端分页**（下钻 `skip`/`take` + `count` 真值）⇒ 能真的翻到最后一页。
 */

/** 这一来源的表格行（需求级；展开后才有） */
function destRowsOf(row: PeggingSupplyGroupRow): PeggingDestRow[] {
  return detailOf(row)?.destRows ?? []
}

/** 这一来源的分配总条数（后端 count 真值；null = 没取到，不是 0） */
function destTotalOf(row: PeggingSupplyGroupRow): number | null {
  return detailOf(row)?.total ?? supplyDetailTotals.value[row.key] ?? null
}

/** 这一来源当前是第几页（1 起） */
function destPageOf(row: PeggingSupplyGroupRow): number {
  return detailOf(row)?.page ?? supplyDetailPages.value[row.key] ?? 1
}

/** 这一来源每页条数 */
function destPageSizeOf(row: PeggingSupplyGroupRow): number {
  return detailOf(row)?.pageSize ?? supplyDetailPageSizes.value[row.key] ?? 10
}

/** 「已承接 / 缺口」取不到数时的说法（还在补齐 vs 口径取不全，不混为一谈） */
function scopeMissText(d: PeggingDestRow): string {
  return d.scopePending ? '—（正在补齐订单口径）' : '—（本次口径不完整，算不准）'
}

/** 展开行表格翻页（服务端分页） */
async function onDestPageChange(row: PeggingSupplyGroupRow, page: number): Promise<void> {
  await store.setSupplyDetailPage(row.key, page)
  loadPiTotalsOf(detailOf(row))
}

/** 展开行表格换每页条数（回第 1 页重取） */
async function onDestPageSizeChange(row: PeggingSupplyGroupRow, size: number): Promise<void> {
  await store.setSupplyDetailPageSize(row.key, size)
  loadPiTotalsOf(detailOf(row))
}

/**
 * **需求侧交期**（客户交期 / 承诺交期；5号位 2026-12-01 复函 P07-R12 落码）。
 *
 * ⚠️ 后端给的是**日期**（`[Order].CustomerDueDate` / `[Order].PromisedDate`）
 *   ⇒ 原样取日期部分显示，**不做时区位移**（位移会把日期挪走）。
 * ⚠️ 库里约 **4.5% 是 2016～2019 的历史旧交期** ⇒ 页面**只显示、不判晚到**
 *   （晚到定义待 0号位 裁）。
 */
function dueDateText(v: string | null | undefined): string {
  return v ? String(v).slice(0, 10) : '未提供'
}

/** 展开行来源摘要里的承诺性（一组内可能多个取值 ⇒ 全部列出） */
function groupCommitmentText(row: PeggingSupplyGroupRow): string {
  if (!row.commitmentStatuses.length) return '未提供'
  return row.commitmentStatuses.map((c: string) => commitmentLabel(c)).join('、')
}

/** 供给事实列：没有来源单据号时怎么说（库存行＝自有库存，没有外部单据） */
function supplyIdentityText(row: PeggingSupplyGroupRow): string {
  return row.supplyType === 'INVENTORY' ? '无（自有库存）' : '无来源单据号'
}

/**
 * 供给事实格的悬停说明（5号位 2026-12-02 **R30**）。
 *
 * ⚠️ `INVENTORY` 来源**天然没有来源单据号**（库存不是凭单据来的）
 *   ⇒ 这一格只显示「类型[工厂]」，**「未提供」是事实、不是缺数据**；
 *   `PIPELINE` 等来源两者都有值。
 */
function supplyFactHint(row: PeggingSupplyGroupRow): string {
  if (row.supplyDocumentNo) return `来源单据号：${row.supplyDocumentNo}`
  return row.supplyType === 'INVENTORY'
    ? '库存来源没有来源单据号（自有库存），所以这里只显示来源类型与工厂——事实如此'
    : '这一来源没有来源单据号'
}

/**
 * **真实供给时间**（按**来源类型**分词）
 *
 * ⚠️ 2026-12-08（用户圈图，与 P03 同口径）：库存来源**没有可用时间这个概念**（在库即用）
 *   ⇒ 不写「未提供」（那会让人以为「应该有、只是没给」）；
 *   非库存来源无值 ⇒ 仍「未提供」（那才是真缺值）。
 * ⚠️ 有值一律显真值（走 `formatUtcDateTime` 正式格式）。
 */
function supplyAvailableTimeText(row: PeggingSupplyGroupRow): string {
  if (row.earliestAvailableTime) return formatUtcDateTime(row.earliestAvailableTime)
  return row.supplyType === 'INVENTORY' ? '在库即用' : '未提供'
}

/** 真实供给时间格的悬停说明（**R30**：库存来源天然没有可用时间） */
function supplyTimeHint(row: PeggingSupplyGroupRow): string {
  if (row.earliestAvailableTime) return '这一来源的真实可用时间'
  return row.supplyType === 'INVENTORY'
    ? '库存来源没有可用时间（自有库存随时可用），所以这一格显示「在库即用」——事实如此'
    : '后端没有给这一来源的可用时间'
}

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

/* ===== F5：来源单据号 与 来源单据类型 联动（设计稿 F4/F5 行）=====
 *
 * 「选 PO 时提示填 PO 号」：选了**采购类**单据类型 ⇒ 提示来源单据号该填采购单号。
 * ⚠️ 采购类＝**采购订单 / 在途**（在途单据号在 dev 实测就是 `POT-…` 采购在途单号）。
 * ⚠️ 值域若按贵方回执换成另一套码，**这里按码判断**（PURCHASE_ORDER / PIPELINE）⇒ 换码时同步改这一处。
 */
const PO_LIKE_DOCUMENT_TYPES = ['PURCHASE_ORDER', 'PIPELINE']
const supplyDocumentNoHint = computed(() => {
  const picked = supplyDocumentTypes.value.filter((v) => PO_LIKE_DOCUMENT_TYPES.includes(v))
  if (!picked.length) return ''
  const labels = picked.map((v) => SUPPLY_DOCUMENT_TYPE_LABELS[v] ?? v).join(' / ')
  return `已选「${labels}」：来源单据号请填采购单号（PO 号）`
})

/* ===== F2：工厂下拉（代码＋名称）=====
 *
 * 候选源：`GET /api/governance/factories`（`GovernanceController.cs:1540`，挂 `aps.plan.view` ⇒ 本页账号读得到；
 *   dev 实测 49 条：BJ 北京工厂 / CN 中国工厂 / CN6课 中国特注品6课 / SH 中国特注品上海 / TJ 天津工厂 + 44 条 TF_* 测试厂）。
 *   码与 PSA 的 `DemandFactoryCode` / `SupplyFactoryCode` **同一空间**（dev 实测需求厂 BJ、供给厂 CN）。
 * ⚠️ **一页一个下拉**（用户 2026-12-01 拍板：筛选区只要 F1～F5 五项）⇒ 绑定**需求工厂**
 *   （`demandFactoryCode`）。后端另有 `supplyFactoryCode` 谓词（供给工厂）⇒ 该口径的筛选入口
 *   随之撤除；已去函 5号位（R19）请确认口径，若要供给厂口径，前端一处改动即可接回。
 * ⚠️ 候选拉不到（403 / 网络）⇒ **回落成手填框**（谓词只认码，手填照样生效），
 *   并在筛选条说明里写明「候选取不到，可直接手填工厂码」—— 不摆一个空下拉（空下拉＝假筛选）。
 */
const factoryOptions = ref<{ code: string; name: string }[]>([])
const factoryOptionsFailed = ref(false)
async function loadFactoryOptions(): Promise<void> {
  try {
    const rows = await domainApi.listFactories()
    factoryOptions.value = rows.map((f) => ({ code: f.code, name: f.name }))
    factoryOptionsFailed.value = false
  } catch (err) {
    factoryOptions.value = []
    factoryOptionsFailed.value = true
    console.warn('[PeggingTrace] 工厂候选取不到，回落手填', err)
  }
}

/* ===== F1：物料下拉（编码/品名）=====
 *
 * ✅ **候选端点已开放**（5号位 2026-12-01 复函 **R18** 落码）：
 *   `GET /api/pegging-trace/materials?search=&limit=` → `code` / `name` / `uom`，
 *   模糊匹配、`limit≤200`、**类级 `aps.plan.view`** ⇒ 本页账号读得到
 *   （此前两处物料端点挂的是 `aps.setup.view` / `aps.manual_eta.view` ⇒ 候选一直是空的）。
 *
 * ⚠️ **回执明令：加防抖 + 最短 2 字符**（`Material` LIKE 全扫约 **1.0s/次**，
 *   逐字打就逐字打 ⇒ 打满后端）。⇒ 只在**停手 300ms** 后、且**输入 ≥2 个字符**时才发请求。
 * ⚠️ **不许逐行查主数据**（R21-④）：治理端点 5.35s/次、24 并发打满后端 ⇒ 品名/单位由后端投影带出。
 * ⇒ 下拉仍允许**手输编码**（`allow-create`），后端 `materialCode` LIKE 谓词已在 ⇒ 手输即生效。
 */
const materialOptions = ref<{ code: string; name: string; uom: string }[]>([])
const materialSearchLoading = ref(false)
const materialSearchFailed = ref(false)
/** 最短检索字符数（回执 R18 明令） */
const MATERIAL_SEARCH_MIN = 2
/** 防抖间隔（ms；回执 R18 明令「加防抖」） */
const MATERIAL_SEARCH_DEBOUNCE = 300
/** 候选条数上限（后端上限 200） */
const MATERIAL_SEARCH_LIMIT = 200
let materialSearchTimer: ReturnType<typeof setTimeout> | null = null

/** 按检索词取物料候选（R18 端点；约 1.0s/次 ⇒ 必须防抖 + 最短 2 字符） */
async function searchMaterialCandidates(query: string): Promise<void> {
  const q = query.trim()
  if (q.length < MATERIAL_SEARCH_MIN) {
    materialOptions.value = []
    return
  }
  materialSearchLoading.value = true
  try {
    const rows = await peggingTraceApi.materials({ search: q, limit: MATERIAL_SEARCH_LIMIT })
    materialOptions.value = rows.map((r) => ({
      code: r.code,
      name: r.name ?? '',
      uom: r.uom ?? ''
    }))
    materialSearchFailed.value = false
  } catch (err) {
    // 取不到 ⇒ 候选清空（不摆假候选）；手输编码仍可用
    materialOptions.value = []
    materialSearchFailed.value = true
    console.warn('[PeggingTrace] 物料候选取不到', err)
  } finally {
    materialSearchLoading.value = false
  }
}

/** 下拉输入 ⇒ 停手后再检索（防抖；回执 R18） */
function onMaterialSearch(query: string): void {
  if (materialSearchTimer) clearTimeout(materialSearchTimer)
  materialSearchTimer = setTimeout(() => {
    void searchMaterialCandidates(query)
  }, MATERIAL_SEARCH_DEBOUNCE)
}

/* ===== F3：仓库下拉（代码＋名称）=====
 *
 * 候选源：`GET /api/governance-query/warehouses`（`GovernanceQueryController.cs:59`，**类级**挂
 *   `aps.plan.view` ⇒ 本页账号读得到；dev 实测 258 条，样例 `970108` → `SH_原材料库(课税)`）。
 *   ⇒ 下拉按「代码 名称」同时显示（用户要求：不只是代码）。
 * ⚠️ **后端谓词未上线**：`/api/pegging-trace` 参数表里**没有** `supplyWarehouseCode`
 *   （`PeggingTraceController.cs:54-66`）⇒ 选了**暂不生效** ⇒ 页面在选中时写明这一点，
 *   不假称「已筛过」。已去函 5号位（R16）请加谓词（零 DDL，列表与 count 同一 WHERE）。
 */
const warehouseOptions = ref<{ code: string; name: string }[]>([])
const warehouseOptionsFailed = ref(false)
async function loadWarehouseOptions(): Promise<void> {
  try {
    const rows = await warehouseDictionaryApi.listWarehouses()
    warehouseOptions.value = rows.map((w) => ({ code: w.code, name: w.name ?? '' }))
    warehouseOptionsFailed.value = false
    // 仓码 → 仓名的字典顺手灌给仓库解析器（省一次字典请求）
    setWarehouseNames(warehouseOptions.value)
  } catch (err) {
    warehouseOptions.value = []
    warehouseOptionsFailed.value = true
    console.warn('[PeggingTrace] 仓库候选取不到', err)
  }
}

/* ===== 详情 Drawer ===== */
const selected = ref<PeggingTraceDto | null>(null)
const drawerOpen = ref(false)
/**
 * 供给侧仓库解析（2026-11-20；D1；2026-12-04 加组级解析并换权威端点）。
 *
 * ⚠️ **PSA 的 `supplyWarehouseCode` 全 0 填充**（5号位 11-20 复函 D1）⇒ 不再拿它当仓库显示；
 *   仓库改由**供给事实行**（采购在途档案的存储地点）解析 ⇒ 查不到显「未提供」。
 * ⚠️ **2026-12-04**：权威端点从 `supply-combos`（挂 `aps.manual_eta.view`）换成
 *   `supply-fact-trace`（挂 `aps.plan.view`＝**本页自己的权限**）⇒ 进得了本页就一定读得到仓库。
 */
const {
  resolve: resolveWarehouses,
  resolveGroups: resolveGroupWarehouses,
  groupWarehouseOf,
  setWarehouseNames,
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

/* ===== 页签（2026-12-01 Supply-first 改版）=====
 *
 * ①「供给清单」：Supply-first 主表（默认），展开行看承接明细表；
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
 * 用户打开这一页先要回答两件事：**这是哪个域的哪一版、数据截止到什么时候**。
 * 后端给了就显示（版本 DTO：`domainKey` / `versionCode` / `dataCutoffTime`），
 * 没给就写「未提供」，不猜。
 *
 * ⚠️ 2026-12-02（用户圈掉版本条右侧四段）：「状态 / 供给批次 / 共 N 笔分配 /
 *   分配记录写入于」＋「当前计划版本、当前账号可见的笔数…」一行说明**整块撤除**
 *   ⇒ 版本条现在只剩「产品域 / 版本 / 数据截至」三段。
 *   （版本状态仍有其它去处：版本下拉的文案 ＋ 空页面时的版本提示条。）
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

/* ===== 供给清单：展开状态 =====
 *
 * ⚠️ 仓库的权威在**供给事实行**（采购在途档案的存储地点），PSA 的 `supplyWarehouseCode` 全 0 填充
 *   ⇒ 不拿它当仓库显示（5号位 2026-11-20 复函 D1）。
 * ✅ **2026-12-04**：主表的仓库列改成**列表级**解析（采购在途来源按 PO × 物料），
 *   ⇒ 不再「展开哪一行才查哪一行」；这里的展开只管**逐笔明细**与抽屉。
 */
const expandedGroupKeys = ref<string[]>([])

/**
 * 展开一个来源 ⇒ 按来源键下钻取逐笔分配（服务端），再按需要查仓库 / PI 位置总量。
 *
 * ⚠️ **Element Plus 2.9 的表没有 `row-expand` 事件**，展开只有 `expand-change`
 *   （参数＝行 ＋ 当前展开行数组；**不带**「这次是展开还是收起」）
 *   ⇒ 以前写 `@row-expand` 是**死绑定**：点了展开箭头，明细永远不去取（页面永远停在
 *   「展开后显示这一来源被谁承接。」）。
 *   ⇒ 这里按「这一行现在在展开列表里」判断，**只在展开时**取数（收起不取）。
 *
 * ⚠️ 仓库解析要等明细到手才做（明细是下钻取的，不是主表给的）。
 */
async function onGroupExpand(row: PeggingSupplyGroupRow, expanded: unknown): Promise<void> {
  const isOpen = Array.isArray(expanded)
    ? expanded.some((r) => (r as PeggingSupplyGroupRow)?.key === row.key)
    : expanded === true
  if (!isOpen) return
  if (expandedGroupKeys.value.includes(row.key)) return
  expandedGroupKeys.value = [...expandedGroupKeys.value, row.key]
  await store.loadSupplySourceDetail(row.key)
  const detail = detailOf(row)
  if (!detail) return
  void resolveWarehouses(
    detail.rows.map((r) => ({
      poNo: r.supplyDocumentNo,
      materialCode: r.materialCode,
      materialId: r.materialId
    }))
  )
  loadPiTotalsOf(detail)
}

/**
 * PI 类型的需求 ⇒ 顺带取该 PI 的「位置总量」（5号位 2026-12-01 复函 §二 新端点）。
 *
 * ⚠️ 2026-12-01：展开行改表格 + **服务端分页** ⇒ 每一页的需求不同 ⇒ 翻页后要再取一次。
 */
function loadPiTotalsOf(detail: PeggingSupplyDetail | null): void {
  if (!detail) return
  // 需求级读面（R26）随行给根订单 MTS 指令号 ⇒ 先按需求行取，再补 trace 行（loadPiTotal 内部去重）
  for (const r of detail.destRows ?? []) {
    if (r.orderType === 'PRODUCTION_INSTRUCTION' && r.rootInstructionNo) {
      void loadPiTotal(r.rootInstructionNo)
    }
  }
  for (const r of detail.rows) {
    if (r.orderType === 'PRODUCTION_INSTRUCTION' && r.rootInstructionNo) {
      void loadPiTotal(r.rootInstructionNo)
    }
  }
}

/* ===== 供给清单：仓库（2026-12-04 改成**列表级**解析）=====
 *
 * ⚠️ **列表端点拿不到仓库**（dev 实测 2026-12-04，PV 999692）：
 *   `/api/pegging-trace/supplies` 的归组行**四类来源全都没有仓码/仓名**
 *   （R22 的 `supplyWarehouseCode` 现值全空 ⇒ 序列化时键被省掉）。
 * ⚠️ **库存 / 在制 / 跨厂三类来源后端根本不记库位**（自有库存的存放位置没有端点）
 *   ⇒ 这一列对这三类来源**没有可显示的值**（不是「展开就能拿到」）。
 * ✅ **采购在途来源有**：按「PO × 物料」到供给事实行（采购在途档案）查存储地点
 *   （dev 实测 50/50 个在途组都命中**唯一**仓库：BE12453 → 990102 BJ_5课_保税材料库；
 *    POC-26092356 → 980105 CN_3课_原材料库(课税)）。
 * ⇒ 主表**不再等展开**：在途行在**列表级**解析；其余类型如实显「—」＋原因说明。
 *
 * ⚠️ **2026-12-04 第三轮（R1/R2-①）**：后端在归组行里补了**仓码数组 / 仓名数组**
 *   （`supplyWarehouseCodes` / `supplyWarehouseNames`）⇒ **数组是权威源**
 *   （单值键只在**唯一仓**时给值，多仓 ⇒ null）。
 *   ⚠️ 现库内两数组**恒 `[]`**（PSA 仓码列全空，12-01 之后没有新批跑出）
 *   ⇒ 上面的「在途反查」旁路**暂时保留**（回执 §二.4：新批落值当天可撤，撤不撤我方定）。
 */

/** 只有**采购在途**来源有可查的存储地点（供给事实行＝采购在途档案） */
const WAREHOUSE_RESOLVABLE_TYPE = 'PIPELINE'

/** 仓库格的状态（决定显示什么 + 悬停说什么） */
type GroupWarehouseState =
  | 'row' // 后端在归组行里给了（R22）
  | 'resolved' // 按 PO × 物料解析到唯一仓库
  | 'ambiguous' // 命中多个不同仓库
  | 'unresolved' // 查过、查不到
  | 'pending' // 正在查
  | 'not-applicable' // 这类来源后端没有库位

interface GroupWarehouseView {
  code: string
  name: string
  state: GroupWarehouseState
}

/** 可见行的仓库解析（一个 PO 一次请求；并发限 3 在封装里） */
function resolveVisibleWarehouses(): void {
  const rows = supplyGroups.value.filter(
    (r) =>
      r.supplyType === WAREHOUSE_RESOLVABLE_TYPE &&
      !!r.supplyDocumentNo &&
      // ⚠️ 后端已给仓码（单值或**数组**）⇒ 不用再反查
      !r.supplyWarehouseCode &&
      !r.supplyWarehouseCodes.length &&
      !groupWarehouseOf(r.key)?.resolved
  )
  if (rows.length === 0) return
  void resolveGroupWarehouses(
    rows.map((r) => ({ key: r.key, poNo: r.supplyDocumentNo, materialCodes: r.materialCodes }))
  )
}

watch(supplyGroups, () => resolveVisibleWarehouses(), { immediate: true })

/**
 * 这一组（一个来源）的仓库：**代码 ＋ 名称**（两行显示；稿 v0.2 §4.3 第 4 列）。
 *
 * ✅ **2026-12-01（R22）**：归组行自带 `supplyWarehouseCode` / `supplyWarehouseName`（现值全空）。
 * ✅ **2026-12-04 第三轮（R1/R2-①）**：归组行新带**仓码数组 / 仓名数组**，
 *   且单值键**只在唯一仓时给值**（多仓 ⇒ null）⇒ **数组是权威源**，多仓全量列出。
 * ✅ **2026-12-04 第二轮**：行内没有时，**采购在途来源**按「PO × 物料」在**列表级**解析；
 *   库存／在制／跨厂三类来源**后端没有库位** ⇒ 显「—」（**不再写「展开后显示」**：
 *   那是个空头承诺 —— 展开库存行拿到的仍是「未提供」）。
 */
function groupWarehouseView(row: PeggingSupplyGroupRow): GroupWarehouseView {
  // ① 行内**仓码数组**（2026-12-04 R1/R2-①，**权威源**：多仓时单值键为 null）
  if (row.supplyWarehouseCodes.length) {
    return {
      code: row.supplyWarehouseCodes.join('、'),
      // ⚠️ 仓名数组与仓码数组**不按位对齐**（字典未命中的仓码不入列）⇒ 各自成列，不配对
      name: row.supplyWarehouseNames.filter(Boolean).join('、'),
      state: 'row'
    }
  }
  // ② 行内单值仓码/仓名（R22；旧构建只有这两个键）⇒ 直接用
  if (row.supplyWarehouseCode) {
    return { code: row.supplyWarehouseCode, name: row.supplyWarehouseName ?? '', state: 'row' }
  }
  // ③ 组级解析结果（采购在途档案）
  const g = groupWarehouseOf(row.key)
  if (g?.resolved) {
    if (g.warehouses.length === 1) {
      const w = g.warehouses[0]
      return { code: w.storageCode, name: w.storageName ?? '', state: 'resolved' }
    }
    if (g.warehouses.length > 1) {
      return { code: '多个仓库', name: '这一来源跨了多个仓库', state: 'ambiguous' }
    }
    return { code: '未提供', name: '', state: 'unresolved' }
  }
  // ④ 不是采购在途来源 ⇒ 后端没有库位 ⇒ 这一列对它没有意义
  if (row.supplyType !== WAREHOUSE_RESOLVABLE_TYPE) {
    return { code: '—', name: '', state: 'not-applicable' }
  }
  return { code: '—', name: '', state: 'pending' }
}

/** 这一组仓库为什么是这么个说法（悬停说明） */
function groupWarehouseHint(row: PeggingSupplyGroupRow): string {
  const v = groupWarehouseView(row)
  switch (v.state) {
    case 'row':
      return row.supplyWarehouseCodes.length > 1
        ? '这一来源跨了多个仓库：后端在归组行里给了**仓码数组**（全量列出，不是挑一个）；仓名只给仓字典里有的码。'
        : '仓码与仓名由后端在归组行里给出。'
    case 'resolved':
      return '来源：采购在途档案（供给事实行）的存储地点，按「PO × 物料」匹配。'
    case 'ambiguous':
      return '这一来源下这个物料对应多个仓库，无法确定是哪一个；请到来源事实行核对。'
    case 'unresolved':
      return '采购在途档案（供给事实行）里查不到这个来源的存储地点（该 PO+物料没有事实行）⇒ 显「未提供」。'
    case 'pending':
      return '正在按采购在途档案（PO × 物料）查这个来源的存储地点。'
    default:
      return '自有库存／在制／跨厂来源，后端没有记录库位（货已在本厂，不区分库位）⇒ 这一列对这类来源没有可显示的值。'
  }
}

/* ===== PI 位置总量（5号位 2026-12-01 复函 §二 新端点）=====
 *
 * `GET /api/pi-position/{piNo}/total?planVersionId=` ⇒ 该 PI 全部 Position 行的 `Quantity` 之和。
 * ⚠️ **不是 PSA 供给量**（PSA 没有 PI 类供给行）⇒ 页面按「PI 位置总量」语义展示，
 *   绝不与供给清单的「可承接量」混为一谈。
 */
const piTotals = ref<Record<string, PiPositionTotalDto | null>>({})
const piTotalLoading = ref<Record<string, boolean>>({})

async function loadPiTotal(piNo: string): Promise<void> {
  const pv = planVersionId.value
  if (pv == null || piNo in piTotals.value) return
  piTotalLoading.value = { ...piTotalLoading.value, [piNo]: true }
  try {
    const t = await piApi.total(piNo, pv)
    piTotals.value = { ...piTotals.value, [piNo]: t }
  } catch {
    piTotals.value = { ...piTotals.value, [piNo]: null }
  } finally {
    const next = { ...piTotalLoading.value }
    delete next[piNo]
    piTotalLoading.value = next
  }
}

/**
 * PI 位置总量怎么显示（没取到就如实写「取不到」，不编数）。
 *
 * ⚠️ 2026-12-01：改按**需求行**取（展开行改成表格后，逐笔链路的 `PeggingChainRow`
 *   不再上屏 ⇒ 位置总量改挂在表格的「PI 位置总量」列上）。
 */
function piTotalOf(d: PeggingDestRow): string {
  // 需求级读面（R26）随行下发根订单 MTS 指令号 ⇒ 以它为准，trace 行回落
  const piNo = d.rootInstructionNo ?? d.firstAllocation?.rootInstructionNo
  if (!piNo) return '未提供（这一版没有回填 PI 号）'
  if (piTotalLoading.value[piNo]) return '取数中…'
  const t = piTotals.value[piNo]
  if (!t) return '取不到（端点不可用或该 PI 不在数据范围内）'
  return `${qty(t.totalQuantity)}（${num(t.positionCount)} 个位置）`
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
      materialCode: String(filter.value.materialCode ?? '').trim() || undefined,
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
  // F2 工厂候选（代码＋名称）；取不到 ⇒ 回落手填框（不摆空下拉）
  void loadFactoryOptions()
  // F3 仓库候选（代码＋名称；后端谓词未上线 ⇒ 选中后页面写明「暂不生效」）
  void loadWarehouseOptions()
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
onBeforeUnmount(() => {
  if (materialSearchTimer) clearTimeout(materialSearchTimer)
  store.reset()
})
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
        </div>
      </div>
    </ElCard>

    <!-- ===== 搜索条 =====
         2026-12-01 用户拍板：**筛选区只要这五项**（物料 / 工厂 / 仓库 / 来源单据类型 /
         来源单据号）⇒ 订单号、承诺状态下拉、第二个工厂下拉（供给工厂）**整块撤除**。
         ⚠️ 撤除的代价（页面里仍可用、只是入口没了）：
           · 订单号筛选与「订单齐套」视图 ⇒ 只能靠带 `?orderNo=` 的深链进入；
           · 承诺状态筛选 ⇒ 前端不再按承诺状态筛（后端谓词仍在，`commitmentStatus` 传参保留）；
           · 供给工厂筛选 ⇒ 前端只按**需求工厂**筛（用户拍板：一页一个工厂下拉）。
         ⚠️ F1 物料下拉（2026-12-01 本轮七，R18 落码后）：**候选端点已开放**
           `GET /api/pegging-trace/materials`（类级 `aps.plan.view`）⇒ 输入 ≥2 字符按编码/品名检索；
           ⚠️ `Material` LIKE 全扫约 1.0s/次 ⇒ **必须防抖 + 最短 2 字符**，不许逐行调用；
           仍保留**手输编码**即生效（后端 `materialCode` LIKE 谓词已在）。 -->
    <ElCard class="panel" shadow="never">
      <div class="filter-row">
        <!-- F1 物料：可输入下拉（编码/品名）；候选来自 /api/pegging-trace/materials（R18）
             ⚠️ 远程检索：**防抖 300ms + 最短 2 个字符**（回执 R18 明令，1.0s/次）；
                仍允许**手输编码**（allow-create）⇒ 手输即生效。
             ⚠️ 2026-12-02：`value-on-clear=""` 必带 —— Element Plus 单选下拉点「×」
                发出的清空值默认是 **undefined**（不是 ''）⇒ 下游 `.trim()` 会抛
                「Cannot read properties of undefined」⇒ 整张供给清单取不到。 -->
        <div class="filter-item">
          <ElSelect
            v-model="filter.materialCode"
            filterable
            remote
            allow-create
            default-first-option
            clearable
            :value-on-clear="''"
            :remote-method="onMaterialSearch"
            :loading="materialSearchLoading"
            placeholder="物料编码或品名"
            style="width: 220px"
            @change="applyNow"
          >
            <ElOption
              v-for="m in materialOptions"
              :key="m.code"
              :label="`${m.code}（${m.name}）`"
              :value="m.code"
            />
          </ElSelect>
        </div>
        <!-- F2 工厂：一个下拉（代码＋名称）；绑定**需求工厂**（用户 12-01 拍板） -->
        <div class="filter-item">
          <ElSelect
            v-if="factoryOptions.length"
            v-model="filter.demandFactoryCode"
            filterable
            allow-create
            default-first-option
            clearable
            :value-on-clear="''"
            placeholder="工厂"
            style="width: 200px"
            @change="applyNow"
          >
            <ElOption
              v-for="f in factoryOptions"
              :key="f.code"
              :label="`${f.code}（${f.name}）`"
              :value="f.code"
            />
          </ElSelect>
          <ElInput
            v-else
            v-model="filter.demandFactoryCode"
            placeholder="工厂码，如 BJ"
            clearable
            style="width: 160px"
          />
        </div>
        <!-- F3 仓库：字典来自 `GET /api/governance-query/warehouses`（挂 `aps.plan.view`）
             ⚠️ 后端谓词未上线 ⇒ 选了暂不生效（页面在下方写明） -->
        <div class="filter-item">
          <ElSelect
            v-model="filter.warehouseCode"
            filterable
            clearable
            :value-on-clear="''"
            placeholder="仓库"
            style="width: 260px"
            @change="applyNow"
          >
            <ElOption
              v-for="w in warehouseOptions"
              :key="w.code"
              :label="`${w.code} ${w.name ?? ''}`"
              :value="w.code"
            />
          </ElSelect>
        </div>
        <div class="filter-item">
          <ElSelect
            v-model="supplyDocumentTypes"
            multiple
            collapse-tags
            collapse-tags-tooltip
            placeholder="全部来源单据类型"
            style="width: 220px"
            @change="applyNow"
          >
            <ElOption
              v-for="o in supplyDocumentTypeOptions"
              :key="o.value"
              :label="o.label"
              :value="o.value"
            />
          </ElSelect>
        </div>
        <!-- F5 来源单据号：与 F4 联动（选了采购类 ⇒ 提示填 PO 号） -->
        <div class="filter-item">
          <ElInput
            v-model="filter.supplyDocumentNo"
            placeholder="来源单据号"
            clearable
            style="width: 200px"
          />
        </div>
        <div class="filter-actions">
          <ElButton @click="store.resetFilter()">重置</ElButton>
        </div>
      </div>
      <!-- 仓库：谓词已上线，但 PSA 该列现值全空 ⇒ 选了是「明确零行」，不是查询失败 -->
      <div v-if="filter.warehouseCode" class="filter-note hint-line">
        「仓库」筛选：后端查询条件已上线，但库里这一列目前没有值 ⇒ 选了会没有结果（明确零行，
        不是查询失败）；等仓库码落到分配记录上当天即生效。
      </div>
      <!-- F5：来源单据号 与 来源单据类型 联动（选了采购类 ⇒ 提示填 PO 号） -->
      <div v-if="supplyDocumentNoHint" class="filter-note hint-line">{{
        supplyDocumentNoHint
      }}</div>
      <div v-if="factoryOptionsFailed" class="filter-note hint-line">
        工厂候选取不到（无权限或取数失败），已改回手填工厂码，可直接输入如 BJ
      </div>
    </ElCard>

    <!-- ===== 三个页签（2026-12-01 Supply-first 改版；用户拍板 5 条）===== -->
    <ElTabs v-model="activeTab" class="pt-tabs">
      <!-- ① 供给清单（Supply-first 主表；一行 = 一个来源，展开行看承接明细表） -->
      <ElTabPane label="供给清单" name="supply">
        <ElCard class="panel" shadow="never">
          <template #header>
            <div class="panel-header">
              <span>供给清单</span>
              <span class="hint-text">
                一行 = 一个来源（Supply）；「承接去向」＝它被谁承接掉了（客户订单 / 生产指示 /
                需求条数 / 物料种数）；展开这一行看**承接明细表**：一行 = 一个需求被这一来源
                承接（需要 / 已承接 / 缺口 / 交期），可翻页看全部
              </span>
            </div>
          </template>

          <!-- 取数失败必须说清原因（空表会被读成「这一版没有来源」） -->
          <ElAlert
            v-if="supplyGroupError"
            type="error"
            :closable="false"
            show-icon
            :title="`供给清单取不到：${supplyGroupError}`"
            class="error-alert"
          />

          <ElTable
            :data="supplyGroups"
            :loading="supplyGroupLoading"
            border
            stripe
            size="small"
            row-key="key"
            class="pt-supply-table"
            @expand-change="onGroupExpand"
          >
            <!-- 展开行：来源摘要 → 承接明细表（一行 = 一个需求；稿 v0.2 §4 P07 / UI-05 / UI-13） -->
            <ElTableColumn type="expand" width="48">
              <template #default="{ row }: { row: PeggingSupplyGroupRow }">
                <div class="chain">
                  <div v-if="detailStateOf(row) === 'loading'" class="chain-title">
                    正在取这一来源的承接明细…
                  </div>
                  <div v-else-if="detailStateOf(row) === 'failed'" class="chain-title">
                    这一来源的承接明细取不到（端点不可用、权限不足或网络异常），换一条来源看看。
                  </div>
                  <div v-else-if="!detailOf(row)" class="chain-title">
                    展开后显示这一来源被谁承接。
                  </div>
                  <template v-else>
                    <!-- ① 来源摘要：这一行是什么来源、被承接掉多少、什么时候能到、算不算承诺 -->
                    <div class="chain-src">
                      <ElTag size="small" effect="plain">{{
                        supplyTypeLabel(row.supplyType)
                      }}</ElTag>
                      <span class="mono">{{
                        row.supplyDocumentNo ?? supplyIdentityText(row)
                      }}</span>
                      <span class="chain-kv">
                        <span class="chain-k">可承接量</span>{{ qty(row.allocatedQty) }}
                      </span>
                      <span class="chain-kv">
                        <span class="chain-k">供给时间</span>{{ supplyAvailableTimeText(row) }}
                      </span>
                      <span class="chain-kv">
                        <span class="chain-k">承诺性</span>{{ groupCommitmentText(row) }}
                      </span>
                    </div>
                    <div class="chain-title">
                      这一来源被 {{ num(row.allocationCount) }} 笔分配承接，下面按需求列出它被谁承接
                      <template v-if="destTotalOf(row) != null">
                        （共 {{ num(destTotalOf(row)) }} 笔，后端计数真值，可翻页看全部）
                      </template>
                    </div>
                    <!-- ② 承接明细表（2026-12-01 用户拍板：表格 + 分页）
                         一行 = 一个需求被这一来源承接的情况（需求级量不按笔重复）。
                         ⚠️ 内层列模板的 `row` = **需求行**（遮住外层的来源行）；
                           内层列一律只用需求行的字段，需要来源行的地方在表格外面取。 -->
                    <ElTable :data="destRowsOf(row)" size="small" border stripe class="dest-table">
                      <ElTableColumn label="顶层订单" min-width="150">
                        <template #default="{ row }: { row: PeggingDestRow }">
                          <span class="mono">{{
                            row.rootOrderNo ?? '未提供（后端未给订单号）'
                          }}</span>
                        </template>
                      </ElTableColumn>
                      <ElTableColumn label="订单类型" width="110">
                        <template #default="{ row }: { row: PeggingDestRow }">
                          <ElTag size="small" effect="plain">{{
                            orderTypeLabel(row.orderType)
                          }}</ElTag>
                        </template>
                      </ElTableColumn>
                      <ElTableColumn label="物料" min-width="150">
                        <template #default="{ row }: { row: PeggingDestRow }">
                          <span class="mono">{{ row.materialCode }}</span>
                          <!-- R21-④：品名由后端投影在行里（前端不逐行查主数据） -->
                          <div v-if="row.materialName" class="sub">{{ row.materialName }}</div>
                        </template>
                      </ElTableColumn>
                      <!-- 数量单位＝物料主数据的计量单位（R21-④：后端已投影 `uom`）；没给只写数 -->
                      <ElTableColumn label="需要" width="130" align="right">
                        <template #default="{ row }: { row: PeggingDestRow }">
                          {{ qty(row.demandQty) }}<span v-if="row.uom"> {{ row.uom }}</span>
                        </template>
                      </ElTableColumn>
                      <ElTableColumn label="已承接" width="180" align="right">
                        <template #default="{ row }: { row: PeggingDestRow }">
                          <span v-if="row.allocatedQty == null" class="muted">{{
                            scopeMissText(row)
                          }}</span>
                          <span v-else
                            >{{ qty(row.allocatedQty)
                            }}<span v-if="row.uom"> {{ row.uom }}</span></span
                          >
                        </template>
                      </ElTableColumn>
                      <ElTableColumn label="缺口" width="180" align="right">
                        <template #default="{ row }: { row: PeggingDestRow }">
                          <span v-if="row.gapQty == null" class="muted">{{
                            scopeMissText(row)
                          }}</span>
                          <span v-else
                            >{{ qty(row.gapQty) }}<span v-if="row.uom"> {{ row.uom }}</span></span
                          >
                        </template>
                      </ElTableColumn>
                      <ElTableColumn label="NeedBy" width="120">
                        <template #default="{ row }: { row: PeggingDestRow }">
                          {{ row.needBy ?? '未提供' }}
                        </template>
                      </ElTableColumn>
                      <ElTableColumn label="客户交期" width="120">
                        <template #default="{ row }: { row: PeggingDestRow }">
                          {{ dueDateText(row.demandDueDate) }}
                        </template>
                      </ElTableColumn>
                      <ElTableColumn label="承诺交期" width="120">
                        <template #default="{ row }: { row: PeggingDestRow }">
                          {{ dueDateText(row.promisedDate) }}
                        </template>
                      </ElTableColumn>
                      <ElTableColumn label="独立详情" width="100">
                        <template #default="{ row }: { row: PeggingDestRow }">
                          <a
                            v-if="row.rootOrderId"
                            href="javascript:;"
                            class="sub-link"
                            @click.stop="
                              openOrderIndependent({
                                orderId: row.rootOrderId,
                                materialCode: row.materialCode,
                                seq: row.firstAllocation?.allocationSequence ?? null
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
                      <!-- PI 位置总量（5号位 2026-12-01 复函 §二 已落的读面；只有 PI 类型的需求有值） -->
                      <ElTableColumn label="PI 位置总量" width="140">
                        <template #default="{ row }: { row: PeggingDestRow }">
                          <span v-if="row.orderType === 'PRODUCTION_INSTRUCTION'">{{
                            piTotalOf(row)
                          }}</span>
                          <span v-else class="muted">—</span>
                        </template>
                      </ElTableColumn>
                    </ElTable>
                    <div class="dest-foot">
                      <span class="muted">
                        「需要 / 已承接 /
                        缺口」是需求级的量：「已承接」＝该需求被**所有来源**承接掉的合计；
                        口径取不全时不落数字（不拿半个来源相减出假缺口）。
                        <br />
                        数量单位取物料主数据的<strong>计量单位</strong>（回执 R21-④：后端已投影
                        <code>uom</code>）⇒ 没给单位的物料只给数量、不写单位。
                        <br />
                        <strong>NeedBy（需求时点）</strong>后端全库无源这一位（回执 R28）⇒
                        恒「未提供」。
                        <strong>承诺交期</strong>后端字段已随行下发，但上游订单里这一列
                        <strong>全是空值</strong>（回执 R27）⇒ 显「未提供」是事实，
                        <strong>不会拿客户交期顶替</strong>。
                      </span>
                      <ElPagination
                        small
                        background
                        layout="total, sizes, prev, pager, next, jumper"
                        :current-page="destPageOf(row)"
                        :page-size="destPageSizeOf(row)"
                        :page-sizes="[10, 20, 50]"
                        :total="destTotalOf(row) ?? destRowsOf(row).length"
                        @current-change="(p: number) => onDestPageChange(row, p)"
                        @size-change="(s: number) => onDestPageSizeChange(row, s)"
                      />
                    </div>
                    <!-- ③ 未承接的需求（分配量 0）：后端读面还没有需求级清单 ⇒ 如实写未提供 -->
                    <div class="chain-unfilled">
                      未承接的需求（分配量
                      0）：未提供（后端没有给需求级清单，未承接的需求不在分配表里）
                    </div>
                  </template>
                </div>
              </template>
            </ElTableColumn>

            <!-- ① 供给事实（一行紧凑写法：类型[工厂] 单据号） -->
            <ElTableColumn label="供给事实" min-width="210">
              <template #default="{ row }: { row: PeggingSupplyGroupRow }">
                <!-- 2026-12-01（用户拍板）：这一格改成**一行紧凑写法**「类型[工厂] 单据号」
                     - 徽标 + 「无（自有库存）」+ 归组说明长文 + 「只看这个来源」链接 ⇒ 四段全撤
                     - 供给工厂码缺（PIPELINE 行全空）⇒ 不出空方括号，只留类型名 -->
                <ElTooltip :content="supplyFactHint(row)" placement="top">
                  <span>
                    <span class="supply-fact">{{ supplyTypeLabel(row.supplyType) }}</span>
                    <span v-if="row.supplyFactoryCode" class="mono"
                      >[{{ row.supplyFactoryCode }}]</span
                    >
                    <span v-if="row.supplyDocumentNo" class="mono">
                      {{ row.supplyDocumentNo }}</span
                    >
                  </span>
                </ElTooltip>
              </template>
            </ElTableColumn>
            <!-- ② 物料（编码 + 品名 + 单位；R21-④：品名/单位由后端投影 ⇒ 前端不逐行查主数据） -->
            <ElTableColumn label="物料" min-width="190">
              <template #default="{ row }: { row: PeggingSupplyGroupRow }">
                <div class="mono">
                  {{
                    row.materialCodes.slice(0, 2).join('、') +
                    (row.materialCodes.length > 2 ? ' 等' : '')
                  }}
                </div>
                <!-- 单物料来源：后端给品名/单位（多物料来源后端**不拼假名** ⇒ 这里不给） -->
                <div v-if="row.materialName" class="sub">{{ row.materialName }}</div>
                <div v-if="row.uom" class="sub">单位：{{ row.uom }}</div>
                <div v-if="materialKindsOf(row) > 2" class="sub">
                  本来源覆盖 {{ num(materialKindsOf(row)) }} 种物料
                </div>
              </template>
            </ElTableColumn>
            <!-- ③ 需求厂（2026-12-04 第三轮：后端在归组行里补了「需求厂数组」）
                 ⚠️ 归组行**没有单值需求厂键**（dev 实测 200 行全缺键）⇒ 只读数组。
                 ⚠️ 空数组＝该组没有需求厂 ⇒ 显「未提供」，**不拿供给厂顶替**。 -->
            <ElTableColumn label="需求厂" width="130">
              <template #default="{ row }: { row: PeggingSupplyGroupRow }">
                <ElTooltip :content="demandFactoryHint(row)" placement="top">
                  <div>
                    <div :class="{ muted: !row.demandFactoryCodes.length }">
                      {{
                        row.demandFactoryCodes.length ? row.demandFactoryCodes.join('、') : '未提供'
                      }}
                    </div>
                    <div v-if="row.demandFactoryCodes.length > 1" class="sub">
                      承接了 {{ row.demandFactoryCodes.length }} 个需求厂
                    </div>
                  </div>
                </ElTooltip>
              </template>
            </ElTableColumn>
            <!-- ④ 供给厂（2026-12-04：原「需求厂 → 供给厂」改**单列供给厂**）
                 ⚠️ 口径：`supplyFactoryCode` ＝ **供给方（发货厂）**
                   （3号位 2026-11-16 R1.1 裁定；冻结 07 v5.1.16 :4171）
                   ⇒ 库存／在制＝本厂自己的货；跨厂＝对方厂（另打「跨厂」标签）；
                     采购在途来源库里没落厂 ⇒ 显「未提供」。
                 ⚠️ 需求厂已由上一列给出（2026-12-04 第三轮：后端补了需求厂数组）
                   ⇒ 逐笔的「需求厂 → 供给厂」对照仍在「分配明细」页签看。 -->
            <ElTableColumn label="供给厂" width="150">
              <template #default="{ row }: { row: PeggingSupplyGroupRow }">
                <ElTooltip :content="supplyFactoryHint(row)" placement="top">
                  <div>{{ row.supplyFactoryCode }}</div>
                </ElTooltip>
                <ElTag
                  v-if="row.crossFactory"
                  size="small"
                  type="warning"
                  effect="plain"
                  class="cross-tag"
                  title="这一来源涉及跨厂边"
                >
                  跨厂
                </ElTag>
              </template>
            </ElTableColumn>
            <!-- ⑤ 仓库（代码 + 名称两行；2026-12-04 第二轮改成列表级解析，第三轮改读**仓码数组**）
                 ⚠️ **ElTooltip 的默认插槽只支持一个根节点**（Element Plus 的 OnlyChild）：
                   两个平级节点时它只渲染**第一个** ⇒ 仓名那一行会被悄悄吞掉
                   （实测：仓码出来、仓名不见）。⇒ 两行必须包在**同一个** div 里。 -->
            <ElTableColumn label="仓库" width="180">
              <template #default="{ row }: { row: PeggingSupplyGroupRow }">
                <ElTooltip :content="groupWarehouseHint(row)" placement="top">
                  <div>
                    <div
                      :class="{
                        muted:
                          groupWarehouseView(row).state === 'not-applicable' ||
                          groupWarehouseView(row).state === 'pending'
                      }"
                    >
                      {{ groupWarehouseView(row).code }}
                    </div>
                    <div v-if="groupWarehouseView(row).name" class="sub">
                      {{ groupWarehouseView(row).name }}
                    </div>
                  </div>
                </ElTooltip>
              </template>
            </ElTableColumn>
            <!-- ⑥ 可承接量（= 这一来源被分配出去的合计；**不是**该来源的可用量） -->
            <ElTableColumn label="可承接量" width="120" align="right">
              <template #default="{ row }: { row: PeggingSupplyGroupRow }">
                <ElTooltip
                  content="这一来源被承接掉多少（被分配出去的合计）；不是该来源的可用量（供给侧可用量待后端裁定后才会给）"
                  placement="top"
                >
                  <span>{{ qty(row.allocatedQty) }}</span>
                </ElTooltip>
              </template>
            </ElTableColumn>
            <!-- ⑥ 真实供给时间 -->
            <ElTableColumn label="真实供给时间" width="160">
              <template #default="{ row }: { row: PeggingSupplyGroupRow }">
                <ElTooltip :content="supplyTimeHint(row)" placement="top">
                  <span>{{ supplyAvailableTimeText(row) }}</span>
                </ElTooltip>
              </template>
            </ElTableColumn>
            <!-- ⑦ 承诺性（后端 CommitmentStatus 原值） -->
            <ElTableColumn label="承诺性" width="110">
              <template #default="{ row }: { row: PeggingSupplyGroupRow }">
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
            <!-- ⑧ 承接去向：这一来源被谁承接掉了（客户订单 / 生产指示 / 需求条目 / 物料种数）
                 ⚠️ 2026-12-01（用户拍板甲案）：**撤掉分配带条形图**，整列改纯文字数字。
                   · 旧行头写的需求条数取的是**展开下钻的行数**，而下钻被后端 500 行上限截断
                     ⇒ 屏幕上是上限不是真值（真值＝后端行内 demandCount）⇒ 一并撤。
                   · 分配带唯一能上色的维度是「晚到」，而晚到永远判不出来 ⇒ 953 段全同色，
                     段宽差异又被 min-width 吃光 ⇒ 纯装饰，工厂用户读不出任何东西。 -->
            <ElTableColumn label="承接去向" min-width="200">
              <template #default="{ row }: { row: PeggingSupplyGroupRow }">
                <div class="dest">
                  <div
                    class="dest-main"
                    :class="{
                      'dest-empty':
                        row.salesOrderCount != null &&
                        row.piOrderCount != null &&
                        row.salesOrderCount + row.piOrderCount <= 0
                    }"
                  >
                    {{ destHeadText(row) }}
                  </div>
                  <div class="sub">{{ destSubText(row) }}</div>
                </div>
              </template>
            </ElTableColumn>
          </ElTable>

          <ElEmpty
            v-if="!supplyGroupLoading && !supplyGroups.length"
            :description="listEmptyText"
            class="tab-empty"
          />

          <!-- 供给清单翻页（服务端分页；总数取 /supplies/count） -->
          <div v-if="supplyGroupTotal !== null && supplyGroupTotal > 0" class="pager">
            <span class="pager-total">
              服务端命中 {{ num(supplyGroupTotal) }} 个来源 · 本页已显示
              {{ supplyGroups.length }} 个
            </span>
            <div class="pager-nav">
              <ElButton
                size="small"
                :disabled="supplyGroupPage <= 1 || supplyGroupLoading"
                @click="store.prevSupplyGroupPage()"
                >上一页</ElButton
              >
              <span class="pager-info">第 {{ supplyGroupPage }} 页</span>
              <ElButton
                size="small"
                :disabled="supplyGroupMaxPage !== null && supplyGroupPage >= supplyGroupMaxPage"
                @click="store.nextSupplyGroupPage()"
                >下一页</ElButton
              >
            </div>
          </div>

          <div class="filter-note">
            说明：一行 = 一个来源（Supply）。<strong>归组由后端做</strong>：有来源单据号的按
            「供给类型 + 工厂 + 单据号」归一行；没有来源单据号的按 「供给类型 + 工厂 +
            物料编码」归一行（同一类库存会合并成一行，不丢弃）。本表覆盖本次筛选下的<strong>全部来源</strong>（不再是「前若干笔」的子集），来源身份键由后端给出。
            「<strong>可承接量</strong>」＝这一来源被分配出去的合计，表示它被承接掉多少，
            <strong>不是该来源的可用量</strong>（供给侧可用量后端还在裁定，暂不提供）。
            「<strong>承接去向</strong>」＝这一来源被谁承接掉：<strong>客户订单</strong>（客户单，要盯交期）
            与<strong>生产指示</strong>（自己排产）各多少张、承接了多少笔、涉及几种物料。 ⚠️
            列表端点给的这几个计数是<strong>「没算」的 0</strong>（全表去重太慢 ⇒ 后端退化成 0） ⇒
            页面把它们当<strong>「未给」</strong>（不写数字，写「点开查看」），
            再按<strong>单来源查询</strong>逐行补真值（补到后显示真数）。
            「<strong>供给厂</strong>」＝<strong>供给方（发货厂）</strong>（3号位 2026-11-16
            裁定）：
            库存／在制是本厂自己的货，跨厂是对方厂（另打「跨厂」标签），采购在途来源库里没落厂 ⇒
            显「未提供」。
            「<strong>需求厂</strong>」＝这一来源承接的<strong>需求厂</strong>（后端在归组行里给的
            需求厂数组，已去重并升序；一个来源可能承接<strong>多个</strong>需求厂）；
            该组没有需求厂时显「未提供」（<strong>不用供给厂顶替</strong>）。 要看「需求厂 →
            供给厂」逐笔对照，去<strong>「分配明细」</strong>页签。
            「<strong>仓库</strong>」＝<strong>采购在途</strong>来源的<strong>收货库</strong>：
            归组行的<strong>仓码数组</strong>现值全空，页面按<strong>「PO × 物料」</strong>到
            <strong>采购在途档案</strong>查存储地点，<strong>列表上直接显示</strong>仓码与仓名
            （保税库／课税库／一般贸易库差别会影响这批料能不能用）；查不到或命中多个仓库时显「未提供」。
            ⚠️ <strong>库存／在制／跨厂三类来源后端没有记录库位</strong>（货已在本厂，不区分库位） ⇒
            这一列对它们显「—」，<strong>不是「展开就能看到」</strong>。
            物料的<strong>品名与单位</strong>后端已投影在归组行里（回执 R21-④），本列直接显示。 ⚠️
            <strong>内制 Q/S/U 不在本页口径内</strong>：内制的净量口径见
            <strong>P03 制造净量账</strong>，本页的供给行上没有需求级 Q/S/U。 ⚠️
            <strong>晚到判不出来</strong
            >：后端现在给了<strong>客户交期</strong>与<strong>承诺交期</strong>两列， 但库里约
            <strong>4.5%</strong> 是 2016～2019 的历史旧交期，直接判晚到会整片标红 ⇒
            晚到定义<strong>待裁定</strong>，本页只把交期两列显示出来，<strong>不自己判晚到</strong>。
            <strong>承诺交期</strong>那一列虽然字段已上线，但订单里的值<strong>全是空</strong> ⇒
            显「未提供」是事实，<strong>不会拿客户交期顶替</strong>。
            <strong>供给事实</strong
            >里的单据号与<strong>真实供给时间</strong>：库存来源天然没有单据号、没有可用时间（自有库存），所以这两格是「未提供」——事实如此；在途等来源这两格都有值。
            <strong>展开行</strong
            >按需求列表：这一来源被几笔分配承接，下面逐行列出每个需求被承接的情况 （顶层订单 /
            订单类型 / 物料 / 需要 / 已承接 / 缺口 / NeedBy / 客户交期 / 承诺交期 / 独立详情），
            同一需求只列一行、可翻页看全部； PI 类型的需求另给<strong>PI 位置总量</strong
            >（位置快照口径，不是供给量）；后端还没给的位写 「未提供」并注明原因。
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
  min-width: 132px;
  padding: 8px 14px;
  font: inherit;
  text-align: left;
  cursor: pointer;
  background: #fff;
  border: 1px solid #e2e8f0;
  border-radius: 6px;
  flex-direction: column;
  align-items: flex-start;
  gap: 2px;

  &:hover {
    border-color: #94a3b8;
  }

  &.active {
    background: #ecf5ff;
    border-color: #409eff;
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

/* 联动提示行（F5 选采购类 ⇒ 提示填 PO 号；工厂候选取不到 ⇒ 提示手填） */
.hint-line {
  color: var(--el-color-warning-dark-2);
}

.muted {
  font-size: 12px;
  color: #94a3b8;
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

/* 供给清单的行不整行可点（只有展开箭头是入口） */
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

/* ===== 展开行：来源摘要 → 承接明细表（表格 + 分页）===== */
.chain {
  padding: 8px 12px 12px;
  background: #f8fafc;
}

.chain-title {
  margin: 8px 0 6px;
  font-size: 12px;
  font-weight: 600;
  color: #475569;
}

/* 来源摘要行：类型徽标 + 单据号 + 四个关键值 */
.chain-src {
  display: flex;
  padding: 6px 10px;
  font-size: 13px;
  background: #fff;
  border: 1px solid #e2e8f0;
  border-radius: 4px;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px 14px;
}

/* 「键：值」里的小标签 */
.chain-kv {
  color: #334155;
}

.chain-k {
  margin-right: 4px;
  font-size: 12px;
  color: #94a3b8;
}

/* 未承接的需求（后端没有需求级数据）—— 它不是一笔分配，也不是表格的一行 */
.chain-unfilled {
  padding: 6px 10px;
  font-size: 12px;
  color: #94a3b8;
  background: #fff;
  border: 1px dashed #cbd5e1;
  border-radius: 4px;
}

/* ===== 展开行「承接明细表」（2026-12-01 用户拍板：表格 + 分页）===== */
.dest-table {
  margin-top: 4px;
}

/* 表格下方的口径说明 + 分页器 */
.dest-foot {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 6px 16px;
  margin-top: 8px;
}

.dest-foot .muted {
  font-size: 12px;
  line-height: 1.5;
}

/* 行内的次级入口（承接明细表的「独立详情」链接） */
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

/* ===== 承接去向（2026-12-01 用户拍板甲案：撤掉分配带，整列改纯文字数字）=====
 * 数字取**后端行内真值**（salesOrderCount / piOrderCount / demandCount / materialCount）
 * ⇒ 不用展开下钻，也就不会再出现「500 个需求」那种上限假数。 */
.dest-main {
  font-size: 13px;
  line-height: 1.5;
  color: #334155;
}

/* 这一来源没有关联到任何顶层订单（后端给的是 0/0） */
.dest-main.dest-empty {
  color: #94a3b8;
}

/* 编码类字段（等宽小字，品名/单位另起一行） */
.mono {
  font-family: 'JetBrains Mono', 'Cascadia Mono', Consolas, monospace;
  font-size: 12px;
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
  font-weight: 600;
  color: #f56c6c;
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
