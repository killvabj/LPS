/**
 * APS V1 4号位 — 生产部门主数据 lookup API
 *
 * 后端端点：GET /api/governance/lookups/departments?search={编码片段}
 *   - 由 3 号位 在 lps/LPS.APS.Web/Controllers/SetupRuleController.cs:299-313 落地
 *   - 3 号位 直接读源表 ProductionDepartment（红线 #4：主数据全量返回）
 *   - 权限：aps.setup.view（与 Setup 同包共享）
 *
 * 用途：
 *   - TaskSplitRuleConfig.vue / Drawer「生产部门」下拉真实数据源
 *     （替代 G2 未决时 4 号位 临时从 /api/schedule/gantt/{id} resources[].productionDepartmentId 去重的过渡实现）
 *   - Opm / ManualEta 等页面部门筛选（如需）
 *
 * 设计要点：
 *   - 不修改后端（4 号位 硬约束），仅前端封装既有端点
 *   - 不动 mock（生产演示主要走真实后端；4 号位 UI 默认 VITE_USE_MOCK=false）
 *
 * 2026-11-24：修正权限码写法 + 补兜底端点前置条件（依据 4号位致3号位_函_业务范围清库…_v1.1_20261124.md R2 补录）
 *   - ⚠️ 本文件两个端点的权限**都不是** `aps.resourcecalendar.view`（此前我方注释写错），
 *     正确写法是 **`aps.resource_calendar.view`（下划线）**：
 *     · `GET /api/governance/lookups/departments` ⇒ `aps.setup.view`（本文件头部已载）
 *     · `GET /api/production-departments`      ⇒ `aps.resource_calendar.view`
 *   - ⇒ **只持 `aps.auth.user.edit`（RBAC 维护）的账号，两个端点都会 403**
 *     （本文件 listDepartments 失败返回 []、listProductionDepartmentsOrThrow 抛错
 *      ⇒ 调用方 useScopeValueOptions 显「取不到」并禁建该维，fail-closed，不回落全量）。
 *
 * 2026-11-25：**本文件不再被范围维护页使用**（依据
 *   APS_V1_3号位致4号位_清库脚本先解绑再删行_Q4解绑已做勘误_生产课端点权限裁甲候选改Scope字典_R2R3认收_回执_v1.0_20261124.md
 *   §二 R2 裁甲：范围维护页「新建 Department 范围」候选改从 Scope 字典取）
 *   ⇒ `useScopeValueOptions` 已改读 `GET /api/rbac/scopes?scopeType=Department`（挂 aps.auth.user.edit），
 *   上面那两个端点在本页的 403 缺口**不再影响范围维护**。
 *   本文件其余调用方不变：TaskSplitRuleConfig / Gantt / 上级工作日历 / OPM / 换型两页等。
 *
 * 2026-11-27：`listProductionDepartmentsOrThrow` 加**可选** `silent` 参数（依据
 *   APS_V1_3号位致4号位5号位_P02订单页业务范围_裁丙行上执行部门列加服务端筛选不裁乙可见性收窄_OR1OR2OR3与边界备位_回执_v1.0_20261124.md §二 OR3 丙）
 *   - 订单页「执行部门」筛选的候选源走本端点；该端点要 `aps.resource_calendar.view`，
 *     无该权限的角色会 403 ⇒ 该页有兜底候选（行上已加载到的执行部门）⇒ 不必弹错误提示。
 *   - ⚠️ 只加**可选**参数，**不改**其余调用方的默认行为（默认仍弹提示、仍抛错）。
 */

import { apsHttp } from './http'

/** 部门 lookup 项（与 Setup 共享 DTO DepartmentLookupItem） */
export interface DepartmentLookupItem {
  masterId: number
  code: string
  stageCode: string
  sourceDeptCode: string | null
  holon: string | null
  /**
   * 部门归属工厂（= ProductionDepartment.FactoryId）
   *  - 冻结 v5.1.12 §1.11 line 3284：INT FK → Factory.Id，**可空**（兼容早期未明确归厂的部门）
   *  - 冻结 v5.1.12 line 2946：PWC 的 DEPARTMENT 行「须校验其 FactoryId 一致」——后端写入时已 400 拦截
   *
   * 10-14 已落地：3号位 A组 A1 补齐（DepartmentLookupItem 增字段 + MasterDataLookupRepository
   *   LookupDepartmentsAsync 增 [FactoryId] 投影），dev 实测 200/200 条均有值。
   *   消费方仍按"可空"处理（历史行可能为空）。
   */
  factoryId?: number | null
}

/** 生产部门项（GET /api/production-departments；5号位 ProductionDepartmentController 出参） */
export interface ProductionDepartmentItem {
  /** 生产部门 Id（= RoutingOperation.ProductionDepartmentId 的 FK 值） */
  id: number
  /** 部门编码（如 BJ_ASSY_涂布组） */
  deptCode: string
  /** 部门名称（如 BJ组立_涂布组）—— 用户展示口径 */
  deptName: string
  /** 是否启用 */
  isActive: boolean
}

export const departmentLookupApi = {
  /**
   * 全量活跃部门（GET）
   *  - 后端端点：GET /api/governance/lookups/departments
   *  - SQL：直接读源表 ProductionDepartment（红线 #4 全量返回）
   *  - 用途：Drawer 部门下拉真实数据源（替代 G2 过渡）
   *  - `limit`：后端缺省 200，dev 实库 287 个部门 ⇒ 需要「部门→工厂」全量映射时传 500
   *  - 失败：返回空数组（前端兜底，UI 显示空态）
   */
  async listDepartments(limit = 200): Promise<DepartmentLookupItem[]> {
    try {
      return await apsHttp.get<DepartmentLookupItem[]>({
        url: '/api/governance/lookups/departments',
        params: { limit }
      })
    } catch {
      return []
    }
  },

  /**
   * 生产部门全量（GET，**带部门名称**）
   *  - 后端端点：GET /api/production-departments（5号位 ProductionDepartmentController）
   *  - 出参：{ id, deptCode, deptName, isActive }；dev 实测 288 行（无分页）
   *  - 用途：把「生产部门 Id」翻译成「部门名称」展示（如 OPM 工序列表的部门列）
   *  - ⚠️ 权限：aps.resource_calendar.view（资源日历域）⇒ 只持 aps.rule.* 的角色会 403
   *  - 严格版（失败抛错）：页面据此区分「取不到部门名」与「没有部门」
   *  - `silent`：403（如角色无 `aps.resource_calendar.view`）时**不弹错误提示**，
   *    供「取不到就退回本地兜底候选」的页面使用（2026-11-27 订单页执行部门筛选用）
   */
  async listProductionDepartmentsOrThrow(opts?: {
    silent?: boolean
  }): Promise<ProductionDepartmentItem[]> {
    return apsHttp.get<ProductionDepartmentItem[]>({
      url: '/api/production-departments',
      silent: opts?.silent
    })
  },

  /**
   * 模糊搜索部门（GET，search=DeptCode）
   *  - 与 listDepartments() 同源；保留以备 ElAutocomplete 场景
   *  - 失败：返回空数组
   */
  async searchDepartments(search: string): Promise<DepartmentLookupItem[]> {
    const q = String(search ?? '').trim()
    if (q.length < 1) return []
    try {
      return await apsHttp.get<DepartmentLookupItem[]>({
        url: '/api/governance/lookups/departments',
        params: { search: q }
      })
    } catch {
      return []
    }
  }
}
