/**
 * APS V1 4号位 — 甘特页 A 组三项探针反向破坏自证（2026-11-03）
 *
 * 背景：领导判「用不了」后的差距清单，A 组 = 纯前端、零后端依赖、当天可上的三项：
 *   A1 按订单 / 按物料分组；A3 只看延期 / 只看工序过滤；A4 任务号写在条内。
 *   新增静态探针 GT91–GT96（见 scripts/verify-acceptance.mjs）。
 *
 * 用法：node scripts/selfverify-gantt-a-group.mjs
 *   逐条改坏 ⇒ 对应 GT 必须转红 ⇒ 再还原。探针假绿比没探针更坏。
 *
 * 纪律同 selfverify-gantt-usability.mjs：
 *   ① 变异锚点必须命中代码处（MISSING-MUTATION-ANCHOR = 这一条没验过）
 *   ② 一个 id 下有多行断言 ⇒ 判红看该 id 的所有行
 *   ③ 被搜字面量必须**彻底消失**（改名要改到调用形一起断，不能只加后缀）
 *   ④ 字面量出现多次时要一次全改（all）
 *
 * 2026-11-21（依据《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4 P04 收口）新增：
 *   · GT128：三种组织方式按稿原句命名并**置顶** ＋「按部门定位」筛选接入 filteredTasks
 *           ＋ 前端侧筛选常驻「命中 N / 已加载 M」计数（不把「没筛到」说成「没有」）。
 *   · GT129：共享 Task 的跨订单份额**在甘特上解释**——悬停卡逐行给份额 ＋ 组织方式①行名
 *           标「共担 N 条」 ＋ 共担订单**不重复画条**（不重复占资源）＋ `taskShare` 缺键
 *           **不替后端断言**「只有一个订单」。
 *   · GT97 补一条：漏 import `ElDatePicker` ⇒ 任务清单「自选时间窗」的日期选择器静默不渲染
 *     （2026-11-21 实查到的真缺陷，已修并锁死）。
 *
 * 2026-12-03 新增 GT133（P05 任务清单 keyword 第四路 ＋「所属订单号」列，依据
 * 5号位-2026-12-02《P05 任务清单 keyword 补订单号第四路回执…》）：
 *   · 带 keyword 的超时必须分档到 60s（后端 9～10s）；
 *   · 搜索框口径四路；「所属订单号」列读 `row.orderNo`（**不读 `rootOrderNo`**＝两个不同的数）；
 *   · 关键词的本地复核按**请求键**（store 的 `taskListLoadedKeyword`），
 *     不按本地字段逐行丢行（第四路命中的是「所属订单号」，客户端无从复核）。
 */
import { readFileSync, writeFileSync } from 'node:fs'
import { spawnSync } from 'node:child_process'
import { dirname, join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const ROOT = resolve(dirname(fileURLToPath(import.meta.url)), '..')

const GANTT = 'src/views/Aps/Gantt.vue'
const DHX = 'src/components/DhxGantt/src/DhxGantt.vue'
const DHX_TYPES = 'src/components/DhxGantt/src/types.ts'
const SCHEDULE_STORE = 'src/store/modules/aps/schedule.ts'
const SCHEDULE_API = 'src/api/aps-v1/schedule.ts'

const cases = [
  /* ===== GT91：分组维度选项 ===== */
  {
    // ⚠️ 2026-12-03：「按订单」已**撤除** ⇒ 判据变成「下拉里**没有**它 + 剩 6 项」
    //   ⇒ 变异方向反过来：**把它塞回去** ⇒ 「按订单已撤 / 选项数 6」两条同时转红。
    id: 'GT91',
    file: GANTT,
    from: "{ value: 'material', label: '按物料' }",
    to: "{ value: 'order', label: '按订单' },\n  { value: 'material', label: '按物料' }"
  },
  {
    // 「按物料」选项被摘掉 ⇒ 应转红
    id: 'GT91',
    file: GANTT,
    from: "{ value: 'material', label: '按物料' }",
    to: "{ value: 'materialX', label: '按物料' }"
  },

  /* ===== GT92：泳道行 id 与任务 parent 同源 ===== */
  {
    // 「按物料」泳道行 id 前缀被改（与 parent 不一致 ⇒ 任务条找不到自己的行 ⇒ 整批条子静默消失）⇒ 应转红
    id: 'GT92',
    file: GANTT,
    from: 'id: `lane-material-${code}`,',
    to: 'id: `lane-mat-${code}`,'
  },
  {
    // 任务 parent 改成另一套写法 ⇒ 与泳道行 id 不同源 ⇒ 应转红
    id: 'GT92',
    file: GANTT,
    from: "case 'material':\n      return `lane-material-${materialGroupValue(task)}`",
    to: "case 'material':\n      return `lane-mat-${task.materialCode ?? '未标注物料'}`"
  },
  {
    // 泳道侧改了取值助手（与 parent 侧断链）⇒ 应转红
    // ⚠️ 只判「文件里出现过 materialGroupValue」的话，改成 materialGroupValueX 探针照绿（假绿）
    id: 'GT92',
    file: GANTT,
    from: 'const key = materialGroupValue(t)',
    to: 'const key = materialGroupValueX(t)'
  },
  {
    // 分组键改取自自造字段（不是后端已给的 materialCode）⇒ 应转红
    id: 'GT92',
    file: GANTT,
    from: 'return t.materialCode?.trim() || MATERIAL_UNLABELED',
    to: 'return (t.taskId as unknown as string) || MATERIAL_UNLABELED'
  },
  {
    // 组织方式①：`orderChainParts()` 算出的 laneId 与泳道分支的行 id 不是同一个字面量
    //   （只改一处 ⇒ 任务条落不进叶子行 ⇒ 整批条子静默消失）⇒ 应转红
    id: 'GT92',
    file: GANTT,
    from: 'laneId: `lane-oc-d-${orderKey}::${stageKey}::${deptKey}`',
    to: 'laneId: `lane-oc-x-${orderKey}::${stageKey}::${deptKey}`'
  },

  /* ===== GT93：工具栏筛选控件 ===== */
  {
    // 「只看延期」复选框被删 ⇒ 应转红
    id: 'GT93',
    file: GANTT,
    from: '<ElCheckbox v-model="onlyDelayed" class="gantt-filter-check">只看延期</ElCheckbox>',
    to: ''
  },
  {
    // 复选框绑到别的状态上 ⇒ 应转红
    id: 'GT93',
    file: GANTT,
    from: 'v-model="onlyDelayed"',
    to: 'v-model="onlyDelayedX"'
  },
  {
    // 工序下拉退化成单选 ⇒ 应转红
    id: 'GT93',
    file: GANTT,
    from: 'v-model="operationFilter"\n          multiple',
    to: 'v-model="operationFilter"'
  },

  /* ===== GT94：过滤真正接入 filteredTasks ===== */
  {
    // 「只看延期」改成按工序筛（不是后端给的 isDelayed）⇒ 应转红
    id: 'GT94',
    file: GANTT,
    from: 'tasks = tasks.filter((t) => t.isDelayed)',
    to: 'tasks = tasks.filter((t) => t.operationCode)'
  },
  {
    // 「只看工序」改成按任务号筛 ⇒ 应转红
    // ⚠️ 2026-12-05 口径改为**按「名+码」成对**过滤（原锚点 raw || OP_NAME_MISSING 已不存在）
    id: 'GT94',
    file: GANTT,
    from: 'operationFilter.value.includes(key)',
    to: 'operationFilter.value.includes(t.taskNo)'
  },
  {
    // 工序选项改从「过滤后」取 ⇒ 打开筛选后选项自己消失 ⇒ 应转红
    // ⚠️ 2026-12-04：锚点必须**带上下文**（`availableOperations` 里那句后面紧跟
    //   `const name = t.operationName?.trim() ?? ''`）——光用 `for (const t of ganttData.value?.tasks ?? [])`
    //   会命中**文件里第一处**同名循环（不在 availableOperations 里）⇒ 变异打空了 ⇒ 假绿。
    id: 'GT94',
    file: GANTT,
    from: "for (const t of ganttData.value?.tasks ?? []) {\n    const name = t.operationName?.trim() ?? ''",
    to: "for (const t of filteredTasks.value) {\n    const name = t.operationName?.trim() ?? ''"
  },

  /* ===== GT95：页面层给「工序 | 订单号」标签（任务号不上条）===== */
  {
    // 任务行不再带标签 ⇒ 应转红
    id: 'GT95',
    file: GANTT,
    from: 'barLabel: barLabelOf(t),',
    to: 'barLabel: undefined,'
  },
  {
    // 标签不再带生产指示号（退回只写工序）⇒ 应转红
    id: 'GT95',
    file: GANTT,
    from: 'barLabel: barLabelOf(t),',
    to: 'barLabel: t.taskNo,'
  },
  {
    // 标签函数内部退回任务号（用户要求条上不出现任务号）⇒ 应转红
    id: 'GT95',
    file: GANTT,
    from: 'const instruction = t.mtS_InstructionNo?.trim()',
    to: 'const instruction = t.taskNo?.trim()'
  },
  {
    // 标签函数退回订单号（订单号整片相同，上条等于零信息）⇒ 应转红
    id: 'GT95',
    file: GANTT,
    from: 'const instruction = t.mtS_InstructionNo?.trim()',
    to: 'const instruction = t.orderNo?.trim()'
  },
  {
    // 条上工序退回「只显工序码」（工序名不见了，与下拉/首列不一致）⇒ 应转红
    // ⚠️ 2026-12-05：条标签工序段改成 `名（码）`；锚点带**上一行**以锁定 barLabelOf
    //   （`gridLabelOf` 里那行同名，但上一行不同 ⇒ 不会误伤）。
    id: 'GT95',
    file: GANTT,
    from: "const instruction = t.mtS_InstructionNo?.trim()\n  const op = operationLabelOf(operationNameOf(t), t.operationCode ?? '')",
    to: "const instruction = t.mtS_InstructionNo?.trim()\n  const op = t.operationCode ?? ''"
  },

  /* ===== GT96：任务号一律写在条内（无条尾外挂标签）===== */
  {
    // 条内标签被整块摘掉 ⇒ 条上不写字 ⇒ 应转红
    id: 'GT96',
    file: DHX,
    from: "if (!task || !task.barLabel) return ''",
    to: "if (true || !task.barLabel) return ''"
  },
  {
    // 又出现条尾外挂标签（dhx-tail-label 类名回到条内 span 上）⇒ 应转红
    // ⚠️ 2026-12-05：条内标签内容改走 `highlightOpCode`（工序码那段调浅）⇒ 锚点同步
    id: 'GT96',
    file: DHX,
    from: '<span class="dhx-bar-label">${highlightOpCode(escapeHtml(task.barLabel), task.operationCode)}</span>',
    to: '<span class="dhx-tail-label">${highlightOpCode(escapeHtml(task.barLabel), task.operationCode)}</span>'
  },
  {
    // 条宽判断写反（撑得下反而不写）⇒ 应转红
    id: 'GT96',
    file: DHX,
    from: "if (!task || !task.barLabel) return ''",
    to: "if (!task || !task.barLabel || barLabelFits(task)) return ''"
  },
  {
    // 条内 flex 容器被去掉（标记重新掉行、样式对不上）⇒ 应转红
    id: 'GT96',
    file: DHX,
    from: 'class="dhx-bar-inner"',
    to: 'class="dhx-bar-row"'
  },
  {
    // 省略号截断被摘（过窄的任务号会溢出条外）⇒ 应转红
    // ⚠️ 2026-12-04：锚点更新——`.dhx-bar-label` 样式块 11-06 起多了 `font-weight: 600;`，
    //   老锚点整块已不存在（MISSING-MUTATION-ANCHOR）⇒ 收窄到**块内唯一**那两行。
    id: 'GT96',
    file: DHX,
    from: 'line-height: 26px;\n  text-overflow: ellipsis;',
    to: 'line-height: 26px;\n  text-overflow: clip;'
  },
  {
    // 条内容重新放开溢出 ⇒ 文字盖到相邻条上 ⇒ 应转红
    id: 'GT96',
    file: DHX,
    from: 'overflow: hidden !important;',
    to: 'overflow: visible !important;'
  },
  {
    // 类型位被删（页面给的标签传不进来）⇒ 应转红
    id: 'GT96',
    file: DHX_TYPES,
    from: 'barLabel?: string',
    to: 'barLabelX?: string'
  },

  /* ===== GT143：工序码「括号半角」＋「颜色调浅」（2026-12-05 二次微调）===== */
  {
    // 工序码括号退回全角（占地方）⇒ 应转红
    id: 'GT143',
    file: GANTT,
    from: 'if (n && c) return `${n}(${c})`',
    to: 'if (n && c) return `${n}（${c}）`'
  },
  {
    // 下拉选项里工序码不再单独一段（颜色调浅失效）⇒ 应转红
    id: 'GT143',
    file: GANTT,
    from: 'class="op-code-soft"',
    to: 'class="op-code-plain"'
  },
  {
    // 条内标签不再裹工序码（工序码调浅失效）⇒ 应转红
    id: 'GT143',
    file: DHX,
    from: 'highlightOpCode(escapeHtml(task.barLabel), task.operationCode)',
    to: 'escapeHtml(task.barLabel)'
  },
  {
    // 工序码的浅色样式被去掉（opacity 归 1 ⇒ 与工序名同色）⇒ 应转红
    id: 'GT143',
    file: DHX,
    from: ':deep(.dhx-op-code) {\n  opacity: 0.7;\n}',
    to: ':deep(.dhx-op-code) {\n  opacity: 1;\n}'
  },

  /* ===== GT31：左表首列悬停显示完整文本 ===== */
  {
    // 首列 title 被摘掉（悬停看不到完整文本）⇒ 应转红
    id: 'GT31',
    file: DHX,
    from: 'return `<span title="${escapeHtml(plain)}">',
    to: 'return `<span>'
  },

  /* ===== GT120：左表首列合并物料 ===== */
  {
    // 首列退回「工序 | 订单」⇒ 应转红
    id: 'GT120',
    file: GANTT,
    from: 'text: gridLabelOf(t),',
    to: 'text: barLabelOf(t),'
  },
  {
    // 列标题没带上物料 ⇒ 应转红
    // ⚠️ 2026-12-04：首列表头改由**页面下发**（`props.firstColumnLabel`）⇒ 锚点跟着改成现形。
    id: 'GT120',
    file: DHX,
    from: "label: props.firstColumnLabel || '工序 / 阶段 / 指示号 / 物料',",
    to: "label: '工序 / 指示号 / 物料',"
  },
  {
    // 首列列宽缩回原值（没吃掉物料列让出的宽度）⇒ 应转红
    id: 'GT120',
    file: DHX,
    from: 'width: 340,',
    to: 'width: 300,'
  },
  {
    // 左表总宽没跟着收（列宽合计 ≠ grid_width，右侧留白）⇒ 应转红
    id: 'GT120',
    file: DHX,
    from: 'grid_width = 690',
    to: 'grid_width = 660'
  },
  {
    // 类型位把物料加回来（又在首列之外开一列）⇒ 应转红
    id: 'GT120',
    file: DHX_TYPES,
    from: 'barLabel?: string',
    to: 'barLabel?: string\n  material?: string'
  },

  /* ===== GT121：左表 开始/结束/数量（无时长列）+ 悬停/搜索补执行字段 ===== */
  {
    // 「结束」列被换成「时长」⇒ 泳道 75h 与子任务 1/2h 又混在一列 ⇒ 应转红
    id: 'GT121',
    file: DHX,
    from: "name: 'endText',",
    to: "name: 'duration',"
  },
  {
    // 「数量」列被换成「时长」⇒ 应转红
    id: 'GT121',
    file: DHX,
    from: "name: 'qtyText',",
    to: "name: 'duration',"
  },
  {
    // 任务行「结束」改用开工时间（列在但值错）⇒ 应转红
    id: 'GT121',
    file: GANTT,
    from: "endText: t.plannedEndTime ? formatDate(t.plannedEndTime) : '',",
    to: "endText: t.plannedStartTime ? formatDate(t.plannedStartTime) : '',"
  },
  {
    // 任务行「数量」不再优先取计划加工数量（退回净需求）⇒ 应转红
    id: 'GT121',
    file: GANTT,
    from:
      '      qtyText: sharedQtyUnit.value\n' +
      '        ? String(t.plannedProcessQty ?? t.netQty)\n' +
      '        : `${t.plannedProcessQty ?? t.netQty} ${t.uom}`.trim(),',
    to: '      qtyText: String(t.netQty),'
  },
  {
    // 表头单位被写死成「数量」⇒ PS 不再进头部、格子也没单位 ⇒ 应转红
    id: 'GT121',
    file: DHX,
    from: "label: props.qtyUnit ? `数量(${props.qtyUnit})` : '数量',",
    to: "label: '数量',"
  },
  {
    // 「数量」列被改回右对齐 ⇒ 应转红
    id: 'GT121',
    file: DHX,
    from: "      align: 'left',",
    to: "      align: 'right',"
  },
  {
    // 单位混合/空单位的护栏被删 ⇒ 表头可能把少数行说错 ⇒ 应转红
    id: 'GT121',
    file: GANTT,
    from: "    else if (unit !== u) return ''\n",
    to: ''
  },
  {
    // 页面不再传 qtyUnit ⇒ 表头永远只有「数量」⇒ 应转红
    id: 'GT121',
    file: GANTT,
    from: '        :qty-unit="sharedQtyUnit"\n',
    to: ''
  },
  {
    // 泳道行「结束」清空 ⇒ 泳道整行空一格 ⇒ 应转红
    id: 'GT121',
    file: GANTT,
    from: "endText: spanEnd ? formatDate(spanEnd) : ''",
    to: "endText: ''"
  },
  {
    // 悬停里丢掉生产指示号 ⇒ 应转红
    id: 'GT121',
    file: GANTT,
    from: 'if (t.mtS_InstructionNo) lines.push(`生产指示号：${t.mtS_InstructionNo}`)',
    to: 'if (t.taskNo) lines.push(`任务号：${t.taskNo}`)'
  },
  {
    // 悬停里丢掉订单号（条上已经不显示，悬停是唯一出口）⇒ 应转红
    id: 'GT121',
    file: GANTT,
    from: '  if (t.orderNo) lines.push(`订单：${t.orderNo}`)\n',
    to: ''
  },
  {
    // 搜索栈里摘掉生产指示号 ⇒ 搜指示号搜不到 ⇒ 应转红
    id: 'GT121',
    file: GANTT,
    from: '    t.mtS_InstructionNo,\n    t.mesWorkOrderNo,\n',
    to: ''
  },

  /* ===== GT122：人工泳道按部门拆 + 三段式标签（2026-11-06）===== */
  {
    // 两段分隔符被改回旧写法 ⇒ 应转红
    // ⚠️ 2026-12-04：标签由三段改两段（去掉工厂段）⇒ 锚点跟着改
    id: 'GT122',
    file: GANTT,
    from: "  return `${name} | ${department || '—'}`",
    to: "  return `${name} / ${department || '—'}`"
  },
  {
    // 设备行改回内联拼串（绕过 laneLabel）⇒ 应转红
    // ⚠️ 2026-12-03：设备行第三段已改显「本行任务的执行部门」⇒ 锚点跟着改
    //   （旧锚点早就不在代码里 ⇒ 变异是空操作 ⇒ 自证假绿）
    // ⚠️ 2026-12-04：工厂段已去掉 ⇒ 锚点再跟一次
    id: 'GT122',
    file: GANTT,
    from: '          label: laneLabel(identity, execDeptText || null),',
    to: '          label: `${identity} / ${execDeptText}`,'
  },
  /* ===== GT131：按资源泳道部门段＝本行任务的执行部门（2026-12-03） ===== */
  {
    // 部门段改回设备归属部门（主数据）⇒ 应转红
    id: 'GT131',
    file: GANTT,
    from: '          label: laneLabel(identity, execDeptText || null),',
    to: '          label: laneLabel(identity, r.productionDepartmentName),'
  },
  {
    // 多部门文案（「等 N 个部门」）被抹掉 ⇒ 一行跨多执行部门时说不清 ⇒ 应转红
    id: 'GT131',
    file: GANTT,
    from: '      return `${topName} 等 ${deptCount} 个部门`',
    to: '      return `${topName}`'
  },
  {
    // 悬停里的「本行任务执行部门」整行删掉 ⇒ 行标签换了口径、悬停里查不到 ⇒ 应转红
    id: 'GT131',
    file: GANTT,
    from: '          ? [`本行任务执行部门：${lane.execDeptText}`]',
    to: '          ? []'
  },
  /* ===== GT132：计划版本可见性门（信封 409）＝「这一版当前读不了」（2026-12-03） ===== */
  {
    // 409 判定改成别的 code ⇒ 可见性门的 409 认不出来 ⇒ 应转红
    id: 'GT132',
    file: SCHEDULE_STORE,
    from: 'err instanceof ApiError && err.code === 409',
    to: 'err instanceof ApiError && err.code === 500'
  },
  {
    // gantt 本体的 catch 不再分流 409（直接落普通错误路径）⇒ 应转红
    // ⚠️ 锚点取**第一处**（fetchGantt 在文件里最靠前 ⇒ replace 只改它这一处）
    id: 'GT132',
    file: SCHEDULE_STORE,
    from: '      if (applyVersionBlocked(err, id)) {',
    to: '      if (false) {'
  },
  {
    // 页面提示位整个不渲染 ⇒ 用户看不到「这一版当前读不了」⇒ 应转红
    id: 'GT132',
    file: GANTT,
    from: 'v-if="versionBlockedNotice"',
    to: 'v-if="neverRendered"'
  },
  {
    // 「加载失败」不再让位（409 时同时出现「加载失败」与版本提示）⇒ 应转红
    id: 'GT132',
    file: GANTT,
    from: 'v-if="error && !versionBlocked"',
    to: 'v-if="error"'
  },
  /* ===== GT133：P05 任务清单 keyword 第四路（所属订单号）＋「所属订单号」列（2026-12-03） ===== */
  {
    // 带 keyword 的超时退回 30s ⇒ 后端 9～10s 的正常响应被前端掐成「超时」⇒ 应转红
    id: 'GT133',
    file: SCHEDULE_API,
    from: 'timeout: opts.keyword?.trim() ? 60_000 : 30_000,',
    to: 'timeout: 30_000,'
  },
  {
    // 搜索框退回三路（用户看不到「所属订单号」可搜）⇒ 应转红
    id: 'GT133',
    file: GANTT,
    from: 'placeholder="物料编码 / 物料名称 / 任务号 / 所属订单号"',
    to: 'placeholder="物料编码 / 物料名称 / 任务号"'
  },
  {
    // ⚠️ 「所属订单号」列改读 rootOrderNo ⇒ 与「顶层订单号」混显（两个不同的数被混成一个）⇒ 应转红
    id: 'GT133',
    file: GANTT,
    from: '<code v-if="row.orderNo" class="code-tag">{{ row.orderNo }}</code>',
    to: '<code v-if="row.rootOrderNo" class="code-tag">{{ row.rootOrderNo }}</code>'
  },
  {
    // 关键词本地复核退回「按本地字段逐行丢行」⇒ 后端第四路（所属订单号）命中的行被清空＝假故障 ⇒ 应转红
    id: 'GT133',
    file: GANTT,
    from: '    if (kw !== taskListLoadedKeyword.value.trim().toLowerCase()) return false',
    to: "    if (kw && !`${r.materialCode ?? ''} ${r.materialName ?? ''} ${r.taskNo ?? ''}`.toLowerCase().includes(kw)) return false"
  },
  {
    // store 不再记录「这批行是按哪个关键词取回来的」⇒ 页面永远判成「不是当前关键词」⇒ 一行都不出 ⇒ 应转红
    id: 'GT133',
    file: SCHEDULE_STORE,
    from: "taskListLoadedKeyword.value = request.keyword ?? ''",
    to: "taskListLoadedKeyword.value = ''"
  },
  {
    // 人工泳道标签退回旧的一条「未分配资源」⇒ 应转红
    id: 'GT122',
    file: GANTT,
    from: "      label: laneLabel('人工', v.dept),",
    to: "      label: '未分配资源 | 无指定设备',"
  },
  {
    // 任务归组不再区分人工（全部丢进 lane-unassigned）⇒ 应转红
    // ⚠️ 2026-12-03：人工槽改按**槽**成行（P04 H3）⇒ 锚点跟着改
    //   （旧锚点早就不在代码里 ⇒ 变异是空操作 ⇒ 自证假绿）
    id: 'GT122',
    file: GANTT,
    from: '      return isLaborTask(task) ? laborTaskLaneId(task, resourceMap) : UNASSIGNED_LANE_ID',
    to: '      return UNASSIGNED_LANE_ID'
  },
  {
    // 人工泳道 id 不再按部门 ⇒ 应转红
    id: 'GT122',
    file: GANTT,
    from: '  return `lane-manual-${t.productionDepartmentId ?? 0}`',
    to: '  return UNASSIGNED_LANE_ID'
  },
  {
    // 部门 lookup 只取 200（287 个部门里 87 个拿不到工厂名）⇒ 应转红
    id: 'GT122',
    file: GANTT,
    from: 'departmentLookupApi.listDepartments(500)',
    to: 'departmentLookupApi.listDepartments(200)'
  },
  {
    // 部门 lookup 默认值被改成别的 ⇒ 应转红
    id: 'GT122',
    file: 'src/api/aps-v1/departmentLookup.ts',
    from: 'async listDepartments(limit = 200)',
    to: 'async listDepartments(limit = 100)'
  },
  {
    // 阶段维度不再回落到任务自带 stageCode ⇒ 人工任务全进「未配置」⇒ 应转红
    id: 'GT122',
    file: GANTT,
    from: '  return t.stageCode?.trim() || DIM_UNCONFIGURED_LABEL',
    to: '  return DIM_UNCONFIGURED_LABEL'
  },
  {
    // 泳道行顺序不再按任务流首现序（人工重新置顶的旧规则回归）⇒ 应转红
    id: 'GT66',
    file: GANTT,
    from: '    return [...rows, ...laborRows].sort(',
    to: '    return [...rows, ...laborRows].slice().sort('
  },

  {
    // 空泳道「开始」改回 formatDate(undefined) ⇒ 显示假时间 ⇒ 应转红
    id: 'GT122',
    file: GANTT,
    from: "      startText: spanStart ? formatDate(spanStart) : '',",
    to: '      startText: formatDate(spanStart),'
  },
  {
    // 开始列改回受 dhtmlx 日期模板控制 ⇒ 空值会被兜底成当前时间 ⇒ 应转红
    id: 'GT122',
    file: DHX,
    from: "      name: 'startText',",
    to: "      name: 'start_date',"
  },
  {
    // 设备泳道不再限定「已加载资源」⇒ 全量资源铺出大片空泳道 ⇒ 应转红
    id: 'GT66',
    file: GANTT,
    from: '      .filter((r) => loadedResourceIds.has(r.resourceId))\n',
    to: ''
  },

  /* ===== GT123：分组维度不再提供「按 Domain」（2026-11-06）===== */
  {
    // 下拉重新放出「按 Domain」⇒ 单域版本下恒一条泳道 ⇒ 应转红
    id: 'GT123',
    file: GANTT,
    from: "{ value: 'stage', label: '按阶段' }",
    to: "{ value: 'domain', label: '按 Domain' }"
  },

  /* ===== GT97：模板用到的 El* 组件必须 import 过 ===== */
  {
    // 漏 import ElCheckbox ⇒ 控件在页面里静默不渲染（2026-11-03 headless 实抓的真缺陷）⇒ 应转红
    id: 'GT97',
    file: GANTT,
    from: '  ElCheckbox,\n',
    to: ''
  },
  {
    // 漏 import ElDatePicker ⇒ 任务清单「自选时间窗」的日期选择器静默不渲染（2026-11-21 实查）⇒ 应转红
    id: 'GT97',
    file: GANTT,
    from: '  ElDatePicker,\n',
    to: ''
  },

  /* ===== GT128：P04 三种组织方式按稿命名并置顶 +「按部门定位」筛选 + 常驻计数 ===== */
  {
    // ⚠️ 2026-12-03：档名去掉末段「→任务」/「→时间顺序」（用户批注）
    //   ⇒ 把末段**加回去** ⇒ 现场又看到冗长的「→任务」 ⇒ 应转红
    id: 'GT128',
    file: GANTT,
    from: "{ value: 'orderChain', label: '按根订单→阶段→部门' },",
    to: "{ value: 'orderChain', label: '按根订单→阶段→部门→任务' },"
  },
  {
    // 三种之一被改名（不按稿原句）⇒ 现场在下拉里认不出稿点名的组织方式 ⇒ 应转红
    id: 'GT128',
    file: GANTT,
    from: "{ value: 'resource', label: '按资源' },",
    to: "{ value: 'resource', label: '按资源→时间顺序' },"
  },
  {
    // 三种没置顶（补充视角排到前面）⇒ 应转红
    id: 'GT128',
    file: GANTT,
    from: "{ value: 'orderChain', label: '按根订单→阶段→部门' },",
    to: "{ value: 'stage', label: '按阶段' },\n  { value: 'orderChain', label: '按根订单→阶段→部门' },"
  },
  {
    // 「按部门定位」控件在但不进 filteredTasks ⇒ 点了没反应 ⇒ 应转红
    id: 'GT128',
    file: GANTT,
    from: '  if (departmentFilter.value.length > 0) {',
    to: ''
  },
  {
    // 常驻计数被摘 ⇒ M > N 时用户不知道还有没加载进来的 ⇒ 应转红
    id: 'GT128',
    file: GANTT,
    from: '命中 {{ filteredTasks.length }} 条 / 已加载 {{ loadedTaskCount }} 条',
    to: '命中 {{ filteredTasks.length }} 条'
  },

  /* ===== GT129：共享 Task 的跨订单份额在甘特上解释（不重复占资源 + 缺键不断言） ===== */
  {
    // 缺键/空数组不再挡住（`if (share)`）⇒ 空数组会被写成「本工序由 0 个订单共担」⇒ 应转红
    id: 'GT129',
    file: GANTT,
    from: 'if (share && share.length > 0) {',
    to: 'if (share) {'
  },
  {
    // 替后端断言「本任务只有一个订单」（`taskShare` 缺键 ≠ 单订单）⇒ 应转红
    id: 'GT129',
    file: GANTT,
    from: 'if (share && share.length > 0) {',
    to: "if (share && share.length > 0) {\n    lines.push('本任务只有一个订单')"
  },
  {
    // 泳道行名不再标「共担 N 条」⇒ 稿要求的份额解释在甘特上落空 ⇒ 应转红
    id: 'GT129',
    file: GANTT,
    from: '共担 ${o.sharedCount} 条',
    to: ''
  },
  {
    // 共担订单也各建一条泳道 ⇒ 同一条工序重复占资源 ⇒ 应转红
    id: 'GT129',
    file: GANTT,
    from: 'if (t.taskShare && t.taskShare.length > 1) o.sharedCount++',
    to: "if (t.taskShare && t.taskShare.length > 1) { o.sharedCount++; orders.set('lane-oc-shared-' + t.taskShare[1].orderNo, o) }"
  }
]

function run() {
  const r = spawnSync('node', ['scripts/verify-acceptance.mjs'], {
    cwd: ROOT,
    env: { ...process.env, GROUP: 'gantt' },
    encoding: 'utf8'
  })
  return (r.stdout || '') + (r.stderr || '')
}

let allOk = true
for (const c of cases) {
  const p = join(ROOT, c.file)
  const orig = readFileSync(p, 'utf8')
  const eol = orig.includes('\r\n') ? '\r\n' : '\n'
  const from = c.from.split('\n').join(eol)
  const to = c.to.split('\n').join(eol)
  if (!orig.includes(from)) {
    console.log(`${c.id} (${c.file}): MISSING-MUTATION-ANCHOR — ${c.from.slice(0, 60)}`)
    allOk = false
    continue
  }
  writeFileSync(p, c.all ? orig.split(from).join(to) : orig.replace(from, to), 'utf8')
  let out = ''
  try {
    out = run()
  } finally {
    writeFileSync(p, orig, 'utf8')
  }
  const mine = out.split('\n').filter((l) => l.includes(c.id + ' 静态'))
  const red = mine.some((l) => l.includes('❌'))
  const others = out
    .split('\n')
    .filter(
      (l) => l.includes('❌') && !mine.includes(l) && !l.includes('失败：') && !l.includes('结果')
    )
    .map((l) => l.trim().slice(0, 40))
  console.log(
    `${c.id}: ${red ? 'RED ✅' : 'STILL-GREEN ❌'} | 其它红项=${others.length ? others.join(' / ') : '无'}`
  )
  if (!red) allOk = false
}
console.log(allOk ? '\n自证通过：每条都能被打红' : '\n自证未通过')
process.exit(allOk ? 0 : 1)
