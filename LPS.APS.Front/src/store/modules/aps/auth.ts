/**
 * APS V1 4号位 — 认证 / 当前用户 Pinia store
 *
 * 与项目原 useUserStore 协作：
 *  - 这里只放 APS 业务的 userInfo / 角色 / 权限 / 业务范围
 *  - token 仍由 useUserStore 管理（axios 拦截器读那里）
 *
 * @see 审核报告 §十七.17 认证与权限（3号位 V1 正式职责）
 * @see 审核报告 §十七.17.2 业务范围权限（Factory / ProductFamily / Department / Domain）
 * @see 审核报告 §二十五 7 项权限场景
 *
 * 2026-11-21：`aps.planner`（计划员）**收回** `aps.manual_eta.edit` / `aps.manual_eta.cancel`
 *   （依据 APS_V1_3号位致4号位_P01-P13收口v0.2回执_H1-H10逐条核证裁决_回执_v1.0_20261120.md
 *    H10②「收回计划员写码；`manual_eta.view` 计划员保留只读；V1 写仅 `aps.admin.system` 持；
 *    码本身保留，变更＝角色-权限指派/种子，实施归 4号位」）。
 *   ⇒ 计划员在「人工到货时间」页只剩查看：写按钮按 `aps.manual_eta.edit` 显隐 ⇒ 自然消失（回执「附带知悉」）。
 *   ⚠️ 本表是 **mock 预设**（前端演示用）；运行库绑定见 scripts/seed-dev.mjs 与「角色管理→分配权限」。
 *
 * 2026-11-21：**按 v0.2 核对稿 §3 / §4.9.1 补两个业务角色的能力**（前端侧落地，运行库绑定见
 *   docs/APS_V1_v0.2稿九类角色能力落地清单_4号位_20261121.md 的「角色管理」步骤）：
 *   - `aps.coordinator.material`（**采购担当**）＋`aps.manual_eta.edit` / `aps.manual_eta.cancel`
 *     ⇒ 稿 §3「采购担当：只维护合法 Manual ETA」；与 H10②「计划员在采购侧只读」互补
 *       （计划员仍只有 view；PMC 在采购协同页**只读不维护人工ETA**）。
 *   - `aps.supervisor.workshop`（**车间计划员/车间主任**）＋`aps.plan.run` / `aps.reschedule.manual`
 *     / `aps.candidate.view` / `aps.candidate.confirm`
 *     ⇒ 稿 §4.9.1 **场景7～9**（甘特拖拽 / 设备故障后重排 / 日历变更后重排）：
 *       `aps.plan.run` = POST /api/governance/run/candidate 的端点权限码（发起本地重排）；
 *       `aps.reschedule.manual` = 甘特拖拽门控；`aps.candidate.*` = 候选比较与确认/放弃。
 *   ⚠️ 稿 §4.9.1 UI-20 的「PMC 对场景7/10 无权」**未在权限码层完全收口**：
 *     PMC 仍持 `aps.reschedule.manual`（场景5/6 的 LOCAL+MANUAL_ADJUSTMENT 技术组合要用它），
 *     故 PMC 在甘特页仍会看到场景7～9 入口 ⇒ 服务端按稿 §8 Q11 落码后再收口。
 *
 * 2026-11-24：`aps.admin.system`（系统管理员）mock 预设**补 `aps.admin.run`**（运行治理管理员）。
 *   依据：0号位 2026-11-21 裁决 G-01（见 lps/LPS.APS.Core/Authorization/PermissionCodes.cs:18 RunAdmin）
 *   + 3号位 2026-11-23 已落库（权限行 id=87，dev 实测 recover 端点已注册该策略）+
 *   4号位 2026-11-24 以覆盖式 PUT 绑定到 `aps.admin.system`（45 → 46 码）。
 *   ⇒ P10「运行与版本管理」路由与「人工恢复」按钮改判该码（见 router/modules/aps.ts 与 views/Aps/Run.vue）。
 *   ⚠️ 改判后**须重新登录**才能看到 P10 入口与「人工恢复」按钮（权限码随会话下发）。
 *
 * 2026-11-25：`aps.admin.aps` / `aps.supervisor.workshop` mock 预设**补 `aps.mes.view`**（R1 绑码）。
 *   依据：APS_V1_3号位致5号位_三裁落码核证收执_PL2甲PL3甲OR3丙落码属实_OR2未落按裁_护栏154闭环_收执_v1.0_20261125.md
 *   §五 R1「两行 `[Authorize]` 改 `aps.mes.view`（P11 读面）| 候 4号位 绑码完成知会 → 同日同批」。
 *   - 前端口径：Gantt 的 `MES_VIEW_ROLES`（P11「MES 衔接」页签可见角色）＝ admin.system / admin.aps /
 *     planner / supervisor.workshop / supervisor.teamlead；该页签读面**只有** Gantt.vue 一处调用
 *     （`mesApi.status` / `mesApi.batch`）⇒ 后端一迁 `aps.mes.view`，**这 5 个角色必须都持该码**，
 *     否则页签在迁移当天直接 403 断读。
 *   - 本次 mock 预设改动：admin.aps 19→20 码、supervisor.workshop 7→8 码；planner 本就持（21 码）。
 *   - 运行库绑定已同期执行（dev 实测：admin.aps 20→21、supervisor.workshop 6→7、planner 9→10 码）。
 *
 * 2026-11-25（其二）：**后端已改挂 `aps.mes.view`**（5号位 11-25 复函：两行 `[Authorize]` 已改、落码 r14450；
 *   POST dispatch 仍挂 `aps.mes.dispatch`）⇒ 上面那轮 mock/运行库绑码**正是改码的前置，已闭环**。
 *   - **dev 运行侧实测已是新码**：持 `aps.plan.view` 而不持 `aps.mes.view` 的反例账号
 *     （`ws_proc01` 采购担当 / `ws_emp01` 生产部门员工）调 `GET /api/mes/status` ⇒ **403**；
 *     持 `aps.mes.view` 的 `ws_lead01`／`pmc` ⇒ **200**。
 *   - 本 mock 预设**保持不变**（生产/验收环境的绑码归部署侧，未全部绑齐前不据权限码改页签判据）。
 */

import { defineStore } from 'pinia'
import { computed, ref } from 'vue'
import { apsAuthApi, type UserInfo, type RoleKey, APS_USE_MOCK } from '@/api/aps-v1'
import { useUserStoreWithOut } from '@/store/modules/user'
import { MOCK_ROLE_SCOPE_PRESETS, normalizeScope, type BusinessScope } from './scope'

/** mock 模式可选角色列表（P2 角色门控验证用；生产模式不会暴露此列表）
 *  - 与 dev seed 一致：viewer → aps.viewer.management，pmc → aps.planner，
 *    rule_admin / rule_publisher → aps.admin.aps，admin → aps.admin.system
 *  - 2026-11-21：加入 aps.supervisor.workshop（车间计划员）/ aps.coordinator.material（采购担当）
 *    —— 依据 v0.2 核对稿 §3 的两个业务角色；mock 模式下可直接切角色验证其能力边界。
 *  - 余下 1 个 DDL 角色（aps.service.api）dev 未 seed，mock 模式按 §二十五 场景补 viewer 级演示卡
 */
const MOCK_AVAILABLE_ROLES: RoleKey[] = [
  'aps.viewer.management',
  'aps.planner',
  'aps.admin.aps',
  'aps.admin.system',
  'aps.supervisor.workshop',
  'aps.coordinator.material'
]

/** 把 BusinessScope（前端 4 维度）转 UserInfo 后端 5 维度 + IsGlobal */
function toBackendScope(
  s: BusinessScope
): Pick<
  UserInfo,
  'isGlobal' | 'factories' | 'productFamilies' | 'departments' | 'domains' | 'resourceOrgGroups'
> {
  // 任一维度非空且非全通（空数组表示未限制）→ IsGlobal=false
  const hasAny =
    s.factoryCodes.length > 0 ||
    s.productFamilyCodes.length > 0 ||
    s.departmentCodes.length > 0 ||
    s.domainKeys.length > 0
  return {
    isGlobal: !hasAny,
    factories: s.factoryCodes,
    productFamilies: s.productFamilyCodes,
    departments: s.departmentCodes,
    domains: s.domainKeys,
    resourceOrgGroups: []
  }
}

/** 把 UserInfo 后端扁平 scope 转 BusinessScope（前端 4 维度） */
function fromBackendScope(u: UserInfo): BusinessScope {
  if (u.isGlobal) {
    return normalizeScope({
      factoryCodes: [],
      productFamilyCodes: [],
      departmentCodes: [],
      domainKeys: []
    })
  }
  return normalizeScope({
    factoryCodes: u.factories,
    productFamilyCodes: u.productFamilies,
    departmentCodes: u.departments,
    domainKeys: u.domains
  })
}

/**
 * Mock 模式角色 → userInfo 预设
 *  - roles / permissions：与 dev seed 段 D 一致（v1.2 §23.1 层次码 aps.* 前缀，对齐后端 PermissionCodes.cs 34 码）
 *  - scope：经 toBackendScope() 转后端 5 维度扁平字段（对齐 UserInfoDto）
 *
 * 权限码分布（**前端 mock 真值**；运行库绑定另见「角色管理→分配权限」，两者可能不一致）：
 *  - aps.viewer.management  → 13 个只读（*.view）
 *  - aps.planner            → 21 个（日常排程 + Candidate 确认 + 局部 reschedule；H10② 收回人工 ETA 写码）
 *  - aps.admin.aps          → 20 个（规则/参数/策略 edit + publish；RULE_ADMIN/RULE_PUBLISHER 共用此 DDL 角色；11-25 补 aps.mes.view）
 *  - aps.admin.system       → 44 个全部（含 aps.auth.* / aps.mes.dispatch / aps.demand_protection.release / aps.admin.run）
 *  - aps.supervisor.workshop→ 8 个（车间计划员：场景7～9 + 候选比较/确认；11-25 补 aps.ctp.evaluate + aps.mes.view）
 *  - aps.coordinator.material→ 4 个（采购担当：只维护合法 Manual ETA）
 *
 * 注：v1.2 DDL 把 RULE_ADMIN + RULE_PUBLISHER 合并为单一 aps.admin.aps 角色；
 *     原 §二十五.3「RULE_ADMIN 不能自动拥有发布权」不再由角色码表达，
 *     改由权限码 aps.rule.publish 区分（与后端二次校验同码）。
 */
const MOCK_ROLE_PRESETS: Record<
  RoleKey,
  Pick<
    UserInfo,
    | 'roles'
    | 'permissions'
    | 'isGlobal'
    | 'factories'
    | 'productFamilies'
    | 'departments'
    | 'domains'
    | 'resourceOrgGroups'
  >
> = {
  'aps.viewer.management': {
    roles: ['aps.viewer.management'],
    permissions: [
      'aps.plan.view',
      'aps.ctp.view',
      'aps.candidate.view',
      'aps.rule.view',
      'aps.parameter.view',
      'aps.strategy.view',
      'aps.setup.view',
      // ResourceCalendar / ManualCapacity：3号位 2026-09-24 裁决 viewer 仅 view（2 码）
      //  - 真实绑定见 3号位 Sql/APS_Auth_resource_calendar_role_binding_20260924.sql
      'aps.resource_calendar.view',
      'aps.manual_capacity.view',
      'aps.manual_eta.view',
      'aps.demand_protection.view',
      'aps.mes.view',
      'aps.audit.view'
    ],
    ...toBackendScope(MOCK_ROLE_SCOPE_PRESETS['aps.viewer.management'])
  },
  'aps.planner': {
    roles: ['aps.planner'],
    permissions: [
      'aps.plan.view',
      'aps.plan.run',
      'aps.plan.compare',
      'aps.plan.export',
      'aps.ctp.view',
      'aps.ctp.evaluate',
      'aps.insert.impact.evaluate',
      'aps.reschedule.local',
      'aps.reschedule.manual',
      'aps.candidate.view',
      'aps.candidate.confirm',
      'aps.candidate.activate',
      'aps.setup.view',
      // ResourceCalendar / ManualCapacity：3号位 2026-09-24 裁决 planner = view + edit（**不含 delete**）
      //  - delete 为破坏性删除，收在 admin.aps / admin.system；D2「改时段须删旧窗」由 admin 代办承接
      //  - 真实绑定见 3号位 Sql/APS_Auth_resource_calendar_role_binding_20260924.sql
      'aps.resource_calendar.view',
      'aps.resource_calendar.edit',
      'aps.manual_capacity.view',
      'aps.manual_capacity.edit',
      // H10②（2026-11-21）：计划员在采购侧只读 —— 收回 edit/cancel，只保留 view。
      //   「新增/编辑」按 edit 显隐、「取消」按 cancel 显隐 ⇒ 计划员两个写入口都消失。
      'aps.manual_eta.view',
      'aps.demand_protection.view',
      'aps.mes.view',
      // rbac.md §1.2 audit 行：4 角色均持 aps.audit.view（2026-09-20 Audit 页落地时对齐补码）
      'aps.audit.view'
    ],
    ...toBackendScope(MOCK_ROLE_SCOPE_PRESETS['aps.planner'])
  },
  'aps.admin.aps': {
    roles: ['aps.admin.aps'],
    permissions: [
      'aps.plan.view',
      'aps.rule.view',
      'aps.rule.edit',
      'aps.rule.publish',
      'aps.parameter.view',
      'aps.parameter.edit',
      // D-1：参数集发布是独立权限码（后端 GovernanceController 挂 PermissionCodes.ParameterPublish），
      // 不因持 aps.rule.publish 自动获得。**0号位 10-19 裁定：唯一持有者为 aps.admin.aps**。
      // mock preset 缺此码会让「双轨发布」在 mock 下假过（前端闸放行、真实后端 403）。
      'aps.parameter.publish',
      'aps.strategy.view',
      'aps.strategy.edit',
      'aps.setup.view',
      'aps.setup.edit',
      'aps.setup.publish',
      // ResourceCalendar / ManualCapacity：admin.aps 持全 6 码（同 Setup 先例）
      'aps.resource_calendar.view',
      'aps.resource_calendar.edit',
      'aps.resource_calendar.delete',
      'aps.manual_capacity.view',
      'aps.manual_capacity.edit',
      'aps.manual_capacity.delete',
      // 2026-11-25（R1 绑码）：P11「MES 衔接」读面后端**已改挂** `aps.mes.view`
      //   （3号位致5号位 三裁收执 v1.0 §五 R1「两行 [Authorize] 改 aps.mes.view」；5号位 11-25 复函：已落码 r14450）。
      //   本角色在 Gantt 的 MES_VIEW_ROLES 白名单内 ⇒ 若不持该码，改码当天页签会 403 断读。
      'aps.mes.view',
      // rbac.md §1.2 audit 行：4 角色均持 aps.audit.view（2026-09-20 Audit 页落地时对齐补码）
      'aps.audit.view'
    ],
    ...toBackendScope(MOCK_ROLE_SCOPE_PRESETS['aps.admin.aps'])
  },
  'aps.admin.system': {
    roles: ['aps.admin.system'],
    permissions: [
      'aps.plan.view',
      'aps.plan.run',
      'aps.plan.compare',
      'aps.plan.export',
      'aps.ctp.view',
      'aps.ctp.evaluate',
      'aps.insert.impact.evaluate',
      'aps.reschedule.local',
      'aps.reschedule.manual',
      'aps.candidate.view',
      'aps.candidate.confirm',
      'aps.candidate.activate',
      'aps.rule.view',
      'aps.rule.edit',
      'aps.rule.publish',
      'aps.parameter.view',
      'aps.parameter.edit',
      // D-1：参数集发布独立码按 0号位 10-19 裁定收敛为**仅 aps.admin.aps** 持有，
      // admin.system 刻意不持（系统管理员不兼参数发布，避免两个发布管理员角色并存）。
      'aps.strategy.view',
      'aps.strategy.edit',
      'aps.setup.view',
      'aps.setup.edit',
      'aps.setup.publish',
      // ResourceCalendar / ManualCapacity：admin.system 持全 6 码
      'aps.resource_calendar.view',
      'aps.resource_calendar.edit',
      'aps.resource_calendar.delete',
      'aps.manual_capacity.view',
      'aps.manual_capacity.edit',
      'aps.manual_capacity.delete',
      'aps.manual_eta.view',
      'aps.manual_eta.edit',
      'aps.manual_eta.cancel',
      'aps.demand_protection.view',
      'aps.demand_protection.release',
      'aps.mes.view',
      'aps.mes.dispatch',
      'aps.auth.user.view',
      'aps.auth.user.edit',
      'aps.auth.role.view',
      'aps.auth.role.edit',
      'aps.auth.permission.assign',
      'aps.auth.scope.assign',
      'aps.audit.view',
      // 排程域维护独立码（3号位 2026-10-25 方案甲：授权矩阵 = 仅 aps.admin.system）
      'aps.domain.edit',
      // 运行治理管理员（0号位 2026-11-21 G-01；权限行 id=87，3号位 2026-11-23 已落库并部署）
      //   ⇒ P10「运行与版本管理」的路由门控码；普通候选创建 / 局部重排仍走 aps.plan.run。
      'aps.admin.run'
    ],
    ...toBackendScope(MOCK_ROLE_SCOPE_PRESETS['aps.admin.system'])
  },
  // 余下 3 个 DDL 角色 dev 未 seed，mock 模式按 viewer 级分配演示卡
  'aps.supervisor.workshop': {
    roles: ['aps.supervisor.workshop'],
    // 2026-11-21（v0.2 核对稿 §4.9.1 场景7～9 / §3 车间计划员）：
    //   aps.plan.run          → POST /api/governance/run/candidate 端点权限码（发起本地重排）
    //   aps.reschedule.manual → 甘特拖拽门控（场景7）
    //   aps.candidate.view    → 候选版本比较（场景7～9 的 Candidate 甘特）
    //   aps.candidate.confirm → 确认/放弃（**不含** aps.candidate.activate = 正式采用，见落地清单待核项）
    // 2026-11-25（用户给定的「角色 ↔ 页面」对照表）：生产部门计划员链含 **P09 场景评估与候选**
    //   ⇒ 补 `aps.ctp.evaluate`（插单评估页 /aps/ctp 的路由门控码；角色与权限码是 AND，缺它进不了该页）。
    // 2026-11-25（R1 绑码）：补 `aps.mes.view` —— P11「MES 衔接」读面后端**已改挂**该码（r14450），
    //   本角色在 Gantt 的 MES_VIEW_ROLES 白名单内 ⇒ 不持则改码当天页签 403 断读。
    permissions: [
      'aps.plan.view',
      'aps.audit.view',
      'aps.plan.run',
      'aps.reschedule.manual',
      'aps.ctp.evaluate',
      'aps.candidate.view',
      'aps.candidate.confirm',
      'aps.mes.view'
    ],
    ...toBackendScope(MOCK_ROLE_SCOPE_PRESETS['aps.supervisor.workshop'])
  },
  'aps.coordinator.material': {
    roles: ['aps.coordinator.material'],
    // 2026-11-21（v0.2 核对稿 §3 采购担当「只维护合法 Manual ETA」）：
    //   aps.manual_eta.edit   → 新增 / 编辑
    //   aps.manual_eta.cancel → 取消
    //   与 H10② 互补：计划员(PMC) 采购侧只读（view），采购担当才有写码。
    permissions: [
      'aps.plan.view',
      'aps.manual_eta.view',
      'aps.manual_eta.edit',
      'aps.manual_eta.cancel'
    ],
    ...toBackendScope(MOCK_ROLE_SCOPE_PRESETS['aps.coordinator.material'])
  },
  'aps.service.api': {
    roles: ['aps.service.api'],
    permissions: ['aps.plan.view'],
    ...toBackendScope(MOCK_ROLE_SCOPE_PRESETS['aps.service.api'])
  }
}

export const useApsAuthStore = defineStore('aps.auth', () => {
  const userInfo = ref<UserInfo | null>(null)
  const loading = ref(false)
  const error = ref<string | null>(null)

  /** mock 模式下当前生效的单一角色（用于角色切换器 / 顶部徽章显示）
   *  - 默认 aps.planner：维持原有"演示账号能看也能写"的体验
   *  - 切到 aps.viewer.management 时按钮全部隐藏，用于验证 §二十五.1/.2 场景
   *  - 切到 aps.admin.aps 演示规则管理员权限（v1.2 DDL 已合并 RULE_ADMIN + RULE_PUBLISHER；
   *    §二十五.3「不能自动拥有发布权」改由权限码 aps.rule.publish 表达，不依赖角色）
   */
  const mockActiveRole = ref<RoleKey>('aps.planner')

  const roles = computed<RoleKey[]>(() => userInfo.value?.roles ?? [])
  const permissions = computed<string[]>(() => userInfo.value?.permissions ?? [])
  const hasRole = (role: RoleKey) => roles.value.includes(role)
  /** 权限码校验（页面内写门控 / 按钮显隐专用）
   *  - v1.2 §23.1：与后端 PermissionCodes.cs 34 码比对（一致才放行）
   *  - 不归一化大小写：后端签发与前端比对都用小写 + 点号
   */
  const has = (perm: string) => permissions.value.includes(perm)

  /** DDL 系统角色便捷判断（语义化命名；与 isPmc 等历史别名一一对应） */
  const isAdmin = computed(() => hasRole('aps.admin.system'))
  const isRuleAdmin = computed(() => hasRole('aps.admin.aps'))
  const isPmc = computed(() => hasRole('aps.planner'))
  const isViewer = computed(() => hasRole('aps.viewer.management'))

  /** P1-15 业务范围（4 维度；空数组 = 该维度未限制）
   *  - 来源：userInfo 后端扁平字段（isGlobal + factories + productFamilies + departments + domains）
   *  - IsGlobal=true → 全空（视为"未限制"）；各维度非空 → 受限白名单
   */
  const dataScope = computed<BusinessScope>(() => {
    const u = userInfo.value
    if (!u) return normalizeScope(null)
    return fromBackendScope(u)
  })

  /**
   * 是否全局范围 —— **以后端 `/api/auth/me` 的 `isGlobal` 为准**（2026-11-12 4号位 F2）
   *
   * 旧做法是「四个维度数组是否全空」来推断全局，那是错的：
   *  - 后端 `DataScopeContext`：**Global = 放行全部**；**非 Global 且某维度未授权 = 该维度拒绝**（fail-closed）；
   *    一条范围策略都没配的账号 = 后端 `DataScopeContext.Empty` = 拒绝全部。
   *  - 前端旧推断把「全局」与「什么都没配」压成同一种（全空）⇒ 两者在页面上长得一模一样。
   *
   * ⇒ 凡是问「这个账号是不是不受限」，一律读这里，不要再看数组空不空。
   */
  const isGlobalScope = computed(() => userInfo.value?.isGlobal ?? false)

  /** mock 可切角色列表（生产模式返回空数组；UI 不显示切换器） */
  const mockAvailableRoles = computed<RoleKey[]>(() => (APS_USE_MOCK ? MOCK_AVAILABLE_ROLES : []))

  async function loadUserInfo(): Promise<void> {
    if (APS_USE_MOCK) {
      const preset = MOCK_ROLE_PRESETS[mockActiveRole.value]
      userInfo.value = {
        userId: 1,
        userCode: 'pmc',
        userName: `PMC 演示账号（${mockActiveRole.value}）`,
        roles: preset.roles,
        permissions: preset.permissions,
        isGlobal: preset.isGlobal,
        factories: preset.factories,
        productFamilies: preset.productFamilies,
        departments: preset.departments,
        domains: preset.domains,
        resourceOrgGroups: preset.resourceOrgGroups
      }
      return
    }
    // 真实模式：必须已登录（useUserStore.token 非空）才能调 /me
    const userStore = useUserStoreWithOut()
    if (!userStore.getToken) {
      error.value = '未登录'
      return
    }
    loading.value = true
    try {
      const me = await apsAuthApi.getUserInfo()
      // 角色用后端 roles 覆盖（mock 角色名 VIEWER/PMC 与 DDL 角色码 aps.planner 不同）
      userInfo.value = me
    } catch (err) {
      error.value = (err as Error)?.message ?? '加载用户信息失败'
    } finally {
      loading.value = false
    }
  }

  /** mock 模式角色切换（P2）：只把 roles + 业务范围改成预设
   *  - 仅 APS_USE_MOCK=true 时生效，生产模式调用即 no-op
   *  - 不重置页面 store（Gantt/Candidate/Run 等），切换后停留在原页面就能看到按钮显隐变化
   */
  function mockSwitchRole(role: RoleKey): void {
    if (!APS_USE_MOCK) return
    if (!MOCK_AVAILABLE_ROLES.includes(role)) return
    mockActiveRole.value = role
    const preset = MOCK_ROLE_PRESETS[role]
    if (userInfo.value) {
      userInfo.value = {
        ...userInfo.value,
        roles: preset.roles,
        permissions: preset.permissions,
        isGlobal: preset.isGlobal,
        factories: preset.factories,
        productFamilies: preset.productFamilies,
        departments: preset.departments,
        domains: preset.domains,
        resourceOrgGroups: preset.resourceOrgGroups,
        userName: `PMC 演示账号（${role}）`
      }
    }
  }

  function reset(): void {
    userInfo.value = null
    error.value = null
  }

  return {
    userInfo,
    loading,
    error,
    roles,
    permissions,
    hasRole,
    has,
    isAdmin,
    isRuleAdmin,
    isPmc,
    isViewer,
    dataScope,
    isGlobalScope,
    mockActiveRole,
    mockAvailableRoles,
    mockSwitchRole,
    loadUserInfo,
    reset
  }
})
