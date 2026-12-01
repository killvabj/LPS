/**
 * APS V1 4号位 — 路由级 RBAC 守卫
 *
 * @see 审核报告 v1.1 §十七.17 / §二十五.1
 *
 * 触发条件：路由 meta 含 apsRequiredRoles / apsRequiredPermissions 任一字段
 *  - apsRequiredRoles: 当前用户必须包含至少一个角色
 *  - apsRequiredPermissions: 当前用户必须包含至少一个权限
 *  - APS V1 路由默认不挂（与已保存的硬约束一致 — RBAC 与 APS 路由）
 *  - 待 3 号位真实接口接入后，可逐页开启
 *
 * 行为：越权时跳转 /403（项目已有 NoPermission 页）
 *
 * 2026-11-25：新增「落点解析」两个导出（resolveApsLandingPath / isPathAllowed）。
 *   起因：登录后的落点与 403 页的「返回首页」原先都写死 /aps/overview ⇒
 *   不持 aps.plan.view 的角色（统计人员/员工/采购担当等）登录第一眼必然吃 403；
 *   403 页更糟 —— push(permissionStore.addRouters[0]) 落到框架 mock 演示页
 *   /dashboard/analysis，既不是 APS 页，也违反「页面不得有假数据」。
 *   ⇒ 统一改为「当前用户第一个有权进入的 APS 页」，/aps/overview 排第一
 *     （用户 2026-11-25 要求：有权进总览就先进总览）。
 *
 * 2026-11-25：`isRouteAllowed` / `ApsRouteMeta` 搬到 `@/utils/routeRbac`（本文件再导出）。
 *   依据：用户 2026-11-25 拍板「菜单按权限过滤 —— 无权访问的**不显示**，只管 APS 路由」
 *   ⇒ 菜单剪枝与路由守卫必须用**同一把尺**（否则会出现「菜单能点却 403」或「菜单没了却能进」）
 *   ⇒ 判定逻辑抽到 util；放 util 而不是留这里的另一个原因：菜单剪枝要被单测直接 import，
 *     而 esno 不解析 '@' 别名 ⇒ util 内不引任何别名路径。现有调用方零改动。
 */

import type { Router } from 'vue-router'
import { useApsAuthStore } from '@/store/modules/aps/auth'
import { isRouteAllowed, type ApsRouteMeta } from '@/utils/routeRbac'

/**
 * 2026-11-25：`isRouteAllowed` / `ApsRouteMeta` 搬到 `@/utils/routeRbac`
 *  - 原因：侧边栏菜单剪枝要复用**同一份**判定逻辑（「菜单能见」与「路由能进」同一把尺），
 *    而菜单剪枝要被单测直接 import ⇒ esno 不解析 '@' 别名 ⇒ 纯逻辑放 util 里不带别名依赖。
 *  - 这里**再导出** ⇒ 现有调用方（Overview.vue 等 import 自 '@/router/guard'）零改动。
 */
export { isRouteAllowed }
export type { ApsRouteMeta }

/**
 * 注册 RBAC 守卫到 vue-router
 *  - 仅 APS V1 命名空间下的路由（name 以 'Aps' 开头）触发
 *  - 其它路由不受影响（保持项目原行为）
 */
export function setupApsRouteGuard(router: Router): void {
  router.beforeEach((to, _from, next) => {
    // 仅 APS 路由触发（路由名以 Aps 开头 — 与 modules/aps.ts 一致）
    const isApsRoute = typeof to.name === 'string' && to.name.startsWith('Aps')
    if (!isApsRoute) return next()

    const meta = (to.meta ?? {}) as ApsRouteMeta
    if (!meta.apsRequiredRoles && !meta.apsRequiredPermissions) {
      return next() // 未挂 RBAC = 放行（保持现状）
    }

    const auth = useApsAuthStore()
    const result = isRouteAllowed(meta, {
      roles: auth.roles,
      permissions: auth.userInfo?.permissions ?? []
    })
    if (result.ok) return next()

    // 越权 → 跳 /403（项目已有 NoPermission 页）
    console.warn(`[APS RBAC] 路由 ${to.fullPath} 拒绝: ${result.reason}`)
    return next({ path: '/403', query: { from: to.fullPath } })
  })
}

/**
 * 登录落点优先级（业务主页在前）
 *  ⚠️ 2026-11-25：/aps/overview 排第一 —— **有权进总览的用户一律先进总览**（用户要求）。
 *    其余按「日常最常去的主页」排；治理/权限类页垫底（只有管理员才会落到那儿）。
 */
export const APS_LANDING_PRIORITY: string[] = [
  '/aps/overview', // P01 排产总览
  '/aps/gantt', // P05 甘特图/资源计划
  '/aps/order', // P04 订单/需求计划
  '/aps/pegging-trace', // P02 供需追溯
  '/aps/pi', // P11 生产指示位置
  '/aps/procurement', // P07 采购协同
  '/aps/explanation', // P08 异常与原因解释
  '/aps/run', // P10 运行与版本管理
  '/aps/candidate', // P09 候选版本确认
  '/aps/ctp', // 插单评估
  '/aps/manual-eta', // 人工到货时间
  '/aps/demand-protection',
  '/aps/resource-calendar',
  '/aps/production-work-calendar',
  '/aps/rules',
  '/aps/parameter-set',
  '/aps/task-split-rule-config',
  '/aps/strategy-profile',
  '/aps/operation-planning-mode',
  '/aps/domain',
  '/aps/audit',
  '/aps/rbac-users',
  '/aps/rbac-roles',
  '/aps/rbac-permissions',
  '/aps/rbac-scopes'
]

/** APS 实际页面路径判定（分组壳如 /aps-demand、/strategy-config 不算页面） */
const isApsPagePath = (path: string): boolean => path.startsWith('/aps/')

/**
 * 求「当前用户第一个有权进入的 APS 页」
 *  - 顺序：APS_LANDING_PRIORITY 在前，其余可见 APS 页按路由注册顺序在后
 *  - hidden 页不进侧边栏（/aps/order-detail、/aps/setup/*）⇒ 不作为落点
 *  - 无权进任何 APS 页 ⇒ 返回 ''，由调用方兜底（个人中心）
 */
export function resolveApsLandingPath(
  router: Router,
  ctx: { roles: string[]; permissions: string[] }
): string {
  const rank = (path: string): number => {
    const i = APS_LANDING_PRIORITY.indexOf(path)
    return i >= 0 ? i : APS_LANDING_PRIORITY.length
  }
  const candidates = router
    .getRoutes()
    .filter(
      (r) => isApsPagePath(r.path) && (r.meta as { hidden?: boolean } | undefined)?.hidden !== true
    )
    .sort((a, b) => rank(a.path) - rank(b.path))
  for (const r of candidates) {
    const meta = (r.meta ?? {}) as ApsRouteMeta
    // 未挂 RBAC 的壳路由不放行成落点（真正无门控的页面才作候选）
    if (!meta.apsRequiredRoles && !meta.apsRequiredPermissions) continue
    if (isRouteAllowed(meta, ctx).ok) return r.path
  }
  return ''
}

/**
 * 指定路径当前用户是否可进入
 *  - 路由不存在 ⇒ 不可进入
 *  - 路由未挂 RBAC ⇒ 可进入（与守卫口径一致）
 */
export function isPathAllowed(
  router: Router,
  path: string,
  ctx: { roles: string[]; permissions: string[] }
): boolean {
  const target = (path || '').split('?')[0]
  if (!target) return false
  const route = router.getRoutes().find((r) => r.path === target)
  if (!route) return false
  const meta = (route.meta ?? {}) as ApsRouteMeta
  if (!meta.apsRequiredRoles && !meta.apsRequiredPermissions) return true
  return isRouteAllowed(meta, ctx).ok
}
