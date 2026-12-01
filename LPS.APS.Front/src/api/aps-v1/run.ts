/**
 * APS V1 4号位 — 运行治理 API（页面 9：运行与版本管理；2026-11-20 由「运行与下发」改名）
 *
 * @owner 3号位（runs 列表 / recover / run/candidate）+ 5号位（active-plan / domain-status）
 * @see 4号位文档第 15-16 节（页面 9）
 *
 * 2026-10-16 重整（依据《4号位致3号位/5号位·运行页联调缺口回执》）：
 *  - 删除 `getStatus()` 聚合体取数（后端 `GET /api/governance/runs` 只返 `ScheduleRunGov[]` 裸数组，
 *    端点说明已写明「不做跨域综合统计」）→ 改为 `listRuns()`，另接 5号位两个数据面
 *  - 删除 `dispatch()`：`POST /api/mes/dispatch` 请求体只有 `factoryCode`，且端点说明是
 *    「触发 MES 能力释放路由登记，不触发 2号位 排程」—— 是登记 stub，不是下发；
 *    冻结 §十 要求的链路是 4号位 → 5号位 → 2号位，前端直调也违反该链路 ⇒ MES 区块整块下线
 *  - 删除全部 mock 桩与 `APS_USE_MOCK` 分支
 *
 * 2026-11-23（依据 3号位 2026-11-20《P01-P13收口v0.2回执 H1-H10》H3）：
 *  - `recoverFailedRun` 改**零请求体**（只路径参数 `{originalRunId}`）——受影响域由后端
 *    按原失败 Run 的 `ExpectedDomainKeysJson` 继承；前端不自造域顺序、不传 reason/actor
 *    （后端不消费）。移除不再使用的 `RecoverFailedRunInput` 导入。
 *
 * 2026-11-26：`triggerReschedule` 放宽超时 + 禁跳 /500
 *  （依据 dev 实测 2026-11-26：候选运行是**同步**执行，dev 单次实测 ~51s；
 *    而 axios 实例默认超时 30s ⇒ 前端先掐断请求，DevTools 显示「已取消」，
 *    后端却仍跑完并产出候选版本 ⇒ 「写接口报错≠没写成」）。
 *  - `timeout: 180000`（30s → 180s）；
 *  - `noErrorRedirect: true`：超时不再整页跳 /500（订单页已勾选/筛选状态不能丢）。
 *
 * 2026-11-27：`listRuns` 增加可选 `silent` 开关
 *  （依据《3号位致4号位·局部插单候选BOM批次身份按需求侧来源解析_BL1裁甲_BL2裁乙_BL3收执_回执_v1.0_20261126.md》BL2 裁乙）：
 *   候选页要用 Run 列表取「本次候选未生成」的**可读原因**，该取数是**旁路**
 *   （取不到就退回普通空态），失败不应弹全局错误、也不应跳 /500 ⇒ 允许调用方声明 silent。
 *
 * 2026-11-27：`triggerReschedule` 超时 180s → 900s，**并推翻「前端断连后端照样跑完」的旧口径**
 *  （依据《3号位致4号位·候选局部插单后端闭环_请承接V2候选Run复核与V5端到端_复核请求_v1.0_20261127.md》
 *    §四 V5 端到端复核实测 + §六 差异回执）：
 *   - 实测 dev Run 999564（浏览器发起、客户端断开）errorMessage 全文
 *     「Pegging 失败 1/1：OrderId=12912678:The operation was canceled.」
 *     ⇒ **客户端断连会取消后端这一轮**，不是「后端仍会跑完并产出候选版本」。
 *   - 实测 FAMILY_CYL 域单轮 **9 分 33 秒**（Run 999565 14:10:49 → 14:20:22）
 *     ⇒ 原 `timeout: 180000` **必杀**：3 分钟就把还在算的这一轮取消掉 ⇒ 候选版本必然产不出来。
 *   ⇒ 改 `timeout: 900000`（15 分钟）；同时 `runScope.ts` 的 `businessEntryErrorText` 超时文案同步改写
 *     （旧文案「后台可能仍在创建…不要重复发起」与实测相反，会把用户引到错误结论）。
 */

import { apsHttp } from './http'
import type {
  RecoverFailedRunResult,
  ScheduleRunGovDto,
  ScheduleRunGovPage,
  TriggerRescheduleInput,
  TriggerRescheduleResult
} from './types'

export const runApi = {
  /**
   * Run 列表（3号位 `GET /api/governance/runs`）
   *  - 返回 `ScheduleRunGov[]` 裸数组，**没有任何跨域聚合**（端点说明原文）
   *  - take 缺省 = 后端不限制；页面显式传 take，避免 dev 全表拉取
   *  - ⚠️ 后端 WhenWritingNull 会省掉 null 字段（completedAt / expectedDomainKeysJson / errorMessage …）
   *  - `opts.silent`：失败时不弹全局错误（旁路取数用；见文件头 2026-11-27 变更日志）
   */
  async listRuns(take = 50, opts?: { silent?: boolean }): Promise<ScheduleRunGovDto[]> {
    const rows = await apsHttp.get<ScheduleRunGovDto[]>({
      url: '/api/governance/runs',
      params: { take },
      ...(opts?.silent ? { silent: true as const } : {})
    })
    return rows ?? []
  },

  /**
   * Run 列表**服务端分页**（3号位 2026-11-12 R4 新增端点 `GET /api/governance/runs/paged`）
   *  - 入参：`page`（1 基）/ `pageSize`（后端缺省 100、上限 200）/ `status` / `runType`
   *  - 返回 `{ items, total, page, pageSize }`：`total` 是**按业务范围过滤后**的全量条数
   *  - 服务端排序 `[StartedAt] DESC, [Id] DESC` ⇒ 翻页不会重复/漏行
   *  - 既有数组端点 `GET /api/governance/runs` 原样保留（其它消费方不受影响）
   *
   * ⚠️ 该端点**尚未部署**：调用失败时由 store 降级到 `listRuns()`（数组端点），
   *    故此处 silent + noErrorRedirect —— 不弹全局错误、不跳 /500。
   */
  async listRunsPaged(params: {
    page: number
    pageSize: number
    status?: string
    runType?: string
  }): Promise<ScheduleRunGovPage> {
    return apsHttp.get<ScheduleRunGovPage>({
      url: '/api/governance/runs/paged',
      params: {
        page: params.page,
        pageSize: params.pageSize,
        ...(params.status ? { status: params.status } : {}),
        ...(params.runType ? { runType: params.runType } : {})
      },
      silent: true,
      noErrorRedirect: true
    })
  },

  /**
   * 校验 ScheduleRun.ExpectedDomainKeysJson 冻结规则（v1.4 §十九.2）
   *  - P0-08：FULL_SCHEDULE ≥ 1 Domain；RESCHEDULE 恰 1 Domain
   *  - 后端：POST /api/governance/run/{scheduleRunId}/validate-domain-keys（空 body）
   *  - 返回 200 → 通过；400 → 冻结规则冲突，提示用户无法恢复
   *  - 前端在 recoverFailedRun 之前先调一次（预校验），避免空恢复直接 400
   */
  async validateDomainKeys(scheduleRunId: number): Promise<{ valid: boolean; message: string }> {
    try {
      await apsHttp.post<unknown>({
        url: `/api/governance/run/${scheduleRunId}/validate-domain-keys`,
        data: {}
      })
      return { valid: true, message: 'DomainKey 冻结规则校验通过' }
    } catch (err) {
      // 400 → 校验失败；其它 → 视为无效（兜底）
      const apiErr = err as { code?: number; message?: string }
      return {
        valid: false,
        message: apiErr?.message ?? `校验失败 (code=${apiErr?.code ?? '?'})`
      }
    }
  },

  /**
   * FAILED Run 恢复（§十九.2 / U19）：必须新建 ScheduleRun，不得改回 RUNNING。
   *
   * 后端：`POST /api/governance/run/{failedScheduleRunId}/recover`，**零请求体**。
   * 依据 3号位 2026-11-20《P01-P13收口v0.2回执 H1-H10》**H3**：
   *  - 端点无请求体；受影响域 = 原失败 Run 冻结的 `ExpectedDomainKeysJson`（后端继承）；
   *    新建 RUNNING + 每域 RECOVERY 壳，**旧 FAILED 不动**；审计 ActionCode=RecoverFailedRun。
   *  ⇒ 前端**不自造域顺序、不传域集合**（此前误发 `domainKeys/reason/actor`，后端不消费）。
   * ⚠️ 因为后端不接收 reason ⇒ **不得向用户宣称「恢复原因写入审计」**（假承诺）。
   */
  async recoverFailedRun(input: { originalRunId: number }): Promise<RecoverFailedRunResult> {
    return apsHttp.post<RecoverFailedRunResult>({
      url: `/api/governance/run/${input.originalRunId}/recover`
    })
  },

  /**
   * 候选重排触发（§十九.2 / 文档第 6 节 / 12 节 / 17 节）
   *  - 从 Gantt Drawer / Resource Drawer / "批量人工重排" 入口发起，针对选中 Task/Resource 的 Domain
   *  - P0-03：根据 input.runType 创建 LOCAL_RESCHEDULE（小范围）或 MANUAL_RESCHEDULE（较大范围）
   *  - 成功后前端跳到 Candidate 对比页（页面5）确认采用
   *  2026-09-17 3号位 回执后确认（@see 3号位回执_致4号位_治理端点对接确认_v1.0_20260917.md §四）：
   *   - 端点：POST /api/governance/run/candidate（GovernanceController.cs L627）
   *   - 权限码：aps.plan.run（aps.run.reschedule / aps.run.candidate 均不存在）
   *   - 入参：CreateCandidateRunRequest（字段 RunType / Purpose / DomainKey / BasePlanVersionId? / DataCutoffTime? / Remark?）
   *   - objectRefIds 砍掉（后端无此字段）；reason → Remark
   */
  async triggerReschedule(input: TriggerRescheduleInput): Promise<TriggerRescheduleResult> {
    // 字段映射为后端 CreateCandidateRunRequest（camelCase）
    //  - remark **停传**（2026-09-21 3号位 回执 §一.3：CandidateRunCreateSpec 无 Remark 属性，后端维持丢弃）
    //  - scope 条件透传（§10A；缺省不发 → 后端静默放行，旧调用兼容）
    const data: Record<string, unknown> = {
      runType: input.runType,
      purpose: input.purpose,
      domainKey: input.domainKey,
      basePlanVersionId: input.basePlanVersionId,
      dataCutoffTime: input.dataCutoffTime
    }
    if (input.scope) {
      data.scope = input.scope
    }
    return apsHttp.post<TriggerRescheduleResult>({
      url: '/api/governance/run/candidate',
      data,
      // 候选运行是**同步**执行（后端建壳 → Pegging → 回写，全过程都在这一次请求里完成）。
      // ⚠️ 2026-11-27 实测改口径：客户端断连**会取消后端这一轮**，不是「后端照样跑完」。
      //   证据：dev Run 999564（浏览器发起）errorMessage 全文
      //   「Pegging 失败 1/1：OrderId=12912678:The operation was canceled.」
      //   ⇒ 前端超时＝掐断连接＝把这一轮排产杀掉，候选版本必然产不出来。
      //   实测 FAMILY_CYL 域单轮 **9 分 33 秒**（Run 999565，14:10:49 → 14:20:22）
      //   ⇒ 原 180s 超时**必杀**：3 分钟时就把还在算的这一轮取消掉。
      //   ⇒ timeout 放宽到 900s（15 分钟，留 57% 余量）；若后端将来给出明确上限，
      //     按上限改回（此处不设 0，避免后端异常时前端无限挂起）。
      timeout: 900000,
      // 超时也不整页跳 /500（订单页已勾选的订单和筛选条件会丢）
      noErrorRedirect: true
    })
  }
}
