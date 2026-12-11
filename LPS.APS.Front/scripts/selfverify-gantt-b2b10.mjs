/**
 * APS V1 4号位 — 甘特页 B2/B10/B5/B6-B8 前端收口探针反向破坏自证（2026-11-05）
 *
 * 背景：5号位 2026-11-05 回执《甘特冻结核对 B1 至 B11 逐条答复》——四项已落码，
 *   前端据回执改了 6 处：类型层加 5 个键、详情加 MES 工单号/下发状态、关键路径改三态、
 *   版本悬停补 B10 三键、撤 B6/B7/B8 三个展示位、清单与 CSV 加两列。
 *   新增/改写静态探针：GT85 / GT109 / GT111 / GT113 / GT114 / GT115 / GT116（GT06 守卫项同步收窄）。
 *
 * 用法：node scripts/selfverify-gantt-b2b10.mjs
 *   逐条改坏 ⇒ 对应 GT 必须转红 ⇒ 再还原。探针假绿比没探针更坏。
 *
 * 纪律同 selfverify-gantt-a-group.mjs：
 *   ① 变异锚点必须命中代码处（MISSING-MUTATION-ANCHOR = 这一条没验过）
 *   ② 一个 id 下有多行断言 ⇒ 判红看该 id 的所有行
 *   ③ 被搜字面量必须**彻底消失**（改名要改到调用形一起断，不能只加后缀）
 *   ④ 字面量出现多次时要一次全改（all）
 *
 * 2026-11-19：随 5号位《复函V…》§二 R3″（双键名过渡期）落地同步修锚点：
 *   · GT113 类型层 `mesWorkOrderNo?: string`（2 处）/`dataCutoffTime?: IsoDateTime`（3 处）
 *     ⇒ 改 `all: true`（否则残留处仍满足判据 ⇒ 假绿）；
 *   · GT85/GT113/GT116/GT111 四条锚点随代码改版同步（列名「MES下发状态」、份额读面换 A5
 *     `shares[]`、U14 注释为现锚点）；
 *   · **新增基线红线**：判据在基线即红时，它对任何变异都会「看起来红了」⇒ 变异不构成自证
 *     ⇒ 本脚本先跑一次基线，把这类 id 标 BASELINE-RED 并跳过变异（不报假绿）。
 *
 * 2026-11-19（依据 5号位 2026-11-19《复函R3三键全收录…》§二 **V1.1 映射表三键版**）：
 *   · **新增 GT127 五条变异**（键③ = P11 批次工序行 `dispatchStatus`，**行驱动、语义差一拍**）：
 *     ①P11 列退回裸英文码 ②P11 列套用键①②的「不在下发队列」分类文案
 *     ③P11 列把缺键解释成「未下发」 ④类型层缺键语义登记被抹掉（`all: true`，字面量 2 处）
 *     ⑤键③被提前改名成 `mesDispatchStatus`（V1.1 破坏窗未核准 ⇒ 不得改）。
 *   · GT113 的「缺键中性」判据本轮**收紧**为「键①②同一句『不在下发队列』」，
 *     既有那条 `不在下发队列 → 没有下发记录`（all）的变异现同时覆盖抽屉/清单列/CSV 三处落点。
 */
import { readFileSync, writeFileSync } from 'node:fs'
import { spawnSync } from 'node:child_process'
import { dirname, join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const ROOT = resolve(dirname(fileURLToPath(import.meta.url)), '..')

const GANTT = 'src/views/Aps/Gantt.vue'
const SCHEDULE_TYPES = 'src/api/aps-v1/types/schedule.ts'
const MES_TYPES = 'src/api/aps-v1/types/mes.ts'
const COMMON_TYPES = 'src/api/aps-v1/types/common.ts'
const MOCK = 'src/api/aps-v1/__mocks__/fixtures.ts'

const cases = [
  /* ===== GT113：MES 工单号 / 下发状态（详情 + 清单 + CSV 三处同源）===== */
  {
    // 类型层去掉工单号键 ⇒ 应转红
    //   ⚠️ `mesWorkOrderNo?: string` 在 schedule.ts 出现 **2 次**（甘特行 DTO + P05 清单 DTO）
    //     ⇒ 必须一次全改（all），否则第二处仍满足判据 ⇒ 假绿。
    id: 'GT113',
    file: SCHEDULE_TYPES,
    from: 'mesWorkOrderNo?: string',
    to: 'mesWorkOrderNoX?: string',
    all: true
  },
  {
    // 类型层去掉下发状态键 ⇒ 应转红
    id: 'GT113',
    file: SCHEDULE_TYPES,
    from: 'dispatchStatus?: string',
    to: 'dispatchStatusX?: string'
  },
  {
    // 详情抽屉不再读工单号 ⇒ 应转红
    // ⚠️ 2026-11-18：详情面板的工单号已改读 `detailRow`（P06 详情行），
    //   原锚点 `selectedTask.mesWorkOrderNo` 已不存在（锚点缺失＝这条没验过）⇒ 同步为现锚点。
    id: 'GT113',
    file: GANTT,
    from: 'detailRow?.mesWorkOrderNo',
    to: 'detailRow?.mesWorkOrderNoX',
    all: true
  },
  {
    // 详情抽屉不再读下发状态 ⇒ 应转红
    id: 'GT113',
    file: GANTT,
    from: 'selectedTask.dispatchStatus',
    to: 'selectedTask.dispatchStatusX',
    all: true
  },
  {
    // 任务清单不再显示工单号列 ⇒ 应转红
    id: 'GT113',
    file: GANTT,
    from: 'row.mesWorkOrderNo',
    to: 'row.mesWorkOrderNoX',
    all: true
  },
  {
    // 任务清单不再读 **P05 位键** `mesDispatchStatus`（双键过渡期的终名）⇒ 应转红
    id: 'GT113',
    file: GANTT,
    from: 'row.mesDispatchStatus',
    to: 'row.mesDispatchStatusX',
    all: true
  },
  {
    // 详情退回显示**裸英文码**（不走共享词典）⇒ 应转红
    //   （同一权威位在甘特位/P05 位/P11 位三处显示必须一致）
    id: 'GT113',
    file: GANTT,
    from: 'mesDispatchStatusLabel(selectedTask.dispatchStatus)',
    to: 'selectedTask.dispatchStatus'
  },
  {
    // 把导出列常量加回来（导出已于 2026-12-04 撤除 ⇒ 不得复活）⇒ 应转红
    //   ⚠️ 原锚点（CSV 表头里的「MES工单号」列）随导出代码一起撤了 ⇒ 重锚到脚本区
    id: 'GT113',
    file: GANTT,
    from: '/* ===== 多维度切换（U01',
    to: "const EXPORT_COLUMNS = ['MES工单号'] as const\n\n/* ===== 多维度切换（U01"
  },
  {
    // 缺键文案从中性「不在下发队列」改成断言式 ⇒ 应转红
    //   （⚠️ 原锚点「未建单」已随文案改版消失 ⇒ 同步为现锚点）
    id: 'GT113',
    file: GANTT,
    from: '不在下发队列',
    to: '没有下发记录',
    all: true
  },

  /* ===== GT114：关键路径三态 ===== */
  {
    // 退回「二值 + 缺省 '-'」写法（未判定被当成不是关键路径）⇒ 应转红
    id: 'GT114',
    file: GANTT,
    from: 'selectedTask.isCriticalPath === true',
    to: 'selectedTask.isCriticalPath'
  },
  {
    // 「判定为否」分支被摘掉 ⇒ 应转红
    id: 'GT114',
    file: GANTT,
    from: 'selectedTask.isCriticalPath === false',
    to: 'selectedTask.isCriticalPathX === false'
  },
  {
    // 三态文案「未判定」被改掉 ⇒ 应转红
    id: 'GT114',
    file: GANTT,
    from: '未判定',
    to: '未知',
    all: true
  },

  /* ===== GT115：类型层新增键齐全 ===== */
  {
    // 版本三键少一个 ⇒ 应转红
    //   ⚠️ `dataCutoffTime?: IsoDateTime` 在 schedule.ts 出现 **3 次**
    //     ⇒ 必须一次全改（all），否则残留处仍满足判据 ⇒ 假绿。
    id: 'GT115',
    file: SCHEDULE_TYPES,
    from: 'dataCutoffTime?: IsoDateTime',
    to: 'dataCutoffTimeX?: IsoDateTime',
    all: true
  },
  {
    // 触发方式键被改名 ⇒ 应转红
    id: 'GT115',
    file: SCHEDULE_TYPES,
    from: 'runType?: string',
    to: 'runTypeX?: string'
  },

  /* ===== GT116：B6/B7/B8/B4 四个展示位不得复活 ===== */
  {
    // 数量-时间拆分展示位复活（代码里重新读 taskSegments）⇒ 应转红
    id: 'GT116',
    file: GANTT,
    from: 'shareCount: t.taskShare?.length ?? 1,',
    to: 'shareCount: t.taskShare?.length ?? 1,\n      taskSegments: t.taskSegments,'
  },
  {
    // 事实类型展示位复活（重新用 factType + 中文映射表）⇒ 应转红
    id: 'GT116',
    file: GANTT,
    from: 'shareCount: t.taskShare?.length ?? 1,',
    to: 'shareCount: t.taskShare?.length ?? 1,\n      factTypeLabel: FACT_TYPE_LABELS,'
  },
  {
    // 公共码表里把已删的 FACT_TYPE_LABELS 加回来 ⇒ 应转红
    id: 'GT116',
    file: COMMON_TYPES,
    from: 'export type FactType =',
    to: "export const FACT_TYPE_LABELS: Record<FactType, string> = { FACT: '事实' }\nexport type FactType ="
  },
  {
    // 上游 Stage 阻挡展示位复活 ⇒ 应转红
    id: 'GT116',
    file: GANTT,
    from: 'shareCount: t.taskShare?.length ?? 1,',
    to: 'shareCount: t.taskShare?.length ?? 1,\n      upstreamStageBlocked: t.upstreamStageBlocked,'
  },
  {
    // 跨 Domain 阻挡展示位复活（B4：后端 V1 不做、恒缺键 ⇒ 展示位不得复活）⇒ 应转红
    //   ⚠️ 2026-11-19：原锚点 `<!-- U04：TaskShare 一个 Task 承接多 Order -->` 已随
    //     11-17 份额改读 A5 `shares[]` 消失 ⇒ 同步为现锚点（U14「展示位已撤」注释）。
    id: 'GT116',
    file: GANTT,
    from: '<!-- U14：跨 Domain 共享设备阻挡 —— 展示位已撤（B4）。',
    to:
      '<ElAlert v-if="selectedTask.crossDomainBlocked" type="error" :closable="false">\n                    <template #title>外排程域共享设备阻挡</template>\n                  </ElAlert>\n\n                  <!-- U14：跨 Domain 共享设备阻挡 —— 展示位已撤（B4）。'
  },
  {
    // 跨域阻挡的死样式被加回来 ⇒ 应转红
    id: 'GT116',
    file: GANTT,
    from: '/* U04：TaskShare */',
    to: '.u14-alert {\n  margin-top: 4px;\n}\n\n/* U04：TaskShare */'
  },
  {
    // 样式死代码被加回来 ⇒ 应转红
    id: 'GT116',
    file: GANTT,
    from: '/* Section 16：MES 下发资格 */',
    to: '.segment-section {\n  padding: 12px;\n}\n\n/* Section 16：MES 下发资格 */'
  },
  {
    // mock 又开始造 B8 的数（mock 必须与真实契约同形）⇒ 应转红
    id: 'GT116',
    file: MOCK,
    from: '      mesWorkOrderNo: i % 5 === 0 ?',
    to: '      taskSegments: undefined,\n      mesWorkOrderNo: i % 5 === 0 ?'
  },
  {
    // mock 又开始造 B4 跨域阻挡（真实后端恒缺键）⇒ 应转红
    id: 'GT116',
    file: MOCK,
    from: '      mesWorkOrderNo: i % 5 === 0 ?',
    to: '      crossDomainBlocked: true,\n      mesWorkOrderNo: i % 5 === 0 ?'
  },
  {
    // mock 又开始造 B7 事实类型（真实后端恒缺键）⇒ 应转红
    id: 'GT116',
    file: MOCK,
    from: '      mesWorkOrderNo: i % 5 === 0 ?',
    to: "      factType: 'FACT',\n      mesWorkOrderNo: i % 5 === 0 ?"
  },
  {
    // mock 又开始造 B8 上游 Stage 阻挡（真实后端恒缺键）⇒ 应转红
    id: 'GT116',
    file: MOCK,
    from: '      mesWorkOrderNo: i % 5 === 0 ?',
    to: '      upstreamStageBlocked: true,\n      mesWorkOrderNo: i % 5 === 0 ?'
  },

  /* ===== GT85：导出入口不得复活（2026-12-04 导出撤除后的反向锁）===== */
  {
    // 「导出本页」按钮塞回任务清单页头 ⇒ 应转红
    //   ⚠️ 原两条变异（CSV 里混进未接入列 / 摘掉下发状态列）随导出代码一起撤了
    id: 'GT85',
    file: GANTT,
    from: '      <div class="task-list-head">\n',
    to:
      '      <div class="task-list-head">\n' +
      '        <ElButton size="small" plain @click="exportTaskList">导出本页</ElButton>\n'
  },

  /* ===== GT109：版本项悬停（B10 三键 + 不新增元信息条）===== */
  {
    // 悬停不再带触发来源 ⇒ 应转红
    id: 'GT109',
    file: GANTT,
    from: "`触发来源：${v.triggeredBy || '未提供'}`,",
    to: "`触发来源：未提供`,"
  },
  {
    // 悬停不再带数据截止时间 ⇒ 应转红
    id: 'GT109',
    file: GANTT,
    from: "`数据截止时间：${v.dataCutoffTime ? formatUtcDateTimeSec(v.dataCutoffTime) : '未提供'}`,",
    to: "`数据截止时间：未提供`,"
  },
  {
    // 把数据截止时间提升成页面可见行（元信息条）⇒ 应转红
    id: 'GT109',
    file: GANTT,
    from: '<ElDescriptionsItem label="关键路径">',
    to: '<ElDescriptionsItem label="数据截止时间">\n                      数据截止时间\n                    </ElDescriptionsItem>\n                    <ElDescriptionsItem label="关键路径">'
  },

  /* ===== GT111：TaskShare 中性文案 / TaskSegments 展示位已撤 ===== */
  {
    // TaskShare 缺数据改成断言式文案 ⇒ 应转红
    //   ⚠️ 2026-11-19：份额读面 11-17 起换 A5 `shares[]`，中性文案随之从
    //     「未提供订单份额数据（TaskShare）」改写为「未提供订单份额数据」⇒ 同步为现锚点。
    id: 'GT111',
    file: GANTT,
    from: '未提供订单份额数据',
    to: '单 Order 任务'
  },
  {
    // TaskSegments 中性占位又被加回来（展示位复活）⇒ 应转红
    id: 'GT111',
    file: GANTT,
    from: '<!-- Section 十二 / U20：设备故障影响',
    to:
      '<div class="segment-section">未提供数量-时间拆分数据（TaskSegments）</div>\n                  <!-- Section 十二 / U20：设备故障影响'
  },

  /* ===== GT117：delayReasons 行级 objectType（5号位 2026-11-05 Q2-a 放宽落码）===== */
  {
    // 类型层去掉 objectType 可选键 ⇒ 应转红
    id: 'GT117',
    file: SCHEDULE_TYPES,
    from: "objectType?: 'TASK' | 'ORDER'",
    to: "objectTypeX?: 'TASK' | 'ORDER'"
  },
  {
    // 抽屉三处「订单级」标签全摘掉 ⇒ 应转红
    id: 'GT117',
    file: GANTT,
    from: 'v-if="r.objectType === \'ORDER\'"',
    to: 'v-if="false"',
    all: true
  },
  {
    // mock 不再造订单级事实（与真契约不同形）⇒ 应转红
    id: 'GT117',
    file: MOCK,
    from: "objectType: 'ORDER',",
    to: "objectTypeX: 'ORDER',"
  },
  {
    // mock 的 4 条任务级事实键全摘 ⇒ 应转红
    id: 'GT117',
    file: MOCK,
    from: "objectType: 'TASK',",
    to: "objectTypeX: 'TASK',",
    all: true
  },

  /* ===== GT127：键③（P11 批次工序行 `dispatchStatus`）行驱动、语义差一拍 =====
   * 依据：5号位 2026-11-19 复函 §二 V1.1 映射表（三键版）键③ + 护栏语义表 r14286 第 19 行。
   * 键③ 与键①②**差一拍**：行在则值必在；「缺键」＝该行不在本批列表
   *   ⇒ 前端**按行渲染**，**不把①②的分类文案（「不在下发队列」）套到③上**。
   */
  {
    // P11 列退回显示裸英文码（不走共享词典）⇒ 应转红
    id: 'GT127',
    file: GANTT,
    from: 'mesDispatchStatusLabel(op.dispatchStatus)',
    to: 'op.dispatchStatus'
  },
  {
    // P11 列套用键①②的分类文案「不在下发队列」⇒ 应转红
    //   （否则把「行不存在」与「行在但未下发」混成一类）
    id: 'GT127',
    file: GANTT,
    from: '{{ mesDispatchStatusLabel(op.dispatchStatus) }}',
    to: "{{ op.dispatchStatus ? mesDispatchStatusLabel(op.dispatchStatus) : '不在下发队列' }}"
  },
  {
    // P11 列把缺键解释成「未下发」（断言式状态）⇒ 应转红
    id: 'GT127',
    file: GANTT,
    from: '{{ mesDispatchStatusLabel(op.dispatchStatus) }}',
    to: "{{ op.dispatchStatus ? mesDispatchStatusLabel(op.dispatchStatus) : '未下发' }}"
  },
  {
    // 类型层缺键语义登记被抹掉（不再写「该行不在本批列表」）⇒ 应转红
    //   ⚠️ 该字面量在 mes.ts 出现 **2 处**（文件头变更日志 + DTO 缺键语义注）
    //     ⇒ 必须一次全改（all），否则残留处仍满足判据 ⇒ 假绿。
    id: 'GT127',
    file: MES_TYPES,
    from: '该行不在本批列表',
    to: '该行没有',
    all: true
  },
  {
    // 键③被**提前改名**成 `mesDispatchStatus`（V1.1 破坏窗未核准 ⇒ 不得改）⇒ 应转红
    id: 'GT127',
    file: GANTT,
    from: 'op.dispatchStatus',
    to: 'op.mesDispatchStatus'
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

/**
 * 基线先跑一次，算出**基线即红**的判据 id。
 *
 * ⚠️ 为什么必须查基线：判据本身在基线就红的话，它对**任何**变异都会「看起来红了」
 *   ⇒ 该条变异不构成自证（这正是「假绿」的一种）。
 *   这类条不跑变异，直接报 BASELINE-RED ⇒ 先修判据，再回来自证。
 */
const baselineOut = run()
const baselineRedIds = new Set(
  baselineOut
    .split('\n')
    .filter((l) => l.includes('❌'))
    .map((l) => (l.match(/GT\d+/) || [])[0])
    .filter(Boolean)
)
if (baselineRedIds.size) {
  console.log(`⚠️ 基线即红的判据（变异对它们不构成自证）：${[...baselineRedIds].join(', ')}\n`)
}

let allOk = true
for (const c of cases) {
  if (baselineRedIds.has(c.id)) {
    console.log(`${c.id}: BASELINE-RED ⚠️（该判据基线即红 ⇒ 本条变异不构成自证，先修判据）`)
    allOk = false
    continue
  }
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
    .filter((l) => l.includes('❌') && !mine.includes(l) && !l.includes('失败：') && !l.includes('结果'))
    .map((l) => l.trim().slice(0, 40))
  console.log(
    `${c.id}: ${red ? 'RED ✅' : 'STILL-GREEN ❌'} | 其它红项=${others.length ? others.join(' / ') : '无'}`
  )
  if (!red) allOk = false
}
console.log(allOk ? '\n自证通过：每条都能被打红' : '\n自证未通过')
process.exit(allOk ? 0 : 1)
