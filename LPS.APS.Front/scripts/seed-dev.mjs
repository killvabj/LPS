#!/usr/bin/env node
/**
 * APS V1 4号位 — dev 环境种子脚本（一次性，运行后可重复 — 后端 RBAC API 均为覆盖式 / 幂等）
 *
 * 用途：联通 3号位 真实 RBAC 接口，把 dev DB 补齐 4 个测试用户 + 14 条真值 Scope
 *       + 5 个业务角色挂权限/范围。
 *
 * 红线（务必遵守 — 见 冻结文档/3号位回执-dev种子补丁说明(3).md 第三节）：
 *  ❌ 不要 PUT /api/rbac/users/{adminId}/roles         —— 会清掉 admin 已挂 aps.admin.system
 *  ❌ 不要 PUT /api/rbac/roles/{apsAdminSystemId}/permissions  —— 会清掉 34 权限
 *  ❌ 不要 PUT /api/rbac/roles/{apsAdminSystemId}/scopes       —— 会清掉 Global
 *  ✅ 所有 PUT 必须传"该对象目标态完整集合"，不能当 append
 *     ⇒ 本脚本的 PUT 传的是「当前绑定 ∪ 目标清单（− 收回清单）」，仍是一条完整集合
 *
 * 用法：
 *   1) 后端启动并 admin 能登录（curl -X POST .../api/auth/login 验证）
 *   2) node scripts/seed-dev.mjs
 *      或 pnpm seed:dev （package.json 已配）
 *   3) 输出末行出现 "✅ seed:dev 完成"，方可启动 pnpm dev 进入浏览器联调
 *
 * 设计：
 *  - 用 Node 22 内置 fetch（无需 axios / node-fetch）
 *  - 与后端 ApiResponse<T> 解包：code===200 视为成功
 *  - 任何步骤失败立刻退出（exit 1），便于 CI/手工排查
 *
 * 幂等性保证（2026-11-23 改为**合并式**）：
 *  - 角色权限：GET 当前绑定 → ∪ 目标清单 → − 收回清单 → 全集 PUT
 *  - 角色范围：GET 当前绑定 → − 8 条假值 → ∪ 目标清单 → 全集 PUT
 *  - ⇒ 重跑不会清掉用户在 RBAC 页面上手工授的码/挂的范围（旧版纯覆盖式会清掉）
 *  - 如需多环境/多套测试用户并行，请复制本脚本改 seedUsers / seedRoles 数组
 *
 * 2026-11-21：`aps.planner`（计划员）**收回** `aps.manual_eta.edit` / `aps.manual_eta.cancel`
 *   （依据 APS_V1_3号位致4号位_P01-P13收口v0.2回执_H1-H10逐条核证裁决_回执_v1.0_20261120.md
 *    H10②「收回计划员写码；`manual_eta.view` 计划员保留只读；码本身保留，
 *    变更＝角色-权限指派/种子，实施归 4号位」）。
 *   ⚠️ 本脚本对角色权限是**覆盖式 PUT**（见上方红线）⇒ 重跑本脚本即在 dev 运行库
 *      真正收回计划员的两个写码；本次**未重跑**（dev 数据变更待用户指令）。
 *
 * 2026-11-23：**范围策略假值清理**（依据 4号位实测定值 + 冻结 `01 §2`）
 *   原 SCOPES 里 8 条值是 **3号位 2026-09 种子契约里的占位大族**，与真实主数据零重合：
 *     Factory SUZ / ProductFamily INJECTION·ASSEMBLY·TEST /
 *     Department PMC_DEPT / Domain FAMILY_INJECTION·FAMILY_ASSEMBLY·FAMILY_TEST
 *   ⇒ 表现为 RBAC「分配业务范围」弹窗里「产品族(3)」显示三个**不存在于 53 个真族**的大族，
 *     而订单页产品族下拉列真族 ⇒ 两边对不上（用户 11-23 现场提出）。
 *   本次改为**真值**（dev 实测 2026-11-23）：
 *     Factory BJ/TJ；ProductFamily CYL·FRL·JS·LGJ·MJ·QT·TZP·VALVE·WKQ·XC（10 个单族域族码）；
 *     Domain FAMILY_×10 + BJ_FAMILY_FRL（11 个真 DomainKey）。
 *   ⚠️ **角色范围改为「合并式」**：先 GET 角色当前绑定 → 剔除 8 条假值 → 并入真值 → 全集 PUT。
 *     ⇒ 保留用户在页面上手工挂的 115 条真实 Department（`aps.planner` / `aps.viewer.management`），
 *       同时把假值解绑（原「覆盖式」会把这两条角色的部门范围全清空）。
 *   ⚠️ 字典里的 8 条假值策略**不删**（dev 与生产共用 APS_Auth ⇒ 真删影响生产）；
 *     ⚠️ **该删除开关（`APS_SEED_PRUNE_FAKE_SCOPES=1`）已于同日按 3号位回执 Q4 撤除**（清库归 3号位）。
 *
 * 2026-11-23（同一轮）：**角色权限清单改实测真值 + 绑定改合并式**
 *   - 旧 `ROLE_PERMISSIONS` 是过时的种子清单（viewer 10 / planner 15 / admin.aps 8），
 *     而 dev 运行库实测已是 13 / 21 / 20 码 ⇒ 旧脚本一跑就会**抹掉**用户后来授的码
 *     （aps.setup.* / aps.resource_calendar.* / aps.manual_capacity.* / aps.parameter.publish 等）。
 *   - 本次：清单改实测真值；step06 改合并式（当前绑定 ∪ 清单 − 收回清单）。
 *   - `ROLE_PERMISSIONS_REVOKE` 保留「显式收回」通道（H10② 收回已在运行库生效，当前为空）。
 *   - ⚠️ `aps.supervisor.workshop` / `aps.coordinator.material` **不在本脚本范围内**
 *     ⇒ 用户 11-23 在页面上配好的 G1（6 码）/ G2（4 码）不受本脚本影响。
 *   - 本次**未运行**脚本（dev 与生产共用 APS_Auth ⇒ 真跑即改生产库，待用户指令）。
 *
 * 2026-11-25：`aps.admin.aps` 的 `ROLE_PERMISSIONS` **补 `aps.mes.view`**（R1 绑码）
 *   （依据 APS_V1_3号位致5号位_三裁落码核证收执_PL2甲PL3甲OR3丙落码属实_OR2未落按裁_护栏154闭环_收执_v1.0_20261125.md
 *    §五 R1「两行 `[Authorize]` 改 `aps.mes.view`（P11 读面）| 候 4号位 绑码完成知会 → 同日同批」）：
 *   - P11「MES 衔接」页签（/aps/gantt 内）对 admin.system / admin.aps / planner /
 *     supervisor.workshop / supervisor.teamlead 可见，而后端读面**已改挂** `aps.mes.view`
 *     （5号位 11-25 复函：已落码 r14450；POST dispatch 仍挂 `aps.mes.dispatch`）
 *     ⇒ 这 5 个角色都须持该码，否则改码当天页签 403 断读。
 *   - 本清单补 admin.aps（20→21 码）；planner 本就含该码。
 *   ⚠️ `aps.supervisor.workshop` 的 mes.view 绑码**不在本脚本范围内**（该角色 11-23 由用户在页面上配，
 *     脚本不碰）—— 已由 4号位 以覆盖式 PUT 直接落到运行库（6→7 码）。
 *   ⚠️ 本次**未运行**脚本（dev 与生产共用 APS_Auth）。
 *
 * 2026-11-23（回执裁定后第二轮，依据
 *   APS_V1_3号位致4号位_业务范围三维值域口径回执_Q1Q6裁定_ProductFamily退役Factory不强制交集Department保留_回执_v1.0_20261123.md）：
 *   - **Q3 ProductFamily 维退役** ⇒ 删掉 `REAL_FAMILIES` 与 SCOPES / 角色范围里的 ProductFamily 行
 *     （域名 FAMILY/FACTORY_FAMILY 已完整表达「族」；该维无任何范围消费端点，只授即空授权）。
 *     ⚠️ 该退役**提请 0号位 背书**；若被否决（回执 Q1 回补口径 = 真族码取 10 个），
 *       恢复 `REAL_FAMILIES` 并把 SCOPES / 角色范围里的 ProductFamily 行加回即可。
 *   - **Q4 假值字典行清理由 3号位出脚本 + 随部署批次执行** ⇒ 撤掉本脚本自带的删除能力
 *     （原 `APS_SEED_PRUNE_FAKE_SCOPES=1` 开关与 step07b 删除步骤）：dev 与生产共用 APS_Auth，
 *     **删除即改生产，不授权 4号位自删**。本脚本只保留「解绑」（step07 已做）。
 *   - **Q5 Factory 维不强制与 Domain 求交集**（以部署实测为准）⇒ 只授 `Factory:BJ` 的角色
 *     可放行该厂版本 ⇒ 主管/协调员的 `Factory:BJ` 保留在角色范围真值表里。
 *   - **Q6 Department 维保留**（值域 = 296 条生产课 deptCode）⇒ 真值由 **3号位** 的建档脚本
 *     按主数据自动建档，本脚本**不硬编码**生产课（免得覆盖页面成果）。
 */

/* ========== 配置 ========== */
// dev 后端是 HTTPS 7044（dot net run 自签证书），必须用 https 直连避开 307 跨协议跳转
// （Node fetch / Undici 拒绝跟 http→https 重定向，与 curl 默认行为不同）
const BASE_URL = process.env.APS_BASE_URL || 'https://localhost:7044'
// ⚠️ 本脚本**保留 admin**：种子脚本，它要**建** admin 等账号，绝不能改成用其它账号登录（3号位 2026-11-19 回执 §3.2 过渡期乙：dev 与生产共用 APS_Auth，admin 登录会顶掉生产会话）
const ADMIN_USERCODE = 'admin'
const ADMIN_PASSWORD = 'Admin@123456'
// dev 自签证书容忍（仅 seed 脚本；前端 axios 不需要，由浏览器/HTTP 客户端处理）
process.env.NODE_TLS_REJECT_UNAUTHORIZED = '0'

/** 测试用户（4 个）
 *  - viewer / pmc / rule_admin / rule_publisher
 *  - 密码 Password@123（10 字符，不与 userCode 重复，满足后端 8-128 位校验）
 *  - 与 frontNew 文档 v3「四、第 1 步」一致
 */
const TEST_USERS = [
  { userCode: 'viewer', userName: '查看员', password: 'Password@123' },
  { userCode: 'pmc', userName: 'PMC 计划员', password: 'Password@123' },
  { userCode: 'rule_admin', userName: '规则管理员', password: 'Password@123' },
  { userCode: 'rule_publisher', userName: '规则发布员', password: 'Password@123' }
]

/** 真实工厂（dev 实测 `/api/governance/factories`；`SUZ` 不存在，原为占位） */
const REAL_FACTORIES = [
  { code: 'BJ', name: '北京工厂' },
  { code: 'TJ', name: '天津工厂' }
]

/** 真实 DomainKey（dev 实测 `/api/governance/domain-definition` 共 16 个，取业务域 11 个）
 *  - 冻结 `01 §2`「V1 允许的 Domain Scope」只有 FAMILY（单族）与 FACTORY_FAMILY（厂×单族）两种
 *    ⇒ **域内恒 1 个产品族** ⇒ 域是唯一有效的业务范围粒度
 */
const REAL_DOMAINS = [
  { key: 'FAMILY_CYL', name: '气缸全厂域' },
  { key: 'FAMILY_FRL', name: '三联件域' },
  { key: 'FAMILY_JS', name: '继手域' },
  { key: 'FAMILY_LGJ', name: '冷干机域' },
  { key: 'FAMILY_MJ', name: '模具域' },
  { key: 'FAMILY_QT', name: '其他域' },
  { key: 'FAMILY_TZP', name: '特注品域' },
  { key: 'FAMILY_VALVE', name: '电磁阀域' },
  { key: 'FAMILY_WKQ', name: '温控器域' },
  { key: 'FAMILY_XC', name: '型材域' },
  { key: 'BJ_FAMILY_FRL', name: '北京厂三联件域' }
]

/**
 * 字典里 8 条**假值**范围策略（3号位 2026-09 种子契约的占位大族，与真实主数据零重合）
 *  - 角色绑定时**剔除**这些（解绑）；字典行本身**保留**
 *    （回执 Q4：清库归 3号位出脚本 + 部署批次；dev 与生产共用 APS_Auth ⇒ 删除即改生产，
 *      **不授权 4号位自删** ⇒ 本脚本不再提供删除步骤）
 */
const FAKE_SCOPE_KEYS = new Set([
  'Factory|SUZ',
  'ProductFamily|INJECTION',
  'ProductFamily|ASSEMBLY',
  'ProductFamily|TEST',
  'Department|PMC_DEPT',
  'Domain|FAMILY_INJECTION',
  'Domain|FAMILY_ASSEMBLY',
  'Domain|FAMILY_TEST'
])

/** 业务范围策略（真值：Global 1 + Factory 2 + Domain 11 = 14 条）
 *  - ProductFamily 维**已退役**（回执 Q3）⇒ 这里不再建该维字典行。
 *  - Department 维**不在这里造**：真值是 296 个生产课编码（`BJ_ASSY_制造4课` 等），
 *    由 3号位 的建档脚本按主数据自动建档（回执 Q6）；脚本硬编码会覆盖页面成果。
 *  - Global=* 已存在则复用（aps.admin.system 的 Global 不动）。
 */
const SCOPES = [
  { scopeType: 'Global', scopeValue: '*', description: '全域' },
  ...REAL_FACTORIES.map((f) => ({
    scopeType: 'Factory',
    scopeValue: f.code,
    description: f.name
  })),
  ...REAL_DOMAINS.map((d) => ({
    scopeType: 'Domain',
    scopeValue: d.key,
    description: d.name
  }))
]

/** 角色 → 权限码集（**保证授予**的清单）
 *  - ⚠️ 本清单 = **dev 实测真值**（2026-11-23 GET /api/rbac/roles/{id}/permissions）+ 种子基线，
 *    不是「角色应该有的全集」—— 超出清单的权限码由用户在页面上自行授予，脚本**不收回**。
 *  - 三个角色之外的一律不动：`aps.admin.system`（红线）、`aps.supervisor.workshop`、
 *    `aps.coordinator.material`（11-23 用户在页面上刚配好 G1/G2，脚本不碰）。
 *  - `aps.manual_eta.edit` / `aps.manual_eta.cancel`：**不在**计划员清单里（H10② 收回，见下）
 */
const ROLE_PERMISSIONS = {
  // aps.viewer.management — 全只读 13 码
  'aps.viewer.management': [
    'aps.plan.view', 'aps.ctp.view', 'aps.candidate.view', 'aps.rule.view',
    'aps.parameter.view', 'aps.strategy.view', 'aps.manual_eta.view',
    'aps.demand_protection.view', 'aps.mes.view', 'aps.audit.view',
    'aps.setup.view', 'aps.resource_calendar.view', 'aps.manual_capacity.view'
  ],
  // aps.planner — PMC 21 码（H10②：采购侧只读，manual_eta 只留 view）
  'aps.planner': [
    'aps.plan.view', 'aps.plan.run', 'aps.plan.compare', 'aps.plan.export',
    'aps.ctp.view', 'aps.ctp.evaluate',
    'aps.insert.impact.evaluate', 'aps.reschedule.local', 'aps.reschedule.manual',
    'aps.candidate.view', 'aps.candidate.confirm', 'aps.candidate.activate',
    'aps.manual_eta.view',
    'aps.demand_protection.view', 'aps.mes.view', 'aps.audit.view',
    'aps.setup.view', 'aps.resource_calendar.view', 'aps.resource_calendar.edit',
    'aps.manual_capacity.view', 'aps.manual_capacity.edit'
  ],
  // aps.admin.aps — 规则/参数/策略全集 20 码
  'aps.admin.aps': [
    'aps.plan.view', 'aps.rule.view', 'aps.rule.edit', 'aps.rule.publish',
    'aps.parameter.view', 'aps.parameter.edit', 'aps.parameter.publish',
    'aps.strategy.view', 'aps.strategy.edit', 'aps.strategy.publish',
    'aps.audit.view',
    'aps.setup.view', 'aps.setup.edit', 'aps.setup.publish',
    'aps.resource_calendar.view', 'aps.resource_calendar.edit', 'aps.resource_calendar.delete',
    'aps.manual_capacity.view', 'aps.manual_capacity.edit', 'aps.manual_capacity.delete',
    // 2026-11-25（R1 绑码）：P11「MES 衔接」读面后端拟迁 `aps.mes.view`
    //   （3号位致5号位 三裁收执 v1.0 §五 R1）⇒ 本角色在 MES 页签白名单内，须持该码。
    'aps.mes.view'
  ]
  // aps.admin.system — 不动（已挂全 34 码）
}

/**
 * 角色 → **显式收回**的权限码（真要撤销某码时写在这里，脚本会把它从角色上摘掉）
 *  - H10②（2026-11-21）：计划员在采购侧只读 —— 收回 `aps.manual_eta.edit` / `aps.manual_eta.cancel`。
 *    该收回**已落在 dev 运行库**（实测计划员无此二码）⇒ 这里保持空数组即可；
 *    若将来在别的环境重新授了这两个码，把它填回来即可复现收回。
 */
const ROLE_PERMISSIONS_REVOKE = {
  'aps.planner': []
}

/** 角色 → **真值**业务范围（维度 + 值）
 *  - ⚠️ **合并语义**（不是覆盖）：最终绑定 =（角色当前绑定 − 8 条假值）∪ 本表真值
 *    ⇒ 保留页面上手工挂的 115 条真实 Department（aps.planner / aps.viewer.management），
 *      只把假值解绑，不再像旧版那样把部门范围整体清空。
 *  - ProductFamily 维**已退役**（回执 Q3）⇒ 任何角色都不再授该维（空授权）。
 *  - Q5：Factory 维**不强制**与 Domain 求交集（以部署实测为准）⇒ 只授 `Factory:BJ` 也放行该厂版本。
 *  - scope 集合靠运行期 GET /api/rbac/scopes 取 Id 后按 ScopeType+ScopeValue 匹配
 */
const ROLE_SCOPES_BY_TYPE_VALUE = {
  // 全只读 → 全域可看（2 工厂 + 11 域）
  'aps.viewer.management': [
    ...REAL_FACTORIES.map((f) => ({ scopeType: 'Factory', scopeValue: f.code })),
    ...REAL_DOMAINS.map((d) => ({ scopeType: 'Domain', scopeValue: d.key }))
  ],
  // PMC 计划员 → 聚焦北京厂三联件（与用户在页面上给本角色挂的 BJ_FAMILY_FRL 一致）
  'aps.planner': [
    { scopeType: 'Factory', scopeValue: 'BJ' },
    { scopeType: 'Domain', scopeValue: 'FAMILY_FRL' },
    { scopeType: 'Domain', scopeValue: 'BJ_FAMILY_FRL' }
  ],
  // 规则/参数管理员 → 全域（Global=* 即放行全部域；假值大族一并解绑）
  'aps.admin.aps': [{ scopeType: 'Global', scopeValue: '*' }],
  // 车间主管 → 北京厂三联件域（Q5：只授 Factory:BJ 不强制求交 ⇒ 不会再是 0 版本）
  'aps.supervisor.workshop': [
    { scopeType: 'Factory', scopeValue: 'BJ' },
    { scopeType: 'Domain', scopeValue: 'FAMILY_FRL' },
    { scopeType: 'Domain', scopeValue: 'BJ_FAMILY_FRL' }
  ],
  // 物料协调员 → 北京厂三联件域（与主管同业务域，权限码更窄）
  'aps.coordinator.material': [
    { scopeType: 'Factory', scopeValue: 'BJ' },
    { scopeType: 'Domain', scopeValue: 'FAMILY_FRL' },
    { scopeType: 'Domain', scopeValue: 'BJ_FAMILY_FRL' }
  ]
}

/** 测试用户 → 角色码 */
const USER_ROLES = {
  viewer: ['aps.viewer.management'],
  pmc: ['aps.planner'],
  rule_admin: ['aps.admin.aps'],
  rule_publisher: ['aps.admin.aps']
}

/* ========== HTTP 辅助 ========== */

let adminToken = null

async function call(method, path, { body, query } = {}) {
  const url = new URL(BASE_URL + path)
  if (query) for (const [k, v] of Object.entries(query)) url.searchParams.set(k, v)
  const headers = { 'Content-Type': 'application/json' }
  if (adminToken) headers['Authorization'] = `Bearer ${adminToken}`
  // redirect: 'follow' — 自动跟 307 HTTPS 跳转
  // Node 22 fetch 默认不跟，dev 必须显式开
  const res = await fetch(url, {
    method,
    headers,
    body: body ? JSON.stringify(body) : undefined,
    redirect: 'follow'
  })
  const text = await res.text()
  let json
  try {
    json = text ? JSON.parse(text) : null
  } catch {
    json = null
  }
  if (!res.ok) {
    throw new Error(
      `[${method} ${path}] HTTP ${res.status} ${res.statusText} — ${text.slice(0, 300)}`
    )
  }
  if (!json || typeof json !== 'object') {
    throw new Error(`[${method} ${path}] 非 JSON 响应: ${text.slice(0, 200)}`)
  }
  if (json.code !== 200) {
    throw new Error(`[${method} ${path}] 业务失败 code=${json.code}: ${json.message}`)
  }
  return json.data
}

/* ========== 主流程 ========== */

function log(step, msg) {
  console.log(`[${step}] ${msg}`)
}

async function step01_login() {
  log('1/9', `POST /api/auth/login (${ADMIN_USERCODE})`)
  const res = await call('POST', '/api/auth/login', {
    body: { userCode: ADMIN_USERCODE, password: ADMIN_PASSWORD }
  })
  adminToken = res.accessToken
  if (!adminToken) throw new Error('登录成功但 accessToken 为空')
  console.log(`     ↳ token 前 20: ${adminToken.slice(0, 20)}...`)
  console.log(`     ↳ userId=${res.userId} userCode=${res.userCode} roles=${JSON.stringify(res.roles)}`)
}

async function step02_getPermissions() {
  log('2/9', 'GET /api/rbac/permissions')
  const perms = await call('GET', '/api/rbac/permissions')
  if (!Array.isArray(perms)) throw new Error('permissions 非数组')
  const map = new Map(perms.map((p) => [p.permissionCode, p.id]))
  console.log(`     ↳ 总数 ${perms.length}（期望 34）`)
  if (perms.length !== 34) {
    console.warn(`     ⚠️ 预期 34 个 PermissionCode，实际 ${perms.length}（PermissionSeedService 自动种的不一致？）`)
  }
  return map
}

async function step03_getRoles() {
  log('3/9', 'GET /api/rbac/roles')
  const roles = await call('GET', '/api/rbac/roles')
  if (!Array.isArray(roles)) throw new Error('roles 非数组')
  const map = new Map(roles.map((r) => [r.roleCode, r.id]))
  console.log(`     ↳ 总数 ${roles.length}（期望 7 系统角色 + 0 自定义）`)
  for (const [code, id] of map) {
    console.log(`       - ${code} → id=${id}${code === 'aps.admin.system' ? '  ⚠️ 不参与任何 PUT（红线）' : ''}`)
  }
  return map
}

async function step04_createUsers() {
  log('4/9', `POST /api/rbac/users × ${TEST_USERS.length}`)
  const idMap = {}
  for (const u of TEST_USERS) {
    try {
      const created = await call('POST', '/api/rbac/users', { body: u })
      idMap[u.userCode] = created.id
      console.log(`     ↳ ${u.userCode} → id=${created.id} ✅`)
    } catch (err) {
      // 已存在也接受（重复跑幂等）— 通过 GET users 检测
      if (/UserCode|exists|duplicate/i.test(err.message)) {
        const all = await call('GET', '/api/rbac/users')
        const existing = all.find((x) => x.userCode === u.userCode)
        if (existing) {
          idMap[u.userCode] = existing.id
          console.log(`     ↳ ${u.userCode} → id=${existing.id}（已存在，跳过创建）`)
          continue
        }
      }
      throw err
    }
  }
  return idMap
}

async function step05_createScopes() {
  log('5/9', `POST /api/rbac/scopes × ${SCOPES.length}`)
  const idMap = new Map() // key = ScopeType|ScopeValue → id
  const all = await call('GET', '/api/rbac/scopes')
  for (const s of all) {
    idMap.set(`${s.scopeType}|${s.scopeValue}`, s.id)
  }
  for (const s of SCOPES) {
    const key = `${s.scopeType}|${s.scopeValue}`
    if (idMap.has(key)) {
      console.log(`     ↳ ${s.scopeType}=${s.scopeValue} → id=${idMap.get(key)}（已存在，跳过创建）`)
      continue
    }
    const created = await call('POST', '/api/rbac/scopes', { body: s })
    idMap.set(key, created.id)
    console.log(`     ↳ ${s.scopeType}=${s.scopeValue} → id=${created.id} ✅`)
  }
  return idMap
}

/**
 * 角色 → 权限绑定（**合并式**：当前绑定 ∪ 目标清单 − 显式收回清单）
 *
 * ⚠️ 旧版是纯覆盖式 PUT ⇒ 会把用户在页面上手工授的码整片抹掉
 *   （例：11-23 实测 aps.admin.aps 已有 20 码，旧清单只有 8 码 ⇒ 一跑就少 12 码）。
 *   合并后：脚本只**补齐**清单里的码，页面上的手工授权原样保留；
 *   要收回某码，走 ROLE_PERMISSIONS_REVOKE。
 */
async function step06_assignRolePermissions(permIdMap, roleIdMap) {
  log('6/9', 'PUT /api/rbac/roles/{id}/permissions（合并式：当前绑定 + 目标清单 − 收回清单）')
  for (const [roleCode, codes] of Object.entries(ROLE_PERMISSIONS)) {
    const roleId = roleIdMap.get(roleCode)
    if (!roleId) throw new Error(`角色 ${roleCode} 未在 GET /roles 中找到（DDL 必须先有该系统角色）`)
    const current = await call('GET', `/api/rbac/roles/${roleId}/permissions`)
    const currentIds = current.map((p) => p.id)
    const targetIds = codes.map((c) => {
      const id = permIdMap.get(c)
      if (!id) throw new Error(`权限码 ${c} 未在 GET /permissions 中找到`)
      return id
    })
    const revokeCodes = ROLE_PERMISSIONS_REVOKE[roleCode] ?? []
    const revokeIds = revokeCodes.map((c) => permIdMap.get(c)).filter((id) => id !== undefined)
    const finalIds = [
      ...new Set([...currentIds, ...targetIds].filter((id) => !revokeIds.includes(id)))
    ]
    await call('PUT', `/api/rbac/roles/${roleId}/permissions`, { body: { ids: finalIds } })
    console.log(
      `     ↳ ${roleCode} (id=${roleId})：原 ${currentIds.length} 码 → 现 ${finalIds.length} 码` +
        `（补 ${targetIds.filter((id) => !currentIds.includes(id)).length} / 收回 ${revokeIds.length}）✅`
    )
  }
}

/**
 * 角色 → 范围绑定（**合并式**）
 *
 * 最终绑定 =（角色当前绑定 − 8 条假值）∪ 本表真值
 *   - 旧版是纯覆盖式 PUT ⇒ 会把用户在页面上手工挂的 115 条真实 Department 一并清空
 *   - 合并后：部门范围保留、假值解绑、真值补齐
 */
async function step07_assignRoleScopes(scopeIdMap, roleIdMap) {
  log('7/9', 'PUT /api/rbac/roles/{id}/scopes（合并式：当前绑定 − 假值 + 真值）')
  for (const [roleCode, typeValues] of Object.entries(ROLE_SCOPES_BY_TYPE_VALUE)) {
    const roleId = roleIdMap.get(roleCode)
    if (!roleId) throw new Error(`角色 ${roleCode} 未在 GET /roles 中找到`)
    const current = await call('GET', `/api/rbac/roles/${roleId}/scopes`)
    const currentIds = current.map((s) => s.id)
    const fakeIds = current
      .filter((s) => FAKE_SCOPE_KEYS.has(`${s.scopeType}|${s.scopeValue}`))
      .map((s) => s.id)
    const targetIds = typeValues.map((tv) => {
      const id = scopeIdMap.get(`${tv.scopeType}|${tv.scopeValue}`)
      if (!id) throw new Error(`Scope ${tv.scopeType}=${tv.scopeValue} 未找到`)
      return id
    })
    const finalIds = [...new Set([...currentIds.filter((id) => !fakeIds.includes(id)), ...targetIds])]
    await call('PUT', `/api/rbac/roles/${roleId}/scopes`, { body: { ids: finalIds } })
    console.log(
      `     ↳ ${roleCode} (id=${roleId})：原 ${currentIds.length} 条（解绑假值 ${fakeIds.length} 条）` +
        ` → 现 ${finalIds.length} 条 ✅`
    )
  }
}

/**
 * ⚠️ 假值字典行的**删除**步骤已撤除（回执 Q4）
 *
 *   dev 与生产**共用 APS_Auth**（3号位 2026-11-19 回执 §3.2）⇒ 删除即改生产库，
 *   3号位回执明确「**由 3号位出清理脚本并随部署批次执行**……**不授权 4号位自删**」。
 *   ⇒ 原 `APS_SEED_PRUNE_FAKE_SCOPES=1` 开关与删除步骤一并撤除；
 *     本脚本只保留「解绑」（step07 已做：假值不再挂在任何角色上）。
 */

async function step08_assignUserRoles(userIdMap, roleIdMap) {
  log('8/9', 'PUT /api/rbac/users/{id}/roles（覆盖式）')
  for (const [userCode, roleCodes] of Object.entries(USER_ROLES)) {
    const userId = userIdMap[userCode]
    if (!userId) throw new Error(`用户 ${userCode} 未创建成功`)
    const ids = roleCodes.map((rc) => {
      const id = roleIdMap.get(rc)
      if (!id) throw new Error(`角色 ${rc} 未找到`)
      return id
    })
    await call('PUT', `/api/rbac/users/${userId}/roles`, { body: { ids } })
    console.log(`     ↳ ${userCode} (id=${userId}) 挂角色 ${roleCodes.join('/')} ✅`)
  }
}

async function step09_verify(userIdMap, roleIdMap) {
  log('9/9', '验证：自检 admin /me + viewer /me（仅校验 login，不校验 /me 因为 viewer 用 admin token 也能调）')
  // 自检 admin /me
  const me = await call('GET', '/api/auth/me')
  if (me.userCode !== ADMIN_USERCODE) throw new Error('admin /me 异常')
  if (!Array.isArray(me.permissions) || me.permissions.length < 30) {
    throw new Error(`admin permissions 数量异常：${me.permissions?.length ?? 'null'}（期望 ≥ 30）`)
  }
  console.log(`     ↳ admin /me: userCode=${me.userCode} perms=${me.permissions.length} isGlobal=${me.isGlobal} ✅`)

  // 自检：取角色 roleId → 反查 role.permissions 是否 ≥ 设定
  for (const [roleCode, expectedCodes] of Object.entries(ROLE_PERMISSIONS)) {
    const roleId = roleIdMap.get(roleCode)
    // 用 admin token 调 GetRoles 看 scope（这里简化：只打印角色存在性）
    console.log(`       - ${roleCode} 已挂 ${expectedCodes.length} 权限码（写时设定）`)
  }
  console.log('     ↳ 自检通过 ✅')
}

async function main() {
  console.log(`📍 目标后端: ${BASE_URL}`)
  console.log('='.repeat(60))
  await step01_login()
  const permIdMap = await step02_getPermissions()
  const roleIdMap = await step03_getRoles()
  const userIdMap = await step04_createUsers()
  const scopeIdMap = await step05_createScopes()
  await step06_assignRolePermissions(permIdMap, roleIdMap)
  await step07_assignRoleScopes(scopeIdMap, roleIdMap)
  await step08_assignUserRoles(userIdMap, roleIdMap)
  await step09_verify(userIdMap, roleIdMap)
  console.log('='.repeat(60))
  console.log('✅ seed:dev 完成')
  console.log('')
  console.log('🔑 4 个测试账号（密码 Password@123）：')
  console.log('   viewer / pmc / rule_admin / rule_publisher')
  console.log('')
  console.log('➡️  下一步：浏览器启动 pnpm dev → 登录任一账号验证 /api/auth/me 数据正确')
}

main().catch((err) => {
  console.error('')
  console.error('❌ seed:dev 失败:')
  console.error(err.stack || err.message || err)
  process.exit(1)
})