/**
 * APS V1 4号位 — 路由模块
 *
 * 11 类页面（依据 4号位文档第二十一节 + v1.2 Domain专项扩展）：
 *  阶段 A（只读结果页）  Phase A：overview / order / gantt / explanation / run
 *  阶段 B（CTP/Candidate）Phase B：ctp / candidate
 *  阶段 C（规则参数）    Phase C：rules / domain
 *  阶段 D（异常/PI/MES）Phase D：pi / manual-eta / demand-protection
 *
 * 菜单生成：通过 router meta 自动构建（项目原有 generateRoutes 机制）
 *
 * RBAC（v1.2 §23.1 重新启用）：
 *  - 路由级守卫函数已就绪（src/router/guard.ts setupApsRouteGuard）
 *  - 按三波挂 meta：第一波（admin/draft 风险低）→ 第二波（PMC 写操作）→ 第三波（只读页）
 *  - 第一波当前已挂：domain（仅 SYSTEM_ADMIN）+ rules（持 rule 权限码）
 *  - 第二/三波待办：ctp/candidate/manual-eta/demand-protection（第二波）+ overview/order/gantt/explanation/run/pi（第三波）
 *
 * 菜单分组（10-16 4号位）：本文件全部是 **6 个顶级节点**，侧边栏渲染为 6 个一级菜单：
 *   ① /aps             APS 排产 —— 只留 4 个直达页：排产总览 / 甘特图/资源计划 / 异常与原因解释 / 审计日志
 *   ② /aps-demand      需求与供给     订单/需求计划 · 人工到货时间 · 生产指示位置 · 需求保护释放
 *   ③ /aps-execution   排产执行       插单评估 · 候选版本确认 · 运行与版本管理
 *   ④ /aps-master-data 基础数据与日历  排程域定义维护 · 工艺规划模式 · 资源日历维护 · 上级工作日历
 *   ⑤ /strategy-config 策略配置 —— 汇进同一份 FrozenStrategySnapshot 的 8 页，
 *                       组内顺序 = 实际操作顺序（规则集维护 → 参数集维护 → 批策略 → 换型两页 → 诊断 → 发布规则集 → 策略包版本）
 *                       ⚠️ 规则集与参数集是**两条平行链**（各自建草案、各自发布），
 *                          只在策略包版本上会合（DDL 08:9132-9133）
 *   ⑥ /rbac            角色与权限 —— 用户 / 角色 / 权限码 / 业务范围维护 4 页
 *   ②~⑥ 全是**菜单分组壳**，壳本身不是页面（Layout 包裹 + redirect 到组内首项）：
 *     - 壳**故意不挂** apsRequiredPermissions（guard.ts:72 判无权限码即放行），与现状一致
 *       （本项目菜单本就不按权限过滤，越权在点进子页时由子路由守卫拦 /403）；
 *     - 壳下叶子页一律写**绝对路径**（/aps/xxx）：Vue Router 对以 / 开头的子路径不拼父路径，
 *       页面 URL 与分组前完全一致 ⇒ 老书签、跨页 router.push、verify-rbac.mjs 的 path 断言全部零改动。
 *       面包屑保留分组名（matched = [壳节点, 该页]）：全树只有两层，不触发
 *       routerHelper.ts 的 flatMultiLevelRoutes 摊平（那会让面包屑少一层）；
 *     - 前提：routerHelper.ts 的 pathResolve 对绝对子路径原样返回，否则菜单会跳到不存在的地址。
 *   框架自带的演示版「权限管理」（router/index.ts 的 /authorization，走 mock 未接后端）已 hidden。
 *
 * 甘特图（/aps/gantt）的页签相关 meta（10-27 用户裁决：点菜单后要出页签）：
 *  - noTagsView 已撤 —— 该字段让 store.addVisitedView 直接 return，甘特图点菜单也不进页签栏。
 *  - noCache:true 是配套的：以前甘特图不在 visitedViews 里 ⇒ 从不进 keep-alive 缓存；
 *    进了页签后若参与缓存，切走再切回会命中 dhtmlx 未重算尺寸的旧实例。
 *    不缓存则每次进入都是全新实例，行为与改动前一致。
 *
 * 2026-11-21：两处 meta 调整（依据 APS_V1_3号位致4号位_P01-P13收口v0.2回执_H1-H10逐条核证裁决_
 *   回执_v1.0_20261120.md）：
 *   · `/aps/manual-eta` **追加** `apsRequiredPermissions: ['aps.manual_eta.view']`
 *     —— H10②收回计划员写码后，回执「附带知悉」要求本页 meta **按权限码二次收敛**：
 *     角色只当粗粒度入口，真正判据落到权限码（角色与权限码字段同时存在＝AND，见 guard.ts:48）。
 *     ⇒ 计划员仍持 `manual_eta.view` ⇒ 仍可进页**只读**；admin.system 持三码 ⇒ 可写。
 *   · `/aps/run` **不动 meta**，只加注释：H1 甲案要新增 `aps.admin.run`（运行治理管理员），
 *     该码 3号位 尚未落 ⇒ 前端暂以「系统管理员角色」作展示层分流（详见该 meta 注释）。
 *
 * 2026-11-21：两处 meta 再调（依据 APS_V1_P01-P13_全页面业务设计统一收口核对稿_v0.2_20261114_四项审核修订版.md
 *   §3 九类角色表 + §9 勾稽「P08 PMC＋管理员」）：
 *   · `/aps/manual-eta` 角色门控 **加 `aps.coordinator.material`**（采购担当）——
 *     稿 §3：采购担当「只维护合法 Manual ETA」⇒ 它持 edit/cancel 码，进页后可写；
 *     计划员(PMC) 在采购侧仍只读（H10② 收回写码），管理员保留全权。
 *   · `/aps/explanation` 追加角色门控 `['aps.planner','aps.admin.system']`——
 *     车间计划员拿到 `aps.plan.run`（场景7～9 发起端点码）后，仅靠权限码会把它放进 P08；
 *     稿 §9 勾稽写明 P08 = PMC＋管理员 ⇒ 角色与权限码 AND，双保险。
 *
 * 2026-11-24：`/aps/run`（P10 运行与版本管理）**改挂权限码 `aps.admin.run`**（H1 甲案第②步）。
 *   依据：0号位 2026-11-21 裁决 G-01 + 3号位 2026-11-23 落码（权限行 id=87，已部署）
 *   + 4号位 2026-11-24 覆盖式 PUT 绑定到 `aps.admin.system`（45 → 46 码）。
 *   ⇒ 原 `apsRequiredRoles: ['aps.admin.system']` 撤除（角色字段按 H1 甲案「届时角色字段可退」）。
 *     全库当前仅 `aps.admin.system` 持该码 ⇒ 实际可进范围与改前完全一致（不放大）。
 *   ⚠️ 改判后**须重新登录**：权限码随会话下发，旧会话里没有该码 ⇒ P10 入口与「人工恢复」按钮不显示。
 *
 * 2026-11-21：新增 **`/aps/order-detail`（P03 订单独立详情）**（依据
 *   APS_V1_P01-P13_全页面业务设计统一收口核对稿_v0.2_20261114_四项审核修订版.md §4 **P03**）：
 *   · 稿要求 P03 是**独立工作空间**（独立路由 + 独立页面），不再以 P02 内抽屉形态存在；
 *   · `hidden:true` ⇒ **不进侧边栏**（P03 是从 P02 行 / P07 行 / P08 深链进入的工作空间，不是菜单项）；
 *     静态路由表不过滤 hidden ⇒ 敲 URL / 老书签仍可打开；
 *   · 权限码 `aps.plan.view`，与 P04（/aps/gantt）一致（稿 §4 P03「查询服务对象与P04一致」）；
 *   · **零新端点**：本页只调 `GET /api/order-query/{orderId}/tree`
 *     （5号位 2026-11-16 矩阵 §二 B4「P03 独立详情 = 同 B3 端点」）。
 *
 * 2026-11-25：`/aps/procurement`（采购协同）**追加角色白名单**（依据
 *   APS_V1_P01-P13_业务故事线_分角色讲解与操作手册初版_v0.1_20261121.md §7.7
 *   「使用者：采购担当主用，PMC 只读」）：
 *   · 此前只挂 `aps.plan.view`，而班组（`aps.supervisor.teamlead`）等生产侧角色**也持该码** ⇒ 能进本页，
 *     看到「供应商承诺到货时间 / 未落实缺口」等**采购侧责任域**数据 ⇒ 易误判为班组/生产责任。
 *   · 加 `apsRequiredRoles: ['aps.planner','aps.admin.system','aps.coordinator.material']`（与 /aps/manual-eta 同一写法，
 *     角色与权限码 **AND**）：PMC 只读、采购担当主用、管理员全权；班组/采购侧其它角色不再进本页。
 *   · ⚠️ 已知后果：`aps.viewer.management`（管理层查看）与 `aps.admin.aps` 也持 `aps.plan.view`，
 *     按手册口径同样不再进本页；若业务要放开，在该 meta 加角色码即可。
 *   · ⚠️ 菜单**不按权限过滤**（本文件头注），侧边栏仍会列出「采购协同」⇒ 越权者点进去吃 /403（既有行为，未改）。
 *
 * 2026-11-25：`/aps/gantt`（甘特图/资源计划）**追加角色白名单**（依据同手册 §2 角色链 + §7.4 / §7.5）：
 *   · 手册 §2「采购担当：采购协同→P07→必要时P03」**不含 P04/P05**；§7.4 P04 使用者 =「PMC与生产管理获权角色」、
 *     §7.5 P05 使用者 =「计划员/班组长/员工/管理者获权」⇒ 采购担当不该进本页。
 *   · 此前只挂 `aps.plan.view`，而 `aps.coordinator.material`（采购担当）正持该码 ⇒ 能进本页；
 *     页内「甘特图/资源负荷/MES 衔接」三个页签虽已按角色关掉，但仍剩「任务清单」P05 ⇒ 本次把**整个入口**挡掉。
 *   · 加 `apsRequiredRoles`（与 /aps/procurement / /aps/manual-eta 同一写法，角色与权限码 **AND**）：
 *     admin.system / admin.aps / planner / supervisor.workshop / supervisor.teamlead / operator.production / viewer.management。
 *   · ⚠️ 白名单是**闭合集合**：班组长、员工是**用户自建**角色码，工厂换码自建角色时必须把新码补进来。
 *   · ⚠️ 总览 `/aps/overview` **不动**：手册 §7.1 P01「使用者：所有获权用户」⇒ 采购担当看总览合规。
 *
 * 2026-11-25：**按用户给定的「角色 ↔ 页面」对照表**收口侧边栏菜单可见性（本次唯一依据，优先于 v0.2 稿）：
 *   用户表（页面 ↔ 角色链）：
 *     Domain PMC            P01→P02→P03→P07/采购协同→P08→P09
 *     生产部门计划员（车间）  P05→P04→P06→P12→P11→P09
 *     生产部门班组长         P05→P06→P04→P11
 *     生产部门员工           P05→必要P06
 *     采购担当               采购协同→P07→必要时P03
 *   · 落地口径（三条，避免过度收口）：
 *     ① **只改清单里的页面**（P01～P12 + 采购协同）—— 清单外的页面（审计日志 / 治理三族 / 资源日历 等）保持现状；
 *     ② **五个业务角色按表**；表里没给链的角色（admin.system / admin.aps / viewer.management）保持现状可见；
 *     ③ 角色与权限码仍是 **AND**（见 guard.ts）⇒ 车间计划员要进 P09 插单评估，
 *        还须给 `aps.supervisor.workshop` 补 `aps.ctp.evaluate` 权限码。
 *   · 逐页改动：
 *     P01 /aps/overview      加角色白名单（只剩 PMC 链 + 三个未给链的角色）
 *     P02 /aps/order         加角色白名单（同上）
 *     P03 /aps/order-detail  加角色白名单（PMC 链 + 采购担当「必要时P03」）
 *     P04/P05/P06/P11/P12 /aps/gantt  **移出 aps.planner（PMC 链不含这四页）**
 *     P07 /aps/pegging-trace 加角色白名单（PMC 链 + 采购担当链）
 *     P09 /aps/ctp + /aps/candidate 加角色白名单（PMC 链 + 车间计划员链）
 *     生产指示位置 /aps/pi   本页不在清单里 ⇒ 维持现状，但按用户「车间计划员 需求与供给下的菜单都不用看到」
 *                            把三个生产侧业务角色挡出本页
 *   · ⚠️ 与 v0.2 稿 §3 角色表的差异（本次以用户表为准，若要回退加回角色码即可）：
 *     PMC 失去 P04 甘特/P05 清单/P06 详情/P12 负荷/P11 MES 衔接；车间计划员与班组长失去 P02/P03。
 *
 * 2026-11-26：**Domain PMC（`aps.planner`）加回 `/aps/gantt`（P04 甘特 / P11 MES 衔接 / P12 资源负荷）**
 *   （依据：用户 2026-11-26 口头指令「让 Domain PMC 也看到 P11(任务列表) P12(资源负荷页签) P04(甘特图)」）：
 *   · 11-25 按用户「角色 ↔ 页面」对照表把 `aps.planner` 从本页白名单移出（PMC 链不含 P04/P05/P06/P11/P12），
 *     本次**按同一批用户指示加回** ⇒ 该路由 `apsRequiredRoles` 加 `'aps.planner'`（角色与权限码仍 **AND**）。
 *   · 页面内三个页签的可见角色白名单（`Gantt.vue` 的 `GANTT_VIEW_ROLES` / `LOAD_VIEW_ROLES` / `MES_VIEW_ROLES`）
 *     **本就含 `'aps.planner'`** ⇒ 本路由放开 ⇒ P04 甘特图 / P12 资源负荷 / P11 MES 衔接三个页签同时可见；
 *     「任务清单」P05 本就无角色门控 ⇒ 一并可见。**页签判据未改，仍不碰权限码。**
 *   · ⚠️ 权限侧核实（11-26 dev `https://localhost:7044`，账号 `pmc`）：角色 `aps.planner` 持 10 个权限码，
 *     其中 `aps.plan.view`（P04 甘特 / P12 负荷读面）与 `aps.mes.view`（P11 MES 衔接读面）**都在**；
 *     四个端点对 pmc 实测均 **200**（gantt / resource-load / mes/status / tasks）⇒ 不存在「看得见页签却 403」。
 *
 * 2026-11-25：更正 `/aps/procurement` 路由注释里 A11 三列的**归因**（**页面与路由行为零改动**）
 *   （依据 5号位-2026-11-25-复函4号位-PC1PL5两前置明示_连接键存在系采样毛刺_344of345与485同物料对_A9可用时间列系写入缺口非漏投影_乙prime可落-给4号位抄3号位0号位.md）：
 *   - 「后端缺源」改「**来源未落实**」：关联根订单的**连接键存在**（单号[+物料]，无行级）、一 PO 多根订单；
 *     最早需用日＝全库无需求日期列；晚到＝需求侧无源（供给侧可判）。
 *   - 仍显「未提供」、仍不造「统一需用日」⇒ **三格行为不变**（PC1 裁定权归 3号位）。
 */

const Layout = () => import('@/layout/Layout.vue')

/**
 * 阶段标识：影响菜单"实现状态"角标
 *  - 'A' 已实现
 *  - B 阶段 B 待开发
 *  - C 阶段 C 待开发
 *  - D 阶段 D 待开发
 */
export const apsV1Routes: AppRouteRecordRaw[] = [
  {
    path: '/aps',
    component: Layout,
    redirect: '/aps/overview',
    name: 'ApsV1',
    meta: {
      title: 'APS 排产',
      icon: 'vi-mdi:chart-gantt',
      alwaysShow: true
    },
    children: [
      /* ===== 模块入口与结果页：不埋组，直接挂在「APS 排产」下 ===== */
      {
        path: 'overview',
        component: () => import('@/views/Aps/Overview.vue'),
        name: 'ApsOverview',
        meta: {
          title: '排产总览',
          icon: 'vi-mdi:view-dashboard-outline',
          noCache: true,
          stage: 'A',
          acceptance: 'U01 / U02 / U07',
          // 第三波 RBAC：只读页 - 需持有 aps.plan.view 权限码（5 角色均持有，全员放行）
          apsRequiredPermissions: ['aps.plan.view'],
          // 2026-11-25（用户给定的「角色 ↔ 页面」对照表）：P01 排产总览只服务 **Domain PMC** 链
          //   （Domain PMC：P01→P02→P03→P07/采购协同→P08→P09）
          //   ⇒ 车间计划员 / 班组长 / 员工 / 采购担当 链里都没有 P01 ⇒ 不进本页。
          //   未在对照表给出链的角色（admin.system / admin.aps / viewer.management）保持现状可见。
          apsRequiredRoles: [
            'aps.planner',
            'aps.admin.aps',
            'aps.admin.system',
            'aps.viewer.management'
          ]
        }
      },

      /* 甘特图/资源计划 —— 原属已撤销的「结果查看」组（10-16 用户裁决：不要这层壳） */
      {
        path: 'gantt',
        component: () => import('@/views/Aps/Gantt.vue'),
        name: 'ApsGantt',
        meta: {
          title: '甘特图/资源计划',
          icon: 'vi-mdi:chart-timeline',
          // 10-27 进页签栏（原先 noTagsView:true）；noCache:true 配套，详见文件头说明
          noCache: true,
          stage: 'A',
          acceptance: 'U01 / U06 / U14',
          // 第三波 RBAC：只读页 - 需持有 aps.plan.view
          apsRequiredPermissions: ['aps.plan.view'],
          // 2026-11-25：加**角色白名单** —— 采购担当不进本页。
          //   依据手册 §2 角色链「采购担当：采购协同→P07→必要时P03」**不含 P04/P05**，
          //   §7.4 P04 使用者 = 「PMC与生产管理获权角色」、§7.5 P05 使用者 = 「计划员/班组长/员工/管理者获权」。
          //   ⇒ 此前只挂 aps.plan.view，而 aps.coordinator.material 正好持该码 ⇒ 采购担当能进甘特页
          //     （页内三个页签已按角色关掉，只剩「任务清单」P05，但那格也不该给采购担当）。
          //   白名单（顺序与 scripts/verify-rbac.mjs 的 ROUTES 表逐字一致，源一致性守卫会比对）：
          //     aps.admin.system         系统管理员
          //     aps.admin.aps            工厂参数维护员（获权结果页面）
          //     aps.supervisor.workshop  生产部门计划员 / 车间计划员
          //     aps.supervisor.teamlead  生产部门班组长（用户自建角色码）
          //     aps.operator.production  生产部门员工（用户自建角色码）
          //     aps.viewer.management    部门管理者 / 统计人员
          //   ⚠️ 白名单是**闭合集合**：没列进去的角色码一律进不来。班组长 / 员工是**用户自建**角色码，
          //     工厂里换码自建角色时必须把新码补进来。
          //   ⚠️ aps.service.api 不在列：它 0 权限码，本来就进不来任何 plan.view 页。
          // 2026-11-25（用户给定的「角色 ↔ 页面」对照表）：**移出 aps.planner（Domain PMC）**
          //   —— 用户给的 Domain PMC 链是「P01→P02→P03→P07/采购协同→P08→P09」，
          //   **不含 P04 甘特 / P05 任务清单 / P06 任务详情 / P12 资源负荷**；
          //   这四者同属 /aps/gantt 一条路由 ⇒ 挡掉本页即挡掉这四个页签。
          //   ⚠️ 与 v0.2 稿 §角色能力表「P04 服务对象 = 部门计划员、班组长、PMC」口径**不一致**，
          //     本次以用户 2026-11-25 给定的对照表为准；若要保留 PMC 看甘特，把 'aps.planner' 加回来即可。
          // 2026-11-26（用户 11-26 口头指令）：**把 'aps.planner'（Domain PMC）加回来** ——
          //   PMC 也要看 P04 甘特图 / P11 / P12 资源负荷。页面内三个页签的可见角色白名单
          //   （Gantt.vue 的 GANTT_VIEW_ROLES / LOAD_VIEW_ROLES / MES_VIEW_ROLES）本就含 'aps.planner'
          //   ⇒ 本路由放开即三个页签同时可见（页签判据不改权限码）。
          //   ⚠️ 权限码仍是 AND：PMC 持 aps.plan.view（甘特/负荷）与 aps.mes.view（MES 衔接），
          //     11-26 dev 实测四个端点（P04 gantt / P12 resource-load / P11 mes/status / P05 tasks）对 pmc 均 200。
          apsRequiredRoles: [
            'aps.admin.system',
            'aps.admin.aps',
            'aps.planner',
            'aps.supervisor.workshop',
            'aps.supervisor.teamlead',
            'aps.operator.production',
            'aps.viewer.management'
          ]
        }
      },

      /* 异常与原因解释 —— 同上 */
      {
        path: 'explanation',
        component: () => import('@/views/Aps/Explanation.vue'),
        name: 'ApsExplanation',
        meta: {
          title: '异常与原因解释',
          icon: 'vi-mdi:alert-circle-outline',
          stage: 'A',
          acceptance: 'U09 / U20',
          // 2026-11-21（v0.2 稿 §P08 + §三 权限一致）：P08 = **Domain PMC + 系统管理员**
          //   （角色表里 P08 只挂在系统管理员与 Domain PMC 名下；车间计划员/部门管理者/统计人员没有 P08）。
          //   ⇒ 门控从 `aps.plan.view`（4 角色均持）收窄到 `aps.plan.run`
          //      （dev 实测持有者 = planner〔即 Domain PMC〕+ admin.system〔系统管理员〕）。
          //  - 2026-11-21 再收一层：车间计划员拿到 `aps.plan.run`（场景7～9 发起端点码）后，
          //    单靠权限码会把他们放进 P08 ⇒ 按稿 §9 勾稽「P08 PMC＋管理员」补**角色**门控。
          //    角色与权限码是 **AND**：域 PMC 与系统管理员都进得来，其余角色进不来。
          apsRequiredRoles: ['aps.planner', 'aps.admin.system'],
          apsRequiredPermissions: ['aps.plan.run']
        }
      },

      /* ===== 审计日志页（页面 12 §22.6 Audit / §二十四 / U42）=====
       *  - 门控用专属码 aps.audit.view（rbac.md §1.2：4 角色均持，与其余 rbac 页的
       *    aps.auth.user.edit 仅 admin.system 不同——审计是监督能力，管理层可查看）
       *  - 后端 GET /api/rbac/audit-logs（Policy=AuditView）2026-09-20 curl 实测已就绪
       *  - 10-16 用户裁决：**留在 APS 排产顶层，不进任何分组**（也不并入顶级「角色与权限」
       *    分组——那一组是「配权限」，审计是「查已发生的操作」）
       */
      {
        path: 'audit',
        component: () => import('@/views/Aps/Audit.vue'),
        name: 'ApsAudit',
        meta: {
          title: '审计日志',
          icon: 'vi-ant-design:audit-outlined',
          noCache: true,
          stage: 'E',
          acceptance: 'U42 / §22.6 Audit / §二十四',
          apsRequiredPermissions: ['aps.audit.view']
        }
      }
    ]
  },

  /* ===== 「需求与供给」分组（10-16 4号位第二轮：由 APS 排产内提到**与其平级**）=====
   *  - 本组 4 页 URL 仍是 /aps/xxx（绝对路径 ⇒ 老书签 / router.push / verify-rbac 断言零改动），
   *    壳 path='/aps-demand' 只是菜单分组，不是页面
   *  - 组内顺序 = 使用顺序：订单/需求计划（输入单据）→ 人工到货时间（供给 ETA 修正）
   *    → 生产指示位置（这批货现在在哪个位置）→ 需求保护释放（冻结需求的释放通道）
   * ⚠️ 父分组**故意不挂** apsRequiredPermissions：guard.ts:72 判无权限码即放行，
   *    菜单本就不按权限过滤，越权在点进子页时由子路由守卫拦 /403。
   */
  {
    path: '/aps-demand',
    component: Layout,
    redirect: '/aps/order',
    name: 'ApsGroupDemand',
    meta: {
      title: '需求与供给',
      icon: 'vi-mdi:truck-delivery-outline',
      alwaysShow: true
    },
    children: [
      {
        path: '/aps/order',
        component: () => import('@/views/Aps/Order.vue'),
        name: 'ApsOrder',
        meta: {
          title: '订单/需求计划',
          icon: 'vi-mdi:clipboard-list-outline',
          stage: 'A',
          acceptance: 'U03 / U04 / U05',
          // 第三波 RBAC：只读页 - 需持有 aps.plan.view
          apsRequiredPermissions: ['aps.plan.view'],
          // 2026-11-25（用户给定的「角色 ↔ 页面」对照表）：P02 订单交付总览只服务 **Domain PMC** 链
          //   ⇒ 车间计划员 / 班组长 / 员工 / 采购担当 链里没有 P02 ⇒ 不进本页。
          apsRequiredRoles: [
            'aps.planner',
            'aps.admin.aps',
            'aps.admin.system',
            'aps.viewer.management'
          ]
        }
      },
      /* P03 订单独立详情 —— **不进侧边栏**（hidden），只从 P02 行 / P07 行 / P08 深链进入。
       *
       * 2026-11-21：新建（依据《APS_V1_P01-P13 全页面业务设计统一收口核对稿 v0.2》§4 P03
       *   「订单独立详情【确认】」）：
       *   · 稿要求 P03 是**独立工作空间**（更大空间 + 深层节点检索 + 分享稳定链接 +
       *     返回上一个 P02 筛选位置）⇒ 独立路由 + 独立页面，**不再塞在 P02 抽屉里**。
       *   · 稿要求「与 P02 原页展开使用**同一树、同一数据和同一正式PV**」⇒ 本页只调
       *     `GET /api/order-query/{orderId}/tree`（5号位 2026-11-16 矩阵 §二 B4
       *     「P03 独立详情 = 同 B3 端点，零新端点」），**不建第二套计算**。
       *   · 稿要求「查询服务对象与 P04 一致」⇒ 权限码与 P04（/aps/gantt）同为 `aps.plan.view`。
       *   · `hidden:true` 只影响菜单渲染（useRenderMenuItem.tsx:19 过滤），
       *     静态路由表不过滤 ⇒ 敲 URL / 老书签仍可打开（与 /aps/setup/exact 同理）。
       */
      {
        path: '/aps/order-detail',
        component: () => import('@/views/Aps/OrderDetail.vue'),
        name: 'ApsOrderDetail',
        meta: {
          title: '订单独立详情',
          icon: 'vi-mdi:file-tree',
          hidden: true,
          noCache: true,
          stage: 'A',
          acceptance: 'P03',
          // 第三波 RBAC：只读页 - 需持有 aps.plan.view（与 P04 /aps/gantt 一致）
          apsRequiredPermissions: ['aps.plan.view'],
          // 2026-11-25（用户给定的「角色 ↔ 页面」对照表）：P03 只在 **Domain PMC** 链
          //   与 **采购担当** 链（「采购协同→P07→必要时P03」）里出现 ⇒ 这两个角色可进。
          apsRequiredRoles: [
            'aps.planner',
            'aps.coordinator.material',
            'aps.admin.aps',
            'aps.admin.system',
            'aps.viewer.management'
          ]
        }
      },
      {
        path: '/aps/manual-eta',
        component: () => import('@/views/Aps/ManualEta.vue'),
        name: 'ApsManualEta',
        meta: {
          title: '人工到货时间',
          icon: 'vi-mdi:truck-delivery-outline',
          stage: 'D',
          acceptance: 'P1-7 / 4号位文档第 11 节',
          // 第二波 RBAC：人工到货 ETA 的**写**属采购担当，读属计划员/管理员
          //  - 与 ManualEta.vue 内部权限码门控（has('aps.manual_eta.edit')）一致；路由级做粗粒度
          //  - v1.2 DDL：用后端系统角色码 aps.planner + aps.admin.system
          //  - 2026-11-21（H10② 附带知悉）：**按权限码二次收敛** —— 角色只当粗粒度入口，
          //    判据落到 `aps.manual_eta.view`；计划员已收回 edit/cancel ⇒ 进页只剩只读。
          //  - 2026-11-21（v0.2 核对稿 §3 采购担当「只维护合法 Manual ETA」）：
          //    放开 `aps.coordinator.material`（采购担当）进本页 —— 它持 edit/cancel ⇒ 页内写按钮可见。
          //    角色与权限码是 **AND**：缺任一项即拦下。
          apsRequiredRoles: ['aps.planner', 'aps.admin.system', 'aps.coordinator.material'],
          apsRequiredPermissions: ['aps.manual_eta.view']
        }
      },
      {
        path: '/aps/pi',
        component: () => import('@/views/Aps/Pi.vue'),
        name: 'ApsPi',
        meta: {
          // 2026-10-17 改名：原「供给来源追溯」是自拟名，冻结文档零命中。
          // 2026-11-12 再改：去掉字母「PI」（工厂用户看不懂缩写），
          // 中文名取冻结 01:567「生产指示位置计算」/ 01:786「生产指示位置可能事实包」，
          // 与 07:4042「ProductionInstructionPositionSnapshot（生产指示位置最小快照表）」同源。
          title: '生产指示位置',
          icon: 'vi-mdi:package-variant-closed',
          stage: 'D',
          acceptance: 'U16',
          // 第三波 RBAC：只读页 - 需持有 aps.plan.view
          apsRequiredPermissions: ['aps.plan.view'],
          // ⚠️ 2026-11-25 更正（用户给定的「角色 ↔ 页面」对照表）：
          //   本页是「生产指示位置」，**不是** P11 MES衔接 —— P11 是 /aps/gantt 页内的「MES 衔接」页签
          //   （v0.2 稿 §4 P12「复用 /aps/gantt 资源负荷页签」同理），本页不在用户给的 P01～P12 清单里。
          //   ⇒ 按「未在清单里的页面保持现状」处理：只按用户 2026-11-25「生产部门计划员 需求与供给下的
          //     菜单都不用看到」，把三个生产侧业务角色（计划员 / 班组长 / 员工）挡在本页之外；
          //     Domain PMC / 采购担当 / 管理层 / 管理员 维持现状可见。
          apsRequiredRoles: [
            'aps.planner',
            'aps.coordinator.material',
            'aps.admin.aps',
            'aps.admin.system',
            'aps.viewer.management'
          ]
        }
      },
      {
        path: '/aps/pegging-trace',
        component: () => import('@/views/Aps/PeggingTrace.vue'),
        name: 'ApsPeggingTrace',
        meta: {
          // 冻结 06 v1.38 §7.2 / 09 v2.0 §六 / 03 v2.0 / 13 v1.8 §七 统一要求「Supply/Pegging追溯」。
          // 中文名取冻结术语的意译「供需追溯」（≤6 字，与「规则版本对比」等同组页面同长度量级）。
          title: '供需追溯',
          icon: 'vi-mdi:source-branch',
          stage: 'D',
          acceptance: '06 §7.2 / 09 §六 / 13 §七 Supply-Pegging追溯',
          // 后端 `PeggingTraceController` 的 Policy 同为 PermissionCodes.PlanView
          apsRequiredPermissions: ['aps.plan.view'],
          // 2026-11-25（用户给定的「角色 ↔ 页面」对照表）：P07 供给追溯 只在
          //   「Domain PMC P01→P02→P03→P07/采购协同→P08→P09」与「采购担当 采购协同→P07→必要时P03」两条链里
          //   ⇒ 生产部门三角色按链不进本页。
          apsRequiredRoles: [
            'aps.planner',
            'aps.coordinator.material',
            'aps.admin.aps',
            'aps.admin.system',
            'aps.viewer.management'
          ]
        }
      },
      {
        /* ===== 采购协同（PO 行主表）=====
         * 5号位 2026-11-16《P01～P13＋采购协同 页面—接口实施矩阵 v0.1》A9/A11/A12/A13 行：
         *  - 数据面 A9  GET /api/supply-fact-trace（供给事实行：采购/在途/到厂未入库/已收货）
         *  - 数据面 A13 GET /api/procurement-manual-eta（人工到货，只读关联）
         *  - A11 三列（关联根订单/最早需用日/晚到）**来源未落实** ⇒ 显「未提供」，不造「统一需用日」
         *    ⚠️ 2026-11-25 勘正（5号位 复函）：关联根订单的**连接键存在**（单号[+物料]）但行级不可分、
         *    一 PO 多根订单；最早需用日＝全库无需求日期列；晚到＝需求侧无源
         *  - A12（D-01 版本间新增/变化筛选）缺源 ⇒ 页面置灰（v0.2 §8.1 D-01 允许 V1.1）
         * ⚠️ 菜单名用 5号位矩阵里的原词「采购协同」；**正式菜单名签发权在 0号位**
         *    （我方 11-17 函 Q2 未闭）⇒ 若 0号位另发名字，改这里一处即可。
         * ⚠️ 后端 `SupplyFactTraceController` 的 Policy 同为 PermissionCodes.PlanView
         */
        path: '/aps/procurement',
        component: () => import('@/views/Aps/Procurement.vue'),
        name: 'ApsProcurement',
        meta: {
          title: '采购协同',
          icon: 'vi-mdi:truck-fast',
          noCache: true,
          stage: 'D',
          acceptance: 'P07 / 矩阵 A9·A11·A12·A13',
          // 2026-11-25：按《APS V1 P01-P13 业务故事线 分角色讲解与操作手册 v0.1》§7.7
          //  「使用者：采购担当主用，PMC 只读」加**角色白名单**（与 /aps/manual-eta 同一写法，AND 语义）：
          //  - aps.plan.view 太粗：班组（aps.supervisor.teamlead）等生产侧角色也持该码 ⇒ 能进本页，
          //    看到「供应商承诺到货时间 / 未落实缺口」等**采购侧责任域**数据，易误判成班组责任。
          //  - 角色与权限码是 **AND**：缺任一项即拦下。
          //  - ⚠️ 后果（已知）：aps.viewer.management / aps.admin.aps 也持 plan.view，
          //    按手册口径不再进本页；若业务上要放开，往这一行加角色码即可。
          apsRequiredRoles: ['aps.planner', 'aps.admin.system', 'aps.coordinator.material'],
          apsRequiredPermissions: ['aps.plan.view']
        }
      },
      {
        path: '/aps/demand-protection',
        component: () => import('@/views/Aps/DemandProtection.vue'),
        name: 'ApsDemandProtection',
        meta: {
          title: '需求保护释放',
          icon: 'vi-mdi:shield-lock-outline',
          stage: 'D',
          acceptance: 'P1-11 / 4号位文档第 13 节',
          // 第二波 RBAC：PMC 专属（需求保护释放是计划员的领域操作）
          //  - 与 DemandProtection.vue 内部权限码门控（has('aps.demand_protection.release')）一致；
          //    路由级做粗粒度（dev seed 下 aps.planner 不持有 release 权限码，仅 aps.admin.system 持有）
          //  - v1.2 DDL：用后端系统角色码 aps.planner + aps.admin.system
          apsRequiredRoles: ['aps.planner', 'aps.admin.system']
        }
      }
    ]
  },

  /* ===== 「排产执行」分组（与「APS 排产」平级）=====
   *  - 插单评估（CTP 试算）→ 候选版本确认（真正激活一个排程结果）→ 运行与版本管理（落库 + 推 MES）
   */
  {
    path: '/aps-execution',
    component: Layout,
    redirect: '/aps/ctp',
    name: 'ApsGroupExecution',
    meta: {
      title: '排产执行',
      icon: 'vi-mdi:target',
      alwaysShow: true
    },
    children: [
      {
        path: '/aps/ctp',
        component: () => import('@/views/Aps/Ctp.vue'),
        name: 'ApsCtp',
        meta: {
          title: '插单评估',
          icon: 'vi-mdi:target',
          stage: 'B',
          acceptance: 'U08 / U09 / U11 / U15',
          // 第二波 RBAC：需持有 aps.ctp.evaluate 权限码（PMC / SYSTEM_ADMIN 持有）
          //  - CTP 试算是写操作；VIEWER 只持 aps.ctp.view 不持 evaluate → 被守卫拒绝
          apsRequiredPermissions: ['aps.ctp.evaluate'],
          // 2026-11-25（用户给定的「角色 ↔ 页面」对照表）：P09 场景评估 只在
          //   「Domain PMC …→P09」与「生产部门计划员 …→P09」两条链里
          //   ⇒ 白名单含车间计划员；班组长 / 员工 / 采购担当 按链不进。
          //   ⚠️ 车间计划员要真正进本页，还须在「角色管理」页给 aps.supervisor.workshop 补
          //     `aps.ctp.evaluate` 权限码（角色与权限码是 AND）—— dev 现状它只有 plan.run 等 5 码。
          apsRequiredRoles: ['aps.planner', 'aps.supervisor.workshop', 'aps.admin.system']
        }
      },
      {
        path: '/aps/candidate',
        component: () => import('@/views/Aps/Candidate.vue'),
        name: 'ApsCandidate',
        meta: {
          title: '候选版本确认',
          icon: 'vi-mdi:compare-horizontal',
          stage: 'B',
          acceptance: 'U10 / U11 / U12 / U13 / U14',
          // 第二波 RBAC：需持有 aps.candidate.confirm 权限码（PMC / SYSTEM_ADMIN 持有）
          //  - Candidate 激活是写操作；U11/U12 WHATIF 场景已由 canActivate 字段控制按钮，路由级仅做粗粒度门控
          apsRequiredPermissions: ['aps.candidate.confirm'],
          // 2026-11-25（用户给定的「角色 ↔ 页面」对照表）：P09 候选确认 与 /aps/ctp 同一批角色
          //   （Domain PMC + 生产部门计划员）⇒ 车间计划员进得来（它持 aps.candidate.confirm）。
          apsRequiredRoles: ['aps.planner', 'aps.supervisor.workshop', 'aps.admin.system']
        }
      },
      {
        path: '/aps/run',
        component: () => import('@/views/Aps/Run.vue'),
        name: 'ApsRun',
        meta: {
          // 2026-11-20 菜单改名（依据 用户 2026-11-20 指示）：「运行与下发」→「运行与版本管理」
          //   ⇒ 与 v0.2 稿 P10「运行与 PlanVersion 管理」叫法对齐（这一页管的是 Run 与 PlanVersion，
          //     MES 下发只是它其中一格）。
          title: '运行与版本管理',
          icon: 'vi-mdi:server-network',
          noCache: true,
          stage: 'A',
          acceptance: 'U01 / U02 / U19 / U16-U18',
          // 2026-11-20 门控改口径（v0.2 稿 §4 P10「**只限系统管理员进入**」）：
          //   原口径 `aps.plan.view` —— PMC 也持有 ⇒ PMC 进得来也能点「人工恢复」。
          //   现口径：**系统管理员角色**（本项目 aps.admin.system = 系统管理员）。
          // 2026-11-21（H1 甲案，当时**不动 meta**）：3号位 将新增权限码 `aps.admin.run`
          //   （运行治理管理员；计划员不持；普通候选创建与局部重排仍挂 `aps.plan.run` 不动）。
          //   ⇒ 落码后 4号位 的两步：①「角色管理→分配权限」把 `aps.admin.run` 绑到 `aps.admin.system`
          //      （覆盖式 PUT：先 GET 全量 → 追加 → 全集 PUT）；② 本 meta 改挂
          //      `apsRequiredPermissions: ['aps.admin.run']`（届时角色字段可退）。
          // 2026-11-24（H1 甲案**第②步，本次改挂**）：前置已满足 ——
          //   ① 码已落库并已部署：权限行 id=87「运行治理管理员」（3号位 2026-11-23 建）；
          //      dev 实测 admin 调 `POST /api/governance/run/{id}/recover` 得 400「ScheduleRun 不存在」
          //      ⇒ 端点侧策略已注册并通过授权（pmc 同端点得 403）。
          //   ② 4号位 已于 2026-11-24 以覆盖式 PUT 把该码绑到 `aps.admin.system`（45 → 46 码）。
          //   ⇒ 本 meta 由角色字段改挂权限码字段，角色字段按 H1 甲案「届时角色字段可退」**撤除**
          //     （持码角色即可进 P10）。⚠️ 全库当前仅 `aps.admin.system` 持该码
          //     ⇒ 实际可进范围与改前**完全一致**（不放大、不缩小）。
          apsRequiredPermissions: ['aps.admin.run']
        }
      }
    ]
  },

  /* ===== 「基础数据与日历」分组（与「APS 排产」平级）=====
   *  - 排程域定义维护 = 排在哪（工厂/部门范围）
   *  - 工艺规划模式 = 工序走哪条工艺路线
   *  - 资源日历维护 / 上级工作日历 = 资源什么时候能排（v1.4 §三/§九 三级继承）
   *  - 与顶级「策略配置」分组的分工：本组管**资源的静态前提**，策略配置组管**排产规则与参数**；
   *    两者都是排产输入，但分别喂给不同引擎环节
   */
  {
    path: '/aps-master-data',
    component: Layout,
    redirect: '/aps/domain',
    name: 'ApsGroupMasterData',
    meta: {
      title: '基础数据与日历',
      icon: 'vi-mdi:sitemap-outline',
      alwaysShow: true
    },
    children: [
      /* 排程域定义维护（v1.2 Domain专项 Pkg-3） */
      {
        path: '/aps/domain',
        component: () => import('@/views/Aps/Domain.vue'),
        name: 'ApsDomain',
        meta: {
          title: '排程域定义维护',
          icon: 'vi-mdi:sitemap-outline',
          stage: 'C',
          acceptance: 'Domain专项 §四 / Pkg-3',
          // 第一波 RBAC：仅系统管理员可进（与 Domain.vue 按钮级 canWrite 一致）
          //  v1.2 DDL：用后端系统角色码 aps.admin.system（不再用 SYSTEM_ADMIN 别名）
          apsRequiredRoles: ['aps.admin.system']
        }
      },

      /* ===== 工艺规划属性治理（3 号位 2026-09-23 T1 交付件）=====
       *  - 后端 2 端点：GET /api/governance/routing-operations?materialId=
       *                 PUT /api/governance/routing-operations/{id}/planning-mode
       *  - 权限：view=aps.rule.view / edit=aps.rule.edit（**复用 Rule 码**，零权限种子变更）
       *  - 路由级 OR 语义：持任一权限码即可访问（VIEWER 持 view 可进）
       *  - 红线（0号位 2026-09-23 Q1 裁决）：
       *    #5 接口即契约：本路由不嵌入 Rules.vue，独立维护页（避免混入规则参数主表）
       *    #6 仅 UPDATE 值（DML），无 DDL；sp_SyncRoutingData 不 MERGE OPM
       *  - 依据：frontNew/docs/APS_V1_OPM治理API_S2S3_3号位致4号位_v1.0_20260923.md
       */
      {
        path: '/aps/operation-planning-mode',
        component: () => import('@/views/Aps/Opm.vue'),
        name: 'ApsOperationPlanningMode',
        meta: {
          title: '工艺规划模式',
          icon: 'vi-mdi:cog-transfer-outline',
          noCache: true,
          stage: 'C',
          acceptance: '3号位 T1 OPM 治理 / 字段三来源原则',
          // 路由守卫 OR 语义：持任一权限码即可访问
          //  - aps.rule.view（admin.system / admin.aps / viewer 持；planner 不持）
          //  - aps.rule.edit（仅 admin.aps / admin.system 持）
          apsRequiredPermissions: ['aps.rule.view', 'aps.rule.edit']
        }
      },

      /* ===== 设备资源日历 / 人工能力槽维护（v1.4 三级继承第 3 级 + 5号位 2026-09-24 对接函）=====
       *  - 后端：/api/resource-calendar/*（设备 Resource + ResourceCalendarSlot）
       *          /api/manual-capacity/*（人工能力槽 ManualCapacitySlot + ManualCapacitySlotCalendar）
       *  - 单页 3 Tab：设备资源日历 / 人工能力槽 / 人工槽日历
       *  - 层级定位：工厂 → 部门 → 设备/人工槽 的**第 3 级**；第 1/2 级在「上级工作日历」页
       *  - 权限码：设备 aps.resource_calendar.{view,edit,delete}
       *            人工 aps.manual_capacity.{view,edit,delete}
       *            路由守卫 OR 语义：持 view 任一即可进（按钮级按 edit/delete 细分）
       *  - 红线（v1.4 §23 + 废止清单 O-024，已覆盖 v1.3 §九）：**「本级无窗口 = 不可排」不再是判据**；
       *    本级 MISSING 允许继承上级已认证窗口，仅三级计算后仍无权威合法窗口才判不可排；
       *    「禁止按 7×24 缺省兜底」红线未变，只是适用层级后移到"三级皆无"
       */
      {
        path: '/aps/resource-calendar',
        component: () => import('@/views/Aps/ResourceCalendar.vue'),
        name: 'ApsResourceCalendar',
        meta: {
          title: '资源日历维护',
          icon: 'vi-mdi:calendar-clock-outline',
          noCache: true,
          stage: 'C',
          acceptance: 'v1.3 §三/§五 / 5号位 2026-09-24 对接函',
          apsRequiredPermissions: ['aps.resource_calendar.view', 'aps.manual_capacity.view']
        }
      },

      /* ===== 工厂/部门上级工作日历（v1.4 §三 / §九 + 5号位 2026-10-13 对接函）=====
       *  - 后端：/api/production-work-calendar/*（6 端点：list/upsertWeekly/createException/closeOpen/closeRow/deleteRow）
       *  - 三态语义：WORK 显式可用 / OFF 显式停机（绝不被上级 WORK 复活）/ MISSING = 无行（继承上级）
       *  - 三级继承：FACTORY → DEPARTMENT → 资源（设备 / 人工槽），StageCode 不是固定第 4 层
       *  - 权限码：暂复用 aps.resource_calendar.{view,edit,delete}（5号位 函 §〇.2：G4 前不新增码）
       *            路由守卫 OR 语义：持 view 可进；按钮级按 edit/delete 细分
       *  - ⚠️ 状态：v1.4 = G1 候选，G4 公告前本路由供联调/备料；上线后按 G4 终版微调
       */
      {
        path: '/aps/production-work-calendar',
        component: () => import('@/views/Aps/ProductionWorkCalendar.vue'),
        name: 'ApsProductionWorkCalendar',
        meta: {
          title: '上级工作日历',
          icon: 'vi-mdi:calendar-week-outline',
          noCache: true,
          stage: 'C',
          acceptance: 'v1.4 §三/§九 / 5号位 2026-10-13 PWC 函',
          apsRequiredPermissions: ['aps.resource_calendar.view']
        }
      }
    ]
  },

  /* ===== 策略配置分组（10-16 4号位：把「排产前要先配什么」的页面归堆；10-22 增参数集页）=====
   * 组内各页配的东西**全部汇进同一份 FrozenStrategySnapshot**，是排产的直接输入：
   *   规则集版本 → ① 需求优先级 + ⑦ 换型规则（明确 / 默认两页写的就是 ⑦）
   *   参数集版本 → ②~⑥ 五主题（在「参数集维护」页编辑；**独立主表**，不是规则集的子集）
   *   ⑧ 批策略 → 由「批策略」单独一页产出，不在参数集五主题里
   * 排产时引擎只认「策略包版本」这一个入口（FrozenStrategySnapshotProvider 以
   * strategyProfileVersionId 为键，反查 StrategyProfileVersion.RuleSetVersionId / ParameterSetVersionId），
   * 两者都必须 PUBLISHED ⇒ **发布是两级**，组内顺序即实际配置顺序。
   *
   * 10-16 用户要求移出 APS 排产、与其平级 ⇒ 本条是 apsV1Routes 的**顶级兄弟节点**，
   *   用 Layout 包裹（与 /aps 同级，菜单渲染为可展开的一级菜单）。
   * ⚠️ 子路由一律用**绝对路径**（/aps/xxx）而非相对路径：Vue Router 对以 / 开头的子路径不再拼接父路径，
   *    父节点 path='/strategy-config' 只是菜单分组壳，7 页 URL 仍是 /aps/xxx ⇒ 老书签、
   *    SetupUncovered.vue 的 router.push、Rules.vue:764 的跳转、verify-rbac.mjs 的 path 断言全部零改动。
   *    vue-router 4.5 实测：父路径非前缀时 /aps/rules 的 matched 仍是 [本节点, 该页]，
   *    Layout 会正常渲染（4.0 及以前不成立，若将来升级 vue-router 需重测）。
   * ⚠️ 菜单 index 依赖 routerHelper.ts 的 pathResolve 拼父路径 —— 已同步改为「绝对子路径原样返回」，
   *    否则菜单会跳到 /strategy-config/aps/rules。改动前全仓无绝对子路由，故既有菜单零影响。
   * ⚠️ 父路由**故意不挂** apsRequiredPermissions：guard.ts:72 判无权限码即放行，
   *    与现状一致（本项目菜单本就不按权限过滤，越权在点进去时由子路由守卫拦）。
   */
  {
    path: '/strategy-config',
    component: Layout,
    name: 'ApsStrategyConfig',
    redirect: '/aps/strategy-profile',
    meta: {
      title: '策略配置',
      icon: 'vi-mdi:tune-variant',
      alwaysShow: true
    },
    children: [
      /* --- ① 规则集维护（本页只管规则集；参数集已独立成「参数集维护」页）---
       * RBAC：2026-10-28（3号位 自裁 W-2）**放开 aps.rule.view 只读入口** ——
       *   viewer 持 aps.rule.view ⇒ 可进本页只读查看规则集/版本/段位；
       *   页内所有写动作仍按 aps.rule.edit（新建/编辑/删除/新建草稿/保存段位）
       *   与 aps.rule.publish（校验/发布/停用）逐个显隐 ⇒ view 进入天然只读。
       *   后端读端点均挂 RuleView（GET rule-sets / rule-set/{id}/versions /
       *   rule-set/version/{id} / version/diff / version/{id}/validate）。
       *   PMC（aps.planner）**不持** aps.rule.view / edit / publish → 仍被守卫拒绝跳 /403
       *   （PMC 的换型规则只读入口在 /aps/setup/* 三页）。 */
      {
        path: '/aps/rules',
        component: () => import('@/views/Aps/Rules.vue'),
        name: 'ApsRules',
        meta: {
          // 2026-10-22 改名：本页**只管规则集**（参数集已独立成「参数集维护」页）
          title: '规则集维护',
          icon: 'vi-mdi:cog-outline',
          stage: 'C',
          acceptance: 'U21 / U22',
          // RBAC：rule.view / rule.edit / rule.publish 任一（OR 语义）⇒ 见上方块注释
          apsRequiredPermissions: ['aps.rule.view', 'aps.rule.edit', 'aps.rule.publish']
        }
      },

      /* --- ①' 参数集（独立一族，与规则集**平行**，不是它的子集）---
       * 冻结 DDL：ParameterSet 08:9064 / ParameterSetVersion 08:9081
       * 内容 = 5 主题 JSON（lock / supply / procurement / solverStrategy / candidateGuardrail）
       * 权限码**独立**：aps.parameter.{view, edit, publish}
       *   ⚠️ `aps.rule.publish` **不覆盖**参数集发布（后端 Controller:229 挂 ParameterPublish）——
       *      这是 2026-10-22 前把参数集塞进规则集页时最大的错位。
       * 两族只在 StrategyProfileVersion 上会合（08:9132-9133），各自建草案、各自发布。
       */
      {
        path: '/aps/parameter-set',
        component: () => import('@/views/Aps/ParameterSets.vue'),
        name: 'ApsParameterSets',
        meta: {
          title: '参数集维护',
          icon: 'vi-mdi:format-list-bulleted-type',
          stage: 'C',
          acceptance: 'U21 / U22',
          apsRequiredPermissions: [
            'aps.parameter.view',
            'aps.parameter.edit',
            'aps.parameter.publish'
          ]
        }
      },

      /* --- ② 配 ⑧ 批策略（Material + 部门维度的可拆批 / 可合批）--- */
      {
        path: '/aps/task-split-rule-config',
        component: () => import('@/views/Aps/TaskSplitRuleConfig.vue'),
        name: 'ApsTaskSplitRuleConfig',
        meta: {
          title: '批策略',
          icon: 'vi-mdi:stack-exchange',
          noCache: true,
          stage: 'C',
          acceptance: '3号位 v1.0 契约 / Batch Policy 治理 / DB-003',
          // 路由守卫 OR 语义：持任一权限码即可访问（与 OPM 一致，复用 Rule 码）
          apsRequiredPermissions: ['aps.rule.view', 'aps.rule.edit']
        }
      },

      /* ===== ③ 换型规则两页（Setup 专项指导 v1.2 最终收口版 §四 / §五 / §19.2）=====
       * 后端 13 端点全在 /api/governance/setup-rules/* + /api/governance/operation-resource-eligibility
       * 权限码：aps.setup.{view, edit, publish}（不要用 aps.rule.* 错位）
       *   - VIEWER 仅持 view，可读
       *   - aps.admin.aps 持 view + edit + publish，可维护 DRAFT + 发布
       *   - aps.admin.system 持全部
       * 业务键（§五）：部门 / 阶段 / 当前工序 / 设备 / 前产品 / 后产品
       *   - 命中优先级：明确产品转换规则 > 当前工序+当前设备默认规则 > 0 分钟兜底
       *   - 同产品连续生产 = 0 分钟（除非 A→A 的 EXACT 显式配置）
       *   - 换型分钟 > 0
       *   - 仅 DRAFT 状态的规则集版本可编辑
       *
       * 2026-10-28 用户拍板：⑦ 的增删改并入「规则集维护 → 换型规则」页签，
       * 这两页**从侧边栏隐藏**（meta.hidden）但**路由保留**：
       *   - 静态路由表不按 hidden 过滤（permission.ts generateRoutes('static')），直接敲 URL 仍可打开；
       *   - 保留 /aps/setup/exact 是因为 SetupUncovered.vue 的 router.push、verify-rbac.mjs 的
       *     path 断言、以及老书签都依赖它；
       *   - 菜单渲染侧 useRenderMenuItem.tsx:19 会过滤 meta.hidden。
       */
      {
        path: '/aps/setup/exact',
        component: () => import('@/views/Aps/SetupExact.vue'),
        name: 'ApsSetupExact',
        meta: {
          title: '明确产品转换',
          icon: 'vi-mdi:swap-horizontal-bold',
          hidden: true,
          noCache: true,
          stage: 'C',
          acceptance: 'Setup v1.2 §五 / §19.2',
          apsRequiredPermissions: ['aps.setup.view', 'aps.setup.edit']
        }
      },
      {
        path: '/aps/setup/default',
        component: () => import('@/views/Aps/SetupDefault.vue'),
        name: 'ApsSetupDefault',
        meta: {
          title: '默认换型规则',
          icon: 'vi-mdi:cog-outline',
          hidden: true,
          noCache: true,
          stage: 'C',
          acceptance: 'Setup v1.2 §四 / §19.2',
          apsRequiredPermissions: ['aps.setup.view', 'aps.setup.edit']
        }
      },

      /* --- ④ 只读诊断：哪对产品转换没规则（0 分钟兜底），从这里回填上面两页 --- */
      {
        path: '/aps/setup/uncovered',
        component: () => import('@/views/Aps/SetupUncovered.vue'),
        name: 'ApsSetupUncovered',
        meta: {
          title: '缺失规则查询',
          icon: 'vi-mdi:help-circle-outline',
          noCache: true,
          stage: 'C',
          acceptance: 'Setup v1.2 §19.2',
          apsRequiredPermissions: ['aps.setup.view']
        }
      },

      /* --- ⑤ 换型规则逐条 Diff：从「规则集维护 → 版本对比」页签下钻，不再占菜单 ---
       * 2026-10-28 用户拍板：字段级 Diff 已在规则集页「版本对比」页签，
       * 本页只做换型规则 added/modified/removed 的逐条下钻，页签按钮带
       * `?ruleSetId=&versionId=&otherVersionId=` 直达。
       * ⇒ meta.hidden:true 只影响菜单渲染（useRenderMenuItem.tsx:19），
       *   静态路由表不按 hidden 过滤（permission.ts generateRoutes('static')），
       *   路由必须保留：页签下钻、老书签、verify-rbac path 断言都靠这个 URL。 */
      {
        path: '/aps/setup/diff',
        component: () => import('@/views/Aps/SetupDiff.vue'),
        name: 'ApsSetupDiff',
        meta: {
          title: '规则版本对比',
          icon: 'vi-mdi:file-compare',
          hidden: true,
          noCache: true,
          stage: 'C',
          acceptance: 'Setup v1.2 §19.2',
          apsRequiredPermissions: ['aps.setup.view']
        }
      },

      /* ===== ⑥ **第二级发布**：策略包版本（总开关）=====
       * @see frontNew/docs/project_strategy_profile_audit.md（10-10 审查报告 + 7 项问题）
       * 后端 12 端点全在 /api/governance/strategy-profile/* + /api/governance/strategy-profiles
       * 6 态状态机 + IsDefault 红线（UQ_StrategyProfileVersion_DefaultPublished）
       * 权限码：aps.strategy.{view, edit, publish}（DDL 真值见 PermissionCodes.cs:54-58）
       *   - VIEWER 仅持 view，可读
       *   - aps.admin.aps 持 view + edit，可维护 DRAFT
       *   - aps.admin.system 持全部，可发布
       * 菜单名取冻结文档 07 v5.1.10 §5.6「StrategyProfileVersion（策略包版本表）」的原词，
       * 与「规则集版本」「参数集版本」对齐；分组名保留「策略配置」。
       */
      {
        path: '/aps/strategy-profile',
        component: () => import('@/views/Aps/StrategyProfiles.vue'),
        name: 'ApsStrategyProfiles',
        meta: {
          title: '策略包版本',
          icon: 'vi-mdi:tune-variant',
          noCache: true,
          stage: 'C',
          acceptance: 'v1.6 4号位 补登',
          // 路由守卫 OR 语义：持任一权限码即可访问（VIEWER 持 view 可进）
          apsRequiredPermissions: ['aps.strategy.view', 'aps.strategy.edit', 'aps.strategy.publish']
        }
      }
    ]
  },

  /* ===== 「角色与权限」分组（10-16 4号位：4 个 RBAC 维护页归堆，与「APS 排产」「策略配置」平级）=====
   *  - 用户管理 / 角色管理（第一版）/ 权限码只读 / 业务范围维护（第二版）
   *  - 后端类级 [Authorize(Policy = PermissionCodes.AuthManage = "aps.auth.user.edit")]，
   *    前端 meta 必挂同一码；用 'aps.auth.role.edit' 会前端放行 / 后端 403 错位
   *  - 组内顺序 = 配置顺序：先有用户 → 再给用户配角色 → 看角色能拿哪些权限码 → 配角色的数据可见范围
   *
   * ⚠️ 同「策略配置」分组：这是 apsV1Routes 的**顶级兄弟节点**（Layout 包裹），
   *    4 个子路由写**绝对路径**（/aps/rbac-*），父路径 /rbac 只是菜单分组壳 ⇒ URL 与搬动前完全一致，
   *    verify-rbac.mjs 按 path 断言的 12 条零改动。
   * ⚠️ 框架自带的演示版「权限管理」（router/index.ts 的 /authorization，走 mock 未接后端）已 hidden，
   *    见该文件同处注释。真正的角色权限维护只有本组这 4 页。
   * ⚠️ 父路由**故意不挂** apsRequiredPermissions：与另两个分组同理，菜单不按权限过滤，
   *    越权在点进去时由子路由守卫拦（guard.ts:72 判父节点无权限码即放行）。
   */
  {
    path: '/rbac',
    component: Layout,
    name: 'ApsRbac',
    redirect: '/aps/rbac-users',
    meta: {
      title: '角色与权限',
      icon: 'vi-mdi:shield-lock-outline',
      alwaysShow: true
    },
    children: [
      {
        path: '/aps/rbac-users',
        component: () => import('@/views/Aps/RbacUsers.vue'),
        name: 'ApsRbacUsers',
        meta: {
          title: '用户管理',
          icon: 'vi-mdi:account-cog-outline',
          noCache: true,
          stage: 'E',
          acceptance: 'F-G5 / RBAC 管理 UI',
          apsRequiredPermissions: ['aps.auth.user.edit']
        }
      },
      {
        path: '/aps/rbac-roles',
        component: () => import('@/views/Aps/RbacRoles.vue'),
        name: 'ApsRbacRoles',
        meta: {
          title: '角色管理',
          icon: 'vi-mdi:shield-account-outline',
          noCache: true,
          stage: 'E',
          acceptance: 'F-G5 / RBAC 管理 UI',
          apsRequiredPermissions: ['aps.auth.user.edit']
        }
      },
      {
        path: '/aps/rbac-permissions',
        component: () => import('@/views/Aps/RbacPermissions.vue'),
        name: 'ApsRbacPermissions',
        meta: {
          title: '权限码',
          icon: 'vi-mdi:key-outline',
          noCache: true,
          stage: 'E',
          acceptance: 'F-G5 / RBAC 管理 UI',
          apsRequiredPermissions: ['aps.auth.user.edit']
        }
      },
      {
        path: '/aps/rbac-scopes',
        component: () => import('@/views/Aps/RbacScopes.vue'),
        name: 'ApsRbacScopes',
        meta: {
          title: '业务范围维护',
          icon: 'vi-mdi:map-marker-radius-outline',
          noCache: true,
          stage: 'E',
          acceptance: 'F-G5 / RBAC 管理 UI',
          apsRequiredPermissions: ['aps.auth.user.edit']
        }
      }
    ]
  }
]

export default apsV1Routes
