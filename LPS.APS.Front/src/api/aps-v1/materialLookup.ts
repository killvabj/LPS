/**
 * APS V1 4号位 — 物料主数据 lookup API
 *
 * 后端端点：GET /api/governance/lookups/materials?search={编码片段}
 *   - 由 5号位 / 3号位 在 lps/LPS.APS.Web/Controllers/SetupRuleController.cs:333 等处落地
 *   - WHERE IsActive=1 AND (Code LIKE '%search%' OR Name LIKE '%search%')
 *   - 后端 SQL 已处理同名/相似排序，前端按返回顺序展示即可
 *   - 权限：与 Setup 同包治理，继承 aps.rule.view（Opm.vue 既有）
 *
 * 用途：
 *   - Opm.vue 顶部输入框由「物料 ID」改为「物料编码」自动补全
 *   - 用户输入编码片段 → fetch-suggestions 拉候选 → 选中后取 masterId 调业务端点
 *
 * 设计要点：
 *   - 不修改后端（4号位 硬约束），仅前端封装既有端点
 *   - mock 模式暂未启用（生产演示主要走真实后端；4号位 UI 默认 VITE_USE_MOCK=false）
 *   - 上层组件调 materialLookupApi.searchMaterials() 即可；debounce 由调用方决定
 *
 * 2026-11-26：插单评估页（P09）物料下拉 403 修复（`/api/governance/lookups/materials` 403）。
 *   - 现象：PMC（aps.planner）进 /aps/ctp ⇒ 物料下拉请求 403 ⇒ 页面弹英文 toast、候选全空。
 *   - 根因：`lookups/materials` 挂 `aps.setup.view`（SetupRuleController.cs:341），
 *     而 PMC 的权限码里没有它（dev 实测 pmc 403 / admin 200；PMC 持的是 aps.manual_eta.view）。
 *   - 本次改动：**严格版**（`listActiveMaterialsOrThrow` / `searchMaterialsOrThrow`）改走
 *     **跨端点链** `MATERIAL_SOURCES`——先试本域读得到的 `procurement-manual-eta/materials`
 *     （同结构、挂 aps.manual_eta.view），403 才换 `governance/lookups/materials`；
 *     全部 403 ⇒ 抛 ApiError(403)，页面提示「可直接手打物料编码」。
 *   - 宽松版（`listActiveMaterials` / `searchMaterials`）**不动**：它们只在 Setup/策略页用，
 *     那些页面的角色本来就持 aps.setup.view。
 *   - ⚠️ 根治口径：后端应在 **CTP 域**落同结构端点（挂 aps.ctp.evaluate），
 *     本页改吃本域端点 ⇒ 不再借道 ManualEta 域（已记 P09 待办，拟出函 3号位/5号位）。
 */

import { ApiError, apsHttp } from './http'
import type { MaterialLookupItem } from './types/material'

/** fetch-suggestions 输入校验（Element Plus 会自动 trim；这里给最低门槛） */
const MIN_SEARCH_LEN = 1

/** 端点直取（失败抛错）：严格版共用，避免各处重复拼 URL */
async function fetchMaterials(params: Record<string, unknown>): Promise<MaterialLookupItem[]> {
  return apsHttp.get<MaterialLookupItem[]>({
    url: '/api/governance/lookups/materials',
    params
  })
}

/**
 * 物料候选端点清单（**按当前账号读得到的顺序**试；403 才换下一个）。
 *
 * 2026-11-26（插单评估页 403 修复）：两个端点返回**同一种结构**
 * （MaterialLookupItem：masterId/code/name/spec/uom/isActive），差别只在**挂哪个权限**：
 *  - `/api/governance/lookups/materials`（SetupRuleController.cs:341）⇒ 挂 `aps.setup.view`
 *    ⇒ **PMC（aps.planner）没有这个码 ⇒ 403**（dev 实测 pmc 403 / admin 200）；
 *  - `/api/procurement-manual-eta/materials`（ProcurementManualEtaController.cs:91）
 *    ⇒ 挂 `aps.manual_eta.view` ⇒ PMC 持（dev 实测 pmc 200）。
 *    该端点本就是 3号位 11-13 裁乙时为「消除抽屉选物料对 aps.setup.view 的跨域依赖」落的，
 *    人工到货时间页在用；此处**临时借用**（同一张物料主数据、同一种返回结构）。
 *
 * ⚠️ 根治口径：应由后端在 **CTP 域**落一个同结构端点（挂 `aps.ctp.evaluate`），
 *   本页改吃本域端点 ⇒ 不再跨域借道。已记入 P09 待办（拟出函 3号位/5号位）。
 */
const MATERIAL_SOURCES: {
  url: string
  perm: string
  build: (q: string) => Record<string, unknown>
}[] = [
  {
    url: '/api/procurement-manual-eta/materials',
    perm: 'aps.manual_eta.view',
    build: (q) => (q ? { search: q, limit: 200 } : { search: '', limit: 200 })
  },
  {
    url: '/api/governance/lookups/materials',
    perm: 'aps.setup.view',
    build: (q) => (q ? { search: q } : { activeOnly: true })
  }
]

/** 是不是「没权限」（403）。后端 403 响应体为空 ⇒ 抛的是原始 axios 错误，不是 ApiError */
function isForbidden(err: unknown): boolean {
  const e = err as { code?: number | string; response?: { status?: number } } | null
  if (!e) return false
  if (e.code === 403) return true
  return e.response?.status === 403
}

/**
 * 跨端点取物料候选：依次试上面的端点，**只有 403 才换下一个**。
 *  - 全部 403 ⇒ 抛错（页面据此提示「没有物料主数据读取权限，可直接手打编码」）
 *  - 其它错误（网络 / 5xx）⇒ 原样抛出
 *
 * ⚠️ 两个端点都 `silent: true` ⇒ 403 不弹全局英文 toast（"Request failed with status code 403"），
 *   由页面在页内用大白话说明（页内错误位是本项目的通例）。
 */
async function fetchMaterialsFromAnySource(q: string): Promise<MaterialLookupItem[]> {
  for (const src of MATERIAL_SOURCES) {
    try {
      return await apsHttp.get<MaterialLookupItem[]>({
        url: src.url,
        params: src.build(q),
        silent: true,
        noErrorRedirect: true
      })
    } catch (err) {
      if (!isForbidden(err)) throw err
    }
  }
  throw new ApiError('当前账号没有物料主数据读取权限', 403)
}

export const materialLookupApi = {
  /** 模糊匹配物料主数据（GET）
   *  - 入参 `search`：物料编码或名称片段（≥ 1 字符；后端上限由 SQL NVARCHAR(50) 决定）
   *  - 返回：MaterialLookupItem[]（已按 IsActive=1 过滤）
   *  - 失败：返回空数组（前端兜底，避免输入框抖动）
   */
  async searchMaterials(search: string): Promise<MaterialLookupItem[]> {
    const q = String(search ?? '').trim()
    if (q.length < MIN_SEARCH_LEN) return []
    try {
      return await fetchMaterials({ search: q })
    } catch {
      return []
    }
  },

  /** 全量活跃物料（GET，无 search，activeOnly=true）
   *  - 后端端点：GET /api/governance/lookups/materials?activeOnly=true
   *  - SQL：`WHERE (@ActiveOnly = 1 AND [IsActive] = 1)` + LIMIT 200
   *  - 用途：CTP 等页面「物料下拉」拉真实数据源（替代前端硬编码 7 条）
   *  - 不动后端：activeOnly 参数已存在（SetupRuleController.cs:334），按既有契约适配
   *  - 失败：返回空数组（前端兜底，下拉空态由调用方处理）
   */
  async listActiveMaterials(): Promise<MaterialLookupItem[]> {
    try {
      return await fetchMaterials({ activeOnly: true })
    } catch {
      return []
    }
  },

  /**
   * 严格版：失败**抛错**，不吞。
   *  - 供「下拉要如实告诉用户查不到 / 查失败」的页面用（CTP 插单评估的物料远程搜索）
   *  - 与上面两个宽松版的区别：宽松版把失败伪装成空列表，页面无法区分
   *    「确实没有物料」和「后端挂了」⇒ 用户会以为厂里没这个料。
   *
   * 2026-11-26：改走**跨端点链** `fetchMaterialsFromAnySource`（先本域可读的端点，
   *   403 才换下一个）—— PMC 没有 `aps.setup.view`，原来这条必 403。
   *   全部端点都 403 ⇒ 抛 `ApiError(…, 403)`，页面据此提示「可手打编码」。
   */
  async listActiveMaterialsOrThrow(): Promise<MaterialLookupItem[]> {
    return fetchMaterialsFromAnySource('')
  },

  /** 严格版模糊搜索（失败抛错，见 listActiveMaterialsOrThrow） */
  async searchMaterialsOrThrow(search: string): Promise<MaterialLookupItem[]> {
    return fetchMaterialsFromAnySource(String(search ?? '').trim())
  }
}
