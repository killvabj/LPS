<script setup lang="ts">
/**
 * APS V1 4号位 — CTP / 插单评估（页面 4 / U07 / U08 / U09 / U11 / U15）
 *
 * 4号位文档第 7-8 节约束：
 *  - CTP 仅展示评估结果，不暴露"采用"按钮（U11）
 *  - Estimated 供给必须显示徽章（U07）
 *  - 根因优先（U09），不只显示 DUE_DATE_RISK
 *  - impactedOrderCount 超阈值仅 Warning，不表示截断（U15）
 *  - 跨 Domain 时显示链式 WHATIF（V1 仅汇总展示）
 *
 * 2026-11-26：「正式纳入」失败提示改大白话（依据 dev 实测 2026-11-26）：
 *   - 候选运行**同步**执行（dev 单次 ~51s），axios 实例默认 30s ⇒ 前端掐断请求、页面弹英文 timeout。
 *   - api 层已放宽超时并禁跳 /500；本页改用 `businessEntryErrorText`（超时提示写明
 *     「后台可能仍在创建，请到『候选版本』页查看，不要重复发起」）。
 *     ⚠️ 该口径已于 2026-11-27 作废（见下条）。
 *
 * 2026-11-27：「正式纳入」超时口径**反转**（依据《3号位致4号位·候选局部插单后端闭环_
 *   请承接V2候选Run复核与V5端到端_复核请求_v1.0_20261127.md》§四 V5 端到端复核实测 + §六 差异回执）：
 *   - dev Run 999564（客户端断开）errorMessage 全文「…：The operation was canceled.」
 *     ⇒ 客户端断连**会取消后端这一轮**；Run 999565 实测单轮 9 分 33 秒
 *     ⇒ api 层超时 180s → 900s，超时文案改为「本次多半已被中止 → 到『运行』页核对 → 失败可重发」。
 *   ⇒ 本页代码零改动（文案与超时都在 api 层），此处只留口径留痕。
 *
 * 2026-11-14 工厂视角改版：
 *  - 物料下拉改**远程搜索**：后端不带 search 时 LIMIT 200 ⇒ 200 条之外的物料在下拉里根本选不到
 *  - 工厂下拉只放 5 个真业务码（后端主数据混着 44 条 TF_* 测试夹具）
 *  - 后端 501（试算能力未接入）翻成大白话，不把内部归属说明甩给用户
 *  - 评估时间用**真实评估时刻**（不是渲染时刻）
 *  - 加「复制结论」：工厂用户要把结论直接发给客户
 *  - 撤页头大标题页头（2026-10-16 定调），标题进卡片头
 *
 * 2026-11-18：接 P09 选单池（5号位 2026-11-18《知会C2-P09选单池pool已落码》r14268～r14270）——
 *  页面顶部加「选单池」卡片：新单 / 老单候选按 **ACTIVE PV 参与关系** 判定
 *  （禁按创建时间 / 单号前缀猜新老，v0.2 点名禁令），选中的订单可一键带入评估表单
 *  （订单号 / 物料 / 数量；工厂与客户请求交期仍由用户自己填，池里没有这两项）。
 *
 * 2026-11-19：修「复制结论」里的**真缺陷**（`vue/no-ref-as-operand` 报出，非排版问题）——
 *  `delayDays` 是 `computed`，此前在**脚本内**的模板字符串里写成 `${delayDays}`（少了 `.value`）
 *  ⇒ 复制给客户/销售的结论文案会打出「（延期 [object Object] 天）」。
 *  现改为 `${delayDays.value}`；模板里的 `{{ delayDays }}` 不用动（模板自动解包）。
 *  另：本文件与 `DemandProtection.vue` 的 prettier 排版偏差一并自动修复（纯排版、无逻辑变化）。
 *
 * 2026-11-20：按 v0.2 稿 §4 P09 收口（依据《APS_V1_P01-P13_全页面业务设计统一收口核对稿
 *   v0.2_20261114_四项审核修订版.md》）：
 *   - §4.9.3 可点击步骤条（选订单→选模式→评估结果→正式纳入→确认/放弃）；
 *     **未来未完成节点不可点击越过**（前置评估没出结果时「正式纳入/确认」禁用并给出提示）。
 *   - §4.9.3 放弃/切换分支：「放弃本次评估」= 不点采用（当前生效版本不变）；
 *     「改按另一模式重新评估」= 1↔2 重新走新 WHATIF（不叠加候选版本）。
 *   - §4.9.1 场景 3/4：新增「正式纳入」入口（NEW_ORDER_INSERT，模式随评估结果，不可改），
 *     只建候选版本，试算结果**不被直接激活**；确认/放弃到「候选版本」页做。
 *   - §4.9.4 业务解释：模式口径（NORMAL / EXPEDITE）随当前用途显示。
 *
 * 2026-11-20：选单池带入**数值订单规范 Id**（依据 5号位-2026-11-20-复函-P01-P13收口v0.2清单十七项逐条裁决_三条可投影已落码B1F1J1_其余不可原因与后移给足-给4号位抄3号位.md
 *   §一 J1「`Order_Canonical.Id` 已投影到选单池」r14322）：
 *   选中订单时把池行的 `orderCanonicalId` 一并带入「正式纳入」弹窗 ⇒ 用户**不用再手填**。
 *   ⚠️ 该值与 `form.orderCanonicalId`（**订单号字符串**）**不是同一个 ID 空间**，两者并存不互相覆盖。
 *
 * 2026-11-23：按《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4 **P09｜§4.9.5 统一结果组件** 收口：
 *   · 受影响订单表补 **「变化天数」列**（正式 ACTIVE 预计完成 vs WHATIF/Candidate 预计完成）：只做两个
 *     后端日期的减法（正=推迟/负=提前），不推算根因；表头「延期」改「**新增延期**」并注明=后端 `becomesDelayed`
 *     （从按期变为延期）。
 *   · **缺正式原因显「未提供」**：`reasons` 为空时显「原因未提供（页面不自行推断）」，不留空白。
 *   ⚠️ **是否「加重」**（原已延期再往后推）需**正式客户交期**（`CtpImpactedOrder` 无 `dueDate`）⇒ 前端不臆断，
 *     已出函 5号位补 `dueDate`/`changeKind`；**真实 Candidate 甘特**载体同样待 5号位 明确（见 P09 函）。
 *
 * 2026-11-26：物料下拉 **403 止血**（用户报插单评估页报 `Request failed with status code 403`）。
 *   - 根因：`GET /api/governance/lookups/materials` 挂 `aps.setup.view`（SetupRuleController.cs:341），
 *     而 PMC（aps.planner）**没有**这个权限码 ⇒ 403 ⇒ 英文全局 toast + 候选全空。
 *   - 修法（纯前端，不动后端、不改 RBAC 数据）：
 *     ① 候选取数改走**跨端点链**（`materialLookup.ts` 内部：先 `procurement-manual-eta/materials`
 *        （挂 aps.manual_eta.view，PMC 持），403 才换 `governance/lookups/materials`），全部 403 才报错。
 *     ② 页面 catch 到 403 只显示**页内大白话**（「当前账号没有物料主数据读取权限，物料请直接输入完整编码」），
 *        不再把英文技术报文甩给用户，也不说成「后端挂了」。
 *     ③ 物料框保持 **allow-create**：候选读不到时也能手打完整编码回车进表单（评估照做）。
 *   - ⚠️ 根治口径（待 3号位/5号位）：后端在 **CTP 域**落同结构端点并挂 `aps.ctp.evaluate`，
 *     否则车间计划员（aps.supervisor.workshop）两个端点都读不到，只能手打编码。
 *
 * 2026-11-26：修「**业务范围越界（Domain）：FAMILY_FRL 不在当前用户授权范围**」（ws_pmc02 评 P5517788）。
 *   - 现象：BJ 厂 FRL 族订单点「评估」⇒ 403（页面红字 + 技术信息 403）。
 *   - 根因（dev 实测）：后端按 materialCode+factoryCode **自动 resolve 域键**，而 resolve 只认
 *     **IsActive=1** 的域（DomainResolver.cs:43）⇒ BJ 的 FRL 族物料落到**全厂族域** `FAMILY_FRL`；
 *     而 BJ 计划员/车间计划员的授权域是**厂×族域** `BJ_FAMILY_FRL`（该域定义当前 IsActive=false）
 *     ⇒ F-G4 范围二次校验 fail-closed ⇒ 403。
 *     （实测：ws_pmc02 / pmc 无 domainKey ⇒ 403 FAMILY_FRL；带 domainKey=BJ_FAMILY_FRL ⇒ 过范围校验，
 *       落到 501「试算能力未接入」——**该 501 与本条无关**，是 1号位/2号位 能力未接入的既有状态。）
 *   - 修法（纯前端，不动后端、不改 RBAC 数据）：**评估显式带 `domainKey`** = 选单池所属
 *     **计划版本的域键**（池响应顶层 `domainKey`，dev 实测 BJ_FAMILY_FRL）⇒ 契约 §3.2「显式优先」，
 *     评估落在用户正在看的那个域里（既过得了范围校验，也与用户看的版本同域）。
 *     拿不到版本域（纯新单 / 池未加载）⇒ 不带该字段 ⇒ 交回后端 resolve（行为与改前一致）。
 *   - 另：403 在页内翻成大白话（「当前账号没有这个排程域的处理权限…」），不再甩内部域键给用户。
 *
 * 2026-12-10：按《P09插单评估页显示内容与字段清单_依据收口核对稿v0.2_20261210.md》
 *   （底稿＝v0.2 收口核对稿 §4.9）**收敛本页显示**：
 *   - 【改】表单「业务用途」下拉 ⇒「**评估模式**」，选项＝**正常承诺 / 急单影响**（§七 第 6 项：
 *     二选一模式，**页面不许出现 RunType/Purpose 技术选择器**）；模式解释只留稿 §4.9.4 两条原文。
 *   - 【撤】「复制结论」按钮（用户 12-10 决定撤除）。
 *   - 【撤】「超出阈值」警示条与受影响订单卡头的阈值数字（用户 12-10 决定撤除）。
 *   - 【补】受影响订单表：变化天数改**带符号天数**；新增「**提前**」「**加重延期**」两列
 *     （§九 主级 5/6 项）——「加重延期」缺正式客户交期 ⇒ 显「**未提供**」，不臆断。
 *   - 【补】结果区新增「**供给依据与口径**」卡：规划采购占位是否仅估算（true/false 两态）
 *     ＋ 口径四件套（DomainKey / 计划版本 / 排产运行 / 数据截止时间，缺者显未提供）。
 *   - 【补】结果区新增「**计划变化明细**」卡：Task 资源/时间变化、真实候选甘特（§九 次级 11/12 项）
 *     —— 后端读面未提供 ⇒ 显「未提供」并写明原因。
 *   - 【改】跨域卡：撤除「阶段 B 跨域」内部阶段名与「V1 仅汇总展示，不展开递归」技术措辞
 *     （§十二 第 7 项：页面不得出现内部码/内部阶段名）；**补数量—时间切片**（后端 DTO 已有该字段）。
 *
 * 2026-12-10 二次复核（同一份《P09插单评估页显示内容与字段清单》再逐条对页）：
 *   - 【撤】结果工具条的「**评估时刻**」：稿 §四/§九/§9.4 **均无此项**，且与「供给依据与口径」
 *     卡的「数据截止时间」构成**两个并行时间源**（一个是客户端时刻、一个是真实 Cutoff）⇒ 撤除，
 *     口径时间只由「数据截止时间」承载。
 *   - 【补】「**历史回看（只读）**」标识：稿 §9.4 第 3 条【已有冻结】要求「**历史只读，不能把历史
 *     计划当现场当前执行**」；原先载入会话历史后，结果区与新评估长得完全一样 ⇒ 现显式标出。
 *   - 【补】受影响根订单表**缺值一律显「未提供」**（新完成列 / 提前列），不再用 '-' 占位
 *     （稿 §十二 第 5 条：NULL 是未知，不能转 0、不能留空）。
 *   - 【改】需求保护冲突列改「是 / 否」，与「新增延期」「加重延期」同口径（稿 §九 主级第 7 项
 *     「触及与否」）。
 *   - 【改】受影响根订单卡头单数改用**后端 `impactedOrderCount`**（服务端总数），与判定卡一致
 *     （稿 §十二 第 6 条：不得拿已加载条数冒充总数）。
 */

import { computed, onMounted, reactive, ref } from 'vue'
import dayjs from 'dayjs'
import { storeToRefs } from 'pinia'
import { useRoute, useRouter } from 'vue-router'
import { useCtpStore, type CtpHistoryEntry } from '@/store/modules/aps/ctp'
import { useDomainStore } from '@/store/modules/aps/domain'
import { useApsAuthStore } from '@/store/modules/aps/auth'
import { domainApi } from '@/api/aps-v1/domain'
import { materialLookupApi } from '@/api/aps-v1/materialLookup'
import {
  PRIORITY_MODE_EXPLAIN,
  TRIGGER_BUSINESS_EXPLAIN,
  triggerBusinessEntry,
  businessEntryErrorText
} from '@/api/aps-v1'
import type { BusinessEntrySubmission, DomainKey, PriorityMode } from '@/api/aps-v1'
import OrderPoolPanel from './components/OrderPoolPanel.vue'
import type { PoolPickPayload } from './components/OrderPoolPanel.vue'
import NewOrderInsertDialog from './components/NewOrderInsertDialog.vue'
import type { MaterialLookupItem } from '@/api/aps-v1/types'
import {
  BIZ_ISSUE_FACTORY_CODES,
  ESTIMATED_BADGE_TEXT,
  reasonLabelOf,
  type CtpInput,
  type FactorySummaryDto
} from '@/api/aps-v1/types'

import {
  ElAlert,
  ElButton,
  ElCard,
  ElDatePicker,
  ElEmpty,
  ElInput,
  ElInputNumber,
  ElMessage,
  ElOption,
  ElSelect,
  ElTable,
  ElTableColumn,
  ElTag,
  ElTooltip
} from 'element-plus'

const ctpStore = useCtpStore()
const { result, history, loading, error, errorCode, errorTraceId, hasResult } =
  storeToRefs(ctpStore)

const domainStore = useDomainStore()
function humanLabel(domainKey: string | undefined | null): string {
  return domainStore.label(domainKey)
}

/** 模板内拿到的就一定是 NonNull 的（与 hasResult 配套使用） */
const resultNN = computed(() => result.value!)

/**
 * 当前结果区展示的是否为「**历史回看**」
 *
 * 稿 §9.4 第 3 条【已有冻结】：「**历史只读，不能把历史计划当现场当前执行**」。
 * ⚠️ 载入会话历史后，结果区与「刚跑出来的评估」长得一模一样 ⇒ 用户会把上一轮结论当成
 *   当前结论。⇒ 回看时必须显式标「历史回看（只读）」并给出那一轮的时间。
 *   （真正按 Run 回看真实结果的读面仍缺，见 P09 回执 R5。）
 */
const viewingHistory = ref<CtpHistoryEntry | null>(null)

/** 下拉数据源加载失败提示（不伪造选项，如实告诉用户） */
const optionLoadError = ref<string | null>(null)
/** 物料下拉提示（没搜到 / 查询失败） */
const materialNotice = ref<string | null>(null)

/* ===== 表单本地副本（输入体验用，提交时再写回 store）===== */
const form = reactive({
  orderCanonicalId: '',
  materialCode: '',
  quantity: 100,
  // 空默认：必须由用户从后端真实工厂列表里选，不预填任何硬编码代码
  factoryCode: '',
  requestedDueDate: new Date(Date.now() + 10 * 86400_000).toISOString().slice(0, 10),
  /** 业务用途标签（P0-04：审核报告第 8 节 — 页面提交必须真正传 Purpose） */
  purpose: 'CTP' as 'CTP' | 'INSERT_IMPACT_ANALYSIS'
})

/** 工厂下拉数据源（real API）
 *  - 端点：GET /api/governance/factories（domainApi.listFactories，3号位 落地）
 *  - 返回 FactorySummaryDto[]：id + code + name（后端已 IsActive 过滤）
 *  - ⚠️ 该表混着 44 条测试夹具（`TF_*` / "Test Factory…" / "S1~S4 Factory…"，且 IsActive=1）
 *    ⇒ 铺全表会把测试厂推给用户；按 5号位 11-11 复函 §二 的真业务码白名单过滤
 *    （与异常解释页同一份 BIZ_ISSUE_FACTORY_CODES，`CN6课` 就是正式码，别改写）。
 *  - 失败：空下拉 + 如实提示，**不硬编码兜底**。
 */
const FACTORY_OPTIONS = ref<FactorySummaryDto[]>([])

/** 物料下拉数据源（远程搜索）
 *  - 端点：GET /api/governance/lookups/materials（search=片段 / activeOnly=true）
 *  - ⚠️ 不带 search 时后端 LIMIT 200 ⇒ 200 条之外的物料用下拉根本选不到
 *    ⇒ 改远程搜索：用户敲编码/名称片段，后端 LIKE 查。
 *  - ⚠️ ElSelect 远程模式（filterable + remote）下 Element Plus 会跳过本地过滤，
 *    收窄只能由后端 search 参数完成（前端不再自己 filter）。
 */
const MATERIAL_OPTIONS = ref<MaterialLookupItem[]>([])
const materialLoading = ref(false)
/** 当前选中的物料（远程搜索换了列表后，ElSelect 找不到原选项就只显示编码） */
const selectedMaterial = ref<MaterialLookupItem | null>(null)
let materialSeq = 0

/** 把已选物料并回选项列表，保证下拉里显示的是「编码 名称」而不是裸编码 */
function withSelectedMaterial(list: MaterialLookupItem[]): MaterialLookupItem[] {
  const sel = selectedMaterial.value
  if (!sel || list.some((o) => o.code === sel.code)) return list
  return [sel, ...list]
}

async function loadMaterials(query: string): Promise<void> {
  const seq = ++materialSeq
  const q = String(query ?? '').trim()
  materialLoading.value = true
  try {
    const list = q
      ? await materialLookupApi.searchMaterialsOrThrow(q)
      : await materialLookupApi.listActiveMaterialsOrThrow()
    if (seq !== materialSeq) return
    MATERIAL_OPTIONS.value = withSelectedMaterial(list)
    materialNotice.value = q && !list.length ? `没有编码或名称里带「${q}」的物料` : null
  } catch (err) {
    if (seq !== materialSeq) return
    MATERIAL_OPTIONS.value = []
    // 2026-11-26：403 = 当前账号读不到物料主数据（PMC 没有 aps.setup.view）。
    //   不再把英文技术报文（"Request failed with status code 403"）甩给用户，
    //   也不把它说成「后端挂了」—— 页面改成**可手打编码**，照样能评估。
    materialNotice.value = isForbiddenError(err)
      ? '当前账号没有物料主数据读取权限，物料请直接输入完整编码（回车确认）'
      : '物料查询失败，请稍后重试'
  } finally {
    if (seq === materialSeq) materialLoading.value = false
  }
}

/** 是不是「没权限」（403）：后端 403 响应体为空 ⇒ 抛的是原始 axios 错误，不是 ApiError */
function isForbiddenError(err: unknown): boolean {
  const e = err as { code?: number | string; response?: { status?: number } } | null
  if (!e) return false
  if (e.code === 403) return true
  return e.response?.status === 403
}

function onMaterialSearch(query: string): void {
  void loadMaterials(query)
}

function onMaterialChange(code: string): void {
  selectedMaterial.value = MATERIAL_OPTIONS.value.find((o) => o.code === code) ?? null
  materialNotice.value = null
}

/**
 * 选单池选中的订单带入评估表单（2026-11-18，C2；2026-11-26 补域键上下文）
 *
 * 只带**池里真有的三项**：订单号 / 物料 / 数量。
 * ⚠️ 工厂与客户请求交期**不带**：选单池没有工厂（要用户按自己厂选）；
 *   客户请求交期是客户提出的期望日，≠ 订单自身交期 ⇒ 两者不互相顶替。
 *
 * 2026-11-26：连带**所选计划版本的域键**（`BJ_FAMILY_FRL` 这类厂×族域）一起记下，
 *   评估时显式带给后端 —— 否则后端自动 resolve 会落到另一个域 ⇒ 403 范围越界（详见 onSubmit 注释）。
 */
function onPickOrder(payload: PoolPickPayload): void {
  const row = payload.row
  form.orderCanonicalId = row.orderNo ?? ''
  // 2026-11-20（J1）：数值订单规范 Id 一并带入，场景 3/4「正式纳入」不必再手填
  pickedOrderCanonicalId.value = row.orderCanonicalId ?? undefined
  // 2026-11-26：域键 = 用户正在看的那个计划版本所属的域（授权域与之同源 ⇒ 过得了范围校验）
  pickedDomainKey.value = payload.domainKey || null
  if (row.materialCode) {
    form.materialCode = row.materialCode
    // 物料是远程搜索下拉：把选中的物料并回选项列表，否则下拉里只剩裸编码
    selectedMaterial.value = {
      masterId: 0,
      code: row.materialCode,
      name: row.materialName ?? '',
      spec: '',
      uom: row.uom ?? '',
      isActive: true
    }
    MATERIAL_OPTIONS.value = withSelectedMaterial(MATERIAL_OPTIONS.value)
  }
  if (row.quantity != null) form.quantity = row.quantity
  ElMessage.success(`已带入订单 ${row.orderNo}，工厂和客户请求交期还需要你自己确认`)
}

/** P1-08 入口：Gantt/Workbench 可带 ?purpose=INSERT_IMPACT_ANALYSIS 跳转；Ctp 在挂载时读取并覆盖默认值 */
const route = useRoute()
onMounted(() => {
  if (route.query.purpose === 'INSERT_IMPACT_ANALYSIS') {
    form.purpose = 'INSERT_IMPACT_ANALYSIS'
  }
  // 工厂 / 物料下拉**只展示后端真实数据**。拉取失败时给空下拉 + 红色提示，绝不回退硬编码值 ——
  // 假选项会让用户选到实库里不存在的工厂/物料，提交后才被后端 400（订单页 OD05 同类整改）。
  domainApi
    .listFactories()
    .then((list: FactorySummaryDto[]) => {
      const allow = new Set<string>(BIZ_ISSUE_FACTORY_CODES)
      FACTORY_OPTIONS.value = list.filter((f) => allow.has((f.code ?? '').trim()))
      if (!FACTORY_OPTIONS.value.length) {
        optionLoadError.value = '没有可用的工厂，请联系管理员检查工厂主数据'
      }
    })
    .catch((err) => {
      FACTORY_OPTIONS.value = []
      optionLoadError.value = `工厂列表加载失败，请刷新重试（${(err as Error)?.message ?? '未知错误'}）`
    })
  void loadMaterials('')
})

/* ===== P09 §4.9.3 可点击步骤条 + 放弃/切换分支 =====
 * 新订单路径：选单 → 选模式 → 评估结果 → 正式纳入 → 确认/放弃
 *  - 已完成步骤可点击回看；**未来未完成节点不可点击越过**（前置计算/确认没做就禁用）
 *  - 「确认/放弃」在候选版本页做（本页只负责跳过去）
 *  - 放弃 = 不点采用、不调写端点 ⇒ 当前生效版本不变
 */
type StepKey = 'pick' | 'mode' | 'result' | 'insert' | 'decide'

const router = useRouter()
const apsAuth = useApsAuthStore()

const STEP_LIST: Array<{ key: StepKey; title: string; desc: string }> = [
  { key: 'pick', title: '选订单', desc: '未参与正式排产的新订单' },
  { key: 'mode', title: '选模式', desc: '正常承诺 / 急单影响' },
  { key: 'result', title: '评估结果', desc: '交期、影响与原因' },
  { key: 'insert', title: '正式纳入', desc: '按原模式建候选版本' },
  { key: 'decide', title: '确认或放弃', desc: '在候选版本页比较后决定' }
]

/** 正式纳入后拿到的候选版本（决定第 5 步是否可点） */
const insertedCandidate = ref<{
  runId: number
  candidatePlanVersionId: number
  basePlanVersionId?: number
} | null>(null)

const insertVisible = ref(false)
const insertSubmitting = ref(false)
/**
 * 选单池带入的**数值**订单规范 Id（2026-11-20；J1：5号位 r14322 起池行带 `orderCanonicalId`）。
 *
 * ⚠️ 与 `form.orderCanonicalId`（**字符串**＝订单号，CTP 载荷自用）**不是同一个东西**：
 *   本值 = `Order_Canonical.Id`（数值），与订单号**非同一 ID 空间** ⇒ 两者不互相顶替。
 *   键缺（canonical 无该单号）⇒ undefined ⇒ 正式纳入弹窗退回手填兜底。
 */
const pickedOrderCanonicalId = ref<number | undefined>(undefined)
/**
 * 选单池带入的**域键**（2026-11-26）＝ 所选计划版本所属的排程域（`BJ_FAMILY_FRL` 这类厂×族域）。
 *
 * 为什么要显式带给后端：
 *  - 后端缺省按 materialCode+factoryCode 自动 resolve，而 resolve 只认 **IsActive=1** 的域
 *    ⇒ BJ 的 FRL 族物料解析到**全厂族域** `FAMILY_FRL`；
 *  - 用户的授权域却是**厂×族域** `BJ_FAMILY_FRL` ⇒ F-G4 范围二次校验判越界 ⇒ 403。
 *  - 契约 §3.2「显式 domainKey 优先」⇒ 前端带上版本域，评估就落在用户正在看的那个域里。
 * ⚠️ 拿不到（纯新单 / 选单池未加载）⇒ null ⇒ 不带该字段 ⇒ 交回后端 resolve。
 */
const pickedDomainKey = ref<string | null>(null)

/** 授权排程域（dataScope 收敛后的 active 域） */
const insertDomainOptions = computed<DomainKey[]>(() =>
  domainStore.activeDomains.map((d) => d.domainKey)
)

/** 评估结果里回带的排程域（单域即本域；跨域取第一个） */
const evaluatedDomainKey = computed<DomainKey | undefined>(() => {
  const list = result.value?.domainResults ?? []
  return list.length ? list[0].domainKey : undefined
})

/** 模式：场景 1 = 正常承诺（NORMAL）；场景 2 = 急单影响（EXPEDITE） */
const currentMode = computed<PriorityMode>(() => (form.purpose === 'CTP' ? 'NORMAL' : 'EXPEDITE'))

/** 当前用途对应的触发码（取业务解释文案用） */
const purposeTrigger = computed<'NEW_ORDER_CTP' | 'NEW_ORDER_IMPACT'>(() =>
  form.purpose === 'CTP' ? 'NEW_ORDER_CTP' : 'NEW_ORDER_IMPACT'
)

/** 每步是否可达：未来未完成节点不可点击越过 */
const stepReachable = computed<Record<StepKey, boolean>>(() => ({
  pick: true,
  mode: true,
  result: hasResult.value,
  insert: hasResult.value,
  decide: insertedCandidate.value !== null
}))

/** 当前所处步骤（取最靠后的可达步骤） */
const currentStepKey = computed<StepKey>(() => {
  if (insertedCandidate.value) return 'decide'
  if (hasResult.value) return 'result'
  return 'mode'
})

const poolAnchor = ref<HTMLElement | null>(null)
const modeAnchor = ref<HTMLElement | null>(null)
const resultAnchor = ref<HTMLElement | null>(null)

function scrollTo(el: HTMLElement | null): void {
  el?.scrollIntoView({ behavior: 'smooth', block: 'start' })
}

function onStepClick(step: StepKey): void {
  if (!stepReachable.value[step]) return
  if (step === 'pick') scrollTo(poolAnchor.value)
  else if (step === 'mode') scrollTo(modeAnchor.value)
  else if (step === 'result') scrollTo(resultAnchor.value)
  else if (step === 'insert') insertVisible.value = true
  else if (step === 'decide') {
    router.push({
      name: 'ApsCandidate',
      query: insertedCandidate.value
        ? {
            candidatePlanVersionId: String(insertedCandidate.value.candidatePlanVersionId),
            basePlanVersionId: insertedCandidate.value.basePlanVersionId
              ? String(insertedCandidate.value.basePlanVersionId)
              : undefined,
            source: 'ctp-insert'
          }
        : undefined
    })
  }
}

/** 放弃本次评估（稿 §4.9.3「结束/放弃本次评估（ACTIVE 不变）」） */
function onAbandonEval(): void {
  viewingHistory.value = null
  ctpStore.reset()
  insertedCandidate.value = null
  ElMessage.info('本次试算已放弃，当前生效计划没有任何改变')
}

/** 放弃当前模式，改按另一模式重新评估（稿：1↔2，新 WHATIF、非候选叠加） */
async function onSwitchMode(): Promise<void> {
  form.purpose = form.purpose === 'CTP' ? 'INSERT_IMPACT_ANALYSIS' : 'CTP'
  ctpStore.reset()
  insertedCandidate.value = null
  await onSubmit()
}

/** 正式纳入（场景 3/4）→ 新建候选版本 */
async function submitInsert(payload: BusinessEntrySubmission): Promise<void> {
  insertSubmitting.value = true
  try {
    const r = await triggerBusinessEntry({
      trigger: payload.trigger,
      domainKey: payload.domainKey,
      draft: payload.draft,
      actor: apsAuth.userInfo?.userCode ?? 'unknown'
    })
    insertedCandidate.value = {
      runId: r.newRunId,
      candidatePlanVersionId: r.candidatePlanVersionId,
      basePlanVersionId: r.basePlanVersionId
    }
    insertVisible.value = false
    ElMessage.success(
      `已生成候选版本 #${r.candidatePlanVersionId}，当前生效版本未变；请到「候选版本」页比较后确认采用或放弃`
    )
  } catch (err) {
    ElMessage.error(businessEntryErrorText(err, '正式纳入'))
  } finally {
    insertSubmitting.value = false
  }
}

/* ===== 字典 =====
 * 根因码复用冻结 `07 v5.1.13 §八.1` 权威 15 码（与甘特 / Explanation 页同一份
 * `REASON_CODE_LABELS`，不再维护第二套自拟码表）。
 * ⚠️ 查表必须走 `reasonLabelOf`（全站唯一口径，types/explanation.ts）：
 *    后端将来若返回 15 码之外的受控扩展值，裸索引会得到 `undefined`
 *    ⇒ ElTag 渲染成**空白标签**（甘特 GT02/GT10 踩过）；
 *    实库 95% 的 ReasonCode 是空串（写方未填），更不能裸索引。
 */
/** 根因码 → 标签配色：只看语义大类，未知码给中性 info */
const reasonTagTypeOf = (code: string): 'success' | 'warning' | 'danger' | 'info' => {
  if (code === 'EQUIPMENT_BREAKDOWN_RISK') return 'danger'
  if (code === 'DUE_DATE_RISK' || code === 'CROSS_DOMAIN_VERSION_MISMATCH_RISK') return 'warning'
  if (code === 'ROUTING_FALLBACK' || code === 'STAGE_LEADTIME_FALLBACK' || code === 'BOM_DEGRADE')
    return 'warning'
  return 'info'
}

/* ===== KPI: 评估结果核心指标 ===== */
const requestedDueMs = computed(() => new Date(form.requestedDueDate).getTime())
const earliestMs = computed(() =>
  result.value ? new Date(result.value.earliestCompletion).getTime() : 0
)
const delayDays = computed(() => {
  if (!result.value) return 0
  return Math.max(0, Math.round((earliestMs.value - requestedDueMs.value) / 86400_000))
})

/**
 * 受影响订单的「变化天数」（v0.2 §4.9.5「变化天数」）：
 *   新完成 − 原完成（按日期；正 = 推迟，负 = 提前，0 = 不变）。
 * ⚠️ 只做两个**后端日期**的减法，不推算延期根因；「新增延期」仍以后端 `becomesDelayed` 为准，
 *   是否「加重」需要正式客户交期（读面未提供）⇒ 不在前端臆断（已出函 5号位）。
 */
function impactChangeDays(row: {
  originalCompletion?: string
  newCompletion?: string
}): number | null {
  if (!row.newCompletion || !row.originalCompletion) return null
  return dayjs(row.newCompletion)
    .startOf('day')
    .diff(dayjs(row.originalCompletion).startOf('day'), 'day')
}
/** 变化天数文案（模板用；避免在模板里写 TS 断言，eslint-plugin-vue 模板解析不支持）
 *  2026-12-10：改**带符号天数**（+3 / -2 / 0）——正=推迟、负=提前。
 *  ⚠️ 方向词已独立成「提前」列（稿 §4.9.5 主级第 6 项：**提前与新增/加重延时分列**），
 *    这一列只给**差值本身**，不再混着说方向。
 */
function impactChangeText(row: { originalCompletion?: string; newCompletion?: string }): string {
  const d = impactChangeDays(row)
  if (d === null) return '未提供'
  if (d === 0) return '0 天'
  return d > 0 ? `+${d} 天` : `-${-d} 天`
}
/** 变化天数标签色：推迟=警告、提前=成功、无变化/未知=info（模板用它判断是否用中性文字） */
function impactChangeType(row: {
  originalCompletion?: string
  newCompletion?: string
}): 'warning' | 'success' | 'info' {
  const d = impactChangeDays(row)
  if (d === null || d === 0) return 'info'
  return d > 0 ? 'warning' : 'success'
}
/**
 * 提前天数（稿 §4.9.5 主级第 6 项：**与「新增延期」「加重延期」分列**，不混成一个数）
 *
 * 只有**后端两个日期的差**为负（完成时间提前）才有值。
 * ⚠️ 2026-12-10 二次复核：**未知 ≠ 不提前**（稿 §十二 第 5 条：NULL 是未知，不能转成假值）
 *   —— 缺新完成时间 ⇒ 显「未提供」；确实没提前才显「—」。
 */
function impactAdvanceText(row: { originalCompletion?: string; newCompletion?: string }): string {
  const d = impactChangeDays(row)
  if (d === null) return '未提供'
  if (d >= 0) return '—'
  return `${-d} 天`
}

/**
 * 日期格式化：缺值 / 非法值一律显「未提供」（稿 §十二 第 5 条）
 *
 * ⚠️ 不用 '-'、不用空串、不用 0 顶替 —— NULL 是**未知**，不是「没有」。
 */
function fmtDate(v?: string | null): string {
  if (!v) return '未提供'
  const d = dayjs(v)
  return d.isValid() ? d.format('MM-DD') : '未提供'
}
/**
 * 加重延期（稿 §4.9.5 主级第 5 项：原已延期又被推后）
 *
 * ⚠️ **判「加重」必须有正式客户交期**（原完成时间已晚于客户交期，且新完成时间更晚）。
 *   后端 `CtpImpactedOrderDto` **没有 `dueDate`**（读面未提供，已出函 5号位，回执 R3）
 *   ⇒ 页面显「**未提供**」，**不拿「原完成 vs 客户请求交期」互相顶替**（§2.3：NULL 是未知，不能转 0）。
 */
function impactAggravatedText(row: {
  dueDate?: string
  originalCompletion?: string
  newCompletion?: string
}): string {
  if (!row.dueDate) return '未提供'
  const pushed = impactChangeDays(row)
  if (pushed === null || pushed <= 0) return '否'
  const wasDelayed = dayjs(row.originalCompletion)
    .startOf('day')
    .isAfter(dayjs(row.dueDate).startOf('day'))
  return wasDelayed ? '是' : '否'
}

/** P0-04：purpose-aware 文案（标题/说明/历史过滤）
 *  - CTP 给客户承诺
 *  - INSERT_IMPACT_ANALYSIS 给内部决策，仅试算不可激活
 */
const PURPOSE_TITLE: Record<'CTP' | 'INSERT_IMPACT_ANALYSIS', string> = {
  CTP: '插单评估',
  INSERT_IMPACT_ANALYSIS: '急单影响评估'
}
const PURPOSE_SUB: Record<'CTP' | 'INSERT_IMPACT_ANALYSIS', string> = {
  CTP: '填物料、数量、工厂和客户交期，判断这单能不能按期做完',
  INSERT_IMPACT_ANALYSIS: '评估这单插进来对其它订单/资源的影响（仅试算，不会改为正式计划）'
}
const PURPOSE_HISTORY_TAG: Record<'CTP' | 'INSERT_IMPACT_ANALYSIS', 'primary' | 'info'> = {
  CTP: 'primary',
  INSERT_IMPACT_ANALYSIS: 'info'
}
/**
 * 模式名（2026-12-10 改：原「可靠交期判断 / 插单影响分析」不是稿里的模式名）
 *
 * v0.2 §4.9.2/§4.9.3 的第 2 步是选**模式**，两个模式＝**正常承诺（场景1）/ 急单影响（场景2）**；
 * 「插单影响分析」是场景 2 的业务名，**不是模式名**，两处混用会让用户以为有第三种选择。
 * ⚠️ raw enum（`CTP` / `INSERT_IMPACT_ANALYSIS`）只进接口载荷，**不上屏**（§十二 第 7 项）。
 */
const PURPOSE_LABEL: Record<'CTP' | 'INSERT_IMPACT_ANALYSIS', string> = {
  CTP: '正常承诺',
  INSERT_IMPACT_ANALYSIS: '急单影响'
}
/** 需求保护冲突标签中文化（未知名词回退显示原值，避免漏翻译错位） */
const CONFLICT_TYPE_LABEL: Record<string, string> = {
  PROTECTION_OVERLAP: '保护重叠'
}
/** 模板可调用的安全查找（row.input.purpose 在模板里类型擦除为 string，不能用 as 强转） */
function purposeLabelOf(p: string): string {
  return PURPOSE_LABEL[p as keyof typeof PURPOSE_LABEL] ?? p
}
function purposeTagTypeOf(p: string): 'primary' | 'info' {
  return PURPOSE_HISTORY_TAG[p as keyof typeof PURPOSE_HISTORY_TAG] ?? 'info'
}
function conflictTypeLabelOf(t: string): string {
  return CONFLICT_TYPE_LABEL[t] ?? t
}

/** 按当前 purpose 过滤 HISTORY（CTP / INSERT_IMPACT_ANALYSIS 隔离回看） */
const filteredHistory = computed(() =>
  history.value.filter((h) => h.input.purpose === form.purpose)
)

/* ===== 错误 → 工厂用户看得懂的话 =====
 *  - 501：试算核心能力后端未接入（报文里带内部归属说明，不上屏）
 *  - 400 且提到 DomainKey：物料/工厂落不到同一个排程域
 *  - 403 范围越界：原报文带内部域键（FAMILY_FRL 之类）⇒ 翻成大白话，不甩内部码给用户
 *  - 其它：原样透出正文（traceId 放次要位置，不进标题）
 */
const friendlyError = computed(() => {
  const raw = error.value
  if (!raw) return null
  if (errorCode.value === 501) {
    return '交期试算服务还没开通，现在算不出结论。开通后这里会直接给出按期/延期判断。'
  }
  if (errorCode.value === 403) {
    return '当前账号没有这个排程域的处理权限，请联系管理员开通后再评估。'
  }
  if (/domainkey/i.test(raw)) {
    return '这个物料在这个工厂下找不到对应的排程域，换个物料或工厂再试。'
  }
  return raw
})

/* ===== 结果区口径标注（稿 §4.9.5 / §2.1 第 2 条）=====
 * 页面任何结果显示都要能追到口径：`DomainKey ＋ PlanVersionId ＋ RunId ＋ DataCutoffTime`。
 * ⚠️ 后端结果 DTO 当前**四项全无**（2026-12-10 出函 5号位，回执 R2）
 *   ⇒ 缺者显「未提供」，**不由前端自造**（§2.3：NULL 是未知，不能转 0）。
 */
const resultCaliber = computed(() => {
  const r = result.value
  const domainKey = r?.domainKey ?? evaluatedDomainKey.value ?? pickedDomainKey.value
  return [
    { label: '排程域', value: domainKey ? humanLabel(domainKey) : '未提供' },
    { label: '计划版本', value: r?.planVersionId ? `#${r.planVersionId}` : '未提供' },
    { label: '排产运行', value: r?.runId ? `#${r.runId}` : '未提供' },
    {
      label: '数据截止时间',
      value: r?.dataCutoffTime ? dayjs(r.dataCutoffTime).format('YYYY-MM-DD HH:mm') : '未提供'
    }
  ]
})

/**
 * 规划采购占位是否仅估算（稿 §4.9.5 主级第 8 项）
 *
 * ⚠️ 必须**两态都显**（不能只在 true 时挂个徽章）：规划采购 `ESTIMATED`/`NOT_COMMITTED`
 *   **不是 PO、不是确定承诺**（§2.3 第 2 条）。
 */
const estimatedSupplyText = computed(() =>
  result.value?.dependsOnEstimatedSupply ? '仅估算（非承诺）' : '不依赖估算占位'
)

/* ===== 操作 ===== */
async function onSubmit(): Promise<void> {
  // 新一轮评估 ⇒ 结果区不再是「历史回看」
  viewingHistory.value = null
  // 兜底：必填校验防止 422（撤下拉后用户不再被「请选择事业部」卡住，会直接点评估）
  if (!form.materialCode || !form.factoryCode || !form.requestedDueDate) {
    ElMessage.warning('请填写物料、工厂、客户请求交期后再评估')
    return
  }
  await ctpStore.evaluate({
    // 订单号可留空：生成一个**人能读**的本次评估编号（原来的 PO-<时间戳> 看不出是哪天）
    orderCanonicalId: form.orderCanonicalId || `PO-${dayjs().format('YYYYMMDD-HHmm')}`,
    materialCode: form.materialCode,
    quantity: form.quantity,
    factoryCode: form.factoryCode,
    requestedDueDate: form.requestedDueDate,
    purpose: form.purpose,
    // 2026-11-26：显式带**选单池所属版本的域键**（契约 §3.2：显式 domainKey 优先，缺省才 resolve）。
    //   不带的话后端自动 resolve 只认 IsActive=1 的域 ⇒ BJ 的 FRL 族物料落到全厂族域 FAMILY_FRL
    //   ⇒ 用户的授权域（厂×族域 BJ_FAMILY_FRL）判不中 ⇒ 403「业务范围越界（Domain）」。
    //   键始终显式给（没有就 undefined ⇒ JSON 里不出现该键 ⇒ 交回后端 resolve）。
    domainKey: pickedDomainKey.value || undefined
  })
}
function onReset(): void {
  viewingHistory.value = null
  Object.assign(form, {
    orderCanonicalId: '',
    materialCode: '',
    quantity: 100,
    factoryCode: '',
    requestedDueDate: new Date(Date.now() + 10 * 86400_000).toISOString().slice(0, 10),
    purpose: 'CTP'
  })
  selectedMaterial.value = null
  materialNotice.value = null
  // 2026-11-26：域键上下文随表单一起清（重置后再评估 ⇒ 不带旧域键 ⇒ 交回后端 resolve）
  pickedDomainKey.value = null
  ctpStore.reset()
}
function onLoadHistory(entryId: number): void {
  const entry = history.value.find((h) => h.id === entryId)
  if (!entry) return
  // 标成「历史回看（只读）」：稿 §9.4 第 3 条 —— 历史只读，不能把历史计划当现场当前执行
  viewingHistory.value = entry
  ctpStore.loadFromHistory(entry)
  // 2026-11-26：历史条目里的 domainKey 是**那一轮**的评估上下文，不回灌到表单
  //   （表单没有域键字段；再次评估时用的域键来自当前选单池上下文 pickedDomainKey）。
  const { domainKey: _drop, ...rest } = entry.input as CtpInput & { domainKey?: string }
  void _drop
  Object.assign(form, rest)
  // 历史里的物料可能不在当前选项列表里（远程搜索后列表会被替换）⇒ 找回来，否则下拉只显示裸编码
  selectedMaterial.value = MATERIAL_OPTIONS.value.find((o) => o.code === form.materialCode) ?? null
}
</script>

<template>
  <div class="aps-ctp">
    <!-- ===== 步骤条（v0.2 §4.9.3：可点击的业务导航；未来未完成节点不可点击越过）===== -->
    <div class="step-bar">
      <div v-for="(s, idx) in STEP_LIST" :key="s.key" class="step-item">
        <ElTooltip
          :disabled="stepReachable[s.key]"
          :content="`需先完成前一步（${s.desc}）`"
          placement="top"
        >
          <div
            class="step-node"
            :class="{
              current: currentStepKey === s.key,
              done: stepReachable[s.key],
              locked: !stepReachable[s.key]
            }"
            @click="onStepClick(s.key)"
          >
            <span class="step-index">{{ idx + 1 }}</span>
            <span class="step-text">
              <span class="step-title">{{ s.title }}</span>
              <span class="step-desc">{{ s.desc }}</span>
            </span>
          </div>
        </ElTooltip>
        <Icon v-if="idx < STEP_LIST.length - 1" class="step-arrow" icon="vi-mdi:chevron-right" />
      </div>
    </div>

    <!-- ===== 选单池（2026-11-18 C2：新单 / 老单候选，判据=ACTIVE PV 参与关系）===== -->
    <div ref="poolAnchor">
      <OrderPoolPanel @pick="onPickOrder" />
    </div>

    <!-- ===== 输入表单（2026-11-14：撤页头大标题页头，标题进卡片头）===== -->
    <ElCard class="panel">
      <template #header>
        <div class="panel-header">
          <span>
            {{ PURPOSE_TITLE[form.purpose] }}
            <ElTag
              v-if="form.purpose === 'INSERT_IMPACT_ANALYSIS'"
              size="small"
              effect="dark"
              type="info"
              style="margin-left: 6px"
            >
              试算
            </ElTag>
          </span>
          <span class="muted-tag">{{ PURPOSE_SUB[form.purpose] }}</span>
        </div>
      </template>
      <ElAlert
        v-if="optionLoadError"
        type="error"
        :closable="false"
        show-icon
        :title="optionLoadError"
        class="option-error"
      />
      <ElAlert
        v-if="materialNotice"
        type="warning"
        :closable="false"
        show-icon
        :title="materialNotice"
        class="option-error"
      />
      <div class="input-form">
        <div class="input-field">
          <span class="field-label">订单号</span>
          <ElInput
            v-model="form.orderCanonicalId"
            placeholder="可空，留空自动生成"
            size="default"
            class="field-input"
          />
        </div>
        <div class="input-field">
          <span class="field-label"> 物料<span class="required-mark">*</span> </span>
          <!-- ⚠️ 2026-11-26：`default-first-option` 必须为 true（显式绑定）。
               Element Plus 的 checkDefaultFirstOption 会**优先把「新建项」置为高亮**，
               回车才把手打的完整编码写进 form.materialCode（口径：手打完整编码须能直接回车生效）。
               ⚠️ 之前写的是 `default-first-option="false"`（**字符串**）—— Vue 的 Boolean 属性
               只对空串/属性名做转换，"false" 字符串仍是真值 ⇒ 看着禁用实则启用；
               一旦有人"顺手修成" :default-first-option="false"，手打回车就静默失效。
               静态断言 A18 锁住这一条。 -->
          <ElSelect
            v-model="form.materialCode"
            filterable
            remote
            allow-create
            :default-first-option="true"
            clearable
            reserve-keyword
            :remote-method="onMaterialSearch"
            :loading="materialLoading"
            placeholder="输入物料编码或名称（也可直接输入完整编码）"
            class="field-input"
            @change="onMaterialChange"
          >
            <ElOption
              v-for="opt in MATERIAL_OPTIONS"
              :key="opt.masterId"
              :label="`${opt.code} ${opt.name}`"
              :value="opt.code"
            />
            <template #empty>
              <span class="opt-empty">{{
                materialLoading ? '查询中…' : '没有匹配的物料，可直接输入完整编码回车'
              }}</span>
            </template>
          </ElSelect>
        </div>
        <div class="input-field">
          <span class="field-label"> 数量<span class="required-mark">*</span> </span>
          <ElInputNumber
            v-model="form.quantity"
            :min="1"
            :max="9999"
            :step="10"
            controls-position="right"
            class="field-input"
          />
        </div>
        <div class="input-field">
          <span class="field-label"> 工厂<span class="required-mark">*</span> </span>
          <ElSelect
            v-model="form.factoryCode"
            filterable
            placeholder="选择工厂"
            class="field-input"
          >
            <ElOption
              v-for="opt in FACTORY_OPTIONS"
              :key="opt.code"
              :label="`${opt.name}（${opt.code}）`"
              :value="opt.code"
            />
          </ElSelect>
        </div>
        <div class="input-field">
          <span class="field-label"> 客户请求交期<span class="required-mark">*</span> </span>
          <ElDatePicker
            v-model="form.requestedDueDate"
            type="date"
            value-format="YYYY-MM-DD"
            placeholder="选择日期"
            class="field-input"
          />
        </div>
        <div ref="modeAnchor" class="input-field">
          <span class="field-label">评估模式</span>
          <!-- 2026-12-10：稿 §4.9.2/§4.9.3 第 2 步是选**模式**（正常承诺 / 急单影响），
               页面**不许出现 RunType/Purpose 技术选择器** ⇒ 标签与选项全是中文业务名。 -->
          <ElSelect v-model="form.purpose" class="field-input">
            <ElOption label="正常承诺" value="CTP" />
            <ElOption label="急单影响" value="INSERT_IMPACT_ANALYSIS" />
          </ElSelect>
        </div>
        <div class="input-actions">
          <span class="input-hint">物料、工厂、客户请求交期必填；订单号留空会自动生成</span>
          <div class="input-btns">
            <ElButton
              type="primary"
              :loading="loading"
              :disabled="!form.materialCode || !form.factoryCode || !form.requestedDueDate"
              @click="onSubmit"
            >
              <Icon icon="vi-ep:circle-check" /> 评估
            </ElButton>
            <ElButton @click="onReset">重置</ElButton>
          </div>
        </div>
      </div>

      <!-- 业务解释（v0.2 §4.9.4：**措辞按稿落**，禁止前端自造简化说法）
           2026-12-10：原标题「正常交期承诺评估（按正常优先）」「急单插入影响分析（按急单优先）」
             是前端自造的简化说法 ⇒ 撤除；标题只留**模式名**，正文两行＝稿原文
             （PRIORITY_MODE_EXPLAIN / TRIGGER_BUSINESS_EXPLAIN 已是 §4.9.4 原文）。 -->
      <ElAlert type="info" :closable="false" show-icon class="mode-explain">
        <template #title>{{ PURPOSE_LABEL[form.purpose] }}模式</template>
        <div class="explain-line">{{ PRIORITY_MODE_EXPLAIN[currentMode] }}</div>
        <div class="explain-line">{{ TRIGGER_BUSINESS_EXPLAIN[purposeTrigger] }}</div>
      </ElAlert>
    </ElCard>

    <!-- ===== 错误条（后端报文翻成大白话；内部编号/traceId 只放次要位置）===== -->
    <ElAlert
      v-if="friendlyError"
      type="error"
      :closable="false"
      show-icon
      :title="friendlyError"
      class="eval-error"
    >
      <span v-if="errorCode" class="err-detail">
        技术信息：{{ errorCode }}{{ errorTraceId ? ' / ' + errorTraceId : '' }}
      </span>
    </ElAlert>

    <!-- ===== 结果区 ===== -->
    <div v-if="hasResult" ref="resultAnchor" class="result-area">
      <!-- 历史回看（只读）标识（2026-12-10 二次复核补；稿 §9.4 第 3 条【已有冻结】：
           「历史只读，不能把历史计划当现场当前执行」）—— 载入会话历史后，结果区与新评估
           长得一模一样，不标出来用户会把上一轮结论当成当前结论。 -->
      <ElAlert
        v-if="viewingHistory"
        type="warning"
        :closable="false"
        show-icon
        class="history-readonly-alert"
      >
        <template #title>历史回看（只读）</template>
        这是
        {{ dayjs(viewingHistory.evaluatedAt).format('YYYY-MM-DD HH:mm') }}
        那次评估的结果，仅供对照，不代表当前生效计划。
      </ElAlert>

      <!-- 结果工具条（2026-12-10：**「复制结论」按钮已撤除**，稿未要求；
           二次复核**再撤「评估时刻」**—— 稿 §四/§九/§9.4 均无此项，
           且它与「供给依据与口径」卡的「数据截止时间」构成两个并行时间源
           ⇒ 口径时间只由「数据截止时间」承载。保留：放弃/切换分支（稿 §4.9.3）。） -->
      <div class="result-toolbar">
        <div class="toolbar-btns">
          <!-- 放弃 / 切换分支（v0.2 §4.9.3） -->
          <ElButton size="small" @click="onSwitchMode">
            <Icon icon="vi-ep:refresh" />
            改按{{ form.purpose === 'CTP' ? '急单影响' : '正常承诺' }}重新评估
          </ElButton>
          <ElButton size="small" @click="onAbandonEval">
            <Icon icon="vi-ep:circle-close" /> 放弃本次评估
          </ElButton>
        </div>
      </div>

      <!-- 已正式纳入：提示去候选版本页确认/放弃 -->
      <ElAlert
        v-if="insertedCandidate"
        type="success"
        :closable="false"
        show-icon
        class="inserted-alert"
      >
        <template #title>已生成候选版本</template>
        候选版本 #{{ insertedCandidate.candidatePlanVersionId }} 已生成，当前生效版本没有改变。
        请到「候选版本」页比较后<strong>确认采用</strong>或<strong>放弃</strong>。
      </ElAlert>
      <!-- 顶部判定卡 -->
      <div class="verdict-row">
        <div class="verdict-card" :class="resultNN.meetsRequestedDueDate ? 'pass' : 'fail'">
          <Icon
            class="verdict-icon"
            :icon="
              resultNN.meetsRequestedDueDate ? 'vi-mdi:check-decagram' : 'vi-mdi:alert-octagon'
            "
          />
          <div class="verdict-body">
            <div class="verdict-title">
              <template v-if="form.purpose === 'CTP'">
                {{ resultNN.meetsRequestedDueDate ? '可按期完成' : '无法按期完成' }}
              </template>
              <template v-else>
                {{
                  resultNN.meetsRequestedDueDate
                    ? `插单可插入（影响 ${resultNN.impactedOrderCount} 单）`
                    : `插单需权衡（影响 ${resultNN.impactedOrderCount} 单）`
                }}
              </template>
            </div>
            <div class="verdict-sub">
              {{
                form.purpose === 'CTP'
                  ? '按当前生效版本试算，不改动正式计划'
                  : '仅试算，不改为正式计划'
              }}
            </div>
          </div>
        </div>
        <div class="verdict-card stat">
          <div class="stat-label">客户请求交期</div>
          <div class="stat-val">{{ form.requestedDueDate }}</div>
        </div>
        <div class="verdict-card stat warn" v-if="!resultNN.meetsRequestedDueDate">
          <div class="stat-label">最早完成日期</div>
          <div class="stat-val">{{ dayjs(resultNN.earliestCompletion).format('YYYY-MM-DD') }}</div>
          <div class="stat-sub">延期 {{ delayDays }} 天</div>
        </div>
        <div class="verdict-card stat ok" v-else>
          <div class="stat-label">最早完成日期</div>
          <div class="stat-val">{{ dayjs(resultNN.earliestCompletion).format('YYYY-MM-DD') }}</div>
          <div class="stat-sub">准时</div>
        </div>
      </div>

      <!-- Estimated 徽章 (U07) -->
      <ElAlert
        v-if="resultNN.dependsOnEstimatedSupply"
        type="warning"
        :closable="false"
        show-icon
        class="est-alert"
      >
        <template #title>
          <ElTag effect="dark" size="small" style="background: #8b5cf6; border-color: #8b5cf6">
            估算值
          </ElTag>
          {{ ESTIMATED_BADGE_TEXT }}
        </template>
      </ElAlert>

      <!-- 供给依据与口径（2026-12-10 新增）
           · 「规划采购占位是否仅估算」＝稿 §4.9.5 主级第 8 项（**两态都显**，不能只在 true 时挂徽章）
           · 口径四件套＝DomainKey ＋ PlanVersionId ＋ RunId ＋ DataCutoffTime（§2.1 第 2 条）
             ⚠️ 后端结果 DTO 四项全无（回执 R2）⇒ 缺者显「未提供」，不由前端自造。 -->
      <ElCard class="panel caliber-card">
        <template #header>
          <div class="panel-header">
            <span>供给依据与口径</span>
            <span class="muted-tag">结果可追溯到口径</span>
          </div>
        </template>
        <div class="spec-list">
          <div class="spec-row">
            <span class="spec-label">规划采购占位是否仅估算</span>
            <span class="spec-val" :class="{ warn: resultNN.dependsOnEstimatedSupply }">
              {{ estimatedSupplyText }}
            </span>
          </div>
          <div v-for="c in resultCaliber" :key="c.label" class="spec-row">
            <span class="spec-label">{{ c.label }}</span>
            <span class="spec-val" :class="{ muted: c.value === '未提供' }">{{ c.value }}</span>
          </div>
        </div>
      </ElCard>

      <!-- 主要瓶颈 + 原因 -->
      <div class="content-row">
        <ElCard class="panel">
          <template #header>
            <div class="panel-header">
              <span> 主要瓶颈 </span>
              <span class="muted-tag">根因优先</span>
            </div>
          </template>
          <div class="bottleneck-box">
            <Icon class="bn-icon" icon="vi-mdi:chart-gantt" />
            <span>{{ resultNN.mainBottleneck }}</span>
          </div>
          <h4 class="reason-title">原因（按优先级排序）</h4>
          <div class="reason-list">
            <div
              v-for="(r, idx) in resultNN.reasons"
              :key="idx"
              class="reason-item"
              :class="{ est: r.isEstimated }"
            >
              <span class="reason-rank">{{ idx + 1 }}</span>
              <div class="reason-body">
                <div class="reason-head">
                  <ElTag size="small" :type="reasonTagTypeOf(r.reasonCode)" effect="light">
                    {{ reasonLabelOf(r.reasonCode) }}
                  </ElTag>
                  <ElTooltip v-if="r.isEstimated" :content="ESTIMATED_BADGE_TEXT" placement="top">
                    <ElTag
                      size="small"
                      effect="dark"
                      style="background: #8b5cf6; border-color: #8b5cf6"
                    >
                      估算值
                    </ElTag>
                  </ElTooltip>
                  <span v-if="r.relatedRef" class="reason-rel">
                    {{ r.relatedRef }}
                  </span>
                </div>
                <div class="reason-desc">{{ r.description }}</div>
              </div>
            </div>
          </div>
          <!-- 缺正式原因（v0.2 §4.9.5「缺正式原因显示未提供，不能由拖拽/UI推算」） -->
          <div v-if="!resultNN.reasons.length" class="reason-empty muted">
            原因未提供（后端未给正式瓶颈原因，页面不自行推断）
          </div>
        </ElCard>

        <!-- 受影响根订单（稿 §4.9.5 主级第 2 项：逐单对照 正式ACTIVE预计完成 vs WHATIF/Candidate预计完成） -->
        <ElCard class="panel">
          <template #header>
            <div class="panel-header">
              <span> 受影响根订单 </span>
              <!-- 2026-12-10：阈值数字已撤除（用户决定）；二次复核改用**后端总数**
                   `impactedOrderCount`（服务端给的单数），不拿已加载行数冒充总数（稿 §十二 第 6 条）。 -->
              <ElTag size="small" type="info">{{ resultNN.impactedOrderCount }} 单</ElTag>
            </div>
          </template>
          <div v-if="!resultNN.impactedOrders.length" class="panel-empty">
            <ElEmpty description="无受影响根订单" />
          </div>
          <ElTable v-else :data="resultNN.impactedOrders" size="small" border>
            <ElTableColumn prop="orderNo" label="订单号" width="150" />
            <!-- 原完成 / 新完成：缺值一律显「未提供」（稿 §十二 第 5 条：NULL 是未知，
                 不用 '-'、不用空串、不用 0 顶替） -->
            <ElTableColumn label="原完成" width="140">
              <template #default="{ row }">
                <span :class="{ muted: !row.originalCompletion }">
                  {{ fmtDate(row.originalCompletion) }}
                </span>
              </template>
            </ElTableColumn>
            <ElTableColumn label="新完成" width="140">
              <template #default="{ row }">
                <span
                  :class="{
                    muted: !row.newCompletion,
                    del: row.becomesDelayed && !!row.newCompletion
                  }"
                >
                  {{ fmtDate(row.newCompletion) }}
                </span>
              </template>
            </ElTableColumn>
            <!-- 变化天数（v0.2 §4.9.5 主级第 3 项：正式ACTIVE预计完成 vs WHATIF/Candidate预计完成）：
                 两个后端日期的减法，正=推迟 / 负=提前；不推算根因。
                 2026-12-10：改**带符号天数**，方向词独立到「提前」列。 -->
            <ElTableColumn label="变化天数" width="110" align="center">
              <template #default="{ row }">
                <ElTag
                  v-if="impactChangeType(row) !== 'info'"
                  size="small"
                  :type="impactChangeType(row)"
                >
                  {{ impactChangeText(row) }}
                </ElTag>
                <span v-else class="muted">{{ impactChangeText(row) }}</span>
              </template>
            </ElTableColumn>
            <ElTableColumn
              label="新增延期"
              width="90"
              align="center"
              title="候选版本里从「按期」变为「延期」的订单（后端 becomesDelayed）"
            >
              <template #default="{ row }">
                <ElTag size="small" :type="row.becomesDelayed ? 'danger' : 'success'">
                  {{ row.becomesDelayed ? '是' : '否' }}
                </ElTag>
              </template>
            </ElTableColumn>
            <!-- 加重延期（v0.2 §4.9.5 主级第 5 项）：原已延期又被推后。
                 ⚠️ 需**正式客户交期**才能判，后端读面未提供 ⇒ 显「未提供」，不臆断。 -->
            <ElTableColumn
              label="加重延期"
              width="110"
              align="center"
              title="原已延期又被推后（需正式客户交期才能判，后端未提供该字段时显示未提供）"
            >
              <template #default="{ row }">
                <ElTag v-if="impactAggravatedText(row) === '是'" size="small" type="danger">
                  是
                </ElTag>
                <span v-else-if="impactAggravatedText(row) === '否'" class="muted">否</span>
                <span v-else class="muted">{{ impactAggravatedText(row) }}</span>
              </template>
            </ElTableColumn>
            <!-- 提前（v0.2 §4.9.5 主级第 6 项）：提前天数，与「新增/加重延期」**分列** -->
            <ElTableColumn
              label="提前"
              width="90"
              align="center"
              title="完成时间提前的天数（与新增/加重延时分列，不混成一个数）"
            >
              <template #default="{ row }">
                <span
                  :class="{
                    muted: impactAdvanceText(row) === '—' || impactAdvanceText(row) === '未提供'
                  }"
                >
                  {{ impactAdvanceText(row) }}
                </span>
              </template>
            </ElTableColumn>
            <!-- 需求保护冲突（v0.2 §4.9.5 主级第 7 项：是否触及 + 冲突明细）
                 二次复核：改「是 / 否」，与「新增延期」「加重延期」同口径。 -->
            <ElTableColumn label="需求保护冲突" width="120" align="center">
              <template #default="{ row }">
                <ElTag v-if="row.hasProtectionConflict" size="small" type="warning">是</ElTag>
                <span v-else class="muted">否</span>
              </template>
            </ElTableColumn>
          </ElTable>

          <!-- 需求保护冲突明细 -->
          <h4 v-if="resultNN.protectionConflicts.length" class="reason-title">
            需求保护冲突明细
          </h4>
          <div v-if="resultNN.protectionConflicts.length" class="conflict-list">
            <div v-for="(c, i) in resultNN.protectionConflicts" :key="i" class="conflict-item">
              <ElTag size="small" type="warning" effect="dark">
                {{ conflictTypeLabelOf(c.conflictType) }}
              </ElTag>
              <span class="conflict-msg">{{ c.description }}</span>
            </div>
          </div>
        </ElCard>
      </div>

      <!-- 计划变化明细（2026-12-10 新增；稿 §4.9.5 次级第 11/12 项）
           ⚠️ 后端结果 DTO **没有** Task 级差异、也**没有**真实候选甘特读面（回执 R4）
             ⇒ 两项显「未提供」并写明原因，**不画模拟甘特**（稿：真实 Candidate 甘特，不是模拟图）。 -->
      <ElCard class="panel">
        <template #header>
          <div class="panel-header">
            <span>计划变化明细</span>
            <span class="muted-tag">任务级差异与候选甘特</span>
          </div>
        </template>
        <div class="spec-list">
          <div class="spec-row">
            <span class="spec-label">任务资源与时间变化</span>
            <span class="spec-val muted">未提供</span>
          </div>
          <div class="spec-note"> 后端未返回任务级的资源与时间差异，本次不做任何推算。 </div>
          <div class="spec-row">
            <span class="spec-label">候选版本甘特</span>
            <span class="spec-val muted">未提供</span>
          </div>
          <div class="spec-note"> 真实候选甘特需由候选版本生成后查看；本页不展示模拟甘特图。 </div>
        </div>
      </ElCard>

      <!-- 跨 Domain 链式 WHATIF
           2026-12-10：撤除「阶段 B 跨域」内部阶段名与「V1 仅汇总展示，不展开递归」技术措辞
             （稿 §十二 第 7 项：页面不得出现内部码/内部阶段名）；改中文业务说明 ＋ 补数量—时间切片。 -->
      <ElCard v-if="resultNN.isCrossDomainChained && resultNN.domainResults?.length" class="panel">
        <template #header>
          <div class="panel-header">
            <span>跨排程域链式评估</span>
            <span class="muted-tag">各排程域按依赖顺序传递数量与时间，最终给出一次统一结论</span>
          </div>
        </template>
        <div class="domain-chain">
          <div
            v-for="(d, idx) in resultNN.domainResults"
            :key="d.domainKey"
            class="chain-item"
            :class="{ ok: d.success, fail: !d.success }"
          >
            <div class="chain-head">
              <ElTag size="small" :type="d.success ? 'success' : 'danger'" effect="dark">
                {{ humanLabel(d.domainKey) }}
              </ElTag>
              <span class="chain-time">
                最早完成 {{ dayjs(d.earliestCompletion).format('MM-DD') }}
              </span>
              <Icon
                v-if="idx < (resultNN.domainResults?.length ?? 0) - 1"
                class="chain-arrow"
                icon="vi-mdi:arrow-right-thick"
              />
            </div>
            <div class="chain-bn">{{ d.mainBottleneck }}</div>
            <div v-if="d.failureReason" class="chain-fail">{{ d.failureReason }}</div>
            <!-- 数量—时间切片（2026-12-10 补显示；后端 DTO 已有该字段）
                 稿 §4.9.5 末句：跨域由单域 WHATIF 按拓扑传递**数量—时间切片**，不得只汇总成一个时间点。 -->
            <div class="chain-segments">
              <span class="chain-seg-title">数量与可用时间</span>
              <template v-if="d.quantityTimeSegments?.length">
                <span v-for="(s, si) in d.quantityTimeSegments" :key="si" class="chain-seg">
                  {{ s.quantity }} @ {{ dayjs(s.availableTime).format('MM-DD HH:mm') }}
                </span>
              </template>
              <span v-else class="muted">未提供</span>
            </div>
          </div>
        </div>
      </ElCard>

      <!-- 历史评估（P0-04：按 purpose 过滤，CTP / INSERT_IMPACT_ANALYSIS 隔离回看） -->
      <ElCard v-if="filteredHistory.length" class="panel">
        <template #header>
          <div class="panel-header">
            <span>
              本次会话评估历史
              <ElTag size="small" effect="plain" :type="purposeTagTypeOf(form.purpose)">
                {{ purposeLabelOf(form.purpose) }}
              </ElTag>
              （最多 5 条）
            </span>
            <ElButton size="small" link @click="ctpStore.clearHistory">清空</ElButton>
          </div>
        </template>
        <ElTable :data="filteredHistory" size="small" border>
          <ElTableColumn label="时间" width="140">
            <template #default="{ row }">
              {{ dayjs(row.evaluatedAt).format('MM-DD HH:mm:ss') }}
            </template>
          </ElTableColumn>
          <ElTableColumn label="模式" width="100">
            <template #default="{ row }">
              <ElTag size="small" effect="plain" :type="purposeTagTypeOf(row.input.purpose)">
                {{ purposeLabelOf(row.input.purpose) }}
              </ElTag>
            </template>
          </ElTableColumn>
          <ElTableColumn prop="input.orderCanonicalId" label="订单号" width="160" />
          <ElTableColumn prop="input.materialCode" label="物料" width="80" />
          <ElTableColumn prop="input.quantity" label="数量" width="80" />
          <ElTableColumn label="判定" width="100">
            <template #default="{ row }">
              <ElTag size="small" :type="row.result.meetsRequestedDueDate ? 'success' : 'danger'">
                {{ row.result.meetsRequestedDueDate ? '按期' : '延期' }}
              </ElTag>
            </template>
          </ElTableColumn>
          <ElTableColumn label="最早完成" width="140">
            <template #default="{ row }">
              {{ dayjs(row.result.earliestCompletion).format('YYYY-MM-DD') }}
            </template>
          </ElTableColumn>
          <!-- 2026-12-10：阈值数字已撤除（用户决定），只留受影响单数 -->
          <ElTableColumn label="受影响订单" width="100">
            <template #default="{ row }">
              {{ row.result.impactedOrderCount }}
            </template>
          </ElTableColumn>
          <ElTableColumn label="操作" width="80" align="center">
            <template #default="{ row }">
              <a href="javascript:;" @click="onLoadHistory(row.id)">载入</a>
            </template>
          </ElTableColumn>
        </ElTable>
      </ElCard>
    </div>

    <!-- ===== 空态 ===== -->
    <ElCard v-else class="empty-card">
      <ElEmpty description="填好上面的物料、数量、工厂和客户交期，点「评估」出结论">
        <template #image>
          <Icon style="font-size: 48px; color: #cbd5e1" icon="vi-mdi:target" />
        </template>
      </ElEmpty>
    </ElCard>

    <!-- ===== 正式纳入（场景 3/4）：按原模式建候选版本 ===== -->
    <NewOrderInsertDialog
      :visible="insertVisible"
      @update:visible="insertVisible = $event"
      :submitting="insertSubmitting"
      :domain-options="insertDomainOptions"
      :default-domain-key="evaluatedDomainKey"
      :order-no="form.orderCanonicalId"
      :order-canonical-id="pickedOrderCanonicalId"
      :requested-due-date="form.requestedDueDate"
      :mode="currentMode"
      @submit="submitInsert"
    />
  </div>
</template>

<style lang="less" scoped>
.aps-ctp {
  display: flex;
  min-height: calc(100vh - 100px);
  padding: 16px;
  background: #f5f7fa;
  flex-direction: column;
  gap: 16px;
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

  .muted-tag {
    font-size: 12px;
    font-weight: 400;
    color: #94a3b8;
  }
}

.panel-empty {
  padding: 20px 0;
}

.muted {
  color: #94a3b8;
}

/* 表单 */
.input-form {
  display: grid;
  grid-template-columns: repeat(2, 1fr);
  gap: 14px 20px;
}

.input-field {
  display: flex;
  align-items: center;
  gap: 12px;

  .field-label {
    width: 130px;
    font-size: 13px;
    color: #64748b;
    text-align: right;
    flex-shrink: 0;

    .required-mark {
      margin-left: 4px;
      font-weight: 600;
      color: var(--el-color-danger);
    }
  }

  .field-input {
    flex: 1;
  }
}

.input-actions {
  display: flex;
  padding-top: 14px;
  margin-top: 4px;
  border-top: 1px dashed #e2e8f0;
  grid-column: 1 / -1;
  align-items: center;
  justify-content: space-between;
  gap: 8px;

  .input-hint {
    font-size: 12px;
    color: #94a3b8;
  }

  .input-btns {
    display: flex;
    gap: 8px;
  }
}

.opt-empty {
  padding: 8px 12px;
  font-size: 12px;
  color: #94a3b8;
}

.eval-error {
  .err-detail {
    font-size: 11px;
    color: #94a3b8;
  }
}

/* 结果工具条（2026-12-10 二次复核：撤掉「评估时刻」后只剩放弃/切换两钮 ⇒ 右对齐） */
.result-toolbar {
  display: flex;
  align-items: center;
  justify-content: flex-end;
  padding: 0 2px;
}

/* 历史回看（只读）标识 */
.history-readonly-alert {
  margin-bottom: 12px;
}

/* Verdict 判定 */
.verdict-row {
  display: grid;
  grid-template-columns: 1fr 1fr 1fr;
  gap: 14px;
}

.verdict-card {
  display: flex;
  padding: 16px 20px;
  background: #fff;
  border-left: 4px solid #94a3b8;
  border-radius: 8px;
  box-shadow: 0 1px 4px rgb(0 0 0 / 6%);
  align-items: center;
  gap: 14px;

  .verdict-icon {
    font-size: 36px;
  }

  .verdict-title {
    font-size: 16px;
    font-weight: 600;
    color: #1e293b;
  }

  .verdict-sub {
    margin-top: 4px;
    font-size: 11px;
    color: #94a3b8;
  }

  &.pass {
    border-left-color: #059669;

    .verdict-icon {
      color: #059669;
    }
  }

  &.fail {
    border-left-color: #ef4444;

    .verdict-icon {
      color: #ef4444;
    }
  }

  &.stat {
    flex-direction: column;
    align-items: flex-start;
    gap: 4px;

    .stat-label {
      font-size: 12px;
      color: #94a3b8;
    }

    .stat-val {
      font-size: 20px;
      font-weight: 600;
      color: #1e293b;
    }

    .stat-sub {
      font-size: 11px;
      color: #cbd5e1;
    }

    &.warn .stat-val {
      color: #ef4444;
    }

    &.ok .stat-val {
      color: #059669;
    }
  }
}

/* 受影响订单列 */
.content-row {
  display: grid;
  grid-template-columns: 1fr 1fr;
  gap: 16px;
}

/* 原因列表 */
.bottleneck-box {
  display: flex;
  padding: 12px 16px;
  margin-bottom: 16px;
  font-size: 14px;
  color: #1e293b;
  background: #fef3c7;
  border-left: 3px solid #f59e0b;
  border-radius: 4px;
  align-items: center;
  gap: 10px;

  .bn-icon {
    font-size: 22px;
    color: #f59e0b;
  }
}

.reason-title {
  margin: 16px 0 8px;
  font-size: 13px;
  font-weight: 600;
  color: #475569;
}

.reason-list {
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.reason-item {
  display: flex;
  gap: 10px;
  padding: 10px 12px;
  background: #f8fafc;
  border-left: 3px solid #3b82f6;
  border-radius: 4px;

  &.est {
    background: #faf5ff;
    border-left-color: #8b5cf6;
  }

  .reason-rank {
    width: 22px;
    height: 22px;
    font-size: 12px;
    font-weight: 600;
    line-height: 22px;
    color: #fff;
    text-align: center;
    background: #3b82f6;
    border-radius: 50%;
    flex-shrink: 0;
  }

  .reason-body {
    flex: 1;
  }

  .reason-head {
    display: flex;
    align-items: center;
    gap: 6px;
    flex-wrap: wrap;
  }

  .reason-rel {
    font-family: 'Courier New', monospace;
    font-size: 12px;
    color: #64748b;
  }

  .reason-desc {
    margin-top: 6px;
    font-size: 13px;
    color: #475569;
  }
}

/* Protection 冲突 */
.conflict-list {
  display: flex;
  margin-top: 8px;
  flex-direction: column;
  gap: 6px;
}

.conflict-item {
  display: flex;
  padding: 8px 10px;
  font-size: 12px;
  color: #92400e;
  background: #fef3c7;
  border-radius: 4px;
  align-items: center;
  gap: 8px;
}

/* 表格列样式 */
.del {
  font-weight: 600;
  color: #ef4444;
}

/* 跨 Domain 链 */
.domain-chain {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  align-items: center;
}

.chain-item {
  flex: 1;
  min-width: 180px;
  padding: 10px 14px;
  background: #f0fdf4;
  border: 1px solid #bbf7d0;
  border-radius: 6px;

  &.fail {
    background: #fef2f2;
    border-color: #fecaca;
  }

  .chain-head {
    display: flex;
    align-items: center;
    gap: 8px;

    .chain-time {
      font-size: 12px;
      color: #64748b;
    }

    .chain-arrow {
      font-size: 18px;
      color: #94a3b8;
    }
  }

  .chain-bn {
    margin-top: 6px;
    font-size: 12px;
    color: #475569;
  }

  .chain-fail {
    margin-top: 4px;
    font-size: 11px;
    color: #b91c1c;
  }

  /* 数量—时间切片（2026-12-10 补） */
  .chain-segments {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 6px;
    margin-top: 6px;
    font-size: 11px;
  }

  .chain-seg-title {
    color: #94a3b8;
  }

  .chain-seg {
    padding: 1px 6px;
    color: #475569;
    background: #f8fafc;
    border: 1px solid #e2e8f0;
    border-radius: 4px;
  }
}

/* 口径清单（2026-12-10 新增：供给依据与口径 / 计划变化明细 两卡共用） */
.spec-list {
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.spec-row {
  display: flex;
  align-items: baseline;
  justify-content: space-between;
  gap: 16px;
  font-size: 13px;
}

.spec-label {
  color: #475569;
}

.spec-val {
  color: #0f172a;

  &.warn {
    color: #b45309;
  }

  /* 「未提供」＝中性灰，不与真实值同色 */
  &.muted {
    color: #94a3b8;
  }
}

.spec-note {
  font-size: 12px;
  color: #94a3b8;
}

/* ESTIMATED 顶部徽章 */
.est-alert {
  margin-bottom: 12px;
}

.caliber-card {
  margin-bottom: 12px;
}

.option-error {
  margin-bottom: 12px;
}

/* 空态 */
.empty-card {
  background: transparent;
  border: none;
  border-radius: 8px;
  box-shadow: none;
}

/* ===== 步骤条（v0.2 §4.9.3）===== */
.step-bar {
  display: flex;
  padding: 10px 14px;
  background: #fff;
  border-radius: 8px;
  box-shadow: 0 1px 4px rgb(0 0 0 / 6%);
  align-items: center;
  flex-wrap: wrap;
}

.step-item {
  display: flex;
  align-items: center;
}

.step-node {
  display: flex;
  padding: 6px 12px;
  cursor: pointer;
  border: 1px solid #e2e8f0;
  border-radius: 6px;
  align-items: center;
  gap: 8px;

  &.done {
    border-color: #bfdbfe;
  }

  &.current {
    background: #eff6ff;
    border-color: #3b82f6;
  }

  &.locked {
    cursor: not-allowed;
    background: #f8fafc;

    .step-index {
      background: #cbd5e1;
    }

    .step-title {
      color: #cbd5e1;
    }
  }
}

.step-index {
  display: inline-flex;
  width: 20px;
  height: 20px;
  font-size: 12px;
  font-weight: 600;
  color: #fff;
  background: #94a3b8;
  border-radius: 50%;
  align-items: center;
  justify-content: center;
}

.step-node.done .step-index {
  background: #3b82f6;
}

.step-text {
  display: flex;
  line-height: 1.3;
  flex-direction: column;
}

.step-title {
  font-size: 13px;
  font-weight: 600;
  color: #1e293b;
}

.step-desc {
  font-size: 11px;
  color: #94a3b8;
}

.step-arrow {
  margin: 0 4px;
  font-size: 16px;
  color: #cbd5e1;
}

/* 工具条按钮组 */
.toolbar-btns {
  display: flex;
  gap: 8px;
}

/* 业务解释块 */
.mode-explain {
  margin-top: 12px;

  .explain-line {
    margin-top: 4px;
    font-size: 12px;
    line-height: 1.6;
    color: #475569;
  }
}

.inserted-alert {
  margin-bottom: 12px;
}
</style>
